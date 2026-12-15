using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using WayCargo.Cargo.Infrastructure;

namespace WayCargo.Cargo.Tests;

public sealed class GigaChatTlsTests
{
    [Fact]
    public void Custom_ca_preserves_hostname_validity_and_chain_validation()
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=WayCargo test root", rootKey, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var root = rootRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));
        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=api.giga.chat", leafKey, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: true));
        using var leaf = leafRequest.Create(root, now.AddDays(-1), now.AddDays(1), [1]);
        using var expired = leafRequest.Create(root, now.AddDays(-2), now.AddDays(-1), [2]);
        const SslPolicyErrors chainError = SslPolicyErrors.RemoteCertificateChainErrors;

        Assert.True(GigaChatTlsHandler.Validate(leaf, null, chainError, root));
        Assert.False(GigaChatTlsHandler.Validate(leaf, null, chainError | SslPolicyErrors.RemoteCertificateNameMismatch, root));
        Assert.False(GigaChatTlsHandler.Validate(expired, null, chainError, root));
        using var otherKey = RSA.Create(2048);
        var otherRequest = new CertificateRequest("CN=Other root", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var otherRoot = otherRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));
        Assert.False(GigaChatTlsHandler.Validate(leaf, null, chainError, otherRoot));
    }
}
