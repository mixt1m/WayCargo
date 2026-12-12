using System.Net;
using System.Security.Cryptography;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using WayCargo.Api;
using WayCargo.Identity.Application;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Worker;

namespace WayCargo.DemoData;

public sealed record DemoAccount(string Email, string Description, string? AuthenticatorKey = null);

public static class DemoSeeder
{
    public static async Task<IReadOnlyList<DemoAccount>> RunAsync(IConfiguration configuration, Action<string> report,
        CancellationToken ct = default)
    {
        string password = configuration["DemoData:Password"] ?? "";
        if (password.Length < 12)
            throw new DemoDataException("Set DemoData__Password to a password of at least 12 characters for the demo accounts.");
        string domain = configuration["DemoData:EmailDomain"] ?? "demo.waycargo.test";
        // Reserved by RFC 2606, so the accounts can never belong to real people.
        if (!domain.EndsWith(".test", StringComparison.Ordinal))
            throw new DemoDataException("DemoData__EmailDomain must end with .test.");

        var mailbox = new DemoMailbox();
        await using var api = ApiHost.Build(CreateBuilder(typeof(ApiHost), configuration, mailbox));
        await using var worker = WorkerHost.Build(CreateBuilder(typeof(WorkerHost), configuration, mailbox));
        try
        {
            await api.StartAsync(ct);
            await worker.StartAsync(ct);
            using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
            var client = new DemoClient(http, mailbox, password);
            var progress = new DemoProgress(api.Services.GetRequiredService<NpgsqlDataSource>(), report);

            async Task<string> ProvisionAdministratorAsync(string email, string name)
            {
                await using var scope = api.Services.CreateAsyncScope();
                var administrator = await scope.ServiceProvider.GetRequiredService<AccountAdministration>()
                    .ProvisionAdministratorAsync(email, password, name, ct);
                return administrator.IsSuccess ? administrator.Value.AuthenticatorKey
                    : throw new DemoDataException($"The demo administrator was not created ({administrator.Error.Code}).");
            }

            var accounts = await new DemoScenario(client, progress, domain, DateTimeOffset.UtcNow)
                .RunAsync(ProvisionAdministratorAsync, ct);
            await progress.WaitForEventsAsync(client.Created, ct);
            return accounts;
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await api.StopAsync(CancellationToken.None);
        }
    }

    private static WebApplicationBuilder CreateBuilder(Type host, IConfiguration configuration, DemoMailbox mailbox)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = host.Assembly.GetName().Name
        });
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Configuration.AddConfiguration(configuration);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WayCargo:RedirectToHttps"] = "false",
            ["WayCargo:MinimumLogLevel"] = "Error",
            // Sessions of this process end with it, so its tokens must not be valid anywhere else.
            ["Identity:Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Identity:Web:LoginPermitsPerMinute"] = "100",
            ["Identity:Web:MailPermitsPerMinute"] = "100",
            // Offers waiting for a decision must outlive the preparation of a demonstration.
            ["Orders:ApplicationLifetime"] = "7.00:00:00",
            // Required by option validation. Routes come from StraightLineRoutes and no request is sent.
            ["Geoapify:ApiKey"] = "demo-data-does-not-call-the-provider",
            ["Geoapify:RequestsPerSecond"] = "1",
            ["Geoapify:DailyCreditBudget"] = "1"
        });
        builder.Services.AddSingleton<IRoutingProvider, StraightLineRoutes>();
        builder.Services.AddSingleton<IIdentityMailer>(mailbox);
        return builder;
    }
}

internal sealed class DemoProgress(NpgsqlDataSource database, Action<string> report)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    internal void Report(string message) => report(message);

    internal Task WaitForCandidateAsync(Guid cargoId, CancellationToken ct) => WaitAsync("the cargo to reach Matching",
        async token =>
        {
            await using var command = database.CreateCommand(
                "SELECT EXISTS (SELECT 1 FROM matching.cargo_candidates WHERE cargo_id=$1 AND published)");
            command.Parameters.Add(new NpgsqlParameter { Value = cargoId });
            return await command.ExecuteScalarAsync(token) is true;
        }, ct);

    // Notifications and read models follow these events. Other rows of the outbox belong to other work.
    internal Task WaitForEventsAsync(Guid[] aggregates, CancellationToken ct) => WaitAsync("events to be published", async token =>
    {
        await using var command = database.CreateCommand(
            "SELECT NOT EXISTS (SELECT 1 FROM platform.outbox WHERE aggregate_id=ANY($1) AND published_at IS NULL)");
        command.Parameters.Add(new NpgsqlParameter { Value = aggregates });
        return await command.ExecuteScalarAsync(token) is true;
    }, ct);

    internal static async Task WaitAsync(string subject, Func<CancellationToken, Task<bool>> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        try
        {
            while (!await condition(deadline.Token))
                await Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DemoDataException($"Timed out waiting for {subject}. Check PostgreSQL and RabbitMQ.");
        }
    }
}
