using System.Collections.Immutable;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;

namespace WayCargo.Cargo.Domain;

// Field paths match the camelCase JSON of the HTTP form, e.g. groups[1].massKg.
public static class CargoValidation
{
    public static ImmutableDictionary<string, ImmutableArray<string>> Validate(CargoTerms terms) => CollectErrors(add =>
    {
        ValidateTitle(terms.Title, add);

        if (terms.Description is not null && (terms.Description.Length > CargoLimits.MaxDescriptionLength ||
            terms.Description.Contains('\0', StringComparison.Ordinal)))
        {
            add("description", "The description is limited to 2000 characters.");
        }

        ValidateVisit(terms.Pickup, "pickup", add);
        ValidateVisit(terms.Delivery, "delivery", add);
        if (terms.Pickup.Window.Start < terms.Pickup.Window.End &&
            terms.Delivery.Window.Start < terms.Delivery.Window.End &&
            terms.Delivery.Window.End <= terms.Pickup.Window.Start)
        {
            add("delivery.window", "Delivery must end after the pickup window starts.");
        }

        if (terms.Price is not { Currency: "RUB" } price || price.Amount <= 0 || price.Amount > CargoLimits.MaxPrice ||
            !CargoMath.HasScale(price.Amount, 2))
        {
            add("price", "Enter a positive price in RUB with at most two decimal places.");
        }

        ValidateGroups(terms.Groups, add);
    });

    public static ImmutableDictionary<string, ImmutableArray<string>> ValidateCharacteristics(string title,
        ImmutableArray<CargoGroup> groups) => CollectErrors(add =>
    {
        ValidateTitle(title, add);
        ValidateGroups(groups, add);
    });

    private static void ValidateTitle(string title, Action<string, string> add)
    {
        if (!IsText(title, CargoLimits.MaxTitleLength))
        {
            add("title", "Enter a title of up to 120 characters.");
        }
    }

    private static ImmutableDictionary<string, ImmutableArray<string>> CollectErrors(Action<Action<string, string>> validate)
    {
        var errors = new Dictionary<string, List<string>>();
        validate((path, message) =>
        {
            if (!errors.TryGetValue(path, out var list))
            {
                errors[path] = list = [];
            }

            list.Add(message);
        });
        return errors.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray());
    }

    private static void ValidateVisit(CargoVisit visit, string path, Action<string, string> add)
    {
        if (!IsText(visit.Place.DisplayAddress, CargoLimits.MaxAddressLength))
        {
            add($"{path}.place.displayAddress", "Enter the full address.");
        }

        if (!IsText(visit.Locality, CargoLimits.MaxLocalityLength))
        {
            add($"{path}.locality", "Enter the city or settlement shown before assignment.");
        }

        if (!IsTimeZone(visit.Place.TimeZoneId))
        {
            add($"{path}.place.timeZoneId", "Use an IANA time zone such as Europe/Moscow.");
        }

        if (visit.Window.Start.Offset != TimeSpan.Zero || visit.Window.End.Offset != TimeSpan.Zero ||
            visit.Window.Start >= visit.Window.End)
        {
            add($"{path}.window", "The window must start before it ends.");
        }

        if (visit.ServiceSeconds is < 0 or > CargoLimits.MaxServiceSeconds)
        {
            add($"{path}.serviceSeconds", "Service time is limited to 24 hours.");
        }
    }

    private static void ValidateGroups(ImmutableArray<CargoGroup> groups, Action<string, string> add)
    {
        if (groups.IsDefaultOrEmpty || groups.Length > CargoLimits.MaxGroups)
        {
            add("groups", "Describe from 1 to 50 groups of places.");
            return;
        }

        // Limits are checked on declared counts before any expansion into places.
        long pieces = 0;
        decimal totalMass = 0;
        bool massOverflow = false;
        for (int index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            string path = $"groups[{index}]";
            if (group.Quantity is < 1 or > CargoLimits.MaxQuantity)
            {
                add($"{path}.quantity", "Enter from 1 to 500 identical places.");
            }
            else
            {
                pieces += group.Quantity;
                if (!massOverflow && group.MassKg is > 0 and <= CargoLimits.MaxPieceMassKg)
                {
                    totalMass += group.MassKg * group.Quantity;
                    massOverflow = totalMass > CargoLimits.MaxTotalMassKg;
                }
            }

            if (group.MassKg <= 0 || group.MassKg > CargoLimits.MaxPieceMassKg || !CargoMath.HasScale(group.MassKg, 3))
            {
                add($"{path}.massKg", "Enter a positive mass per place in kg with at most three decimal places.");
            }

            if (group.Shape == CargoGroup.Cuboid)
            {
                if (group.Size is not { } size || !IsDimension(size.LengthMm) || !IsDimension(size.WidthMm) ||
                    !IsDimension(size.HeightMm))
                {
                    add($"{path}.size", "Enter positive dimensions in mm up to 30 000.");
                }

                if (group.DeclaredVolumeM3 is not null)
                {
                    add($"{path}.declaredVolumeM3", "The volume of a box is calculated from its dimensions.");
                }
            }
            else if (!IsText(group.Shape, 32))
            {
                add($"{path}.shape", "Enter the shape.");
            }
            else if (group.DeclaredVolumeM3 is not { } declared || declared <= 0 ||
                declared > CargoLimits.MaxDeclaredVolumeM3 || !CargoMath.HasScale(declared, 9))
            {
                add($"{path}.declaredVolumeM3", "Enter the volume of one place in m³ for this shape.");
            }

            if (group.AllowedOrientations.IsDefaultOrEmpty ||
                group.AllowedOrientations.Distinct().Count() != group.AllowedOrientations.Length ||
                group.AllowedOrientations.Any(value => !Enum.IsDefined(value)))
            {
                add($"{path}.allowedOrientations", "Allow at least one orientation without repeats.");
            }

            if (group.MaxTopMassKg is { } top && (!group.Stackable || top < 0 || top > CargoLimits.MaxTotalMassKg ||
                !CargoMath.HasScale(top, 3)))
            {
                add($"{path}.maxTopMassKg", "A load limit on top applies only to stackable places.");
            }

            if (group.RequiredTemperature is { } range && (range.MinCelsius > range.MaxCelsius ||
                range.MinCelsius < CargoLimits.MinCelsius || range.MaxCelsius > CargoLimits.MaxCelsius ||
                !CargoMath.HasScale(range.MinCelsius, 1) || !CargoMath.HasScale(range.MaxCelsius, 1)))
            {
                add($"{path}.requiredTemperature", "Enter a range from -60 to 60 °C with at most one decimal place.");
            }

            if (!AreTags(group.Tags))
            {
                add($"{path}.tags", "Use up to 16 tags of up to 50 characters.");
            }

            if (!AreTags(group.IncompatibleTags))
            {
                add($"{path}.incompatibleTags", "Use up to 16 tags of up to 50 characters.");
            }
        }

        if (pieces > CargoLimits.MaxPieces)
        {
            add("groups", "A cargo is limited to 500 places.");
        }

        if (massOverflow)
        {
            add("groups", "The total mass is limited to 1 000 000 kg.");
        }

        if (groups.Select(group => group.Id).Where(id => id != Guid.Empty).GroupBy(id => id).Any(ids => ids.Count() > 1))
        {
            add("groups", "Group IDs must be unique.");
        }
    }

    private static bool IsDimension(int value) => value is > 0 and <= CargoLimits.MaxDimensionMm;

    private static bool IsText(string? value, int max) =>
        value is not null && value.Trim().Length is > 0 && value.Length <= max && !value.Any(char.IsControl);

    private static bool AreTags(ImmutableArray<string> tags) =>
        !tags.IsDefault && tags.Length <= CargoLimits.MaxTags &&
        tags.All(tag => IsText(tag, CargoLimits.MaxTagLength));

    private static bool IsTimeZone(string? id) =>
        id is { Length: > 0 and <= 64 } && id.Contains('/', StringComparison.Ordinal) &&
        TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);
}
