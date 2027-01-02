using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Oddin.OddsFeedSdk.TestFakes;

/// <summary>
/// One authority and server certificate per process, made in memory and trusted by CreateClient, and a server
/// certificate of another authority that it does not trust.
/// </summary>
public static class TestCertificates
{
    private static readonly Lazy<Material> Instance = new(
        () => Create("CN=fake authority"),
        LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<Material> Foreign = new(
        () => Create("CN=other fake authority"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static X509Certificate2 ServerCertificate => Instance.Value.ServerCertificate;

    internal static X509Certificate2 ForeignServerCertificate => Foreign.Value.ServerCertificate;

    /// <summary>A fresh copy of the authority that signed the server certificate.</summary>
    public static X509Certificate2 AuthorityCertificate() =>
        X509CertificateLoader.LoadCertificate(Instance.Value.Authority.RawData);

    /// <summary>A fresh copy of the authority that signed nothing the broker serves.</summary>
    public static X509Certificate2 ForeignAuthorityCertificate() =>
        X509CertificateLoader.LoadCertificate(Foreign.Value.Authority.RawData);

    /// <summary>A server certificate of this authority with a private key, naming the given hosts.</summary>
    public static X509Certificate2 CreateServerCertificate(string commonName, params string[] dnsNames)
    {
        var notBefore = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var notAfter = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverRequest = new CertificateRequest("CN=" + commonName, serverKey, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        foreach (string dnsName in dnsNames)
            names.AddDnsName(dnsName);
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        serverRequest.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var issued = serverRequest.Create(
            Instance.Value.Authority,
            notBefore,
            notAfter,
            RandomNumberGenerator.GetBytes(16));
        using var withKey = issued.CopyWithPrivateKey(serverKey);
        var pfx = withKey.Export(X509ContentType.Pkcs12);
        return X509CertificateLoader.LoadPkcs12(pfx, password: null);
    }

    public static string CertificatePem => Instance.Value.CertificatePem;

    public static string PrivateKeyPem => Instance.Value.PrivateKeyPem;

    public static X509ChainPolicy CreateChainPolicy()
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.Add(Instance.Value.Authority);
        return policy;
    }

    public static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = CreateChainPolicy(),
            },
        };
        return new HttpClient(handler);
    }

    private static Material Create(string authorityName)
    {
        // Fixed dates keep the material deterministic and avoid reading the clock.
        var notBefore = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var notAfter = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

        using var authorityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var authorityRequest = new CertificateRequest(authorityName, authorityKey, HashAlgorithmName.SHA256);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        authorityRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var authority = authorityRequest.CreateSelfSigned(notBefore, notAfter);

        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        serverRequest.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        using var issued = serverRequest.Create(authority, notBefore, notAfter, RandomNumberGenerator.GetBytes(16));
        using var withKey = issued.CopyWithPrivateKey(serverKey);
        var pfx = withKey.Export(X509ContentType.Pkcs12);
        // Windows cannot serve TLS with a key that exists in memory only, so the key goes through PKCS #12.
        var serverCertificate = X509CertificateLoader.LoadPkcs12(pfx, password: null);
        ReadWhole(serverCertificate);

        return new Material(
            authority,
            serverCertificate,
            withKey.ExportCertificatePem(),
            serverKey.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>
    /// Reads the key usages once, on one thread. The certificate decodes them at the first read, and a
    /// second thread reading meanwhile can see none: then one of two servers that start at once refuses
    /// the certificate they share.
    /// </summary>
    private static void ReadWhole(X509Certificate2 certificate)
    {
        foreach (var usages in certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>())
            _ = usages.EnhancedKeyUsages;
    }

    private sealed class Material
    {
        public Material(X509Certificate2 authority, X509Certificate2 serverCertificate, string certificatePem, string privateKeyPem)
        {
            Authority = authority;
            ServerCertificate = serverCertificate;
            CertificatePem = certificatePem;
            PrivateKeyPem = privateKeyPem;
        }

        public X509Certificate2 Authority { get; }

        public X509Certificate2 ServerCertificate { get; }

        public string CertificatePem { get; }

        public string PrivateKeyPem { get; }
    }
}
