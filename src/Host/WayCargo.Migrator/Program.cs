using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Npgsql;

using WayCargo.Cargo.Infrastructure;
using WayCargo.Documents.Infrastructure;
using WayCargo.Hosting.Messaging;
using WayCargo.Hosting.Projections;
using WayCargo.Migrator;
using WayCargo.Notifications.Infrastructure;
using WayCargo.Orders.Infrastructure;

string operation = args.Length == 0 ? "migrate" : args[0];
bool valid = operation switch
{
    "migrate" => args.Length <= 1,
    "rebuild-projections" => args.Length == 2 && Guid.TryParse(args[1], out var id) && id != Guid.Empty,
    "replay-projection-dlq" => args.Length == 1,
    _ => false
};
if (!valid)
{
    Console.Error.WriteLine("Usage: WayCargo.Migrator [migrate | rebuild-projections <run-id> | replay-projection-dlq]");
    return 2;
}

var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
using var bootstrapLogs = LoggerFactory.Create(logging => logging.AddJsonConsole());
var logger = bootstrapLogs.CreateLogger("WayCargo.Migrator");
try
{
    var config = builder.Configuration;
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(config.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.")));
    builder.Services.AddSingleton<PostgresMigrations>();
    builder.Services.AddSingleton<ProjectionDeadLetterReplay>();
    builder.Services.AddRabbitMqMessaging(config.GetSection("RabbitMq"),
        BrokerTopology.Platform(NotificationDelivery.Consumer, NotificationDelivery.Bindings));
    builder.Services.AddMongoProjections(config.GetSection("Mongo"));
    builder.Services.AddCargoProjectionSource().AddOrdersProjectionSource();

    // Own the service provider asynchronously because the broker and data source are async-disposable.
    await using var services = builder.Services.BuildServiceProvider();
    using var cancellation = new CancellationTokenSource();
    using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        });
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        cancellation.Cancel();
    };
    var ct = cancellation.Token;

    switch (operation)
    {
        case "migrate":
            await MigrateAsync(services, config, ct);
            break;
        case "rebuild-projections":
            await using (var scope = services.CreateAsyncScope())
            {
                var projections = scope.ServiceProvider.GetRequiredService<ProjectionRebuild>();
                var runId = Guid.Parse(args[1]);
                while (!await projections.RunBatchAsync(runId, ct))
                {
                    ct.ThrowIfCancellationRequested();
                }
            }
            break;
        case "replay-projection-dlq":
            bool replayed = await services.GetRequiredService<ProjectionDeadLetterReplay>().ReplayOneAsync(ct);
            logger.LogInformation("Projection message replayed: {Replayed}.", replayed);
            break;
    }

    logger.LogInformation("Infrastructure operation {Operation} completed.", operation);
    return 0;
}
catch (Exception exception)
{
    logger.LogError("Infrastructure operation {Operation} failed ({Error}, SQLSTATE {SqlState}).",
        operation, exception.GetType().Name, (exception as PostgresException)?.SqlState);
    return 1;
}

static async Task MigrateAsync(IServiceProvider services, IConfiguration config, CancellationToken ct)
{
    // A dedicated session holds the lock across all contexts and releases it even on a failed run.
    var lockOptions = new NpgsqlConnectionStringBuilder(config.GetConnectionString("Postgres")) { Pooling = false };
    await using var session = new NpgsqlConnection(lockOptions.ConnectionString);
    await session.OpenAsync(ct);
    await using var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(1464025667, 0)", session) { CommandTimeout = 120 };
    await acquire.ExecuteNonQueryAsync(ct);

    await services.GetRequiredService<PostgresMigrations>().ApplyAsync(ct);
    await services.GetRequiredService<MongoReadModels>().EnsureIndexesAsync(ct);
    using var objects = new S3DocumentObjectStore(config.GetSection("Documents:S3").Get<S3Options>() ?? new());
    await objects.EnsureBucketAsync(ct);
    await services.GetRequiredService<BrokerTopology>().DeclareAsync(services.GetRequiredService<RabbitMqConsumer>(), ct);
}
