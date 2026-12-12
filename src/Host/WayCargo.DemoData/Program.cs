using Microsoft.Extensions.Configuration;

using WayCargo.DemoData;

var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
try
{
    var accounts = await DemoSeeder.RunAsync(configuration, Console.WriteLine);
    Console.WriteLine();
    Console.WriteLine("Demo accounts (password: the DemoData__Password value):");
    foreach (var account in accounts)
    {
        Console.WriteLine($"  {account.Email}  {account.Description}");
        if (account.AuthenticatorKey is { } key)
            Console.WriteLine($"    authenticator key, displayed once: {key}");
    }
    return 0;
}
catch (DemoDataException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
