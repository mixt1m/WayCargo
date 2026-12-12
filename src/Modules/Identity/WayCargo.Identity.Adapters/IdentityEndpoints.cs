using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;

namespace WayCargo.Identity.Presentation;

public sealed record RegisterRequest(string Email, string Password, string DisplayName, ImmutableArray<BusinessRole> Roles);
public sealed record VerifyEmailRequest(Guid UserId, string Token);
public sealed record LoginRequest(string Email, string Password, string? MfaCode = null);
public sealed record PasswordResetRequest(string Email);
public sealed record PasswordResetConfirmRequest(Guid UserId, string Token, string NewPassword);
public sealed record ProfilePatchRequest(string? DisplayName, string? Phone, ImmutableArray<BusinessRole>? Roles);
// The refresh token travels only in the HttpOnly cookie.
public sealed record SessionResponse(string AccessToken, DateTimeOffset AccessTokenExpiresAt, AccountProfile Profile);

public sealed class IdentityWebOptions
{
    public const string LoginPolicy = "identity-login";
    public const string MailPolicy = "identity-mail";
    public const string RefreshPolicy = "identity-refresh";

    public string RefreshCookie { get; set; } = "__Secure-wc-refresh";
    public string CsrfCookie { get; set; } = "wc-csrf";
    public string CsrfHeader { get; set; } = "X-CSRF-Token";
    // Origins of the web application. Empty means same origin as the API request.
    public string[] AllowedOrigins { get; set; } = [];
    public int LoginPermitsPerMinute { get; set; } = 10;
    // Every page load restores the session, so refresh has its own budget and never spends login attempts.
    public int RefreshPermitsPerMinute { get; set; } = 120;
    public int MailPermitsPerMinute { get; set; } = 5;
}

public static class IdentityEndpoints
{
    private const string RefreshPath = "/api/v1/auth";

    public static IEndpointRouteBuilder MapIdentity(this IEndpointRouteBuilder endpoints)
    {
        var auth = endpoints.MapGroup("/api/v1/auth").WithTags("Identity").AllowAnonymous();
        auth.MapPost("/register", RegisterAsync).WithName("IdentityRegister").RequireRateLimiting(IdentityWebOptions.MailPolicy)
            .Accepts<RegisterRequest>("application/json").Produces(202)
            .ProducesProblem(400).ProducesProblem(413).ProducesProblem(415).ProducesProblem(422).ProducesProblem(429);
        auth.MapPost("/verify-email", VerifyEmailAsync).WithName("IdentityVerifyEmail")
            .Accepts<VerifyEmailRequest>("application/json").Produces(204).ProducesProblem(400).ProducesProblem(422);
        auth.MapPost("/login", LoginAsync).WithName("IdentityLogin").RequireRateLimiting(IdentityWebOptions.LoginPolicy)
            .Accepts<LoginRequest>("application/json").Produces<SessionResponse>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(429);
        auth.MapPost("/refresh", RefreshAsync).WithName("IdentityRefresh").RequireRateLimiting(IdentityWebOptions.RefreshPolicy)
            .Produces<SessionResponse>().ProducesProblem(401).ProducesProblem(403);
        auth.MapPost("/logout", LogoutAsync).WithName("IdentityLogout").Produces(204).ProducesProblem(403);
        auth.MapPost("/password-reset/request", RequestResetAsync).WithName("IdentityRequestPasswordReset")
            .RequireRateLimiting(IdentityWebOptions.MailPolicy)
            .Accepts<PasswordResetRequest>("application/json").Produces(202).ProducesProblem(400).ProducesProblem(422)
            .ProducesProblem(429);
        auth.MapPost("/password-reset/confirm", ConfirmResetAsync).WithName("IdentityConfirmPasswordReset")
            .RequireRateLimiting(IdentityWebOptions.LoginPolicy)
            .Accepts<PasswordResetConfirmRequest>("application/json").Produces(204).ProducesProblem(400)
            .ProducesProblem(422).ProducesProblem(429);

        var me = endpoints.MapGroup("/api/v1/users/me").WithTags("Identity").RequireAuthorization();
        me.MapGet("", GetProfileAsync).WithName("IdentityGetProfile").Produces<AccountProfile>()
            .ProducesProblem(401).ProducesProblem(403);
        me.MapPatch("", UpdateProfileAsync).WithName("IdentityUpdateProfile")
            .Accepts<ProfilePatchRequest>("application/json").Produces<AccountProfile>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(412)
            .ProducesProblem(415).ProducesProblem(422).ProducesProblem(428);
        return endpoints;
    }

    private static async Task<IResult> RegisterAsync(HttpContext context, AccountCommands commands, CancellationToken ct)
    {
        var body = await JsonBody.ReadAsync<RegisterRequest>(context.Request, WireJson.Options, ct);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var request = body.Value;
        var result = await commands.HandleAsync(new RegisterAccount(request.Email, request.Password, request.DisplayName,
            request.Roles), ct);
        return result.IsSuccess ? TypedResults.Accepted((string?)null) : HttpProblems.FromError(context, result.Error);
    }

    private static async Task<IResult> VerifyEmailAsync(HttpContext context, AccountCommands commands, CancellationToken ct)
    {
        var body = await JsonBody.ReadAsync<VerifyEmailRequest>(context.Request, WireJson.Options, ct);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var result = await commands.HandleAsync(new VerifyEmail(body.Value.UserId, body.Value.Token), ct);
        return result.IsSuccess ? TypedResults.NoContent() : HttpProblems.FromError(context, result.Error);
    }

    private static async Task<IResult> LoginAsync(HttpContext context, AccountCommands commands, IdentityWebOptions web,
        CancellationToken ct)
    {
        if (!IsAllowedOrigin(context, web))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.Forbidden));
        }

        var body = await JsonBody.ReadAsync<LoginRequest>(context.Request, WireJson.Options, ct);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var result = await commands.HandleAsync(new SignIn(body.Value.Email, body.Value.Password, body.Value.MfaCode), ct);
        return Session(context, web, result);
    }

    private static async Task<IResult> RefreshAsync(HttpContext context, AccountCommands commands, IdentityWebOptions web,
        CancellationToken ct)
    {
        if (!PassesCsrf(context, web))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.Forbidden));
        }

        var result = await commands.HandleAsync(new RefreshSignIn(context.Request.Cookies[web.RefreshCookie] ?? ""), ct);
        return Session(context, web, result);
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, AccountCommands commands, IdentityWebOptions web,
        CancellationToken ct)
    {
        if (!PassesCsrf(context, web))
        {
            return HttpProblems.FromError(context, new(ErrorCodes.Forbidden));
        }

        await commands.HandleAsync(new SignOut(context.Request.Cookies[web.RefreshCookie]), ct);
        ClearCookies(context, web);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> RequestResetAsync(HttpContext context, AccountCommands commands, CancellationToken ct)
    {
        var body = await JsonBody.ReadAsync<PasswordResetRequest>(context.Request, WireJson.Options, ct);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var result = await commands.HandleAsync(new RequestPasswordReset(body.Value.Email), ct);
        return result.IsSuccess ? TypedResults.Accepted((string?)null) : HttpProblems.FromError(context, result.Error);
    }

    private static async Task<IResult> ConfirmResetAsync(HttpContext context, AccountCommands commands, CancellationToken ct)
    {
        var body = await JsonBody.ReadAsync<PasswordResetConfirmRequest>(context.Request, WireJson.Options, ct);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var request = body.Value;
        var result = await commands.HandleAsync(new ResetPassword(request.UserId, request.Token, request.NewPassword), ct);
        return result.IsSuccess ? TypedResults.NoContent() : HttpProblems.FromError(context, result.Error);
    }

    private static async Task<IResult> GetProfileAsync(HttpContext context, ProfileCommands profiles, CancellationToken ct)
    {
        var result = await profiles.HandleAsync(new GetMyProfile(), ct);
        return Profile(context, result);
    }

    private static async Task<IResult> UpdateProfileAsync(HttpContext context, ProfileCommands profiles,
        CancellationToken ct)
    {
        var body = await JsonBody.ReadAsync<JsonElement>(context.Request, WireJson.Options, ct, 16 * 1024);
        if (!body.IsSuccess)
        {
            return HttpProblems.FromError(context, body.Error);
        }

        var patch = ParsePatch(body.Value);
        if (patch is null)
        {
            return HttpProblems.FromError(context, new(ErrorCodes.BadRequest));
        }

        var ifMatch = context.Request.Headers.IfMatch;
        var result = await profiles.HandleAsync(new UpdateMyProfile(version => VersionETag.CheckIfMatch(ifMatch, version),
            patch), ct);
        return Profile(context, result);
    }

    // Only known members are allowed; phone may be null to clear it.
    internal static ProfilePatch? ParsePatch(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? displayName = null;
        string? phone = null;
        bool phoneSpecified = false;
        ImmutableArray<BusinessRole>? roles = null;
        try
        {
            foreach (var member in document.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "displayName" when member.Value.ValueKind == JsonValueKind.String:
                        displayName = member.Value.GetString();
                        break;
                    case "phone" when member.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                        phoneSpecified = true;
                        phone = member.Value.GetString();
                        break;
                    case "roles" when member.Value.ValueKind == JsonValueKind.Array:
                        roles = member.Value.Deserialize<ImmutableArray<BusinessRole>>(WireJson.Options);
                        break;
                    default:
                        return null;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return new(displayName, phoneSpecified, phone, roles);
    }

    private static IResult Profile(HttpContext context, Result<AccountProfile> result)
    {
        if (!result.IsSuccess)
        {
            return HttpProblems.FromError(context, result.Error);
        }

        context.Response.Headers.ETag = VersionETag.Format(result.Value.Version);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(result.Value);
    }

    private static IResult Session(HttpContext context, IdentityWebOptions web, Result<SignedIn> result)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!result.IsSuccess)
        {
            if (result.Error.Code is ErrorCodes.Unauthorized or ErrorCodes.AccountSuspended &&
                context.Request.Path.StartsWithSegments(RefreshPath + "/refresh", StringComparison.Ordinal))
            {
                ClearCookies(context, web);
            }

            return HttpProblems.FromError(context, result.Error);
        }

        var session = result.Value;
        context.Response.Cookies.Append(web.RefreshCookie, session.RefreshToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Strict,
            Path = RefreshPath,
            Expires = session.RefreshExpiresAt
        });
        // Double-submit token: script reads this cookie and echoes it in the CSRF header.
        context.Response.Cookies.Append(web.CsrfCookie, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            new CookieOptions
            {
                HttpOnly = false,
                Secure = true,
                SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Strict,
                Path = "/",
                Expires = session.RefreshExpiresAt
            });
        return TypedResults.Ok(new SessionResponse(session.Access.Value, session.Access.ExpiresAt, session.Profile));
    }

    private static void ClearCookies(HttpContext context, IdentityWebOptions web)
    {
        context.Response.Cookies.Delete(web.RefreshCookie, new CookieOptions { Path = RefreshPath, Secure = true });
        context.Response.Cookies.Delete(web.CsrfCookie, new CookieOptions { Path = "/", Secure = true });
    }

    internal static bool PassesCsrf(HttpContext context, IdentityWebOptions web)
    {
        string? cookie = context.Request.Cookies[web.CsrfCookie];
        var header = context.Request.Headers[web.CsrfHeader];
        return IsAllowedOrigin(context, web) && !string.IsNullOrEmpty(cookie) && header.Count == 1 &&
            header[0] is { } value && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(cookie),
                Encoding.UTF8.GetBytes(value));
    }

    // Browsers always send Origin on cross-site POST; a present Origin must belong to the web app.
    internal static bool IsAllowedOrigin(HttpContext context, IdentityWebOptions web)
    {
        var origin = context.Request.Headers[HeaderNames.Origin];
        if (origin.Count == 0)
        {
            return true;
        }

        if (origin.Count != 1 || origin[0] is not { } value)
        {
            return false;
        }

        return web.AllowedOrigins.Length == 0
            ? string.Equals(value, $"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase)
            : web.AllowedOrigins.Contains(value, StringComparer.OrdinalIgnoreCase);
    }
}
