using Microsoft.AspNetCore.Authentication;

using Npgsql;

using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Hosting.Diagnostics;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Routing.Contracts.V1;
using WayCargo.Trips.Application;
using WayCargo.Trips.Infrastructure;
using WayCargo.Trips.Presentation;

var builder = WebApplication.CreateBuilder(args);
builder.AddWayCargoDiagnostics();
builder.Services.AddAuthorization();

// Add services to the container.

builder.Services.AddControllers().AddJsonOptions(options => WireJson.Configure(options.JsonSerializerOptions));
builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
// Register only after the host has wired the production adapters.
Type[] tripsDependencies = [typeof(IAuthenticationSchemeProvider), typeof(ICurrentActor), typeof(IActorReader),
    typeof(IVehicleReadService), typeof(IDocumentReader), typeof(IRoutingProvider), typeof(NpgsqlDataSource),
    typeof(ITripsCommandScope), typeof(ITripsPostgresScope)];
bool tripsReady = tripsDependencies.All(type => builder.Services.Any(service => service.ServiceType == type));
if (tripsReady)
{
    builder.Services.AddTrips();
}

builder.Services.AddOpenApi(options =>
{
    if (tripsReady)
    {
        options.DescribeTrips("Bearer");
    }
});

var app = builder.Build();
app.MapWayCargoDiagnostics();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

if (app.Configuration.GetValue("WayCargo:RedirectToHttps", true))
{
    app.UseHttpsRedirection();
}

app.UseAuthorization();

app.MapControllers();
if (tripsReady)
{
    app.MapTrips();
}

app.Run();
