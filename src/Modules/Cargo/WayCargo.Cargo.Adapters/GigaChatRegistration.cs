using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using WayCargo.Cargo.Application;

namespace WayCargo.Cargo.Infrastructure;

internal sealed class GigaChatOptions
{
    public bool Enabled { get; set; }
    public string AuthorizationKey { get; set; } = "";
    public string Scope { get; set; } = "GIGACHAT_API_PERS";
    public string Model { get; set; } = "GigaChat-2";
    public string RootCertificatePath { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 20;
    public int QueueLimit { get; set; } = 2;
    public int RequestsPerUserPerMinute { get; set; } = 3;
    public int RequestsPerDay { get; set; } = 200;

    internal bool IsConfigured => Enabled && AuthorizationKey.Length > 0 &&
        AuthorizationKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=') &&
        Scope is "GIGACHAT_API_PERS" or "GIGACHAT_API_B2B" or "GIGACHAT_API_CORP" &&
        !string.IsNullOrWhiteSpace(Model) && Model.Length <= 64 && !Model.Any(char.IsControl) &&
        TimeoutSeconds is >= 1 and <= 120 && QueueLimit is >= 0 and <= 10 &&
        RequestsPerUserPerMinute is >= 1 and <= 60 && RequestsPerDay is >= 1 and <= 10_000;
}

public static class GigaChatRegistration
{
    public static IServiceCollection AddCargoDescription(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("GigaChat").Get<GigaChatOptions>() ?? new();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(options);
        services.AddScoped<CargoDescriptionHandler>();
        services.AddSingleton<ICargoDescriptionGenerator, GigaChatGenerator>();
        services.AddHttpClient(GigaChatGenerator.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new GigaChatTlsHandler(options.RootCertificatePath))
            .RemoveAllLoggers();
        return services;
    }
}

internal sealed class GigaChatTlsHandler : HttpClientHandler
{
    private readonly X509Certificate2? root;

    public GigaChatTlsHandler(string rootPath)
    {
        AllowAutoRedirect = false;
        UseCookies = false;
        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            root = X509Certificate2.CreateFromPem(File.ReadAllText(rootPath));
            ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
                Validate(certificate, chain, errors, root);
        }
    }

    internal static bool Validate(X509Certificate2? certificate, X509Chain? presentedChain, SslPolicyErrors errors,
        X509Certificate2 root)
    {
        if (errors == SslPolicyErrors.None)
            return true;
        if (certificate is null || errors != SslPolicyErrors.RemoteCertificateChainErrors)
            return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS server authentication
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        if (presentedChain is not null)
        {
            foreach (var element in presentedChain.ChainElements)
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        return chain.Build(certificate);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            root?.Dispose();
    }
}
