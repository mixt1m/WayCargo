namespace WayCargo.BuildingBlocks.Domain;

public sealed record Point(double Latitude, double Longitude)
{
    public double Latitude { get; } = ValidateCoordinate(Latitude, 90, nameof(Latitude));
    public double Longitude { get; } = ValidateCoordinate(Longitude, 180, nameof(Longitude));

    private static double ValidateCoordinate(double value, double limit, string parameter)
    {
        return double.IsFinite(value) && Math.Abs(value) <= limit
            ? value
            : throw new ArgumentOutOfRangeException(parameter);
    }
}

public sealed record Window(DateTimeOffset Start, DateTimeOffset End);

public sealed record SizeMm(int LengthMm, int WidthMm, int HeightMm);

public sealed record Money(decimal Amount, string Currency);

public sealed record Temperature(decimal MinCelsius, decimal MaxCelsius);
