using Microsoft.EntityFrameworkCore;

using Npgsql;

using WayCargo.BuildingBlocks.Persistence.Postgres;

namespace WayCargo.Platform.Tests;

public sealed class PostgresFactAttribute : FactAttribute
{
    public const string Variable = "WAYCARGO_TEST_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"Set {Variable} to a PostgreSQL server connection string with CREATE DATABASE rights.";
        }
    }
}

// Creates a throwaway database per test class, applies platform migrations and drops it afterwards.
public sealed class PlatformDatabase : IAsyncLifetime
{
    private readonly string _name = "waycargo_platform_" + Guid.NewGuid().ToString("N");
    private string? _server;

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _server = Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);
        if (string.IsNullOrEmpty(_server))
        {
            return;
        }

        await using (var admin = NpgsqlDataSource.Create(_server))
        await using (var create = admin.CreateCommand($"CREATE DATABASE \"{_name}\""))
        {
            await create.ExecuteNonQueryAsync();
        }

        DataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_server) { Database = _name }.ConnectionString);
        var options = new DbContextOptionsBuilder<PlatformDbContext>();
        PlatformDbContext.Configure(options, DataSource);
        await using var db = new PlatformDbContext(options.Options);
        await db.Database.MigrateAsync();
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T?> ScalarAsync<T>(string sql, params object[] parameters)
    {
        await using var command = DataSource.CreateCommand(sql);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(_server))
        {
            return;
        }

        await DataSource.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var admin = NpgsqlDataSource.Create(_server);
        await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)");
        await drop.ExecuteNonQueryAsync();
    }
}
