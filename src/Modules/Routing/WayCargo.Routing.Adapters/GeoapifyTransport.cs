using System.Buffers;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Routing.Infrastructure;

internal interface IGeoapifyState
{
    Task<byte[]?> ReadAsync(string key, CancellationToken ct);
    Task WriteAsync(string key, byte[] value, CancellationToken ct);
    Task<TimeSpan> ReserveAsync(int credits, CancellationToken ct);
    Task ChargeAsync(int credits, CancellationToken ct);
    Task DeferAsync(TimeSpan delay, bool rateLimited, CancellationToken ct);
}

internal sealed class GeoapifyTransport(
    IHttpClientFactory clients, IOptions<GeoapifyOptions> configuration, IGeoapifyState state, TimeProvider clock)
{
    internal const string ClientName = "WayCargo.Routing.Geoapify";
    private static readonly Meter Meter = new("WayCargo.Routing");
    private static readonly Counter<long> Cache = Meter.CreateCounter<long>("cache");
    private static readonly Counter<long> Requests = Meter.CreateCounter<long>("requests");
    private static readonly Counter<long> Reservations = Meter.CreateCounter<long>("reserved_credits");
    private static readonly Counter<long> Surcharges = Meter.CreateCounter<long>("estimated_distance_credits");
    private readonly GeoapifyOptions options = configuration.Value;
    private readonly SemaphoreSlim concurrency = new(configuration.Value.MaxConcurrency);

    internal async Task<T> QueryAsync<T>(string path, string? body, int credits, string revision,
        Func<JsonElement, T> parse, Func<T, int> surcharge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(options.Timeout);
        try
        {
            return await QueryCoreAsync(path, body, credits, revision, parse, surcharge, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ContractFailure(ErrorCodes.ProviderUnavailable, reason: RoutingFailureReasons.ProviderTimeout);
        }
    }

    private async Task<T> QueryCoreAsync<T>(string path, string? body, int credits, string revision,
        Func<JsonElement, T> parse, Func<T, int> surcharge, CancellationToken ct)
    {
        string operation = path.Split('?')[0];
        string key = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"geoapify:v1\n{options.ProviderRevision}\n{revision}\n{path}\n{body}")));
        if (options.CacheTtl > TimeSpan.Zero && await state.ReadAsync(key, ct) is { } cached &&
            cached.Length <= options.MaxResponseBytes)
        {
            try
            {
                var result = JsonSerializer.Deserialize<T>(cached, WireJson.Options)!;
                Cache.Add(1, new("operation", operation), new("result", "hit"));
                return result;
            }
            catch (JsonException)
            {
                // Incompatible or damaged entry. A fresh response will replace it.
            }
        }
        Cache.Add(1, new("operation", operation), new("result", options.CacheTtl > TimeSpan.Zero ? "miss" : "disabled"));

        for (int attempt = 0; ; attempt++)
        {
            TimeSpan retryDelay;
            string failure;
            string? reason = null;
            await concurrency.WaitAsync(ct);
            try
            {
                TimeSpan wait = await state.ReserveAsync(credits, ct);
                long waitStarted = clock.GetTimestamp();
                while (wait > TimeSpan.Zero)
                {
                    // Redis can still report a short wait after the timer wakes or another caller takes the slot.
                    if (wait > options.MaxRetryDelay - clock.GetElapsedTime(waitStarted))
                    {
                        throw new ContractFailure(ErrorCodes.QuotaExceeded, reason: RoutingFailureReasons.RequestRateLimit);
                    }

                    await Task.Delay(wait, clock, ct);
                    wait = await state.ReserveAsync(credits, ct);
                }
                Reservations.Add(credits, new KeyValuePair<string, object?>("operation", operation));

                using var client = clients.CreateClient(ClientName);
                using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post,
                    QueryHelpers.AddQueryString(path, "apiKey", options.ApiKey));
                if (body is not null)
                {
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }

                Requests.Add(1, new KeyValuePair<string, object?>("operation", operation));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode)
                {
                    using var document = await ReadAsync(response.Content, ct);
                    T result = Decode(document.RootElement, parse);
                    int extra = surcharge(result);
                    if (extra > 0)
                    {
                        // The provider already answered, so account for observed distance even if the caller cancelled.
                        await state.ChargeAsync(extra, CancellationToken.None);
                        Surcharges.Add(extra, new KeyValuePair<string, object?>("operation", operation));
                    }

                    if (options.CacheTtl > TimeSpan.Zero)
                    {
                        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(result, WireJson.Options);
                        if (payload.Length <= options.MaxResponseBytes)
                        {
                            await state.WriteAsync(key, payload, ct);
                        }
                    }

                    return result;
                }

                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                    && (path.StartsWith("v1/routing?", StringComparison.Ordinal) || path == "v1/routematrix"))
                {
                    throw await RoutingFailureAsync(response.Content, ct);
                }

                failure = response.StatusCode == HttpStatusCode.TooManyRequests
                    ? ErrorCodes.QuotaExceeded : ErrorCodes.ProviderUnavailable;
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    reason = RoutingFailureReasons.ProviderRateLimit;
                if (response.StatusCode != HttpStatusCode.TooManyRequests &&
                    response.StatusCode != HttpStatusCode.RequestTimeout && (int)response.StatusCode < 500)
                {
                    throw new ContractFailure(failure);
                }

                var retryAfter = response.Headers.RetryAfter;
                retryDelay = retryAfter?.Delta ??
                    (retryAfter?.Date is { } date ? date - clock.GetUtcNow() : Backoff(attempt));
                if (retryDelay > TimeSpan.Zero && (reason == RoutingFailureReasons.ProviderRateLimit ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable && retryAfter is not null))
                {
                    await state.DeferAsync(retryDelay, reason == RoutingFailureReasons.ProviderRateLimit, CancellationToken.None);
                }
            }
            catch (HttpRequestException)
            {
                failure = ErrorCodes.ProviderUnavailable;
                retryDelay = Backoff(attempt);
            }
            catch (IOException)
            {
                failure = ErrorCodes.ProviderUnavailable;
                retryDelay = Backoff(attempt);
            }
            finally
            {
                concurrency.Release();
            }

            if (attempt >= options.MaxRetries || retryDelay > options.MaxRetryDelay)
            {
                throw new ContractFailure(failure, reason: reason);
            }

            await Task.Delay(retryDelay < TimeSpan.Zero ? TimeSpan.Zero : retryDelay, clock, ct);
        }
    }

    private async Task<ContractFailure> RoutingFailureAsync(HttpContent content, CancellationToken ct)
    {
        using var document = await ReadAsync(content, ct);
        return Decode(document.RootElement, root =>
        {
            string message = GeoapifyResponse.String(root, "message") ?? "";
            return new ContractFailure(message switch
            {
                _ when message.Contains("no route", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("no path", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("no suitable edges", StringComparison.OrdinalIgnoreCase) => ErrorCodes.NoRoute,
                _ when message.Contains("mode", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("profile", StringComparison.OrdinalIgnoreCase) => ErrorCodes.UnsupportedProfile,
                _ when message.Contains("limit", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("too many", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("exceeds", StringComparison.OrdinalIgnoreCase) => ErrorCodes.InvalidInput,
                _ => ErrorCodes.InvalidProviderResponse
            });
        });
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(250 * (attempt + 1));

    private async Task<JsonDocument> ReadAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > options.MaxResponseBytes)
        {
            throw new ContractFailure(ErrorCodes.InvalidProviderResponse);
        }

        using var data = new MemoryStream();
        await using var stream = await content.ReadAsStreamAsync(ct);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                if (data.Length + read > options.MaxResponseBytes)
                {
                    throw new ContractFailure(ErrorCodes.InvalidProviderResponse);
                }

                data.Write(buffer, 0, read);
            }

            return Decode(data.GetBuffer().AsMemory(0, (int)data.Length), bytes => JsonDocument.Parse(bytes));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static T Decode<TInput, T>(TInput input, Func<TInput, T> parse)
    {
        try
        {
            return parse(input);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or ArgumentOutOfRangeException or OverflowException)
        {
            throw new ContractFailure(ErrorCodes.InvalidProviderResponse);
        }
    }
}
