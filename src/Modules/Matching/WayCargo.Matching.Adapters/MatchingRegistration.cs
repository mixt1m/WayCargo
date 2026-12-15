using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Matching.Application;
using WayCargo.Matching.Contracts.V1;

namespace WayCargo.Matching.Infrastructure;

public static class MatchingRegistration
{
    public static IServiceCollection AddMatching(this IServiceCollection services, PassBudget? budget = null,
        SearchLimits? limits = null)
    {
        budget ??= new();
        limits ??= new();
        if (budget.BatchSize is < 1 or > 200 || budget.Candidates is < 1 or > 1000 ||
            budget.DeadlineSeconds is < 1 or > 300 || limits.FinalVariants is < 1 or > 100 ||
            limits.MatrixCells is < 1 or > 1000 || limits.PackingExpansions is < 1 or > 1000000 ||
            limits.RecommendationTtlSeconds is < 1 or > 86400 || limits.MaxRoutingStops is < 2 or > 50)
            throw new ArgumentOutOfRangeException(nameof(budget));
        services.AddDbContextFactory<MatchingDbContext>((sp, options) =>
            ConfigureDatabase(options, sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton(TimeProvider.System);
        return services.AddSingleton(budget).AddSingleton(limits).AddScoped<CandidateProjection>()
            .AddSingleton<IMatchingFingerprint, MatchingFingerprint>().AddScoped<InsertionSearch>()
            .AddScoped<IRecommendationRevalidator, RecommendationRevalidator>()
            .AddScoped<MatchingAccess>().AddScoped<MatchingJobs>()
            .AddSingleton<ManualMatchingSlots>().AddScoped<ManualMatching>()
            .AddScoped<IManualRecommendationStore, PostgresManualRecommendations>()
            .AddScoped<PrimaryCargoMatching>().AddScoped<IPrimaryCargoStore, PostgresPrimaryCargo>()
            .AddScoped<IPrimaryCargoCalculationReader>(sp => sp.GetRequiredService<PrimaryCargoMatching>())
            .AddScoped<IPrimaryCargoRevalidator>(sp => sp.GetRequiredService<PrimaryCargoMatching>())
            .AddScoped<IRecommendationReader>(sp => sp.GetRequiredService<MatchingJobs>())
            .AddScoped<ComputeHandler>().AddScoped<RecommendationInvalidation>();
    }

    public static void ConfigureDatabase(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", "matching"));

    public static IServiceCollection AddMatchingWorker(this IServiceCollection services) =>
        services.AddHostedService<MatchingWorker>().AddHostedService<MatchingRecovery>();
}

internal sealed class MatchingFingerprint : IMatchingFingerprint
{
    public string Sha256<T>(T value) => WireJson.Sha256(value);
}

internal sealed class RecommendationRevalidator(InsertionSearch search, MatchingAccess access, PassBudget budget)
    : IRecommendationRevalidator
{
    public async Task<RecommendationSnapshot> RecalculateAsync(RecommendationSnapshot submitted, CargoSnapshot cargo,
        TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(budget.DeadlineSeconds));
        try
        {
            await access.DriverAsync(trip.DriverId, deadline.Token);
            await access.RequireEligibilityAsync(trip.DriverId, vehicle.Id, deadline.Token);
            return await search.RecalculateAsync(submitted, cargo, trip, vehicle, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ContractFailure(ErrorCodes.NotFoundWithinBudget);
        }
    }
}

// A broker adapter acknowledges only after the callback completes. A failed
// callback must be redelivered with backoff, including an unexpired lease.
public interface IMatchingCommandConsumer
{
    Task ConsumeAsync(string routingKey, int maxConcurrentDeliveries, Func<ComputeMatching, CancellationToken, Task> handle,
        CancellationToken ct);
    Task ConsumeCargoAsync(Func<IntegrationEvent<CargoChanged>, NpgsqlTransaction, CancellationToken, Task> handle,
        CancellationToken ct);
}

internal sealed class MatchingWorker(IMatchingCommandConsumer consumer, IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var commands = Consume(lifetime.Token);
        var events = consumer.ConsumeCargoAsync(async (message, inbox, ct) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CandidateProjection>().ApplyAsync(message, inbox, ct);
        }, lifetime.Token);
        await Task.WhenAny(commands, events);
        await lifetime.CancelAsync();
        await Task.WhenAll(commands, events);
        if (!stoppingToken.IsCancellationRequested)
            throw new InvalidOperationException("The Matching broker subscription ended.");
    }

    private Task Consume(CancellationToken ct) => consumer.ConsumeAsync(ComputeMatching.RoutingKey, 2,
        async (command, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ComputeHandler>().HandleAsync(command, token);
        }, ct);
}
