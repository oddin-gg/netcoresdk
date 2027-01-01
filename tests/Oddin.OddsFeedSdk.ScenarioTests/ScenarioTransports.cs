using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The transport and its settings against the scenario broker, built the same way by the scenario tests.</summary>
internal static class ScenarioTransports
{
    internal static AmqpSettings Settings(
        BrokerSpace broker,
        string token,
        int prefetch = 10,
        int maxMessageSize = 1 << 20,
        TimeSpan? stepLimit = null,
        TimeSpan? heartbeat = null,
        TimeSpan? closeGrace = null,
        TimeSpan? closeLimit = null,
        string connectionName = "of-sdk-test") =>
        new(
            broker.Host,
            broker.Port,
            token,
            connectionName,
            [TestCertificates.AuthorityCertificate()],
            heartbeat ?? TimeSpan.FromSeconds(10),
            stepLimit ?? TimeSpan.FromSeconds(10),
            maxMessageSize,
            prefetch,
            closeGrace ?? TimeSpan.FromSeconds(1),
            closeLimit ?? TimeSpan.FromSeconds(10));

    internal static BrokerTransport Transport(
        BrokerSpace broker,
        TimeProvider clock,
        AmqpSettings settings,
        IConnectionEvents events,
        ILogger? logger = null,
        Func<long>? aliveAtReceipt = null,
        Func<double>? random = null,
        TimeSpan? firstBackoff = null,
        TimeSpan? maxBackoff = null,
        TimeSpan? resourceBackoff = null,
        TimeSpan? refusalWindow = null)
    {
        var connector = new RabbitBrokerConnector(settings, logger ?? NullLogger.Instance, clock);
        return new BrokerTransport(
            settings,
            connector,
            BrokerSpace.Exchange,
            FeedClock.Of(clock),
            events,
            logger ?? NullLogger.Instance,
            aliveAtReceipt,
            random,
            firstBackoff,
            maxBackoff,
            resourceBackoff,
            refusalWindow);
    }
}
