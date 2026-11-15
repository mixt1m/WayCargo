using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using WayCargo.BuildingBlocks.Persistence.Messaging;

namespace WayCargo.Hosting.Messaging;

public static class MessagingRegistration
{
    public static IServiceCollection AddRabbitMqMessaging(this IServiceCollection services, IConfiguration section)
    {
        var options = section.Get<RabbitMqOptions>() ?? new();
        options.Validate();
        services.TryAddSingleton(options);
        services.TryAddSingleton<RabbitMqConnection>();
        services.TryAddSingleton<RabbitMqPublisher>();
        services.TryAddSingleton<IMessagePublisher>(provider => provider.GetRequiredService<RabbitMqPublisher>());
        services.TryAddSingleton<RabbitMqConsumer>();
        return services;
    }
}
