namespace WayCargo.BuildingBlocks.Application;

public sealed record IdempotentRequest(Guid ActorId, string Operation, string Key, string RequestHash);

public interface IIdempotentExecution
{
    Task<T> RunAsync<T>(IdempotentRequest request, Func<CancellationToken, Task> authorize,
        Func<CancellationToken, Task<T>> execute, CancellationToken ct) where T : class;
}
