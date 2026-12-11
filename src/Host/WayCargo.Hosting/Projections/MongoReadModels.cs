using System.Globalization;

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

using WayCargo.Cargo.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Hosting.Projections;

[BsonIgnoreExtraElements]
public sealed record CargoCardDocument(
    [property: BsonId, BsonGuidRepresentation(GuidRepresentation.Standard)] Guid Id,
    [property: BsonElement("version")] long Version,
    [property: BsonElement("card"), BsonIgnoreIfNull] CargoCardFields? Card);

public sealed record CargoCardFields(
    [property: BsonElement("pickupLocality")] string PickupLocality,
    [property: BsonElement("deliveryLocality")] string DeliveryLocality,
    [property: BsonElement("pickupEnd")] DateTime PickupEndUtc,
    [property: BsonElement("deliveryEnd")] DateTime DeliveryEndUtc,
    [property: BsonElement("expiresAt")] DateTime ExpiresAtUtc,
    [property: BsonElement("massKg"), BsonRepresentation(BsonType.Decimal128)] decimal MassKg,
    [property: BsonElement("volumeM3"), BsonRepresentation(BsonType.Decimal128)] decimal VolumeM3,
    [property: BsonElement("price"), BsonRepresentation(BsonType.Decimal128)] decimal PriceAmount,
    [property: BsonElement("currency")] string Currency);

public sealed record OrderHistoryDocument(
    [property: BsonId] string Id,
    [property: BsonElement("orderId"), BsonGuidRepresentation(GuidRepresentation.Standard)] Guid OrderId,
    [property: BsonElement("version")] long Version,
    [property: BsonElement("state"), BsonRepresentation(BsonType.String)] OrderState State,
    [property: BsonElement("occurredAt")] DateTime OccurredAtUtc);

public sealed record CargoCardCursor(DateTime ExpiresAtUtc, Guid Id);

public sealed class MongoReadModels(IMongoDatabase database, TimeProvider timeProvider)
{
    public const string CargoCollection = "cargo_cards_v1";
    public const string HistoryCollection = "order_history_v1";
    internal const int BatchSize = 100;
    private readonly IMongoCollection<CargoCardDocument> _cards = database.GetCollection<CargoCardDocument>(CargoCollection);
    private readonly IMongoCollection<OrderHistoryDocument> _history = database.GetCollection<OrderHistoryDocument>(HistoryCollection);

    public async Task EnsureIndexesAsync(CancellationToken ct)
    {
        await _cards.Indexes.CreateOneAsync(new CreateIndexModel<CargoCardDocument>(
            Builders<CargoCardDocument>.IndexKeys.Ascending(x => x.Card!.ExpiresAtUtc).Ascending(x => x.Id),
            new CreateIndexOptions<CargoCardDocument>
            {
                Name = "published_expiry_id",
                PartialFilterExpression = Builders<CargoCardDocument>.Filter.Exists(x => x.Card!.ExpiresAtUtc)
            }), cancellationToken: ct);
        await _history.Indexes.CreateOneAsync(new CreateIndexModel<OrderHistoryDocument>(
            Builders<OrderHistoryDocument>.IndexKeys.Ascending(x => x.OrderId).Ascending(x => x.Version),
            new CreateIndexOptions { Name = "order_version", Unique = true }), cancellationToken: ct);
    }

    public async Task<IReadOnlyList<CargoCardDocument>> ListCargoAsync(CargoCardCursor? after, int limit, CancellationToken ct)
    {
        ValidateLimit(limit);
        var filters = Builders<CargoCardDocument>.Filter;
        var filter = filters.Exists(x => x.Card!.ExpiresAtUtc) &
            filters.Gt(x => x.Card!.ExpiresAtUtc, timeProvider.GetUtcNow().UtcDateTime);
        if (after is not null)
        {
            if (after.ExpiresAtUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("The cursor timestamp must be UTC.", nameof(after));
            filter &= filters.Gt(x => x.Card!.ExpiresAtUtc, after.ExpiresAtUtc) |
                (filters.Eq(x => x.Card!.ExpiresAtUtc, after.ExpiresAtUtc) & filters.Gt(x => x.Id, after.Id));
        }
        return await _cards.Find(filter).Sort(Builders<CargoCardDocument>.Sort
            .Ascending(x => x.Card!.ExpiresAtUtc).Ascending(x => x.Id)).Limit(limit).ToListAsync(ct);
    }

    // Trusted read port. The caller must enforce current Orders access before disclosing history.
    public async Task<IReadOnlyList<OrderHistoryDocument>> ListOrderHistoryAsync(Guid orderId, long after,
        int limit, CancellationToken ct)
    {
        ValidateLimit(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        return await _history.Find(x => x.OrderId == orderId && x.Version > after)
            .SortBy(x => x.Version).Limit(limit).ToListAsync(ct);
    }

    public Task<List<CargoCardDocument>> ReadCargoAsync(Guid[] ids, CancellationToken ct) =>
        _cards.Find(Builders<CargoCardDocument>.Filter.In(x => x.Id, ids) &
            Builders<CargoCardDocument>.Filter.Exists(x => x.Card!.ExpiresAtUtc)).ToListAsync(ct);

    public Task<List<OrderHistoryDocument>> ReadHistoryPageAsync(Guid orderId, long after, long through,
        int limit, CancellationToken ct) =>
        _history.Find(x => x.OrderId == orderId && x.Version > after && x.Version <= through)
            .SortBy(x => x.Version).Limit(limit).ToListAsync(ct);

    internal async Task<long> LatestHistoryVersionAsync(Guid orderId, CancellationToken ct) =>
        await _history.Find(x => x.OrderId == orderId).SortByDescending(x => x.Version)
            .Project(x => x.Version).FirstOrDefaultAsync(ct);

    internal async Task ApplyCardAsync(CargoCardRevision revision, CancellationToken ct)
    {
        var card = revision.Card;
        var document = new CargoCardDocument(revision.Id, revision.Version, card is null ? null :
            new(card.PickupLocality, card.DeliveryLocality, card.PickupEnd.UtcDateTime,
                card.DeliveryEnd.UtcDateTime, card.ExpiresAt.UtcDateTime, card.MassKg, card.VolumeM3,
                card.PriceAmount, card.Currency));
        var filter = Builders<CargoCardDocument>.Filter.Where(x => x.Id == document.Id && x.Version < document.Version);
        try
        {
            await _cards.ReplaceOneAsync(filter, document, new ReplaceOptions { IsUpsert = true }, ct);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // A newer revision or a concurrent first insert already owns this ID.
            await _cards.ReplaceOneAsync(filter, document, cancellationToken: ct);
        }
    }

    internal async Task ApplyHistoryAsync(OrderHistoryRevision revision, CancellationToken ct)
    {
        string id = string.Create(CultureInfo.InvariantCulture, $"{revision.OrderId:D}:{revision.Version}");
        var document = new OrderHistoryDocument(id, revision.OrderId, revision.Version, revision.State, revision.OccurredAt.UtcDateTime);
        try
        {
            await _history.ReplaceOneAsync(x => x.Id == id, document, new ReplaceOptions { IsUpsert = true }, ct);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // The same immutable row can be inserted concurrently by delivery and rebuild.
            await _history.ReplaceOneAsync(x => x.Id == id, document, cancellationToken: ct);
        }
    }

    private static void ValidateLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, BatchSize);
    }
}
