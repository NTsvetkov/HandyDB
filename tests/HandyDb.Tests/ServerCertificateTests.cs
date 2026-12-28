using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HandyDb.Tests;

public sealed class ServerCertificateTests
{
    // Проверката на самия MySqlConnector приема подправения сертификат.
    [Fact]
    public void OnlyCertificatesSignedByTheChosenIssuerPass()
    {
        using var issuer = Issuer();
        using var impostor = Issuer();
        using var good = Signed(issuer, 30);
        using var forged = Signed(impostor, 30);
        using var expired = Signed(issuer, -1);

        Assert.True(Passes(good));
        Assert.False(Passes(forged));
        Assert.False(Passes(expired));
        Assert.False(Passes(good, SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.True(Passes(good, SslPolicyErrors.RemoteCertificateNameMismatch, anyName: true));
        Assert.False(Passes(forged, SslPolicyErrors.RemoteCertificateNameMismatch, anyName: true));

        bool Passes(X509Certificate2 certificate, SslPolicyErrors errors = SslPolicyErrors.None, bool anyName = false)
        {
            using var chain = new X509Chain { ChainPolicy = { RevocationMode = X509RevocationMode.NoCheck } };
            chain.ChainPolicy.ExtraStore.Add(issuer);
            return new ServerCertificate(AnyName: anyName).CheckAgainst([issuer])(this, certificate, chain, errors);
        }
    }

    private static X509Certificate2 Issuer()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Handy Test CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(60));
    }

    private static X509Certificate2 Signed(X509Certificate2 issuer, int days)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=db.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.Create(issuer, DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(days), RandomNumberGenerator.GetBytes(8));
    }
}
