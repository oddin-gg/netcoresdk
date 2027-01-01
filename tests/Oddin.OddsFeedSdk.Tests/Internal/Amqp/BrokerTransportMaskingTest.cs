using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The access token stays out of what the transport tells and logs.</summary>
public class BrokerTransportMaskingTest
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly ManualTimeProvider _time = new(Start);
    private readonly FakeBroker _broker = new();
    private readonly RecordingConnectionEvents _connectionEvents = new();
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task AFailedOpenMasksTheVirtualHostTheReasonAndTheCauses()
    {
        _broker.Script(
            FakeBroker.ConnectStep,
            StepScript.Fail(FakeBroker.BrokerError(
                "no access for secret-token",
                Failure.Refused,
                code: 403,
                inner: new IOException("the inner failure for secret-token"))));
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());

        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => transport.OpenAsync("/of-secret-token", TestContext.Current.CancellationToken).OrHang("the open"));

        Assert.Contains("virtual host /of-" + TokenMask.Token + ": no access for " + TokenMask.Token, thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", thrown.ToString(), StringComparison.Ordinal);
        for (Exception? cause = thrown; cause is not null; cause = cause.InnerException)
            Assert.DoesNotContain("secret-token", cause.Message, StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AConnectionLostWithAReasonThatHoldsTheTokenTellsDownWithTheMask()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");

        _broker.Connections[0].LoseConnection("the broker refused user secret-token");
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");

        string down = _connectionEvents.Events.Single(e => e.StartsWith("down:", StringComparison.Ordinal));
        Assert.DoesNotContain("secret-token", down, StringComparison.Ordinal);
        Assert.Contains(TokenMask.Token, down, StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ASecondDownBetweenTheLastChannelAndUpMasksTheReason()
    {
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _connectionEvents.OnEvent = text =>
        {
            if (text == "up")
                _broker.Connections[^1].LoseConnection("the broker refused user secret-token");
        };

        _broker.Connections[0].LoseConnection();
        await _connectionEvents.WhenAsync(e => e == "recovering").OrHang("the first recovering");
        await _time.WhenTimersAsync(1).OrHang("the first pause");
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == 2, "the second recovering");

        string down = _connectionEvents.Events.Where(e => e.StartsWith("down:", StringComparison.Ordinal)).ElementAt(1);
        Assert.Contains(TokenMask.Token, down, StringComparison.Ordinal);
        Assert.Contains("the broker refused user", down, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", down, StringComparison.Ordinal);
        string reason = _connectionEvents.Reasons[1];
        Assert.Contains(TokenMask.Token, reason, StringComparison.Ordinal);
        Assert.Contains("the broker refused user", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", reason, StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task ALostListenerThatThrowsWithTheTokenLogsNoTokenInItsChain()
    {
        var events = new RecordingSessionEvents
        {
            OnEvent = text =>
            {
                if (text.StartsWith("lost:", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "the listener failed for secret-token",
                        new IOException("the inner failure for secret-token"));
                }
            },
        };
        BrokerTransport transport = Transport();
        transport.AddSession(["#"], events);
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        events.Clear();
        FakeBrokerChannel channel = _broker.Channels[1];

        channel.LoseChannel();
        await _broker.WhenCompletedCountAsync(FakeBroker.CloseChannelStep, 1).OrHang("the lost channel closed");

        Assert.Single(_logger.Lines);
        Assert.DoesNotContain("secret-token", _logger.Lines[0], StringComparison.Ordinal);
        Exception logged = Assert.Single(_logger.Exceptions);
        for (Exception? cause = logged; cause is not null; cause = cause.InnerException)
        {
            Assert.DoesNotContain("secret-token", cause.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-token", cause.ToString(), StringComparison.Ordinal);
        }

        Assert.Contains(TokenMask.Token, logged.Message, StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    [Fact]
    public async Task AnUnexpectedLoopFailureWithTheTokenLogsAndTellsDownWithoutIt()
    {
        BrokerTransport transport = Transport();
        var session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        _broker.Script(
            FakeBroker.CloseChannelStep,
            StepScript.Fail(FakeBroker.BrokerError(
                "the close failed for secret-token",
                inner: new IOException("the inner failure for secret-token"))));

        session.Reset();
        await _connectionEvents.WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal)).OrHang("the down");
        await transport.LoopTask!.OrHang("the loop");

        Assert.Single(_logger.Lines);
        Assert.DoesNotContain("secret-token", _logger.Lines[0], StringComparison.Ordinal);
        Exception logged = Assert.Single(_logger.Exceptions);
        for (Exception? cause = logged; cause is not null; cause = cause.InnerException)
            Assert.DoesNotContain("secret-token", cause.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", logged.ToString(), StringComparison.Ordinal);
        string down = _connectionEvents.Events.Single(e => e.StartsWith("down:", StringComparison.Ordinal));
        Assert.DoesNotContain("secret-token", down, StringComparison.Ordinal);
        Assert.Contains(TokenMask.Token, down, StringComparison.Ordinal);
        await CloseAsync(transport);
    }

    private BrokerTransport Transport()
    {
        var settings = new AmqpSettings(
            "mq.example.invalid",
            5671,
            "secret-token",
            "of-sdk-test",
            null,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(5),
            1 << 20,
            10,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10));
        return new BrokerTransport(
            settings,
            _broker,
            "oddinfeed",
            FeedClock.Of(_time),
            _connectionEvents,
            _logger,
            random: () => 0.5);
    }

    private static async Task<TransportCloseReport> CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        return report;
    }
}
