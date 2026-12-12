using Microsoft.Extensions.Configuration;

using Npgsql;

using WayCargo.DemoData;

namespace WayCargo.Platform.Tests;

// Both classes run the production Worker against one broker, so they must not overlap.
[Collection("API composition")]
public sealed class DemoDataTests
{
    private const string Password = "synthetic-password-42";

    [Theory]
    [InlineData(null, "demo.waycargo.test")]
    [InlineData("short", "demo.waycargo.test")]
    [InlineData(Password, "demo.example.com")]
    public async Task UnsafeSettingsAreRefusedBeforeAnyConnection(string? password, string domain)
    {
        var configuration = Configure([], password, domain);
        await Assert.ThrowsAsync<DemoDataException>(() => DemoSeeder.RunAsync(configuration, _ => { }));
    }

    [ApiCompositionFact]
    public async Task DemoDataCoversEveryRoleAndIsCreatedOnce()
    {
        string domain = $"demo-{Guid.NewGuid():N}.waycargo.test";
        var settings = ApiCompositionTests.IntegrationSettings();
        var configuration = Configure(settings, Password, domain);

        var accounts = await DemoSeeder.RunAsync(configuration, _ => { });

        Assert.Equal(6, accounts.Count);
        Assert.All(accounts, account => Assert.EndsWith("@" + domain, account.Email, StringComparison.Ordinal));
        Assert.Single(accounts, account => account.AuthenticatorKey is not null);
        await using var database = NpgsqlDataSource.Create(settings["ConnectionStrings:Postgres"]!);
        Assert.Equal("Closed:2,Confirmed:1,Delivered:1,InTransit:1", await ReadAsync(database, domain, """
            SELECT string_agg(state || ':' || total, ',' ORDER BY state) FROM (
                SELECT o.state, count(*) AS total FROM orders.orders o
                JOIN identity.users u ON u.id = o.driver_id WHERE u.email LIKE $1 GROUP BY o.state) states
            """));
        Assert.Equal("2", await ReadAsync(database, domain, """
            SELECT count(*)::text FROM orders.transport_applications a
            JOIN identity.users u ON u.id = a.driver_id WHERE u.email LIKE $1 AND a.state = 'Pending'
                AND a.expires_at > clock_timestamp() + interval '6 days'
            """));

        var repeated = await Assert.ThrowsAsync<DemoDataException>(() => DemoSeeder.RunAsync(configuration, _ => { }));
        Assert.Contains("already exists", repeated.Message, StringComparison.Ordinal);
    }

    private static IConfiguration Configure(Dictionary<string, string?> settings, string? password, string domain)
    {
        settings["DemoData:Password"] = password;
        settings["DemoData:EmailDomain"] = domain;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static async Task<string?> ReadAsync(NpgsqlDataSource database, string domain, string sql)
    {
        await using var command = database.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter { Value = "%@" + domain });
        return await command.ExecuteScalarAsync() as string;
    }
}
