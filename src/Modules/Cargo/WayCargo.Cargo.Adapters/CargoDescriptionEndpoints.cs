using System.Collections.Immutable;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;

namespace WayCargo.Cargo.Presentation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CargoDescriptionRequest(string Title, ImmutableArray<CargoDescriptionGroup> Groups);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CargoDescriptionGroup(int Quantity, bool Cuboid, decimal MassKg,
    ImmutableArray<Orientation> AllowedOrientations, bool Stackable, bool UniformMass, bool ConstraintsKnown,
    SizeMm? Size = null, decimal? DeclaredVolumeM3 = null, decimal? MaxTopMassKg = null,
    Temperature? RequiredTemperature = null)
{
    internal CargoGroup ToGroup() => new(Guid.Empty, Quantity, Cuboid ? CargoGroup.Cuboid : "Other", Size,
        MassKg, DeclaredVolumeM3, AllowedOrientations, Stackable, MaxTopMassKg, UniformMass,
        RequiredTemperature, [], [], ConstraintsKnown, []);
}

public sealed record CargoDescriptionResponse(string Description);

public static class CargoDescriptionEndpoints
{
    public static void MapCargoDescription(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/ai/cargo-description", GenerateAsync)
            .WithName("CargoGenerateDescription").WithTags("Cargo").RequireAuthorization()
            .Accepts<CargoDescriptionRequest>("application/json").Produces<CargoDescriptionResponse>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(413)
            .ProducesProblem(415).ProducesProblem(422).ProducesProblem(429).ProducesProblem(503);
    }

    private static async Task<IResult> GenerateAsync(HttpContext context, CargoDescriptionHandler handler, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var body = await JsonBody.ReadAsync<CargoDescriptionRequest>(context.Request, WireJson.Options, ct, 32 * 1024);
        if (!body.IsSuccess)
            return HttpProblems.FromError(context, body.Error);

        var groups = body.Value.Groups;
        if (!groups.IsDefault && groups.Any(group => group is null))
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));

        var result = await handler.HandleAsync(new(body.Value.Title,
            groups.IsDefault ? [] : groups.Select(group => group.ToGroup()).ToImmutableArray()), ct);
        return result.IsSuccess
            ? TypedResults.Ok(new CargoDescriptionResponse(result.Value))
            : HttpProblems.FromError(context, result.Error);
    }
}
