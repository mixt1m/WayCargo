using WayCargo.BuildingBlocks.Application;

namespace WayCargo.BuildingBlocks.Persistence.Postgres;

public sealed class IdempotentCommand(PostgresUnitOfWork unitOfWork, PostgresIdempotencyStore store) : IIdempotentExecution
{
    public Task<T> RunAsync<T>(IdempotentRequest request, Func<CancellationToken, Task> authorize,
        Func<CancellationToken, Task<T>> execute, CancellationToken ct) where T : class =>
        unitOfWork.ExecuteAsync(async token =>
        {
            var key = new IdempotencyKey(request.ActorId, request.Operation, request.Key, request.RequestHash);
            var replay = await store.ReserveAsync<T>(key, token);
            await authorize(token);
            if (replay is not null)
                return replay.RequestHash == key.RequestHash && replay.Response is { } result
                    ? result : throw new ContractFailure(ErrorCodes.StateConflict);

            var response = await execute(token);
            await store.CompleteAsync(key, response, token);
            return response;
        }, ct);
}
