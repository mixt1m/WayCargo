using System.Collections.Immutable;
using System.Text.Json;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Fleet.Contracts.V1;

namespace WayCargo.Fleet.Infrastructure;

internal sealed class VehicleRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public long Version { get; set; }
    public bool Active { get; set; }
    public required string BodyKind { get; set; }
    public decimal MaxPayloadKg { get; set; }
    public decimal MaxGrossKg { get; set; }
    public decimal? TareKg { get; set; }
    public string? Interior { get; set; }
    public string? Exterior { get; set; }
    public string? Door { get; set; }
    public required string Supports { get; set; }
    public string? OperatingRange { get; set; }
    public required string Tags { get; set; }

    public VehicleSpecSnapshot ToSnapshot() => new(Id, Version, OwnerId, Active, BodyKind,
        Read<SizeMm>(Interior), Read<RearDoor>(Door), MaxPayloadKg, MaxGrossKg, Read<SizeMm>(Exterior), TareKg,
        JsonSerializer.Deserialize<ImmutableArray<Support>>(Supports, WireJson.Options),
        Read<Temperature>(OperatingRange), JsonSerializer.Deserialize<ImmutableArray<string>>(Tags, WireJson.Options));

    public static VehicleRow FromSnapshot(VehicleSpecSnapshot snapshot) => new()
    {
        Id = snapshot.Id,
        OwnerId = snapshot.DriverId,
        Version = snapshot.Version,
        Active = snapshot.Active,
        BodyKind = snapshot.BodyKind,
        MaxPayloadKg = snapshot.MaxPayloadKg,
        MaxGrossKg = snapshot.MaxGrossKg,
        TareKg = snapshot.TareKg,
        Interior = Write(snapshot.Interior),
        Exterior = Write(snapshot.Exterior),
        Door = Write(snapshot.Door),
        Supports = JsonSerializer.Serialize(snapshot.Supports, WireJson.Options),
        OperatingRange = Write(snapshot.OperatingRange),
        Tags = JsonSerializer.Serialize(snapshot.Tags, WireJson.Options)
    };

    private static T? Read<T>(string? json) where T : class =>
        json is null ? null : JsonSerializer.Deserialize<T>(json, WireJson.Options);

    private static string? Write<T>(T? value) where T : class =>
        value is null ? null : JsonSerializer.Serialize(value, WireJson.Options);
}
