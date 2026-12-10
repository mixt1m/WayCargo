using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;

namespace WayCargo.Administration.Application;

public sealed class DisputeCommands(IIdempotentExecution commands, IActorReader actors, IOrderReadService orders,
    IOrderDisputePort orderDisputes, IDocumentReader documents, IDisputeStore store,
    IDisputeEvents events, IAdministrativeAuditWriter audit)
{
    public Task<Dispute> OpenAsync(Guid orderId, string? reason, Guid[]? evidenceIds, IdempotentRequest key,
        Action<long> checkVersion, CancellationToken ct)
    {
        string explanation = DisputeRules.Reason(reason);
        var evidence = DisputeRules.EvidenceIds(evidenceIds);
        ActorSnapshot? actor = null;
        return commands.RunAsync(key,
            async token => actor = await RequireActorAsync(key.ActorId, false, ReadMode.ForUpdate, token),
            async token =>
            {
                var order = await orders.GetAsync(orderId, ReadMode.ForUpdate, token);
                if (order is null || !DisputeRules.IsParticipant(actor!, order.ShipperId, order.DriverId))
                    throw new ContractFailure(ErrorCodes.NotFound);
                checkVersion(order.Version);
                if (!DisputeRules.CanOpen(order.State)) throw new ContractFailure(ErrorCodes.StateConflict);

                foreach (Guid id in evidence)
                {
                    if (!DisputeRules.CanAttach(await documents.GetAsync(id, ReadMode.ForUpdate, token), key.ActorId, order.Id))
                        throw new ContractFailure(ErrorCodes.NotFound);
                }

                await orderDisputes.SetOpenDisputeAsync(order.Id, order.Version, true, token);
                var now = await events.UtcNowAsync(token);
                var dispute = await store.OpenAsync(order, key.ActorId, explanation, evidence, now, token);
                await events.PublishAsync(dispute, AdministrationEventTypes.DisputeOpened, now, Guid.CreateVersion7(), token);
                return dispute;
            }, ct);
    }

    public Task<Dispute> ResolveAsync(Guid id, string? resolution, IdempotentRequest key, Action<long> checkVersion,
        CancellationToken ct)
    {
        string explanation = DisputeRules.Reason(resolution);
        return commands.RunAsync(key,
            token => RequireActorAsync(key.ActorId, true, ReadMode.ForUpdate, token),
            async token =>
            {
                var hint = await store.GetAsync(id, false, token) ?? throw new ContractFailure(ErrorCodes.NotFound);
                var order = await orders.GetAsync(hint.OrderId, ReadMode.ForUpdate, token)
                    ?? throw new ContractFailure(ErrorCodes.NotFound);
                var dispute = await store.GetAsync(id, true, token) ?? throw new ContractFailure(ErrorCodes.NotFound);
                checkVersion(dispute.Version);
                if (!dispute.IsOpen) throw new ContractFailure(ErrorCodes.StateConflict);

                await orderDisputes.SetOpenDisputeAsync(order.Id, order.Version, false, token);
                var now = await events.UtcNowAsync(token);
                var updated = await store.ResolveAsync(dispute, key.ActorId, explanation, now, token);
                var correlation = Guid.CreateVersion7();
                await audit.AppendAsync(new(key.ActorId, AdministrationEventTypes.DisputeResolved, id, explanation,
                    correlation, now), token);
                await events.PublishAsync(updated, AdministrationEventTypes.DisputeResolved, now, correlation, token);
                return updated;
            }, ct);
    }

    public async Task<ActorSnapshot> RequireActorAsync(Guid id, bool admin, ReadMode mode, CancellationToken ct)
    {
        if (await actors.GetAsync(id, mode, ct) is not { Enabled: true, EmailConfirmed: true } actor ||
            actor.Id != id || admin && !actor.Roles.Contains(BusinessRole.Administrator))
            throw new ContractFailure(ErrorCodes.Forbidden);
        return actor;
    }
}
