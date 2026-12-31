using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Rest;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>How to reach the feed's broker, and how the port waits and closes.</summary>
internal sealed record AmqpSettings(
    string Host,
    int Port,
    string AccessToken,
    string ConnectionName,
    IReadOnlyList<X509Certificate2>? TrustedCertificates,
    TimeSpan Heartbeat,
    TimeSpan StepLimit,
    int MaxMessageSize,
    int Prefetch,
    TimeSpan CloseGrace,
    TimeSpan CloseLimit)
{
    /// <summary>The broker heartbeat, the Go SDK's: a dead connection shows in seconds.</summary>
    internal static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan DefaultCloseGrace = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The SDK's close limit is below the 10 seconds the library waits for an abort close and then returns as if
    /// it had ended, so the SDK's limit always ends first and the report names what did not end.
    /// </summary>
    internal static readonly TimeSpan DefaultCloseLimit = TimeSpan.FromSeconds(8);

    /// <summary>The settings with the access token left out: it is a credential, and printing it leaks it.</summary>
    public override string ToString() =>
        $"AmqpSettings[host={Host}, port={Port}, accessToken={TokenMask.Token}, connectionName={ConnectionName}, trustedCertificates={(TrustedCertificates is null ? "null" : TrustedCertificates.Count.ToString(CultureInfo.InvariantCulture))}, heartbeat={Heartbeat}, stepLimit={StepLimit}, maxMessageSize={MaxMessageSize}, prefetch={Prefetch}, closeGrace={CloseGrace}, closeLimit={CloseLimit}]";

    /// <summary>For the feed: its environment and limits, the step limit its HTTP timeout, and a connection name.</summary>
    internal static AmqpSettings Of(FeedSettings settings, string connectionName)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(connectionName);
        IReadOnlyList<X509Certificate2>? trusted = settings.Options.MessagingTrustedCertificateData is { } data
            ? [.. data.Select(raw => X509CertificateLoader.LoadCertificate(raw))]
            : null;
        return new AmqpSettings(
            settings.Host,
            settings.Port,
            settings.AccessToken,
            connectionName,
            trusted,
            DefaultHeartbeat,
            RestTransport.CutTimeout(settings.HttpClientTimeout),
            settings.Options.MaxMessageSize,
            settings.Options.AmqpPrefetch,
            DefaultCloseGrace,
            DefaultCloseLimit);
    }
}
