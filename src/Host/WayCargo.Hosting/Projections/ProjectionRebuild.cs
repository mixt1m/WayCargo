using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

using WayCargo.Cargo.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Hosting.Projections;

public sealed class ProjectionRebuild(IMongoDatabase database, MongoReadModels models,
    ICargoCardProjectionSource cargo, IOrderHistoryProjectionSource orders)
{
    private readonly IMongoCollection<Checkpoint> _checkpoints = database.GetCollection<Checkpoint>("projection_rebuild_v1");

    // Reuse a run ID to resume. Start a new run after dropping or restoring a collection.
    // Keep live delivery running: inserts behind the scan cursor arrive through the durable queue.
    public async Task<bool> RunBatchAsync(Guid runId, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(runId, Guid.Empty);
        var saved = await _checkpoints.Find(x => x.Id == runId).FirstOrDefaultAsync(ct);
        var current = saved ?? new Checkpoint(runId, 0, null, false, null, 0, false);
        if (current.HistoryDone) return true;

        Checkpoint next;
        if (!current.CargoDone)
        {
            var cards = await cargo.ScanAsync(current.CargoAfter is { } cargoId ? Guid.Parse(cargoId) : null,
                MongoReadModels.BatchSize, ct);
            foreach (var card in cards) await models.ApplyCardAsync(card, ct);
            next = current with { CargoAfter = cards.LastOrDefault()?.Id.ToString("D") ?? current.CargoAfter, CargoDone = cards.Count == 0 };
        }
        else
        {
            var after = current.OrderAfter is { } id ? new OrderHistoryPosition(Guid.Parse(id), current.OrderVersion) : null;
            var history = await orders.ScanAsync(after, MongoReadModels.BatchSize, ct);
            foreach (var row in history) await models.ApplyHistoryAsync(row, ct);
            var last = history.LastOrDefault();
            next = current with
            {
                OrderAfter = last?.OrderId.ToString("D") ?? current.OrderAfter,
                OrderVersion = last?.Version ?? current.OrderVersion,
                HistoryDone = history.Count == 0
            };
        }

        // Checkpoint advances only after every write. Concurrent runs can repeat a page safely.
        next = next with { Revision = checked(current.Revision + 1) };
        if (saved is null)
        {
            try
            {
                await _checkpoints.InsertOneAsync(next, cancellationToken: ct);
            }
            catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                // Another worker persisted the initial page.
            }
            return false;
        }
        var replaced = await _checkpoints.ReplaceOneAsync(x => x.Id == runId && x.Revision == current.Revision, next,
            cancellationToken: ct);
        return replaced.MatchedCount == 1 && next.HistoryDone;
    }

    private sealed record Checkpoint(
        [property: BsonId, BsonGuidRepresentation(GuidRepresentation.Standard)] Guid Id,
        [property: BsonElement("revision")] long Revision,
        [property: BsonElement("cargoAfter")] string? CargoAfter,
        [property: BsonElement("cargoDone")] bool CargoDone,
        [property: BsonElement("orderAfter")] string? OrderAfter,
        [property: BsonElement("orderVersion")] long OrderVersion,
        [property: BsonElement("historyDone")] bool HistoryDone);
}
