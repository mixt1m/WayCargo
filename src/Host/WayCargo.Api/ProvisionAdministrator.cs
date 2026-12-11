using System.Text;

using WayCargo.Identity.Application;

namespace WayCargo.Api;

internal static class ProvisionAdministrator
{
    internal static async Task<int> RunAsync()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("Administrator provisioning requires a private interactive terminal.");
            return 2;
        }

        Console.Write("Administrator email: ");
        string? email = Console.ReadLine();
        Console.Write("Display name: ");
        string? name = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(name))
            return 2;

        Console.Write("Password (hidden): ");
        string password = ReadPassword();
        Console.WriteLine();

        try
        {
            await using var app = ApiHost.Build(WebApplication.CreateBuilder());
            await using var scope = app.Services.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<AccountAdministration>()
                .ProvisionAdministratorAsync(email, password, name, CancellationToken.None);
            if (!result.IsSuccess)
            {
                Console.Error.WriteLine($"Administrator provisioning failed ({result.Error.Code}).");
                return 1;
            }

            Console.WriteLine($"Administrator ID: {result.Value.UserId:D}");
            Console.WriteLine("Enroll the authenticator now. This key is displayed once:");
            Console.WriteLine(result.Value.AuthenticatorKey);
            return 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"Administrator provisioning failed ({exception.GetType().Name}).");
            return 1;
        }
    }

    private static string ReadPassword()
    {
        var password = new StringBuilder();
        for (var key = Console.ReadKey(intercept: true); key.Key != ConsoleKey.Enter;
            key = Console.ReadKey(intercept: true))
        {
            if (key.Key == ConsoleKey.Backspace && password.Length > 0)
                password.Length--;
            else if (!char.IsControl(key.KeyChar))
                password.Append(key.KeyChar);
        }
        return password.ToString();
    }
}
