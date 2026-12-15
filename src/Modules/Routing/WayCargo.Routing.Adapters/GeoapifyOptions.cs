namespace WayCargo.Routing.Infrastructure;

public sealed class GeoapifyOptions
{
    public string ApiKey { get; set; } = "";
    public string BudgetScope { get; set; } = "demo";
    public string ProviderRevision { get; set; } = "1";
    public int RequestsPerSecond { get; set; }
    public int DailyCreditBudget { get; set; }
    public int DailyCreditHeadroom { get; set; }
    public int MaxConcurrency { get; set; } = 4;
    public int MaxStops { get; set; } = 20;
    public int MaxMatrixCells { get; set; } = 100;
    public int MaxGeometryPoints { get; set; } = 100_000;
    public int MaxResponseBytes { get; set; } = 8 * 1024 * 1024;
    public int MaxRetries { get; set; } = 1;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan CacheTtl { get; set; }
    public bool EnableHeavyTruck { get; set; }

    internal bool IsValid() =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        BudgetScope.Length is >= 1 and <= 64 && BudgetScope.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
        !string.IsNullOrWhiteSpace(ProviderRevision) && ProviderRevision.Length <= 64 &&
        RequestsPerSecond is >= 1 and <= 1000 && DailyCreditBudget is >= 1 and <= 10_000_000 &&
        DailyCreditHeadroom >= 0 && DailyCreditHeadroom < DailyCreditBudget &&
        MaxConcurrency is >= 1 and <= 64 && MaxStops is >= 2 and <= 50 &&
        MaxMatrixCells is >= 1 and <= 1000 && MaxGeometryPoints is >= 2 and <= 250_000 &&
        MaxResponseBytes is >= 1024 and <= 32 * 1024 * 1024 && MaxRetries is >= 0 and <= 2 &&
        Timeout > TimeSpan.Zero && Timeout <= TimeSpan.FromMinutes(1) &&
        MaxRetryDelay >= TimeSpan.Zero && MaxRetryDelay <= Timeout &&
        CacheTtl >= TimeSpan.Zero && CacheTtl <= TimeSpan.FromDays(7);
}
