namespace WayCargo.BuildingBlocks.Domain;

public interface IDomainEvent
{
    DateTimeOffset OccurredAt { get; }
}
