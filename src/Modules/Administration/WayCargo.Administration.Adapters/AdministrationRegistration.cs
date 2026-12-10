using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Npgsql;

using WayCargo.Administration.Application;
using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Persistence;

namespace WayCargo.Administration.Infrastructure;

public static class AdministrationRegistration
{
    public static IServiceCollection AddAdministrationModule(this IServiceCollection services)
    {
        services.AddPlatformPersistence();
        services.AddDbContext<AdministrationDbContext>((provider, options) =>
            AdministrationDbContext.Configure(options, provider.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddScoped<AdministrationStore>();
        services.TryAddScoped<IDisputeStore>(provider => provider.GetRequiredService<AdministrationStore>());
        services.TryAddScoped<IDisputeEvents, DisputeEvents>();
        services.TryAddScoped<IAdministrativeAuditWriter, AuditWriter>();
        services.TryAddScoped<DisputeCommands>();
        return services;
    }
}
