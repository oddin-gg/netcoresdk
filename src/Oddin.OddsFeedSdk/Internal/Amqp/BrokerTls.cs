using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// Checks the broker's certificate: the system's store when the client gave no certificates, otherwise only
/// the client's own certificates, with the name and the chain always checked and revocation never checked.
/// </summary>
internal sealed class BrokerTls
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    private readonly string _host;
    private readonly IReadOnlyList<X509Certificate2>? _trusted;
    private string? _failure;

    internal BrokerTls(string host, IReadOnlyList<X509Certificate2>? trusted)
    {
        _host = host;
        _trusted = trusted;
    }

    /// <summary>Why the last check refused, or null when it accepted or has not run.</summary>
    internal string? Failure => Volatile.Read(ref _failure);

    /// <summary>The validation callback of the library; it never throws.</summary>
    internal bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        try
        {
            if (Check(_host, _trusted, certificate, chain, errors, out string? failure))
            {
                Volatile.Write(ref _failure, null);
                return true;
            }

            Volatile.Write(ref _failure, failure);
            return false;
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _failure, "the certificate could not be checked: " + exception.Message);
            return false;
        }
    }

    /// <summary>
    /// Checks <paramref name="certificate"/> for <paramref name="host"/>. With no <paramref name="trusted"/>
    /// certificates the system's store decides and only <see cref="SslPolicyErrors.None"/> is accepted;
    /// otherwise the name is checked here and the chain is built anew against <paramref name="trusted"/>,
    /// with the certificates the broker sent in the extra store.
    /// </summary>
    internal static bool Check(
        string host,
        IReadOnlyList<X509Certificate2>? trusted,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        out string? failure)
    {
        if (certificate is null)
        {
            failure = "the broker sent no certificate";
            return false;
        }

        if (trusted is null)
        {
            if (errors == SslPolicyErrors.None)
            {
                failure = null;
                return true;
            }

            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            {
                failure = $"the certificate does not name {host}";
                return false;
            }

            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
            {
                failure = "the broker sent no certificate";
                return false;
            }

            if (chain is not null && chain.ChainStatus.Length > 0)
            {
                failure = ChainText(chain.ChainStatus);
                return false;
            }

            failure = "the certificate was refused: " + errors;
            return false;
        }

        using X509Certificate2 leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        if (!leaf.MatchesHostname(host, allowWildcards: true, allowCommonName: !IPAddress.TryParse(host, out _)))
        {
            failure = $"the certificate does not name {host}";
            return false;
        }

        using var built = new X509Chain();
        built.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        built.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        built.ChainPolicy.DisableCertificateDownloads = true;
        built.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));
        foreach (X509Certificate2 authority in trusted)
            built.ChainPolicy.CustomTrustStore.Add(authority);
        if (chain is not null)
        {
            var added = new HashSet<string>(StringComparer.Ordinal);
            foreach (X509ChainElement element in chain.ChainElements)
                AddExtra(built.ChainPolicy.ExtraStore, element.Certificate, added);
            foreach (X509Certificate2 extra in chain.ChainPolicy.ExtraStore)
                AddExtra(built.ChainPolicy.ExtraStore, extra, added);
        }

        if (built.Build(leaf))
        {
            failure = null;
            return true;
        }

        failure = ChainText(built.ChainStatus);
        return false;
    }

    private static void AddExtra(
        X509Certificate2Collection extraStore,
        X509Certificate2 certificate,
        HashSet<string> added)
    {
        if (added.Add(certificate.Thumbprint))
            extraStore.Add(certificate);
    }

    private static string ChainText(X509ChainStatus[] statuses)
    {
        var parts = new List<string>(statuses.Length);
        foreach (X509ChainStatus status in statuses)
        {
            string text = status.StatusInformation?.Trim() ?? string.Empty;
            if (text.Length == 0)
                text = status.Status.ToString();
            parts.Add(text);
        }

        return parts.Count == 0 ? "the certificate chain was refused" : string.Join("; ", parts);
    }
}
