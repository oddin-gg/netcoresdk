using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Oddin.OddsFeedSdk.TestFakes;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

public class BrokerSpaceTest : ScenarioTest
{
    private readonly FakeBroker _broker;

    public BrokerSpaceTest(FakeBroker broker)
        : base(broker)
    {
        _broker = broker;
    }

    [Fact]
    public async Task ATokenOpensItsOwnVirtualHostOnlyAndAnUnknownTokenNowhere()
    {
        await using var other = await _broker.OpenAsync(Clock).OrHang("the other broker space");

        await using (var own = await BrokerClient.ConnectAsync(Broker).OrHang("the own connection"))
            Assert.True(own.IsOpen);

        var foreign = BrokerClient.Factory(Broker);
        foreign.VirtualHost = other.VirtualHost;
        await AssertRefusedAsync(foreign, "NOT_ALLOWED");

        var unknownOwn = BrokerClient.Factory(Broker);
        unknownOwn.UserName = "unknown-" + Guid.NewGuid().ToString("N");
        await AssertRefusedAsync(unknownOwn, "ACCESS_REFUSED");

        var unknownOther = BrokerClient.Factory(Broker);
        unknownOther.UserName = "unknown-" + Guid.NewGuid().ToString("N");
        unknownOther.VirtualHost = other.VirtualHost;
        await AssertRefusedAsync(unknownOther, "ACCESS_REFUSED");
    }

    [Fact]
    public async Task ATokenComesWithoutAPasswordAndTheManagementUserWithItsOwn()
    {
        var token = BrokerClient.Factory(Broker);
        token.Password = "wrong";
        await AssertRefusedAsync(token, "ACCESS_REFUSED");

        var management = BrokerClient.Factory(Broker);
        management.UserName = FakeBroker.ManagementUser;
        await AssertRefusedAsync(management, "ACCESS_REFUSED");
        management.Password = "wrong";
        await AssertRefusedAsync(management, "ACCESS_REFUSED");
    }

    [Fact]
    public async Task TheRoutingKeyIsTheOneOfTheFeed()
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");
        var message = BrokerClient.EventMessage("od:match:3");

        await Broker.PublishAsync(message).OrHang("publishing");
        await Broker.PublishAsync(message, "7").OrHang("publishing to a node");

        Assert.Equal("hi.-.live.odds_change.-.od:match.3.-", (await consumer.NextAsync("the message")).RoutingKey);
        Assert.Equal("hi.-.live.odds_change.-.od:match.3.7", (await consumer.NextAsync("the one of the node")).RoutingKey);
    }

    [Fact]
    public async Task APublishThatNoQueueTakesThrowsAndTheUnroutedOnePassesAndTheOtherWayRound()
    {
        var message = BrokerClient.EventMessage("od:match:1");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Broker.PublishAsync(message).OrHang("the unrouted publish"));
        await Broker.PublishUnroutedAsync(message).OrHang("the unrouted publish");

        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");

        await Broker.PublishAsync(message).OrHang("the routed publish");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Broker.PublishUnroutedAsync(message).OrHang("the unrouted publish"));

        var received = await consumer.NextAsync("the routed message");
        Assert.Equal("od:match:1", BrokerClient.EventIdOf(received.Body));
    }

    [Fact]
    public async Task AnUnroutedLowPriorityMessageIsNotTakenByAQueueBoundToTheHighPriorityKey()
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        IReadOnlyList<string> keys = ["hi.-.live.odds_change.-.od:match.1.8"];
        await using var consumer = await BrokerClient.ConsumeAsync(connection, keys).OrHang("the consumer");

        await Broker.PublishUnroutedAsync(BrokerClient.EventMessage("od:match:1"), "8", lowPriority: true)
            .OrHang("the unrouted low priority publish");
    }

    [Fact]
    public async Task TheMessageCarriesTheStampOfTheClockMovedForwardByAnHour()
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");

        var before = Clock.GetUtcNow();
        Clock.Advance(TimeSpan.FromHours(1));
        var afterAdvance = Clock.GetUtcNow();

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:2")).OrHang("publishing");
        var received = await consumer.NextAsync("the stamped message");

        var stamp = long.Parse(
            XDocument.Parse(received.Body).Root!.Attribute("timestamp")!.Value,
            CultureInfo.InvariantCulture);
        Assert.True(stamp >= afterAdvance.ToUnixTimeMilliseconds(), "the stamp is before the moved clock");
        Assert.True(stamp >= before.AddHours(1).ToUnixTimeMilliseconds(), "the stamp did not move an hour forward");
        Assert.True(stamp <= Clock.GetUtcNow().ToUnixTimeMilliseconds(), "the stamp is after the clock");
        Assert.Equal(stamp / 1000, received.Timestamp);
        Assert.Equal("application/xml", received.ContentType);
    }

    [Fact]
    public async Task CountingUnacknowledgedDeliveriesWithNoClientQueueIsAnError()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Broker.UnacknowledgedAsync().OrHang("the unacknowledged count"));
        Assert.Contains("amq.gen-", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosingTheChannelOfAnUnknownQueueIsAnError()
    {
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Broker.CloseChannelAsync("amq.gen-unknown").OrHang("closing the unknown channel"));

        Assert.StartsWith("no channel consumes from amq.gen-unknown", error.Message, StringComparison.Ordinal);

        await Broker.PublishAsync(BrokerClient.EventMessage("od:match:12")).OrHang("publishing");
        var received = await consumer.NextAsync("the message of the other consumer");
        Assert.Equal("od:match:12", BrokerClient.EventIdOf(received.Body));
    }

    [Fact]
    public async Task TheClientChecksTheNameAndTheAuthorityOfTheBroker()
    {
        await using (var trusted = await BrokerClient.ConnectAsync(Broker).OrHang("the trusted connection"))
            Assert.True(trusted.IsOpen);

        var otherName = BrokerClient.Factory(Broker);
        otherName.Ssl.ServerName = "other.invalid";
        await AssertRefusedAsync(otherName, "certificate");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var foreign = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(100));
        Assert.False(BrokerClient.Validate(this, foreign, null, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public async Task DisposingASpaceEndsTheConnectionOfItsClient()
    {
        var other = await _broker.OpenAsync(Clock).OrHang("the other broker space");
        try
        {
            await using var connection = await BrokerClient.ConnectAsync(other).OrHang("the connection");
            var down = new TaskCompletionSource<ShutdownEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.ConnectionShutdownAsync += (_, e) =>
            {
                down.TrySetResult(e);
                return Task.CompletedTask;
            };
            await using var consumer = await BrokerClient.ConsumeAsync(connection).OrHang("the consumer");

            await other.DisposeAsync().AsTask().OrHang("the dispose");
            var shutdown = await down.Task.OrHang("the closed connection");

            Assert.NotEqual(ShutdownInitiator.Peer, shutdown.Initiator);
            Assert.False(connection.IsOpen);
        }
        finally
        {
            await other.DisposeAsync().AsTask().OrHang("the dispose");
        }
    }

    [Fact]
    public async Task NothingOfADisposedSpaceStaysInTheBroker()
    {
        var other = await _broker.OpenAsync(Clock).OrHang("the other broker space");
        var virtualHost = $"api/vhosts/{Uri.EscapeDataString(other.VirtualHost)}";
        Assert.Equal(200, (await _broker.SendAsync(HttpMethod.Get, virtualHost).OrHang("the virtual host")).Status);

        await other.DisposeAsync().AsTask().OrHang("the dispose");

        Assert.Equal(404, (await _broker.SendAsync(HttpMethod.Get, virtualHost).OrHang("the virtual host")).Status);
        using var client = new TcpClient();
        var refused = await Assert.ThrowsAsync<SocketException>(
            () => client.ConnectAsync(other.Host, other.Port, TestContext.Current.CancellationToken).AsTask()
                .OrHang("the connection to the old relay"));
        Assert.Equal(SocketError.ConnectionRefused, refused.SocketErrorCode);
        var oldToken = BrokerClient.Factory(Broker);
        oldToken.UserName = other.Token;
        await AssertRefusedAsync(oldToken, "ACCESS_REFUSED");
    }

    private static async Task AssertRefusedAsync(ConnectionFactory factory, string reason)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => factory.CreateConnectionAsync(TestContext.Current.CancellationToken)
                .OrHang("the refused connection"));
        Assert.Contains(reason, error.ToString(), StringComparison.Ordinal);
    }
}
