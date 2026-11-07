using WayCargo.BuildingBlocks.Domain;
using WayCargo.Fleet.Domain;

namespace WayCargo.Fleet.Tests;

public sealed class VehicleSpecificationTests
{
    private static VehicleSpecification Specification => new("Box", new SizeMm(4000, 2000, 1800),
        new(10, 0, 1990, 1800), 1000m, 3500m, null, 2500m,
        [new(4000, 1200m, 2200m), new(-200, 1300m, 2500m)], null, ["dry", " dry ", "cold"]);

    [Theory]
    [InlineData("1000.000", true)]
    [InlineData("1000.0000", false)]
    [InlineData("999999999999999.999", true)]
    [InlineData("1000000000000000", false)]
    public void MassMustFitStorageExactly(string value, bool valid)
    {
        Assert.Equal(valid, VehicleSpecification.IsMass(decimal.Parse(value,
            System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void PreservesUnknownSupportsAndRejectsInconsistentReactions()
    {
        var spec = Specification;
        Assert.True(spec.AreSupportsValid());
        Assert.True((spec with { Supports = [] }).AreSupportsValid());
        Assert.False((spec with { Supports = [new(0, 1600m, 1500m)] }).AreSupportsValid());
        Assert.False((spec with { Supports = [new(0, 1300m, 2200m), new(0, 1200m, 2200m)] }).AreSupportsValid());
        Assert.False((spec with { TareKg = 2000m }).AreSupportsValid());
    }

    [Fact]
    public void GeometryChecksOffsetsAndAvoidsIntegerOverflow()
    {
        var spec = Specification;
        Assert.True(spec.IsDoorValid());
        Assert.False((spec with { Interior = null }).IsDoorValid());
        Assert.False((spec with { Door = new(int.MaxValue, 0, 10, 100) }).IsDoorValid());
    }

    [Fact]
    public void CanonicalSpecificationDoesNotChangeWhenSetsAreReordered()
    {
        var spec = Specification.Normalize();
        var vehicle = Vehicle.Create(Guid.CreateVersion7(), spec);
        Assert.Equal(new[] { "cold", "dry" }, vehicle.Snapshot.Tags);
        Assert.Equal(-200, vehicle.Snapshot.Supports[0].Xmm);
        var reordered = (spec with { Tags = ["dry", "cold"], Supports = [.. spec.Supports.Reverse()] }).Normalize();
        Assert.False(vehicle.WouldRevise(reordered));
    }
}
