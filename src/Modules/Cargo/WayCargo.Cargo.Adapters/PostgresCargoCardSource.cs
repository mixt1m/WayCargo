using Npgsql;
using NpgsqlTypes;

using WayCargo.Cargo.Contracts.V1;

namespace WayCargo.Cargo.Infrastructure;

public sealed class PostgresCargoCardSource(NpgsqlDataSource dataSource) : ICargoCardProjectionSource
{
    private const string Columns = """
        id, version, state, pickup_locality, delivery_locality, pickup_end, delivery_end,
        expires_at, total_mass_kg, total_volume_m3, price_amount, price_currency
        """;

    public async Task<CargoCardRevision?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM cargo.listings WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return (await ReadAsync(command, ct)).SingleOrDefault();
    }

    public async Task<IReadOnlyList<CargoCardRevision>> ScanAsync(Guid? after, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
        await using var command = dataSource.CreateCommand($"""
            SELECT {Columns} FROM cargo.listings WHERE ($1::uuid IS NULL OR id > $1)
            ORDER BY id LIMIT $2
            """);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)after ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        return await ReadAsync(command, ct);
    }

    private const string PublishedPage = """
        FROM cargo.listings WHERE state = 'Published' AND expires_at > statement_timestamp()
            AND ($1::uuid IS NULL OR id < $1)
        ORDER BY id DESC LIMIT $2
        """;

    public async Task<IReadOnlyList<(Guid Id, long Version)>> ListPublishedVersionsAsync(Guid? after, int limit,
        CancellationToken ct)
    {
        await using var command = PublishedCommand("id, version", after, limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var page = new List<(Guid, long)>();
        while (await reader.ReadAsync(ct))
            page.Add((reader.GetGuid(0), reader.GetInt64(1)));
        return page;
    }

    public async Task<IReadOnlyList<PublicCargoCardSnapshot>> ListPublishedCardsAsync(Guid? after, int limit,
        CancellationToken ct)
    {
        await using var command = PublishedCommand(Columns, after, limit);
        var rows = await ReadAsync(command, ct);
        return rows.ConvertAll(row => row.Card!);
    }

    private NpgsqlCommand PublishedCommand(string columns, Guid? after, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 101);
        var command = dataSource.CreateCommand($"SELECT {columns} {PublishedPage}");
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)after ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        return command;
    }

    private static async Task<List<CargoCardRevision>> ReadAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<CargoCardRevision>();
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetGuid(0);
            long version = reader.GetInt64(1);
            PublicCargoCardSnapshot? card = reader.GetString(2) == nameof(CargoState.Published)
                ? new(id, version, reader.GetString(3), reader.GetString(4),
                    reader.GetFieldValue<DateTimeOffset>(5), reader.GetFieldValue<DateTimeOffset>(6),
                    reader.GetFieldValue<DateTimeOffset>(7), reader.GetDecimal(8), reader.GetDecimal(9),
                    reader.GetDecimal(10), reader.GetString(11))
                : null;
            rows.Add(new(id, version, card));
        }
        return rows;
    }
}
