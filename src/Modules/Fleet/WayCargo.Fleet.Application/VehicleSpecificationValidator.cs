using FluentValidation;

using WayCargo.Fleet.Domain;

namespace WayCargo.Fleet.Application;

internal sealed class VehicleSpecificationValidator : AbstractValidator<VehicleSpecification>
{
    public VehicleSpecificationValidator()
    {
        RuleFor(spec => spec.BodyKind).NotEmpty().MaximumLength(VehicleSpecification.MaxLabelLength)
            .Must(value => value is not null && !value.Contains('\0')).OverridePropertyName("bodyKind");
        RuleFor(spec => spec.Interior).Must(size => size is null || VehicleSpecification.IsSize(size))
            .WithMessage("Interior dimensions must be positive.").OverridePropertyName("interior");
        RuleFor(spec => spec.Exterior).Must(size => size is null || VehicleSpecification.IsSize(size))
            .WithMessage("Exterior dimensions must be positive.").OverridePropertyName("exterior");
        RuleFor(spec => spec).Must(spec => spec.IsDoorValid())
            .WithMessage("The door must fit the interior.").OverridePropertyName("door");
        RuleFor(spec => spec.MaxPayloadKg).Must(value => value > 0 && VehicleSpecification.IsMass(value))
            .WithMessage("Enter a positive mass in kg with at most three decimal places.")
            .OverridePropertyName("maxPayloadKg");
        RuleFor(spec => spec.MaxGrossKg).Must(value => value > 0 && VehicleSpecification.IsMass(value))
            .WithMessage("Enter a positive mass in kg with at most three decimal places.")
            .OverridePropertyName("maxGrossKg");
        RuleFor(spec => spec.TareKg).Must(value => value is null || (value > 0 && VehicleSpecification.IsMass(value.Value)))
            .WithMessage("Enter a positive mass in kg with at most three decimal places.")
            .OverridePropertyName("tareKg");
        RuleFor(spec => spec).Must(spec => spec.AreMassLimitsConsistent())
            .When(spec => spec.MaxGrossKg > 0 && spec.MaxPayloadKg > 0)
            .WithMessage("Payload and known tare must fit within the gross limit.").OverridePropertyName("maxGrossKg");
        RuleFor(spec => spec).Must(spec => spec.AreSupportsValid())
            .WithMessage("Check support positions, reactions, and their sum against tare.").OverridePropertyName("supports");
        RuleFor(spec => spec.OperatingRange).Must(range => range is null || range.MinCelsius <= range.MaxCelsius)
            .WithMessage("The minimum temperature must not exceed the maximum.").OverridePropertyName("operatingRange");
        RuleFor(spec => spec.Tags).Must(tags => !tags.IsDefault && tags.Length <= VehicleSpecification.MaxTags &&
            tags.All(tag => !string.IsNullOrWhiteSpace(tag) && tag.Length <= VehicleSpecification.MaxLabelLength &&
                !tag.Contains('\0')))
            .WithMessage("Check the number and length of tags.").OverridePropertyName("tags");
    }
}
