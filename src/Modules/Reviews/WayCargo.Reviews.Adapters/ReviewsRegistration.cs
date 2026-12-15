using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Npgsql;

using WayCargo.BuildingBlocks.Persistence;
using WayCargo.Reviews.Application;
using WayCargo.Reviews.Contracts.V1;

namespace WayCargo.Reviews.Infrastructure;

public static class ReviewsRegistration
{
    public static IServiceCollection AddReviewsModule(this IServiceCollection services)
    {
        services.AddPlatformPersistence();
        services.AddDbContext<ReviewsDbContext>((provider, options) =>
            ReviewsDbContext.Configure(options, provider.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddScoped<ReviewStore>();
        services.TryAddScoped<IReviewWriter>(provider => provider.GetRequiredService<ReviewStore>());
        services.TryAddScoped<IShipperReputationReader>(provider => provider.GetRequiredService<ReviewStore>());
        services.TryAddScoped<ReviewCommands>();
        return services;
    }
}
