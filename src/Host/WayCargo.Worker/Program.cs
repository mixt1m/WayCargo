using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using WayCargo.Fleet.Infrastructure;
using WayCargo.Matching.Application;
using WayCargo.Matching.Infrastructure;
using WayCargo.Packing.Application;
using WayCargo.Routing.Infrastructure;
using WayCargo.Trips.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);
// AB01 adds the shared PostgreSQL, Redis, broker and A-owned module adapters here.
builder.Services.AddFleet().AddTrips().AddRouting(builder.Configuration.GetSection("Geoapify")).AddPacking();
var geo = builder.Configuration.GetSection("Geoapify").Get<GeoapifyOptions>() ?? new();
var search = builder.Configuration.GetSection("Matching:Search").Get<SearchLimits>() ?? new();
builder.Services.AddMatching(builder.Configuration.GetSection("Matching:Pass").Get<PassBudget>(),
    search with { MaxRoutingStops = Math.Min(geo.MaxStops, search.MaxRoutingStops),
        MatrixCells = Math.Min(geo.MaxMatrixCells, search.MatrixCells) }).AddMatchingWorker();

using var host = builder.Build();
await host.RunAsync();
