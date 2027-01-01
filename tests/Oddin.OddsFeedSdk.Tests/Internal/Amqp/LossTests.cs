using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The transport over the fake broker and the manual clock, as the tests of a loss use it.</summary>
public abstract class LossTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private protected readonly ManualTimeProvider _time = new(Start);
    private protected readonly FakeBroker _broker = new();
    private protected readonly RecordingConnectionEvents _connectionEvents = new();
    private protected readonly RecordingLogger _logger = new();

    private protected BrokerTransport Transport(
        Func<double>? random = null,
        TimeSpan? firstBackoff = null,
        TimeSpan? maxBackoff = null,
        TimeSpan? resourceBackoff = null,
        TimeSpan? refusalWindow = null,
        ILogger? logger = null,
        string token = "secret-token")
    {
        var settings = new AmqpSettings(
            "mq.example.invalid",
            5671,
            token,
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
            logger ?? _logger,
            aliveAtReceipt: null,
            random: random ?? (() => 0.5),
            firstBackoff: firstBackoff,
            maxBackoff: maxBackoff,
            resourceBackoff: resourceBackoff,
            refusalWindow: refusalWindow);
    }

    private protected FakeBrokerChannel CurrentSessionChannel() =>
        _broker.Channels.Last(c => c.Consuming && !c.AutoAck);

    private protected FakeBrokerChannel CurrentChannel(string binding) =>
        _broker.Channels.Last(c => c.Consuming && !c.AutoAck && c.Bindings.Contains(binding));

    private protected Task WaitForTimerAsync() => Wait.UntilAsync(() => _time.PendingTimers >= 1, "the pending timer");

    private protected async Task RecoverAndAdvanceAsync(int recoveringCount, long waitMillis)
    {
        await Wait.UntilAsync(
            () => _connectionEvents.Events.Count(e => e == "recovering") == recoveringCount,
            $"recovering {recoveringCount}");
        await _time.WhenTimersAsync(recoveringCount).OrHang($"the pause {recoveringCount}");
        Assert.Equal(waitMillis, _connectionEvents.Waits[recoveringCount - 1]);
        _time.Advance(TimeSpan.FromMilliseconds(waitMillis));
    }

    private protected static RawDelivery Take(SessionQueue queue)
    {
        Assert.True(queue.TryTake(out RawDelivery delivery));
        return delivery;
    }

    private protected static async Task<TransportCloseReport> CloseAsync(BrokerTransport transport)
    {
        TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
        Assert.True(report.AllEnded);
        return report;
    }
}
