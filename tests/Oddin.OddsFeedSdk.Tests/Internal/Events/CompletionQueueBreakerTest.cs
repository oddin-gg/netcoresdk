using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Events;

/// <summary>
/// Cases that try to make a full control queue lose an event recovery's completion, put it out of
/// its place in the order, or leave what it counts behind: a burst far past the capacity beside the
/// status changes, a status that replaces another across a completion, a callback that throws, a
/// close with completions queued.
/// </summary>
public class CompletionQueueBreakerTest : IAsyncLifetime
{
    private const long Producer = 1;
    private static readonly URN Match0 = new("od:match:1");
    private static readonly URN Match1 = new("od:match:2");
    private static readonly URN Sentinel = new("od:match:999999");

    private readonly ManualTimeProvider _time =
        new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly FeedClock _clock;
    private readonly GlobalEvents _events = new();
    private readonly EventsListener _listener;
    private readonly Dictionary<long, IProducer> _producers = new() { [Producer] = new TestProducer(1, "pre") };
    private EventsDispatcher? _dispatcher;

    public CompletionQueueBreakerTest()
    {
        _clock = FeedClock.Of(_time);
        _listener = new EventsListener(_events);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _listener.Release();
        if (_dispatcher is not null)
        {
            _dispatcher.Stop();
            await _dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
                .OrHang("the events dispatcher stopped");
        }

        _listener.Dispose();
    }

    private IProducer ProducerFor(long id)
        => _producers.TryGetValue(id, out IProducer? producer)
            ? producer
            : new TestProducer((int)id, "unknown", known: false);

    private EventsDispatcher Started()
    {
        var made = new EventsDispatcher(_events, ProducerFor, _clock, NullLogger.Instance);
        _dispatcher = made;
        made.Start();
        return made;
    }

    /// <summary>The events thread is inside the callback of a completion, which waits for the release.</summary>
    private async Task WedgeAsync(EventsDispatcher dispatcher)
    {
        _listener.Wedge();
        dispatcher.EventRecoveryCompleted(Producer, Match0, 0);
        await _listener.AwaitWedgedAsync();
    }

    private async Task AssertSentinelNextAsync()
    {
        _dispatcher!.EventRecoveryCompleted(Producer, Sentinel, long.MaxValue);
        Assert.Equal("EventRecoveryCompleted " + Sentinel + " " + long.MaxValue, await _listener.NextAsync());
    }

    [Fact]
    public async Task ABurstOfCompletionsFarPastTheCapacityIsHeardInFullAndInOrderBesideTheStatusChanges()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        int count = RecoveryMachine.MaxPendingCompletions + 50;
        var expected = new List<string> { "EventRecoveryCompleted od:match:1 0" };
        for (int i = 1; i <= count; i++)
        {
            dispatcher.EventRecoveryCompleted(Producer, Match1, i);
            expected.Add("EventRecoveryCompleted od:match:2 " + i);
            // the status has one slot: the newest stands, where it was reported last
            dispatcher.ProducerStatus(
                new ProducerStatusChange(Producer, i % 2 == 0, false, StatusCause.Unsubscribed, i));
        }

        expected.Add("ProducerDown oddsfeed-events");
        Assert.Equal(0, dispatcher.DroppedLosses);
        Assert.Equal(count, dispatcher.UndeliveredCompletions());

        _listener.Release();

        Assert.Equal(expected, await _listener.TakeAsync(expected.Count));
        await AssertSentinelNextAsync();
        Assert.Equal(0, dispatcher.Queued);
        Assert.Equal(0, dispatcher.UndeliveredCompletions());
    }

    [Fact]
    public async Task AStatusThatReplacesAnotherAcrossACompletionIsHeardAfterTheCompletion()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, 1));
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 2));

        _listener.Release();

        Assert.Equal(
            ["EventRecoveryCompleted od:match:1 0", "EventRecoveryCompleted od:match:2 1", "ProducerUp oddsfeed-events"],
            await _listener.TakeAsync(3));
        await AssertSentinelNextAsync();
    }

    [Fact]
    public async Task ACompletionWhoseCallbackThrowsLeavesNothingCountedAndTheNextOnesAreHeard()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        _listener.ThrowOnce = true;
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.EventRecoveryCompleted(Producer, Match1, 2);
        Assert.Equal(2, dispatcher.Queued);

        _listener.Release();

        // the failure of the first is reported after the control events: its failure is the fourth thing heard, and
        // the queue is empty once it has been
        Assert.Equal(
            [
                "EventRecoveryCompleted od:match:1 0",
                "EventRecoveryCompleted od:match:2 1",
                "EventRecoveryCompleted od:match:2 2",
                "CallbackFailed EventRecoveryCompleted true the client's callback failed"
            ],
            await _listener.TakeAsync(4));
        Assert.Equal(0, dispatcher.UndeliveredCompletions());
        Assert.Equal(0, dispatcher.Queued);
    }

    [Fact]
    public async Task CompletionsQueuedWhenTheDispatcherClosesAreNotHeardAndNothingIsCountedAfterwards()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        for (int i = 1; i <= 20; i++)
        {
            dispatcher.EventRecoveryCompleted(Producer, Match1, i);
        }

        Assert.Equal(20, dispatcher.Queued);

        dispatcher.Stop();
        _listener.Release();
        await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped");
        dispatcher.EventRecoveryCompleted(Producer, Match1, 99);

        Assert.Equal(["EventRecoveryCompleted od:match:1 0"], await _listener.TakeAsync(1));
        Assert.False(_listener.TryRead(out _));
        Assert.Equal(0, dispatcher.Queued);
    }

    [Fact]
    public async Task TheCompletionsTheEventsThreadHasNotTakenAreTheUndeliveredOnesAndNothingElseIs()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        Assert.Equal(0, dispatcher.UndeliveredCompletions());
        for (int i = 1; i <= 5; i++)
        {
            dispatcher.EventRecoveryCompleted(Producer, Match1, i);
            dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, i));
        }

        Assert.Equal(5, dispatcher.UndeliveredCompletions());

        _listener.Release();

        Assert.Equal(7, (await _listener.TakeAsync(7)).Count);
        Assert.Equal(0, dispatcher.UndeliveredCompletions());
    }

    [Fact]
    public async Task TheCompletionsQueuedWhenTheDispatcherClosesAreNoLongerUndelivered()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        for (int i = 1; i <= 20; i++)
        {
            dispatcher.EventRecoveryCompleted(Producer, Match1, i);
        }

        Assert.Equal(20, dispatcher.UndeliveredCompletions());

        dispatcher.Stop();
        _listener.Release();
        await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped");

        Assert.Equal(0, dispatcher.UndeliveredCompletions());
    }

    [Fact]
    public async Task ACompletionFromTheCallbackItselfIsQueuedBehindWhatIsThereAndHeardOnce()
    {
        EventsDispatcher dispatcher = Started();
        int again = 0;
        _listener.InCompletion = () =>
        {
            if (Interlocked.Increment(ref again) <= 100)
            {
                dispatcher.EventRecoveryCompleted(Producer, Match1, 1_000 + Volatile.Read(ref again));
            }
        };
        dispatcher.EventRecoveryCompleted(Producer, Match0, 0);

        Assert.Equal(101, (await _listener.TakeAsync(101)).Count);
        await AssertSentinelNextAsync();
        Assert.Equal(0, dispatcher.Queued);
    }
}
