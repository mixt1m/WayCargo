using System.Globalization;
using System.Text;

using Microsoft.AspNetCore.WebUtilities;

using MongoDB.Driver;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Cargo.Presentation;
using WayCargo.Hosting.Projections;
using WayCargo.Orders.Application;
using WayCargo.Orders.Contracts.V1;
using WayCargo.Orders.Presentation;

namespace WayCargo.Api;

public sealed record OrderTimelineEntry(long Version, OrderState State, DateTimeOffset OccurredAt);

internal static class ProjectionEndpoints
{
    internal static void MapProjectionReads(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/cargo/published/summary", CargoAsync).RequireAuthorization().WithTags("Cargo")
            .WithName("CargoPublishedSummary").Produces<CargoListPage<PublicCargoCardSnapshot>>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(503);
        endpoints.MapGet("/api/v1/orders/{id:guid}/timeline", TimelineAsync).RequireAuthorization().WithTags("Orders")
            .WithName("OrderTimeline").Produces<OrderPage<OrderTimelineEntry>>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503);
    }

    private static Task<IResult> CargoAsync(HttpContext http, string? cursor, string? limit, CargoQueries access,
        PostgresCargoCardSource source, MongoReadModels mongo, CancellationToken ct) => GuardAsync(http, async () =>
    {
        int size = PageSize(limit);
        if (await access.CheckCatalogAccessAsync(size, ct) is { } error)
            return HttpProblems.FromError(http, error);
        Guid? after = Decode(cursor) is { } text
            ? Guid.TryParseExact(text, "D", out var id) ? id : throw new ContractFailure(ErrorCodes.BadRequest)
            : null;

        var versions = await source.ListPublishedVersionsAsync(after, size + 1, ct);
        var projected = versions.Count == 0 ? [] :
            await ReadProjectionAsync(token => mongo.ReadCargoAsync([.. versions.Select(row => row.Id)], token), ct);
        IReadOnlyList<PublicCargoCardSnapshot> rows;
        var byId = projected?.ToDictionary(row => row.Id);
        if (byId is not null && versions.All(row => byId.TryGetValue(row.Id, out var card) && card.Version == row.Version))
        {
            rows = [.. versions.Select(row => ToSnapshot(byId[row.Id]))];
        }
        else
        {
            var fallback = await source.ListPublishedCardsAsync(after, size + 1, ct);
            rows = [.. fallback.Select(card => card with
            {
                PickupEnd = Milliseconds(card.PickupEnd),
                DeliveryEnd = Milliseconds(card.DeliveryEnd),
                ExpiresAt = Milliseconds(card.ExpiresAt)
            })];
        }

        return TypedResults.Ok(new CargoListPage<PublicCargoCardSnapshot>([.. rows.Take(size)],
            rows.Count > size ? Encode(rows[size - 1].Id.ToString("D")) : null));
    });

    private static Task<IResult> TimelineAsync(Guid id, HttpContext http, string? cursor, string? limit,
        OrderAccess access, IOrderHistoryProjectionSource source, MongoReadModels mongo, CancellationToken ct) =>
        GuardAsync(http, async () =>
        {
            int size = PageSize(limit);
            long after = 0;
            if (Decode(cursor) is { } text &&
                (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out after) || after < 1))
                throw new ContractFailure(ErrorCodes.BadRequest);

            // Validate current participation and take the authoritative upper version in the same Orders read.
            long through = (await access.DetailAsync(id, administrator: false, ct)).Order.Version;
            if (after >= through)
                return TypedResults.Ok(new OrderPage<OrderTimelineEntry>([], null));

            var projected = await ReadProjectionAsync(
                token => mongo.ReadHistoryPageAsync(id, after, through, size + 1, token), ct);
            IReadOnlyList<OrderTimelineEntry> rows;
            if (projected?.Count == Math.Min(through - after, size + 1) &&
                projected.Select((row, index) => row.Version == after + index + 1).All(matches => matches))
            {
                rows = [.. projected.Select(row => new OrderTimelineEntry(row.Version, row.State, row.OccurredAtUtc))];
            }
            else
            {
                var history = await source.ReadAsync(id, after, through, size + 1, ct);
                rows = [.. history.Select(row => new OrderTimelineEntry(row.Version, row.State, Milliseconds(row.OccurredAt)))];
            }

            return TypedResults.Ok(new OrderPage<OrderTimelineEntry>([.. rows.Take(size)],
                rows.Count > size ? Encode(rows[size - 1].Version.ToString(CultureInfo.InvariantCulture)) : null));
        });

    private static PublicCargoCardSnapshot ToSnapshot(CargoCardDocument row)
    {
        var card = row.Card!;
        return new(row.Id, row.Version, card.PickupLocality, card.DeliveryLocality, card.PickupEndUtc,
            card.DeliveryEndUtc, card.ExpiresAtUtc, card.MassKg, card.VolumeM3, card.PriceAmount, card.Currency);
    }

    private static DateTimeOffset Milliseconds(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeMilliseconds(value.ToUnixTimeMilliseconds());

    private static async Task<List<T>?> ReadProjectionAsync<T>(Func<CancellationToken, Task<List<T>>> read,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(250));
        try { return await read(deadline.Token); }
        catch (Exception exception) when (!ct.IsCancellationRequested &&
            exception is MongoException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    private static int PageSize(string? value) => value is null ? 50 :
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int limit) && limit is >= 1 and <= 100
            ? limit : throw new ContractFailure(ErrorCodes.BadRequest);

    private static string? Decode(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor)) return null;
        if (cursor.Length > 128) throw new ContractFailure(ErrorCodes.BadRequest);
        try { return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(cursor)); }
        catch (FormatException) { throw new ContractFailure(ErrorCodes.BadRequest); }
    }

    private static string Encode(string value) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(value));

    private static async Task<IResult> GuardAsync(HttpContext http, Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (ContractFailure exception)
        {
            return HttpProblems.FromError(http, new(exception.Code));
        }
    }
}
