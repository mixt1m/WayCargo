using System.Collections.Immutable;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Routing.Contracts.V1;

namespace WayCargo.Routing.Presentation;

public static class RoutingEndpoints
{
    public static RouteGroupBuilder MapRoutingGeocoding(this IEndpointRouteBuilder endpoints, string rateLimitPolicy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rateLimitPolicy);
        var group = endpoints.MapGroup("/api/v1/geo")
            .RequireAuthorization().RequireRateLimiting(rateLimitPolicy).WithTags("Routing");
        group.WithMetadata(
            ProblemMetadata(StatusCodes.Status422UnprocessableEntity),
            ProblemMetadata(StatusCodes.Status429TooManyRequests),
            ProblemMetadata(StatusCodes.Status503ServiceUnavailable));

        group.MapGet("/suggestions", (string text, int? limit, IAddressAutocompleteProvider provider,
            HttpContext context, CancellationToken ct) =>
                RespondAsync(context, () => provider.SuggestAsync(text, limit ?? 5, ct)))
            .Produces<ImmutableArray<GeocodeCandidate>>();
        group.MapGet("/search", (string text, int? limit, IGeocoder provider,
            HttpContext context, CancellationToken ct) =>
                RespondAsync(context, () => provider.SearchAsync(text, limit ?? 5, ct)))
            .Produces<ImmutableArray<GeocodeCandidate>>();
        group.MapGet("/reverse", async (double lat, double lon, IGeocoder provider,
            HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            Point point;
            try
            {
                point = new(lat, lon);
            }
            catch (ArgumentOutOfRangeException)
            {
                return HttpProblems.FromError(context, new(ErrorCodes.InvalidInput));
            }

            return await RespondAsync(context, () => provider.ReverseAsync(point, ct));
        }).Produces<GeocodeCandidate>().Produces(StatusCodes.Status204NoContent);
        return group;
    }

    private static ProducesResponseTypeMetadata ProblemMetadata(int status) =>
        new(status, typeof(ProblemDetails), ["application/problem+json"]);

    private static async Task<IResult> RespondAsync<T>(HttpContext context, Func<Task<T>> run)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            T response = await run();
            return response is null ? TypedResults.NoContent() : TypedResults.Ok(response);
        }
        catch (ContractFailure failure)
        {
            return HttpProblems.FromError(context, failure.ToError());
        }
    }
}
