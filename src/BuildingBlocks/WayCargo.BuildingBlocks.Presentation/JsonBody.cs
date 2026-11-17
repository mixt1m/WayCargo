using System.Text.Json;

using Microsoft.AspNetCore.Http;

using WayCargo.BuildingBlocks.Application;

namespace WayCargo.BuildingBlocks.Presentation;

public static class JsonBody
{
    public const int DefaultMaxBytes = 64 * 1024;

    // 415 for another media type, 413 beyond maxBytes, 400 for malformed or non-wire JSON.
    public static async Task<Result<T>> ReadAsync<T>(HttpRequest request, JsonSerializerOptions options,
        CancellationToken ct, int maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.HasJsonContentType())
        {
            return Result<T>.Failure(new(ErrorCodes.UnsupportedMediaType));
        }

        if (request.ContentLength > maxBytes)
        {
            return Result<T>.Failure(new(ErrorCodes.PayloadTooLarge));
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return Result<T>.Failure(new(ErrorCodes.PayloadTooLarge));
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(buffer.ToArray(), options);
            return value is null ? Result<T>.Failure(new(ErrorCodes.BadRequest)) : Result<T>.Success(value);
        }
        catch (JsonException)
        {
            return Result<T>.Failure(new(ErrorCodes.BadRequest));
        }
    }
}
