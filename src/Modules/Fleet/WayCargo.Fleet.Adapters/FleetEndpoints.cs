using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Fleet.Application;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Fleet.Domain;

namespace WayCargo.Fleet.Presentation;

public sealed record FleetVehiclePage(IReadOnlyList<VehicleSpecSnapshot> Items, string? NextCursor);

public static class FleetEndpoints
{
    private const string VehicleRoute = "FleetGetVehicle";
    private const string Json = "application/json";

    public static RouteGroupBuilder MapFleet(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/vehicles").WithTags("Fleet").RequireAuthorization();
        group.MapPost("", CreateAsync).WithName("FleetCreateVehicle")
            .WithMetadata(new FleetHttpContract(Idempotency: true, Example: """
                {"bodyKind":"Фургон","interior":null,"door":null,"maxPayloadKg":"1000","maxGrossKg":"3500",
                 "exterior":null,"tareKg":null,"supports":[],"operatingRange":null,"tags":[]}
                """))
            .Accepts<VehicleSpecification>(Json).Produces<VehicleSpecSnapshot>(201)
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409)
            .ProducesProblem(413).ProducesProblem(415).ProducesProblem(422);
        group.MapGet("/mine", ListAsync).WithName("FleetListVehicles").WithMetadata(new FleetHttpContract(ETag: false)).Produces<FleetVehiclePage>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
        group.MapGet("/{id:guid}", GetAsync).WithName(VehicleRoute).WithMetadata(new FleetHttpContract()).Produces<VehicleDetails>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);
        group.MapPatch("/{id:guid}", ReviseAsync).WithName("FleetReviseVehicle")
            .WithMetadata(new FleetHttpContract(IfMatch: true, Example: """{"maxPayloadKg":"950"}"""))
            .Accepts<VehiclePatchDocument>(Json).Produces<VehicleSpecSnapshot>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(412).ProducesProblem(413).ProducesProblem(415).ProducesProblem(422).ProducesProblem(428);
        group.MapPost("/{id:guid}/deactivate", DeactivateAsync).WithName("FleetDeactivateVehicle").WithMetadata(new FleetHttpContract(IfMatch: true, Idempotency: true))
            .Produces<VehicleSpecSnapshot>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(428);
        return group;
    }

    private static async Task<IResult> CreateAsync(HttpContext context, VehicleCommands commands, CancellationToken ct)
    {
        if (!TryReadKey(context.Request, out string key))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var body = await VehicleJson.ReadAsync(context.Request, ct);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var spec = VehicleJson.Parse(body.Value);
        if (!spec.IsSuccess)
        {
            return HttpProblems.FromError(context, spec.Error);
        }

        var result = await commands.HandleAsync(new CreateVehicle(spec.Value,
            new(key, WireJson.Sha256(spec.Value))), ct);
        return Respond(context, result, snapshot =>
            TypedResults.CreatedAtRoute(snapshot, VehicleRoute, new { id = snapshot.Id }));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext context, VehicleQueries queries, CancellationToken ct)
    {
        var result = await queries.HandleAsync(new GetVehicle(id), ct);
        if (!result.IsSuccess)
        {
            return HttpProblems.FromError(context, result.Error);
        }

        context.Response.Headers.ETag = VersionETag.Format(result.Value.Vehicle.Version);
        return TypedResults.Ok(result.Value);
    }

    private static async Task<IResult> ListAsync(HttpContext context, VehicleQueries queries, CancellationToken ct,
        int limit = 50, string? cursor = null)
    {
        Guid? after = null;
        if (cursor is not null)
        {
            if (cursor.Length != 22)
            {
                return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
            }

            try
            {
                after = new Guid(WebEncoders.Base64UrlDecode(cursor));
                if (WebEncoders.Base64UrlEncode(after.Value.ToByteArray()) != cursor)
                {
                    return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
                }
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
            }
        }

        var result = await queries.HandleAsync(new ListVehicles(after, limit), ct);
        return result.IsSuccess
            ? TypedResults.Ok(new FleetVehiclePage(result.Value.Items, result.Value.NextId is { } next
                ? WebEncoders.Base64UrlEncode(next.ToByteArray()) : null))
            : HttpProblems.FromError(context, result.Error);
    }

    private static async Task<IResult> ReviseAsync(Guid id, HttpContext context, VehicleCommands commands,
        CancellationToken ct)
    {
        var body = await VehicleJson.ReadAsync(context.Request, ct);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var ifMatch = context.Request.Headers.IfMatch;
        var result = await commands.HandleAsync(new ReviseVehicle(id, version => VersionETag.CheckIfMatch(ifMatch, version),
            current => VehicleJson.Patch(current, body.Value)), ct);
        return Respond(context, result, TypedResults.Ok);
    }

    private static async Task<IResult> DeactivateAsync(Guid id, HttpContext context, VehicleCommands commands,
        CancellationToken ct)
    {
        if (!TryReadKey(context.Request, out string key))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var ifMatch = context.Request.Headers.IfMatch;
        var result = await commands.HandleAsync(new DeactivateVehicle(id, version =>
            VersionETag.CheckIfMatch(ifMatch, version),
            new(key, WireJson.Sha256(new { id, ifMatch = ifMatch.ToString() }))), ct);
        return Respond(context, result, TypedResults.Ok);
    }

    private static IResult Respond(HttpContext context, Result<VehicleSpecSnapshot> result,
        Func<VehicleSpecSnapshot, IResult> success)
    {
        if (!result.IsSuccess)
        {
            return HttpProblems.FromError(context, result.Error);
        }

        context.Response.Headers.ETag = VersionETag.Format(result.Value.Version);
        return success(result.Value);
    }

    private static bool TryReadKey(HttpRequest request, out string key)
    {
        var values = request.Headers["Idempotency-Key"];
        key = values.ToString();
        return values.Count == 1 && key.Length is > 0 and <= 128 &&
            key.All(character => character is >= '!' and <= '~' and not ',');
    }
}
