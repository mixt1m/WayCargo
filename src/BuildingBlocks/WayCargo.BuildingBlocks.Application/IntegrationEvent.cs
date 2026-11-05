namespace WayCargo.BuildingBlocks.Application;

public interface IIntegrationEventPayload;

public sealed record IntegrationEvent<TPayload>(
    Guid EventId,
    string Type,
    int SchemaVersion,
    Guid AggregateId,
    long AggregateVersion,
    DateTimeOffset OccurredAt,
    Guid CorrelationId,
    Guid CausationId,
    TPayload Payload) where TPayload : IIntegrationEventPayload
{
    public const int CurrentSchemaVersion = 1;
    public const string Exchange = "waycargo.events.v1";
}
