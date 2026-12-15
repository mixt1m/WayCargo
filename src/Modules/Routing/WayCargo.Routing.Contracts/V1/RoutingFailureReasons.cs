namespace WayCargo.Routing.Contracts.V1;

public static class RoutingFailureReasons
{
    public const string DailyCreditBudget = "DailyCreditBudget";
    public const string RequestRateLimit = "RequestRateLimit";
    public const string ProviderRateLimit = "ProviderRateLimit";
    public const string ProviderTimeout = "ProviderTimeout";
}
