using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>How the broker's certificate is checked: the system's store, or only the client's own certificates.</summary>
public class BrokerTlsTest
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";
    private static readonly DateTimeOffset ValidFrom = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ValidTo = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ATrustedAuthorityIsAccepted()
    {
        using var root = new Signer("CN=root");
        using var leaf = root.IssueLeaf("localhost", ["localhost"], ServerAuth, ValidFrom, ValidTo);
        Assert.True(BrokerTls.Check("localhost", [root.Certificate], leaf, null, SslPolicyErrors.None, out string? failure));
        Assert.Null(failure);
    }

    [Fact]
    public void AnotherAuthorityIsRefusedWithTheChainsStatus()
    {
        using var root = new Signer("CN=root");
        using var other = new Signer("CN=other");
        using var leaf = root.IssueLeaf("localhost", ["localhost"], ServerAuth, ValidFrom, ValidTo);
        Assert.False(BrokerTls.Check("localhost", [other.Certificate], leaf, null, SslPolicyErrors.None, out string? failure));
        Assert.NotNull(failure);
        Assert.Contains("certificate", failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ANameTheCertificateDoesNotHaveIsRefusedWithTheHost()
    {
        using var root = new Signer("CN=root");
        using var leaf = root.IssueLeaf("localhost", ["localhost"], ServerAuth, ValidFrom, ValidTo);
        Assert.False(BrokerTls.Check(
            "feed.example.invalid",
            [root.Certificate],
            leaf,
            null,
            SslPolicyErrors.None,
            out string? failure));
        Assert.NotNull(failure);
        Assert.Contains("does not name feed.example.invalid", failure);
    }

    [Fact]
    public void AnExpiredCertificateIsRefused()
    {
        using var root = new Signer("CN=root");
        using var leaf = root.IssueLeaf(
            "localhost",
            ["localhost"],
            ServerAuth,
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero));
        Assert.False(BrokerTls.Check("localhost", [root.Certificate], leaf, null, SslPolicyErrors.None, out string? failure));
        Assert.NotNull(failure);
        Assert.Contains("expired", failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NoCertificateIsRefused()
    {
        using var root = new Signer("CN=root");
        Assert.False(BrokerTls.Check("localhost", [root.Certificate], null, null, SslPolicyErrors.None, out string? failure));
        Assert.NotNull(failure);
        Assert.Contains("no certificate", failure);
        Assert.False(BrokerTls.Check("localhost", null, null, null, SslPolicyErrors.None, out string? noTrustFailure));
        Assert.NotNull(noTrustFailure);
        Assert.Contains("no certificate", noTrustFailure);
    }

    [Fact]
    public void ACertificateOnlyForClientAuthenticationIsRefused()
    {
        using var root = new Signer("CN=root");
        using var leaf = root.IssueLeaf("localhost", ["localhost"], ClientAuth, ValidFrom, ValidTo);
        Assert.False(BrokerTls.Check("localhost", [root.Certificate], leaf, null, SslPolicyErrors.None, out string? failure));
        Assert.NotNull(failure);
        Assert.Contains("certificate", failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ASelfSignedCertificateGivenAsTrustedWorks()
    {
        using var self = new Signer("CN=localhost", isCa: true, eku: ServerAuth, dnsNames: ["localhost"]);
        Assert.True(BrokerTls.Check(
            "localhost",
            [self.Certificate],
            self.Certificate,
            null,
            SslPolicyErrors.None,
            out string? failure));
        Assert.Null(failure);
    }

    [Fact]
    public void ABrokerThatSendsItsIntermediateIsAcceptedAndOneThatDoesNotIsRefused()
    {
        using var root = new Signer("CN=root");
        using var intermediate = new Signer("CN=intermediate", root.Certificate, isCa: true);
        using var leaf = intermediate.IssueLeaf("localhost", ["localhost"], ServerAuth, ValidFrom, ValidTo);
        using var sent = BuildChain(leaf, root.Certificate, intermediate.Certificate);

        Assert.True(BrokerTls.Check(
            "localhost",
            [root.Certificate],
            leaf,
            sent,
            SslPolicyErrors.None,
            out string? failure));
        Assert.Null(failure);

        Assert.False(BrokerTls.Check(
            "localhost",
            [root.Certificate],
            leaf,
            null,
            SslPolicyErrors.None,
            out string? missingFailure));
        Assert.NotNull(missingFailure);
    }

    [Fact]
    public void AnIntermediateAuthorityGivenAloneIsNotATrustAnchor()
    {
        using var root = new Signer("CN=root");
        using var intermediate = new Signer("CN=intermediate", root.Certificate, isCa: true);
        using var leaf = intermediate.IssueLeaf("localhost", ["localhost"], ServerAuth, ValidFrom, ValidTo);
        using var sent = BuildChain(leaf, root.Certificate, intermediate.Certificate);

        Assert.False(BrokerTls.Check(
            "localhost",
            [intermediate.Certificate],
            leaf,
            sent,
            SslPolicyErrors.None,
            out string? failure));
        Assert.NotNull(failure);
    }

    [Fact]
    public void WithoutOwnCertificatesOnlyNoPolicyErrorsIsAccepted()
    {
        using var root = new Signer("CN=root");
        using var leaf = root.IssueLeaf("localhost", ["localhost"], ServerAuth, ValidFrom, ValidTo);
        Assert.True(BrokerTls.Check("localhost", null, leaf, null, SslPolicyErrors.None, out string? failure));
        Assert.Null(failure);

        Assert.False(BrokerTls.Check(
            "localhost",
            null,
            leaf,
            null,
            SslPolicyErrors.RemoteCertificateNameMismatch,
            out string? nameFailure));
        Assert.NotNull(nameFailure);
        Assert.Contains("does not name localhost", nameFailure);

        using var systemChain = new X509Chain();
        Assert.False(systemChain.Build(leaf));
        Assert.False(BrokerTls.Check(
            "localhost",
            null,
            leaf,
            systemChain,
            SslPolicyErrors.RemoteCertificateChainErrors,
            out string? chainFailure));
        Assert.NotNull(chainFailure);
        Assert.Contains("certificate", chainFailure, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void AnIpAddressOnlyInTheCommonNameIsRefused(string address)
    {
        using var root = new Signer("CN=root");
        using var leaf = root.IssueLeaf(address, [], ServerAuth, ValidFrom, ValidTo);
        Assert.False(BrokerTls.Check(
            address,
            [root.Certificate],
            leaf,
            null,
            SslPolicyErrors.None,
            out string? failure));
        Assert.NotNull(failure);
        Assert.Contains("does not name", failure);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void AnIpAddressInTheSanIsAccepted(string address)
    {
        using var root = new Signer("CN=root");
        using var leaf = root.IssueLeaf("localhost", [], ServerAuth, ValidFrom, ValidTo, ipAddresses: [address]);
        Assert.True(BrokerTls.Check(
            address,
            [root.Certificate],
            leaf,
            null,
            SslPolicyErrors.None,
            out string? failure));
        Assert.Null(failure);
    }

    [Fact]
    public void ADnsNameOnlyInTheCommonNameIsAccepted()
    {
        using var root = new Signer("CN=root");
        using var leaf = root.IssueLeaf("localhost", [], ServerAuth, ValidFrom, ValidTo);
        Assert.True(BrokerTls.Check(
            "localhost",
            [root.Certificate],
            leaf,
            null,
            SslPolicyErrors.None,
            out string? failure));
        Assert.Null(failure);
    }

    [Fact]
    public void TheCallbackNeverThrows()
    {
        using var root = new Signer("CN=root");
        var disposed = root.IssueLeaf("localhost", ["localhost"], ServerAuth, ValidFrom, ValidTo);
        disposed.Dispose();
        var tls = new BrokerTls("localhost", [root.Certificate]);
        Assert.False(tls.Validate(this, disposed, null, SslPolicyErrors.None));
        Assert.NotNull(tls.Failure);
    }

    private static X509Chain BuildChain(X509Certificate2 leaf, X509Certificate2 root, X509Certificate2 intermediate)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.ExtraStore.Add(intermediate);
        Assert.True(chain.Build(leaf));
        return chain;
    }

    private sealed class Signer : IDisposable
    {
        private readonly ECDsa _key;

        internal Signer(
            string subject,
            X509Certificate2? issuer = null,
            bool isCa = true,
            string? eku = null,
            string[]? dnsNames = null)
        {
            _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest(subject, _key, HashAlgorithmName.SHA256);
            if (isCa)
            {
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                request.CertificateExtensions.Add(
                    new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            }
            else
            {
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            }

            if (dnsNames is not null)
            {
                var names = new SubjectAlternativeNameBuilder();
                foreach (string name in dnsNames)
                    names.AddDnsName(name);
                request.CertificateExtensions.Add(names.Build());
            }

            if (eku is not null)
            {
                request.CertificateExtensions.Add(
                    new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(eku) }, false));
            }

            if (issuer is null)
            {
                Certificate = request.CreateSelfSigned(ValidFrom, ValidTo);
            }
            else
            {
                using var issued = request.Create(issuer, ValidFrom, ValidTo, RandomNumberGenerator.GetBytes(16));
                Certificate = issued.CopyWithPrivateKey(_key);
            }
        }

        internal X509Certificate2 Certificate { get; }

        internal X509Certificate2 IssueLeaf(
            string commonName,
            string[] dnsNames,
            string eku,
            DateTimeOffset notBefore,
            DateTimeOffset notAfter,
            string[]? ipAddresses = null)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=" + commonName, key, HashAlgorithmName.SHA256);
            if (dnsNames.Length > 0 || ipAddresses is { Length: > 0 })
            {
                var names = new SubjectAlternativeNameBuilder();
                foreach (string name in dnsNames)
                    names.AddDnsName(name);
                if (ipAddresses is not null)
                {
                    foreach (string address in ipAddresses)
                        names.AddIpAddress(IPAddress.Parse(address));
                }

                request.CertificateExtensions.Add(names.Build());
            }

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(eku) }, false));
            return request.Create(Certificate, notBefore, notAfter, RandomNumberGenerator.GetBytes(16));
        }

        public void Dispose()
        {
            Certificate.Dispose();
            _key.Dispose();
        }
    }
}
