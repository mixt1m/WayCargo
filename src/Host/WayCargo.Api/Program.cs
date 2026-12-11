using WayCargo.Api;

if (args is ["provision-administrator"])
{
    Environment.ExitCode = await ProvisionAdministrator.RunAsync();
    return;
}

var app = ApiHost.Build(WebApplication.CreateBuilder(args));
app.Run();
