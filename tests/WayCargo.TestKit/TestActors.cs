using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Identity.Contracts.V1;

namespace WayCargo.TestKit;

// Identity stand-ins: the X-Test-User header names the authenticated user, the dictionary holds authoritative state.
public sealed class TestActors : IActorReader
{
    public ConcurrentDictionary<Guid, ActorSnapshot> Users { get; } = new();

    public Guid Add(params BusinessRole[] roles)
    {
        var id = Guid.CreateVersion7();
        Users[id] = new(id, 1, true, true, [.. roles]);
        return id;
    }

    public void Suspend(Guid id) => Users[id] = Users[id] with { Enabled = false };

    public Task<ActorSnapshot?> GetAsync(Guid userId, ReadMode mode, CancellationToken ct) =>
        Task.FromResult(Users.GetValueOrDefault(userId));
}

public sealed class HeaderActor(IHttpContextAccessor http) : ICurrentActor
{
    public Guid? UserId => Guid.TryParse(http.HttpContext?.User.FindFirstValue("sub"), out var id) ? id : null;
}

public sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "Test";
    public const string Header = "X-Test-User";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(Request.Headers.TryGetValue(Header, out var user)
            ? AuthenticateResult.Success(new(new(new ClaimsIdentity([new Claim("sub", user.ToString())], Name)), Name))
            : AuthenticateResult.NoResult());
}

public static class TestIdentity
{
    // Registers the header authentication, the current actor and the given authoritative actors.
    public static IServiceCollection AddTestIdentity(this IServiceCollection services, TestActors actors)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<IActorReader>(actors);
        services.AddScoped<ICurrentActor, HeaderActor>();
        services.AddAuthentication(TestAuthentication.Name)
            .AddScheme<AuthenticationSchemeOptions, TestAuthentication>(TestAuthentication.Name, null);
        services.AddAuthorization();
        return services;
    }
}
