using Microsoft.AspNetCore.Builder;

using WayCargo.Worker;

var app = WorkerHost.Build(WebApplication.CreateBuilder(args));
await app.RunAsync();
