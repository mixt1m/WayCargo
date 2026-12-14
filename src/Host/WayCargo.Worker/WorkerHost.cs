using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Documents.Infrastructure;
using WayCargo.Hosting;
using WayCargo.Hosting.Diagnostics;
using WayCargo.Hosting.Messaging;
using WayCargo.Hosting.Projections;
using WayCargo.Identity.Infrastructure;
using WayCargo.Matching.Infrastructure;
using WayCargo.Notifications.Infrastructure;
using WayCargo.Orders.Infrastructure;
using WayCargo.Tracking.Application;
using WayCargo.Tracking.Infrastructure;

namespace WayCargo.Worker;

public static class WorkerHost
{
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });

        builder.AddWayCargoDiagnostics();
        var configuration = builder.Configuration;
        var outbox = configuration.GetSection("Outbox").Get<OutboxOptions>() ?? new();
        outbox.Validate();
        builder.Services.AddAuthorization();
        builder.Services.AddWayCargoPlanning(configuration)
            .AddIdentityReaders()
            .AddCargoModule(configuration)
            .AddOrdersModule(configuration)
            .AddDocumentOrphanSweeper(configuration)
            .AddTrackingStorage(configuration.GetSection("Tracking").Get<TrackingOptions>())
            .AddNotificationsModule()
            .AddMongoProjections(configuration.GetSection("Mongo"))
            .AddRabbitMqMessaging(configuration.GetSection("RabbitMq"),
                BrokerTopology.Platform(NotificationDelivery.Consumer, NotificationDelivery.Bindings))
            .AddWayCargoDependencyChecks(worker: true)
            .AddSingleton(outbox).AddSingleton<PostgresOutboxStore>()
            .AddSingleton<OutboxDispatcher>()
            .AddSingleton<BrokerOutboxWorker>()
            .AddHostedService(provider => provider.GetRequiredService<BrokerOutboxWorker>())
            .AddSingleton<IMatchingCommandConsumer, MatchingBrokerConsumer>()
            .AddHostedService<MatchingInputsConsumer>()
            .AddHostedService<OrdersTripCompletionConsumer>()
            .AddMatchingWorker()
            .AddNotificationsConsumer()
            .AddMongoProjectionConsumer()
            .AddCargoExpiryWorker()
            .AddOrdersExpiryWorker()
            .AddOrderAutoCloseWorker()
            .AddTrackingCleanup();
        builder.Services.AddHealthChecks().AddCheck<BrokerOutboxWorker>("rabbitmq-topology", tags: ["ready"]);

        var app = builder.Build();
        app.MapWayCargoDiagnostics();
        return app;
    }
}
