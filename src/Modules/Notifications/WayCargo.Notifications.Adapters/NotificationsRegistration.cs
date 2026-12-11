using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

using Npgsql;

using WayCargo.BuildingBlocks.Persistence;
using WayCargo.Hosting.Messaging;

namespace WayCargo.Notifications.Infrastructure;

public static class NotificationsRegistration
{
    public static IServiceCollection AddNotificationsModule(this IServiceCollection services)
    {
        services.AddPlatformPersistence();
        services.AddDbContext<NotificationsDbContext>((provider, options) =>
            NotificationsDbContext.Configure(options, provider.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddScoped<NotificationStore>();
        services.TryAddScoped<NotificationDelivery>();
        return services;
    }

    // Worker supplies AddRabbitMqMessaging and the Orders read port before enabling consumption.
    public static IServiceCollection AddNotificationsConsumer(this IServiceCollection services) =>
        services.AddHostedService<NotificationsConsumer>();
}

internal sealed class NotificationsConsumer(RabbitMqConsumer consumer, IServiceScopeFactory scopes)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        consumer.RunResilientAsync(new(NotificationDelivery.Consumer, NotificationDelivery.Bindings, 1, HandleAsync),
            stoppingToken);

    private async Task HandleAsync(ReceivedMessage message, CancellationToken ct)
    {
        if (!Guid.TryParseExact(message.MessageId, "D", out var id))
            throw new InvalidDataException("A notification message must have an event ID.");
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotificationDelivery>()
            .ProcessAsync(message.RoutingKey, id, message.Body, ct);
    }
}
