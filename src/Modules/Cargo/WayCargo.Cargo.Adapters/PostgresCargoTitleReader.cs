using System.Collections.Immutable;

using Npgsql;

using WayCargo.Cargo.Contracts.V1;

namespace WayCargo.Cargo.Infrastructure;

internal sealed class PostgresCargoTitleReader(NpgsqlDataSource dataSource) : ICargoTitleReader
{
    public async Task<ImmutableDictionary<Guid, string>> GetAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct)
    {
        if (cargoIds.IsEmpty) return ImmutableDictionary<Guid, string>.Empty;
        await using var command = dataSource.CreateCommand("SELECT id, title FROM cargo.listings WHERE id = ANY($1)");
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. cargoIds] });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var titles = ImmutableDictionary.CreateBuilder<Guid, string>();
        while (await reader.ReadAsync(ct)) titles.Add(reader.GetGuid(0), reader.GetString(1));
        return titles.ToImmutable();
    }
}
