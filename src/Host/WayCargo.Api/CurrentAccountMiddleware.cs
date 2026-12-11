using System.Security.Claims;

using Microsoft.AspNetCore.Authorization;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Infrastructure;

namespace WayCargo.Api;

internal sealed class CurrentAccountMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ICurrentActor current, IActorReader actors)
    {
        var metadata = context.GetEndpoint()?.Metadata;
        if (context.User.Identity is ClaimsIdentity { IsAuthenticated: true } identity &&
            metadata?.GetMetadata<IAuthorizeData>() is not null &&
            metadata.GetMetadata<IAllowAnonymous>() is null)
        {
            if (current.UserId is not { } id)
            {
                await HttpProblems.FromError(context, new(ErrorCodes.Unauthorized)).ExecuteAsync(context);
                return;
            }

            var actor = await actors.GetAsync(id, ReadMode.Snapshot, context.RequestAborted);
            if (actor is not { Enabled: true, EmailConfirmed: true })
            {
                await HttpProblems.FromError(context, new(actor is { Enabled: true }
                    ? ErrorCodes.EmailNotConfirmed : ErrorCodes.AccountSuspended)).ExecuteAsync(context);
                return;
            }

            // A JWT can retain a removed role until expiry. A newly granted role requires a new JWT.
            foreach (var claim in identity.FindAll(IdentityClaims.Role).ToArray())
            {
                if (!actor.Roles.Any(role => string.Equals(role.ToString(), claim.Value, StringComparison.Ordinal)))
                    identity.RemoveClaim(claim);
            }
        }

        await next(context);
    }
}
