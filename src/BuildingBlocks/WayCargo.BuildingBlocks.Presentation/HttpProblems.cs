using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;

using WayCargo.BuildingBlocks.Application;

namespace WayCargo.BuildingBlocks.Presentation;

public static class HttpProblems
{
    public static ProblemHttpResult FromError(HttpContext context, Error error, TimeSpan? retryAfter = null)
    {
        int status = error.Code switch
        {
            ErrorCodes.BadRequest => StatusCodes.Status400BadRequest,
            ErrorCodes.Unauthorized or ErrorCodes.InvalidCredentials or ErrorCodes.MfaRequired
                => StatusCodes.Status401Unauthorized,
            ErrorCodes.Forbidden or ErrorCodes.EmailNotConfirmed or ErrorCodes.AccountSuspended
                => StatusCodes.Status403Forbidden,
            ErrorCodes.NotFound => StatusCodes.Status404NotFound,
            ErrorCodes.StaleVersion or ErrorCodes.StateConflict or ErrorCodes.TermsChanged or ErrorCodes.Expired or
                ErrorCodes.VehicleBusy or ErrorCodes.DriverBusy or ErrorCodes.TripDepartureNotReached or
                ErrorCodes.TripCargoOnboard or ErrorCodes.TripOrdersOutstanding or
                ErrorCodes.ProvenInfeasible or ErrorCodes.NotFoundWithinBudget or ErrorCodes.NeedsManualReview
                => StatusCodes.Status409Conflict,
            ErrorCodes.PreconditionFailed => StatusCodes.Status412PreconditionFailed,
            ErrorCodes.PayloadTooLarge => StatusCodes.Status413PayloadTooLarge,
            ErrorCodes.UnsupportedMediaType => StatusCodes.Status415UnsupportedMediaType,
            ErrorCodes.InvalidInput or ErrorCodes.UnsupportedProfile or ErrorCodes.NoRoute
                => StatusCodes.Status422UnprocessableEntity,
            ErrorCodes.PreconditionRequired => StatusCodes.Status428PreconditionRequired,
            ErrorCodes.QuotaExceeded => StatusCodes.Status429TooManyRequests,
            ErrorCodes.ProviderUnavailable or ErrorCodes.InvalidProviderResponse
                => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError
        };

        if (status == StatusCodes.Status429TooManyRequests && retryAfter is { Ticks: >= 0 } delay)
        {
            context.Response.Headers.RetryAfter = Math.Ceiling(delay.TotalSeconds)
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        Dictionary<string, object?> extensions = new()
        {
            ["code"] = status == StatusCodes.Status500InternalServerError ? "InternalError" : error.Code,
            ["traceId"] = context.TraceIdentifier
        };

        if (status == StatusCodes.Status422UnprocessableEntity && error.Errors is not null)
        {
            extensions["errors"] = error.Errors;
        }

        return TypedResults.Problem(statusCode: status, title: ReasonPhrases.GetReasonPhrase(status),
            extensions: extensions);
    }
}
