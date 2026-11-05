namespace WayCargo.Matching.Contracts.V1;

public sealed record ComputeMatching(Guid JobId)
{
    public const string RoutingKey = "matching.compute.v1";
}
