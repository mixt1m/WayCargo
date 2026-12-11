using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence.Messaging;
using WayCargo.BuildingBlocks.Persistence.Postgres;

namespace WayCargo.BuildingBlocks.Persistence;

public static class PlatformRegistration
{
    // The host registers the shared NpgsqlDataSource before calling this.
    public static IServiceCollection AddPlatformPersistence(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(IDbContextFactory<PlatformDbContext>)))
        {
            services.AddDbContextFactory<PlatformDbContext>((provider, options) =>
                PlatformDbContext.Configure(options, provider.GetRequiredService<NpgsqlDataSource>()));
        }
        services.TryAddScoped<PostgresUnitOfWork>();
        services.TryAddScoped<PostgresIdempotencyStore>();
        services.TryAddScoped<IIdempotentExecution, IdempotentCommand>();
        services.TryAddScoped<PostgresOutbox>();
        services.TryAddScoped<PostgresInbox>();
        services.TryAddSingleton<PostgresOutboxStore>();
        return services;
    }

    // Runs in the Worker process; several dispatchers may run thanks to leases.
    // The host also registers an IMessagePublisher for the broker.
    public static IServiceCollection AddOutboxDispatcher(this IServiceCollection services, IConfiguration section)
    {
        var options = section.Get<OutboxOptions>() ?? new();
        options.Validate();
        services.TryAddSingleton(options);
        services.AddHostedService<OutboxDispatcher>();
        return services;
    }
}
