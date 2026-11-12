using WayCargo.BuildingBlocks.Application;
using WayCargo.Tracking.Application;

namespace WayCargo.Tracking.Tests;

public sealed class GpsValidationTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    internal static GpsSample Sample(DateTimeOffset at) => new(Guid.NewGuid(), at, 55, 37, 10, 4, 90);

    [Fact]
    public void BatchLimitAndTimestampBoundaries()
    {
        TrackingOptions options = new();
        var batch = Enumerable.Range(0, 100).Select(_ => Sample(Now)).ToArray();
        Assert.Equal(100, GpsValidation.Validate(new(batch), Now, options).Length);
        Reject([.. batch, Sample(Now)]);
        Reject([]);
        Reject(null);
        Reject([null]);
        Assert.Equal(2, GpsValidation.Validate(new([Sample(Now.AddDays(-30)), Sample(Now.AddSeconds(30))]),
            Now, options).Length);
        Reject([Sample(Now.AddDays(-30).AddTicks(-1))]);
        Reject([Sample(Now.AddSeconds(30).AddTicks(1))]);
        Reject([Sample(Now.ToOffset(TimeSpan.FromHours(3)))]);
    }

    [Fact]
    public void ValidatesCoordinatesAndOptionalFields()
    {
        var sample = Sample(Now);
        Reject([sample with { ClientSampleId = Guid.Empty }]);
        Reject([sample with { Latitude = 91 }]);
        Reject([sample with { Longitude = -181 }]);
        Reject([sample with { Longitude = double.NaN }]);
        Reject([sample with { AccuracyMeters = -1 }]);
        Reject([sample with { AccuracyMeters = double.PositiveInfinity }]);
        Reject([sample with { SpeedMetersPerSecond = -1 }]);
        Reject([sample with { HeadingDegrees = 360 }]);
        Assert.Single(GpsValidation.Validate(new([sample with { SpeedMetersPerSecond = null, HeadingDegrees = null }]),
            Now, new()));
    }

    private static void Reject(IReadOnlyList<GpsSample?>? samples) =>
        Assert.Equal(ErrorCodes.InvalidInput, Assert.Throws<ContractFailure>(
            () => GpsValidation.Validate(new(samples), Now, new())).Code);
}
