using System.Collections.Immutable;

using Npgsql;

using NpgsqlTypes;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;

namespace WayCargo.Cargo.Infrastructure;

internal sealed class CargoTransaction(PostgresUnitOfWork unitOfWork, PostgresIdempotencyStore idempotency,
    PostgresOutbox outbox) : ICargoTransaction
{
    public bool InTransaction => unitOfWork.CurrentTransaction is not null;

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, Func<T, bool> shouldCommit,
        CancellationToken ct) => unitOfWork.ExecuteAsync(work, shouldCommit, ct);

    public Task<DateTimeOffset> UtcNowAsync(CancellationToken ct) => unitOfWork.DatabaseNowAsync(ct);

    public async Task<CargoReplay?> ReserveAsync(CargoRequestKey key, CancellationToken ct) =>
        await idempotency.ReserveAsync<CargoDetails>(Key(key), ct) is { } replay
            ? new(replay.RequestHash, replay.Response)
            : null;

    public Task CompleteAsync(CargoRequestKey key, CargoDetails response, CancellationToken ct) =>
        idempotency.CompleteAsync(Key(key), response, ct);

    public Task AppendAsync(IntegrationEvent<CargoChanged> message, CancellationToken ct) =>
        outbox.AppendAsync(message, ct);

    private static IdempotencyKey Key(CargoRequestKey key) => new(key.ActorId, key.Operation, key.Key, key.RequestHash);
}

internal sealed class PostgresCargoStore(PostgresUnitOfWork unitOfWork) : ICargoStore
{
    private const string ListingColumns = """
        id, owner_id, version, state, title, description,
        ST_Y(pickup_location::geometry), ST_X(pickup_location::geometry), pickup_address, pickup_locality,
        pickup_time_zone, pickup_start, pickup_end, pickup_service_seconds,
        ST_Y(delivery_location::geometry), ST_X(delivery_location::geometry), delivery_address, delivery_locality,
        delivery_time_zone, delivery_start, delivery_end, delivery_service_seconds,
        price_amount, price_currency, created_at, published_at, expires_at, assigned_order_id
        """;

    public async Task<CargoListingState?> GetAsync(Guid id, ReadMode mode, CancellationToken ct)
    {
        if (mode == ReadMode.ForUpdate)
        {
            unitOfWork.RequireTransaction();
        }

        var rows = await ReadAsync($"SELECT {ListingColumns} FROM cargo.listings WHERE id = $1" +
            (mode == ReadMode.ForUpdate ? " FOR UPDATE" : string.Empty), ct, P(id, NpgsqlDbType.Uuid));
        return rows.SingleOrDefault();
    }

    public Task<ImmutableArray<CargoListingState>> GetManyAsync(ImmutableArray<Guid> ids, CancellationToken ct) =>
        ReadAsync($"SELECT {ListingColumns} FROM cargo.listings WHERE id = ANY($1)", ct,
            P(ids.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));

    public async Task<ImmutableDictionary<Guid, long>> GetPublishedVersionsAsync(ImmutableArray<Guid> ids, CancellationToken ct)
    {
        await using var command = unitOfWork.CreateCommand("""
            SELECT id,version FROM cargo.listings
            WHERE id = ANY($1) AND state = 'Published' AND expires_at > statement_timestamp()
            """);
        command.Parameters.Add(P(ids.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var versions = ImmutableDictionary.CreateBuilder<Guid, long>();
        while (await reader.ReadAsync(ct))
            versions.Add(reader.GetGuid(0), reader.GetInt64(1));
        return versions.ToImmutable();
    }

    public Task<ImmutableArray<CargoListingState>> ListByOwnerAsync(Guid ownerId, CargoState? state,
        CargoPageRequest page, CancellationToken ct) => ReadAsync($"""
            SELECT {ListingColumns} FROM cargo.listings
            WHERE owner_id = $1 AND ($2::text IS NULL OR state = $2) AND ($3::uuid IS NULL OR id < $3)
            ORDER BY id DESC LIMIT $4
            """, ct, P(ownerId, NpgsqlDbType.Uuid), P(state?.ToString(), NpgsqlDbType.Text),
        P(page.After, NpgsqlDbType.Uuid), P(page.Limit, NpgsqlDbType.Integer));

    public Task<ImmutableArray<CargoListingState>> ListPublishedAsync(CargoPageRequest page, CancellationToken ct) =>
        ReadAsync($"""
            SELECT {ListingColumns} FROM cargo.listings
            WHERE state = 'Published' AND expires_at > clock_timestamp() AND ($1::uuid IS NULL OR id < $1)
            ORDER BY id DESC LIMIT $2
            """, ct, P(page.After, NpgsqlDbType.Uuid), P(page.Limit, NpgsqlDbType.Integer));

    public async Task<ImmutableArray<Guid>> DueForExpiryAsync(int limit, CancellationToken ct)
    {
        await using var command = unitOfWork.CreateCommand("""
            SELECT id FROM cargo.listings WHERE state = 'Published' AND expires_at <= clock_timestamp()
            ORDER BY expires_at, id LIMIT $1
            """);
        command.Parameters.Add(P(limit, NpgsqlDbType.Integer));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var ids = ImmutableArray.CreateBuilder<Guid>();
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids.ToImmutable();
    }

    public async Task InsertAsync(CargoListingState listing, CancellationToken ct)
    {
        unitOfWork.RequireTransaction();
        await using (var command = unitOfWork.CreateCommand("""
            INSERT INTO cargo.listings (id, owner_id, version, state, title, description,
                pickup_location, pickup_address, pickup_locality, pickup_time_zone, pickup_start, pickup_end,
                pickup_service_seconds, delivery_location, delivery_address, delivery_locality, delivery_time_zone,
                delivery_start, delivery_end, delivery_service_seconds, price_amount, price_currency, total_mass_kg,
                total_volume_m3, piece_count, published_at, expires_at, assigned_order_id, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6,
                ST_SetSRID(ST_MakePoint($8, $7), 4326)::geography, $9, $10, $11, $12, $13, $14,
                ST_SetSRID(ST_MakePoint($16, $15), 4326)::geography, $17, $18, $19, $20, $21, $22,
                $23, $24, $25, $26, $27, $28, $29, $30, $31, $31)
            """))
        {
            command.Parameters.Add(P(listing.Id, NpgsqlDbType.Uuid));
            command.Parameters.Add(P(listing.OwnerId, NpgsqlDbType.Uuid));
            AddListing(command, listing);
            command.Parameters.Add(P(listing.CreatedAt, NpgsqlDbType.TimestampTz));
            await command.ExecuteNonQueryAsync(ct);
        }

        await InsertItemsAsync(listing, ct);
    }

    public async Task UpdateAsync(CargoListingState listing, long expectedVersion, bool termsChanged,
        CancellationToken ct)
    {
        unitOfWork.RequireTransaction();
        await using (var command = unitOfWork.CreateCommand("""
            UPDATE cargo.listings SET version = $3, state = $4, title = $5, description = $6,
                pickup_location = ST_SetSRID(ST_MakePoint($8, $7), 4326)::geography, pickup_address = $9,
                pickup_locality = $10, pickup_time_zone = $11, pickup_start = $12, pickup_end = $13,
                pickup_service_seconds = $14,
                delivery_location = ST_SetSRID(ST_MakePoint($16, $15), 4326)::geography, delivery_address = $17,
                delivery_locality = $18, delivery_time_zone = $19, delivery_start = $20, delivery_end = $21,
                delivery_service_seconds = $22, price_amount = $23, price_currency = $24, total_mass_kg = $25,
                total_volume_m3 = $26, piece_count = $27, published_at = $28, expires_at = $29,
                assigned_order_id = $30, updated_at = clock_timestamp()
            WHERE id = $1 AND version = $2
            """))
        {
            command.Parameters.Add(P(listing.Id, NpgsqlDbType.Uuid));
            command.Parameters.Add(P(expectedVersion, NpgsqlDbType.Bigint));
            AddListing(command, listing);
            if (await command.ExecuteNonQueryAsync(ct) != 1)
            {
                throw new ContractFailure(ErrorCodes.StaleVersion, listing.Id);
            }
        }

        if (termsChanged)
        {
            await using var delete = unitOfWork.CreateCommand("DELETE FROM cargo.items WHERE cargo_id = $1");
            delete.Parameters.Add(P(listing.Id, NpgsqlDbType.Uuid));
            await delete.ExecuteNonQueryAsync(ct);
            await InsertItemsAsync(listing, ct);
        }
    }

    // Parameters $3..$30 shared by insert and update.
    private static void AddListing(NpgsqlCommand command, CargoListingState listing)
    {
        var terms = listing.Terms;
        command.Parameters.Add(P(listing.Version, NpgsqlDbType.Bigint));
        command.Parameters.Add(P(listing.State.ToString(), NpgsqlDbType.Text));
        command.Parameters.Add(P(terms.Title, NpgsqlDbType.Varchar));
        command.Parameters.Add(P(terms.Description, NpgsqlDbType.Varchar));
        AddVisit(command, terms.Pickup);
        AddVisit(command, terms.Delivery);
        command.Parameters.Add(P(terms.Price.Amount, NpgsqlDbType.Numeric));
        command.Parameters.Add(P(terms.Price.Currency, NpgsqlDbType.Char));
        command.Parameters.Add(P(CargoListing.TotalMassKg(terms.Groups), NpgsqlDbType.Numeric));
        command.Parameters.Add(P(CargoListing.TotalVolumeM3(terms.Groups), NpgsqlDbType.Numeric));
        command.Parameters.Add(P(terms.Groups.Sum(group => group.Quantity), NpgsqlDbType.Integer));
        command.Parameters.Add(P(listing.PublishedAt, NpgsqlDbType.TimestampTz));
        command.Parameters.Add(P(listing.ExpiresAt, NpgsqlDbType.TimestampTz));
        command.Parameters.Add(P(listing.AssignedOrderId, NpgsqlDbType.Uuid));
    }

    private static void AddVisit(NpgsqlCommand command, CargoVisit visit)
    {
        command.Parameters.Add(P(visit.Place.Location.Latitude, NpgsqlDbType.Double));
        command.Parameters.Add(P(visit.Place.Location.Longitude, NpgsqlDbType.Double));
        command.Parameters.Add(P(visit.Place.DisplayAddress, NpgsqlDbType.Varchar));
        command.Parameters.Add(P(visit.Locality, NpgsqlDbType.Varchar));
        command.Parameters.Add(P(visit.Place.TimeZoneId, NpgsqlDbType.Varchar));
        command.Parameters.Add(P(visit.Window.Start, NpgsqlDbType.TimestampTz));
        command.Parameters.Add(P(visit.Window.End, NpgsqlDbType.TimestampTz));
        command.Parameters.Add(P(visit.ServiceSeconds, NpgsqlDbType.Bigint));
    }

    private async Task InsertItemsAsync(CargoListingState listing, CancellationToken ct)
    {
        var batch = new NpgsqlBatch(unitOfWork.RequireTransaction().Connection, unitOfWork.RequireTransaction());
        await using var _ = batch;
        for (int position = 0; position < listing.Terms.Groups.Length; position++)
        {
            var group = listing.Terms.Groups[position];
            var item = new NpgsqlBatchCommand("""
                INSERT INTO cargo.items (id, cargo_id, position, quantity, shape, length_mm, width_mm, height_mm,
                    mass_kg, volume_m3, declared_volume_m3, allowed_orientations, stackable, max_top_mass_kg,
                    uniform_mass, min_celsius, max_celsius, tags, incompatible_tags, constraints_known, piece_ids)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21)
                """);
            item.Parameters.Add(P(group.Id, NpgsqlDbType.Uuid));
            item.Parameters.Add(P(listing.Id, NpgsqlDbType.Uuid));
            item.Parameters.Add(P(position, NpgsqlDbType.Integer));
            item.Parameters.Add(P(group.Quantity, NpgsqlDbType.Integer));
            item.Parameters.Add(P(group.Shape, NpgsqlDbType.Varchar));
            item.Parameters.Add(P(group.Size?.LengthMm, NpgsqlDbType.Integer));
            item.Parameters.Add(P(group.Size?.WidthMm, NpgsqlDbType.Integer));
            item.Parameters.Add(P(group.Size?.HeightMm, NpgsqlDbType.Integer));
            item.Parameters.Add(P(group.MassKg, NpgsqlDbType.Numeric));
            item.Parameters.Add(P(CargoMath.PieceVolume(group), NpgsqlDbType.Numeric));
            item.Parameters.Add(P(group.DeclaredVolumeM3, NpgsqlDbType.Numeric));
            item.Parameters.Add(P(group.AllowedOrientations.Select(value => value.ToString()).ToArray(),
                NpgsqlDbType.Array | NpgsqlDbType.Text));
            item.Parameters.Add(P(group.Stackable, NpgsqlDbType.Boolean));
            item.Parameters.Add(P(group.MaxTopMassKg, NpgsqlDbType.Numeric));
            item.Parameters.Add(P(group.UniformMass, NpgsqlDbType.Boolean));
            item.Parameters.Add(P(group.RequiredTemperature?.MinCelsius, NpgsqlDbType.Numeric));
            item.Parameters.Add(P(group.RequiredTemperature?.MaxCelsius, NpgsqlDbType.Numeric));
            item.Parameters.Add(P(group.Tags.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text));
            item.Parameters.Add(P(group.IncompatibleTags.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text));
            item.Parameters.Add(P(group.ConstraintsKnown, NpgsqlDbType.Boolean));
            item.Parameters.Add(P(group.PieceIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
            batch.BatchCommands.Add(item);
        }

        await batch.ExecuteNonQueryAsync(ct);
    }

    private async Task<ImmutableArray<CargoListingState>> ReadAsync(string sql, CancellationToken ct,
        params NpgsqlParameter[] parameters)
    {
        var listings = new List<(CargoListingState State, ImmutableArray<CargoGroup>.Builder Groups)>();
        await using (var command = unitOfWork.CreateCommand(sql))
        {
            command.Parameters.AddRange(parameters);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                listings.Add((ReadListing(reader), ImmutableArray.CreateBuilder<CargoGroup>()));
            }
        }

        if (listings.Count == 0)
        {
            return [];
        }

        var byId = listings.ToDictionary(listing => listing.State.Id, listing => listing.Groups);
        await using (var items = unitOfWork.CreateCommand("""
            SELECT cargo_id, id, quantity, shape, length_mm, width_mm, height_mm, mass_kg, declared_volume_m3,
                allowed_orientations, stackable, max_top_mass_kg, uniform_mass, min_celsius, max_celsius, tags,
                incompatible_tags, constraints_known, piece_ids
            FROM cargo.items WHERE cargo_id = ANY($1) ORDER BY cargo_id, position
            """))
        {
            items.Parameters.Add(P(byId.Keys.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
            await using var reader = await items.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                byId[reader.GetGuid(0)].Add(ReadGroup(reader));
            }
        }

        return [.. listings.Select(listing => listing.State with
        {
            Terms = listing.State.Terms with { Groups = listing.Groups.ToImmutable() }
        })];
    }

    private static CargoListingState ReadListing(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), Enum.Parse<CargoState>(reader.GetString(3)),
        new(reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), ReadVisit(reader, 6),
            ReadVisit(reader, 14), [], new(reader.GetDecimal(22), reader.GetString(23))),
        Time(reader, 24), OptionalTime(reader, 25), OptionalTime(reader, 26),
        reader.IsDBNull(27) ? null : reader.GetGuid(27));

    private static CargoVisit ReadVisit(NpgsqlDataReader reader, int at) => new(
        new(new(reader.GetDouble(at), reader.GetDouble(at + 1)), reader.GetString(at + 2), reader.GetString(at + 4)),
        reader.GetString(at + 3), new(Time(reader, at + 5), Time(reader, at + 6)), reader.GetInt64(at + 7));

    private static CargoGroup ReadGroup(NpgsqlDataReader reader) => new(
        reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : new SizeMm(reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6)),
        Trim(reader.GetDecimal(7)), reader.IsDBNull(8) ? null : Trim(reader.GetDecimal(8)),
        [.. reader.GetFieldValue<string[]>(9).Select(Enum.Parse<Orientation>)], reader.GetBoolean(10),
        reader.IsDBNull(11) ? null : Trim(reader.GetDecimal(11)), reader.GetBoolean(12),
        reader.IsDBNull(13) ? null : new Temperature(Trim(reader.GetDecimal(13)), Trim(reader.GetDecimal(14))),
        [.. reader.GetFieldValue<string[]>(15)], [.. reader.GetFieldValue<string[]>(16)], reader.GetBoolean(17),
        [.. reader.GetFieldValue<Guid[]>(18)]);

    // numeric columns keep their declared scale; the domain and the wire use the shortest form.
    private static decimal Trim(decimal value) => value / 1.000000000000000000000000000000000m;

    private static DateTimeOffset Time(NpgsqlDataReader reader, int at) => reader.GetFieldValue<DateTimeOffset>(at);

    private static DateTimeOffset? OptionalTime(NpgsqlDataReader reader, int at) =>
        reader.IsDBNull(at) ? null : reader.GetFieldValue<DateTimeOffset>(at);

    private static NpgsqlParameter P(object? value, NpgsqlDbType type) =>
        new() { Value = value ?? DBNull.Value, NpgsqlDbType = type };
}
