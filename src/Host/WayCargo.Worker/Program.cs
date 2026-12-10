using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

using WayCargo.Hosting.Diagnostics;

var builder = WebApplication.CreateBuilder(args);
builder.AddWayCargoDiagnostics();
builder.Services.AddAuthorization();
// AB01 registers the business ports and starts the consumers after broker topology is ready.

var app = builder.Build();
app.MapWayCargoDiagnostics();
await app.RunAsync();
