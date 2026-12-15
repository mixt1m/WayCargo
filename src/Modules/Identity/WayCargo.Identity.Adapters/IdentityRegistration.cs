using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Npgsql;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Persistence;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;
using WayCargo.Identity.Presentation;

namespace WayCargo.Identity.Infrastructure;

public static class IdentityRegistration
{
    // Ports for processes without HTTP sessions (Worker, Migrator): no current actor.
    public static IServiceCollection AddIdentityReaders(this IServiceCollection services)
    {
        services.AddPlatformPersistence();
        services.TryAddScoped<IActorReader, PostgresActorReader>();
        services.TryAddScoped<IContactReader, PostgresContactReader>();
        services.TryAddScoped<IPublicProfileReader, PostgresPublicProfileReader>();
        services.TryAddSingleton<ICurrentActor, NoCurrentActor>();
        return services;
    }

    // The API host also calls UseAuthentication, UseAuthorization, UseRateLimiter and MapIdentity.
    public static IServiceCollection AddIdentityModule(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Identity").Get<IdentitySettings>() ?? new();
        settings.Validate();
        var jwt = configuration.GetSection("Identity:Jwt").Get<JwtOptions>() ?? new();
        var validation = jwt.ValidationParameters();
        var web = configuration.GetSection("Identity:Web").Get<IdentityWebOptions>() ?? new();
        var smtp = configuration.GetSection("Identity:Smtp").Get<SmtpOptions>() ?? new();

        services.AddPlatformPersistence();
        services.AddHttpContextAccessor();
        services.AddSingleton(settings).AddSingleton(jwt).AddSingleton(web).AddSingleton(smtp);
        services.AddScoped<ICurrentActor, HttpCurrentActor>();
        services.TryAddScoped<IActorReader, PostgresActorReader>();
        services.TryAddScoped<IContactReader, PostgresContactReader>();
        services.TryAddScoped<IPublicProfileReader, PostgresPublicProfileReader>();
        services.AddDbContext<IdentityStoreContext>((provider, options) =>
            IdentityStoreContext.Configure(options, provider.GetRequiredService<NpgsqlDataSource>()));

        var dataProtection = services.AddDataProtection().SetApplicationName("WayCargo");
        if (configuration["Identity:DataProtectionKeysPath"] is { Length: > 0 } keys)
        {
            // Email and reset links must survive restarts and work across API instances.
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keys));
        }
        if (configuration["Identity:DataProtectionCertificatePath"] is { Length: > 0 } certificatePath)
        {
            try
            {
                var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, null, X509KeyStorageFlags.EphemeralKeySet);
                if (!certificate.HasPrivateKey)
                {
                    certificate.Dispose();
                    throw new InvalidOperationException("The Data Protection certificate requires a private key.");
                }
                dataProtection.ProtectKeysWithCertificate(certificate);
            }
            catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("The configured Data Protection certificate could not be loaded.");
            }
        }

        services.AddIdentityCore<UserAccount>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.SignIn.RequireConfirmedEmail = true;
                options.Password.RequiredLength = 10;
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<IdentityStoreContext>()
            .AddDefaultTokenProviders();
        services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = TimeSpan.FromHours(24));

        services.AddScoped<IIdentityTransaction, IdentityTransaction>();
        services.AddScoped<IRefreshSessionStore, RefreshSessionStore>();
        services.AddSingleton<IAccessTokenIssuer, JwtAccessTokenIssuer>();
        services.TryAddSingleton<IIdentityMailer, SmtpIdentityMailer>();
        services.AddScoped<AccountCommands>();
        services.AddScoped<ProfileCommands>();
        services.AddScoped<AccountAdministration>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = validation;
            options.Events = new JwtBearerEvents
            {
                // Problem Details with a code instead of an empty 401.
                OnChallenge = async context =>
                {
                    context.HandleResponse();
                    await HttpProblems.FromError(context.HttpContext, new(ErrorCodes.Unauthorized))
                        .ExecuteAsync(context.HttpContext);
                },
                OnForbidden = context => HttpProblems.FromError(context.HttpContext, new(ErrorCodes.Forbidden))
                    .ExecuteAsync(context.HttpContext)
            };
        });
        services.AddAuthorization();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, _) =>
            {
                TimeSpan? retry = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : null;
                await HttpProblems.FromError(context.HttpContext, new(ErrorCodes.QuotaExceeded), retry)
                    .ExecuteAsync(context.HttpContext);
            };
            options.AddPolicy(IdentityWebOptions.LoginPolicy, context => PerClient(context, web.LoginPermitsPerMinute));
            options.AddPolicy(IdentityWebOptions.RefreshPolicy, context => PerClient(context, web.RefreshPermitsPerMinute));
            options.AddPolicy(IdentityWebOptions.MailPolicy, context => PerClient(context, web.MailPermitsPerMinute));
        });
        return services;
    }

    private static RateLimitPartition<string> PerClient(HttpContext context, int permits) =>
        RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });

    private sealed class NoCurrentActor : ICurrentActor
    {
        public Guid? UserId => null;
    }
}
