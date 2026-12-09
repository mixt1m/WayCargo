using Microsoft.EntityFrameworkCore;

using Npgsql;

using WayCargo.BuildingBlocks.Persistence.Postgres;

using Xunit;

namespace WayCargo.TestKit;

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

// A throwaway database per test class with the platform schema migrated.
// Modules add their own migrations through MigrateAsync. Like the Migrator, it installs PostGIS first.
public sealed class TestDatabase : IAsyncLifetime
{
    private readonly string _name = "waycargo_test_" + Guid.NewGuid().ToString("N");
    private string? _server;

    public NpgsqlDataSource DataSource { get; private set; } = null!;
    public string ConnectionString { get; private set; } = string.Empty;
    public bool Available => !string.IsNullOrEmpty(_server);

    public async Task InitializeAsync()
    {
        _server = Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable);
        if (!Available)
        {
            return;
        }

        await using (var admin = NpgsqlDataSource.Create(_server!))
        await using (var create = admin.CreateCommand($"CREATE DATABASE \"{_name}\""))
        {
            await create.ExecuteNonQueryAsync();
        }

        ConnectionString = new NpgsqlConnectionStringBuilder(_server) { Database = _name }.ConnectionString;
        DataSource = NpgsqlDataSource.Create(ConnectionString);
        await using (var postgis = DataSource.CreateCommand("CREATE EXTENSION IF NOT EXISTS postgis"))
        {
            await postgis.ExecuteNonQueryAsync();
        }

        await MigrateAsync(options => new PlatformDbContext(Configure<PlatformDbContext>(options, PlatformDbContext.Configure)));
    }

    public async Task MigrateAsync<TContext>(Func<NpgsqlDataSource, TContext> create) where TContext : DbContext
    {
        await using var db = create(DataSource);
        await db.Database.MigrateAsync();
    }

    public static DbContextOptions<TContext> Configure<TContext>(NpgsqlDataSource dataSource,
        Action<DbContextOptionsBuilder, NpgsqlDataSource> configure) where TContext : DbContext
    {
        var options = new DbContextOptionsBuilder<TContext>();
        configure(options, dataSource);
        return options.Options;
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
        if (!Available)
        {
            return;
        }

        await DataSource.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var admin = NpgsqlDataSource.Create(_server!);
        await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)");
        await drop.ExecuteNonQueryAsync();
    }
}

public sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable)))
        {
            Skip = $"Set {PostgresFactAttribute.Variable} to a PostgreSQL server connection string.";
        }
    }
}
