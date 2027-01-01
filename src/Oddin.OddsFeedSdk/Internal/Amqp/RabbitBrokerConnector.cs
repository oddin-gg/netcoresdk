using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Logging;
using RabbitMQ.Client;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>The broker port over the RabbitMQ client library: connections, channels and their sockets.</summary>
internal sealed class RabbitBrokerConnector : IBrokerConnector
{
    private readonly AmqpSettings _settings;
    private readonly TimeProvider _time;
    private readonly TokenMask _mask;
    private readonly BrokerCallbackHandler _callbacks;

    internal RabbitBrokerConnector(AmqpSettings settings, ILogger logger, TimeProvider time)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        ArgumentNullException.ThrowIfNull(logger);
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _mask = new TokenMask(settings.AccessToken);
        _callbacks = new BrokerCallbackHandler(logger, _mask);
    }

    /// <summary>
    /// The library's inbound body limit: min(128 MiB, max(64 MiB, <paramref name="maxMessageSize"/> + 1 MiB)),
    /// computed without overflow.
    /// </summary>
    internal static uint InboundMessageBodySize(int maxMessageSize)
    {
        long size = (long)maxMessageSize + (1L << 20);
        long clamped = Math.Min(128L << 20, Math.Max(64L << 20, size));
        return (uint)clamped;
    }

    public async Task<IBrokerConnection> ConnectAsync(
        string virtualHost,
        IConnectionListener listener,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(virtualHost);
        ArgumentNullException.ThrowIfNull(listener);
        cancellationToken.ThrowIfCancellationRequested();

        var tracker = new SocketTracker();
        X509Certificate2[]? trusted = _settings.TrustedCertificates is { } certificates
            ? [.. certificates.Select(certificate => X509CertificateLoader.LoadCertificate(certificate.RawData))]
            : null;
        var tls = new BrokerTls(_settings.Host, trusted);
        try
        {
            ConnectionFactory factory = CreateFactory(virtualHost, tracker, tls);
            IConnection connection;
            try
            {
                connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                tracker.Cut();
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception exception)
            {
                tracker.Cut();
                cancellationToken.ThrowIfCancellationRequested();
                BrokerFailure failure = tls.Failure is { } tlsFailure
                    ? new BrokerFailure(Failure.Network, 0, _mask.Text(tlsFailure), _mask.Exception(exception))
                    : Failures.FromException(exception, _mask);
                bool timedOut = Failures.IsTimeout(exception, cancellationToken);
                throw new BrokerException(failure, timedOut, connectionLost: false);
            }

            return new RabbitBrokerConnection(connection, tracker, _settings, _mask, _time, listener, _callbacks);
        }
        finally
        {
            if (trusted is not null)
            {
                foreach (X509Certificate2 certificate in trusted)
                    certificate.Dispose();
            }
        }
    }

    internal ConnectionFactory CreateFactory(string virtualHost, SocketTracker tracker, BrokerTls tls)
    {
        var factory = new ConnectionFactory
        {
            HostName = _settings.Host,
            Port = _settings.Port,
            VirtualHost = virtualHost,
            UserName = _settings.AccessToken,
            Password = string.Empty,
            AutomaticRecoveryEnabled = false,
            TopologyRecoveryEnabled = false,
            ConsumerDispatchConcurrency = 1,
            ClientProvidedName = _settings.ConnectionName,
            RequestedHeartbeat = _settings.Heartbeat,
            RequestedConnectionTimeout = _settings.StepLimit,
            HandshakeContinuationTimeout = _settings.StepLimit,
            ContinuationTimeout = _settings.StepLimit,
            MaxInboundMessageBodySize = InboundMessageBodySize(_settings.MaxMessageSize),
            Ssl = new SslOption
            {
                Enabled = true,
                ServerName = _settings.Host,
                AcceptablePolicyErrors = SslPolicyErrors.None,
                CheckCertificateRevocation = false,
                Version = SslProtocols.None,
                CertificateValidationCallback = tls.Validate,
            },
            SocketFactory = tracker.CreateSocket,
        };
        factory.ClientProperties["SDK"] = "net";
        factory.ClientProperties["SDK_version"] = SdkVersion.Version;
        return factory;
    }
}
