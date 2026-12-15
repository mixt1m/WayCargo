using System.Threading.RateLimiting;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;

using Microsoft.OpenApi;

using WayCargo.Administration.Infrastructure;
using WayCargo.Administration.Presentation;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Cargo.Presentation;
using WayCargo.Documents.Infrastructure;
using WayCargo.Documents.Presentation;
using WayCargo.Fleet.Presentation;
using WayCargo.Hosting;
using WayCargo.Hosting.Diagnostics;
using WayCargo.Hosting.Messaging;
using WayCargo.Hosting.Projections;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Infrastructure;
using WayCargo.Identity.Presentation;
using WayCargo.Matching.Presentation;
using WayCargo.Notifications.Infrastructure;
using WayCargo.Notifications.Presentation;
using WayCargo.Orders.Infrastructure;
using WayCargo.Orders.Presentation;
using WayCargo.Reviews.Infrastructure;
using WayCargo.Reviews.Presentation;
using WayCargo.Routing.Presentation;
using WayCargo.Tracking.Application;
using WayCargo.Tracking.Infrastructure;
using WayCargo.Tracking.Presentation;
using WayCargo.Trips.Presentation;

namespace WayCargo.Api;

public static class ApiHost
{
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });

        var configuration = builder.Configuration;
        builder.AddWayCargoDiagnostics();
        var services = builder.Services.AddWayCargoPlanning(configuration);

        services.AddIdentityModule(configuration)
            .AddCargoModule(configuration)
            .AddCargoDescription(configuration)
            .AddOrdersModule(configuration)
            .AddDocumentsModule(configuration)
            .AddTrackingStorage(configuration.GetSection("Tracking").Get<TrackingOptions>())
            .AddTrackingEndpoints()
            .AddRabbitMqMessaging(configuration.GetSection("RabbitMq"),
                BrokerTopology.Platform(NotificationDelivery.Consumer, NotificationDelivery.Bindings))
            .AddHostedService<TrackingAccessConsumer>()
            .AddWayCargoDependencyChecks(worker: false)
            .AddNotificationsModule()
            .AddReviewsModule()
            .AddAdministrationModule()
            .AddMongoProjections(configuration.GetSection("Mongo"));

        const string geocodingPolicy = "geocoding";
        int geocodingPermits = configuration.GetValue("Geoapify:GeocodingPermitsPerMinute", 30);
        if (geocodingPermits < 1)
            throw new InvalidOperationException("Geoapify:GeocodingPermitsPerMinute must be positive.");
        int matchingPermits = configuration.GetValue("Matching:JobPermitsPerMinute", 30);
        if (matchingPermits < 1)
            throw new InvalidOperationException("Matching:JobPermitsPerMinute must be positive.");
        static RateLimitPartition<string> PerUser(HttpContext context, int permits) =>
            RateLimitPartition.GetFixedWindowLimiter(context.User.FindFirst("sub")?.Value ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permits,
                    Window = TimeSpan.FromMinutes(1)
                });
        services.AddRateLimiter(options =>
        {
            options.AddPolicy(geocodingPolicy, context => PerUser(context, geocodingPermits));
            options.AddPolicy(MatchingEndpoints.JobPolicy, context => PerUser(context, matchingPermits));
        });

        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.Events.OnMessageReceived = context =>
            {
                var request = context.Request;
                if (request.IsHttps && request.Path == "/hubs/tracking" &&
                    !request.Headers.ContainsKey("Authorization") &&
                    request.Query.TryGetValue("access_token", out var token) && token.Count == 1)
                {
                    context.Token = token[0];
                }
                return Task.CompletedTask;
            };
        });

        var web = configuration.GetSection("Identity:Web").Get<IdentityWebOptions>() ?? new();
        services.AddCors(options => options.AddDefaultPolicy(policy =>
            policy.WithOrigins(web.AllowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()
                .WithExposedHeaders("ETag", "Location", "Retry-After", "X-Correlation-ID")));

        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
        {
            context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
            context.ProblemDetails.Extensions.TryAdd("code", context.ProblemDetails.Status switch
            {
                400 => "BadRequest",
                404 => "NotFound",
                405 => "MethodNotAllowed",
                413 => "PayloadTooLarge",
                415 => "UnsupportedMediaType",
                _ => "InternalError"
            });
        });
        services.AddControllers().AddJsonOptions(options => WireJson.Configure(options.JsonSerializerOptions));
        services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        services.AddOpenApi(options =>
        {
            const string bearer = JwtBearerDefaults.AuthenticationScheme;
            options.DescribeFleet(bearer);
            options.DescribeTrips(bearer);
            options.DescribeMatching(bearer);
            options.DescribeOrders(bearer);
            options.DescribeTracking(bearer);
            options.DescribeA06(bearer);
            options.DescribeWireContract(web);
            options.AddOperationTransformer((operation, context, _) =>
            {
                var metadata = context.Description.ActionDescriptor.EndpointMetadata;
                if (metadata.OfType<Microsoft.AspNetCore.Authorization.IAuthorizeData>().Any() &&
                    !metadata.OfType<Microsoft.AspNetCore.Authorization.IAllowAnonymous>().Any() &&
                    operation.Security is not { Count: > 0 })
                {
                    operation.Security = [new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference(bearer, context.Document)] = []
                    }];
                }
                return Task.CompletedTask;
            });
        });

        var app = builder.Build();
        app.MapWayCargoDiagnostics();
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            ExceptionHandler = context => HttpProblems.FromError(context,
                new(context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error is Npgsql.NpgsqlException
                    ? ErrorCodes.ProviderUnavailable : "InternalError")).ExecuteAsync(context),
            SuppressDiagnosticsCallback = _ => true
        });
        app.UseStatusCodePages();
        if (app.Environment.IsDevelopment())
            app.MapOpenApi();
        else if (configuration.GetValue("WayCargo:RedirectToHttps", true))
            app.UseHsts();

        if (configuration.GetValue("WayCargo:RedirectToHttps", true))
            app.UseHttpsRedirection();

        app.UseRouting();
        app.UseCors();
        app.UseAuthentication();
        app.UseMiddleware<CurrentAccountMiddleware>();
        app.UseRateLimiter();
        app.UseAuthorization();

        app.MapControllers();
        app.MapIdentity();
        app.MapIdentityAdministration();
        app.MapCargo();
        app.MapCargoDescription();
        app.MapFleet();
        app.MapRoutingGeocoding(geocodingPolicy);
        app.MapTrips();
        app.MapMatching();
        app.MapTransportApplications();
        app.MapOrders();
        app.MapProjectionReads();
        app.MapDocuments();
        app.MapTracking();
        app.MapNotifications();
        app.MapReviews();
        app.MapAdministration();

        return app;
    }
}
