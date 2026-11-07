using WayCargo.Fleet.Contracts.V1;

namespace WayCargo.Fleet.Domain;

public sealed class Vehicle
{
    private Vehicle(VehicleSpecSnapshot snapshot) => Snapshot = snapshot;

    public VehicleSpecSnapshot Snapshot { get; private set; }

    public static Vehicle Create(Guid driverId, VehicleSpecification spec) =>
        new(new(Guid.CreateVersion7(), 1, driverId, true, spec.BodyKind, spec.Interior, spec.Door,
            spec.MaxPayloadKg, spec.MaxGrossKg, spec.Exterior, spec.TareKg, spec.Supports,
            spec.OperatingRange, spec.Tags));

    public static Vehicle Restore(VehicleSpecSnapshot snapshot) => new(snapshot);

    public bool WouldRevise(VehicleSpecification specification) =>
        !VehicleSpecification.FromSnapshot(Snapshot).Matches(specification);

    public void Revise(VehicleSpecification spec)
    {
        RequireActive();
        Snapshot = Snapshot with
        {
            Version = checked(Snapshot.Version + 1),
            BodyKind = spec.BodyKind,
            Interior = spec.Interior,
            Door = spec.Door,
            MaxPayloadKg = spec.MaxPayloadKg,
            MaxGrossKg = spec.MaxGrossKg,
            Exterior = spec.Exterior,
            TareKg = spec.TareKg,
            Supports = spec.Supports,
            OperatingRange = spec.OperatingRange,
            Tags = spec.Tags
        };
    }

    public void Deactivate()
    {
        RequireActive();
        Snapshot = Snapshot with { Version = checked(Snapshot.Version + 1), Active = false };
    }

    private void RequireActive()
    {
        if (!Snapshot.Active)
        {
            throw new InvalidOperationException("The vehicle is inactive.");
        }
    }
}
