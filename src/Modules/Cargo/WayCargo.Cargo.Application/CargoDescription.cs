using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;
using WayCargo.Identity.Contracts.V1;

namespace WayCargo.Cargo.Application;

public sealed record GenerateCargoDescription(string Title, ImmutableArray<CargoGroup> Groups);

public sealed record CargoDescriptionFacts(string Title, int PieceCount, decimal TotalMassKg, decimal TotalVolumeM3,
    ImmutableArray<CargoDescriptionGroupFacts> Groups);

public sealed record CargoDescriptionGroupFacts(int Quantity, bool Cuboid, SizeMm? SizeMm, decimal MassPerPieceKg,
    decimal VolumePerPieceM3, ImmutableArray<Orientation> AllowedOrientations, bool Stackable,
    decimal? MaxTopMassKg, Temperature? RequiredTemperature, bool UniformMass, bool ConstraintsKnown);

public interface ICargoDescriptionGenerator
{
    Task<Result<string>> GenerateAsync(Guid shipperId, CargoDescriptionFacts facts, CancellationToken ct);
}

public sealed partial class CargoDescriptionHandler(ICurrentActor current, IActorReader actors,
    ICargoDescriptionGenerator generator)
{
    public async Task<Result<string>> HandleAsync(GenerateCargoDescription query, CancellationToken ct)
    {
        if (current.UserId is not { } userId)
            return Result<string>.Failure(new(ErrorCodes.Unauthorized));

        var actor = await actors.GetAsync(userId, ReadMode.Snapshot, ct);
        if (CargoAccess.Check(actor, BusinessRole.Shipper) is { } refusal)
            return Result<string>.Failure(refusal);
        if (actor is { EmailConfirmed: false })
            return Result<string>.Failure(new(ErrorCodes.EmailNotConfirmed));

        var errors = CargoValidation.ValidateCharacteristics(query.Title, query.Groups);
        if (!errors.IsEmpty)
            return Result<string>.Failure(new(ErrorCodes.InvalidInput, Errors: errors));

        string title = query.Title.Trim().Normalize(NormalizationForm.FormKC);
        if (title.Length > CargoLimits.MaxTitleLength || SensitiveTitle().IsMatch(title) ||
            title.Count(char.IsDigit) >= 7 || title.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
        {
            return Result<string>.Failure(new(ErrorCodes.InvalidInput,
                Errors: errors.Add("title", ["Use a cargo title without personal or contact information."])));
        }

        var groups = query.Groups.Select(group =>
        {
            bool cuboid = group.Shape == CargoGroup.Cuboid;
            return new CargoDescriptionGroupFacts(group.Quantity, cuboid, cuboid ? group.Size : null,
                group.MassKg, CargoMath.PieceVolume(group), group.AllowedOrientations, group.Stackable,
                group.MaxTopMassKg, group.RequiredTemperature, group.UniformMass, group.ConstraintsKnown);
        }).ToImmutableArray();
        return await generator.GenerateAsync(userId, new(title, groups.Sum(group => group.Quantity),
            groups.Sum(group => group.Quantity * group.MassPerPieceKg),
            groups.Sum(group => group.Quantity * group.VolumePerPieceM3), groups), ct);
    }

    // The title is the only free-text field. Block common contacts, address markers and Russian patronymics.
    [GeneratedRegex("""
        @ | https?\s*: | www\.
        | \b(?:тел(?:ефон)?|email|e-mail|почта|адрес|улица|переулок|проспект|квартира|паспорт|инн|снилс)\b
        | \b(?:ул|пер|просп|кв|д)\.
        | \b[\p{L}]+(?:ович|евич|овна|евна|ична)\b
        | \b[\p{L}]\.\s*[\p{L}]\.
        | (?-i:\b[А-ЯЁ][а-яё]{2,}\s+[А-ЯЁ][а-яё]+(?:ов|ев|ёв|ин|ова|ева|ёва|ина|ский|ская)\b)
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex SensitiveTitle();
}
