using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Events;

/// <summary>
/// The gaps of the events dispatcher: a throwing subscriber before another, an interrupt from
/// outside, events reported after the stop, and the time a failure was reported.
/// </summary>
public class EventsDispatcherGapsTest : IAsyncLifetime
{
    private const long Producer = 1;
    private static readonly URN Match1 = new("od:match:2");

    private readonly ManualTimeProvider _time =
        new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly FeedClock _clock;
    private readonly GlobalEvents _events = new();
    private readonly EventsListener _listener;
    private readonly Dictionary<long, IProducer> _producers = new() { [Producer] = new TestProducer(1, "pre") };
    private EventsDispatcher? _dispatcher;

    public EventsDispatcherGapsTest()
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

    [Theory]
    [InlineData("Closed")]
    [InlineData("ProducerDown")]
    public async Task TwoSubscribersOfOneEventTheFirstThrowsTheSecondIsCalledAndTheFailureIsReportedOnce(string kind)
    {
        EventsDispatcher dispatcher = Started();
        var secondCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (kind == "Closed")
        {
            _events.Closed += (_, _) => throw new InvalidOperationException("the first subscriber's bug");
            _events.Closed += (_, _) => secondCalled.TrySetResult();
            dispatcher.Down("lost");
        }
        else
        {
            _events.ProducerDown += (_, _) => throw new InvalidOperationException("the first subscriber's bug");
            _events.ProducerDown += (_, _) => secondCalled.TrySetResult();
            dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        }

        await secondCalled.Task.OrHang("the second subscriber");
        CallbackFailureEventArgs failure = await _listener.NextFailureAsync();
        Assert.Equal(kind, failure.Callback);
        Assert.True(failure.IsClientCode);
        Assert.Equal("the first subscriber's bug", failure.Exception.Message);
        Assert.Equal(1, dispatcher.CallbackFailures);
        dispatcher.CallbackFailed("sentinel", false, new InvalidOperationException("sentinel"), null);
        Assert.Equal("sentinel", (await _listener.NextFailureAsync()).Callback);
        Assert.False(_listener.Failures.TryRead(out _));
    }

    [Fact]
    public async Task AnInterruptOfTheWaitingEventsThreadIsSwallowedAndTheNextEventIsHeard()
    {
        EventsDispatcher dispatcher = Started();
        await Wait.UntilAsync(
            () => (dispatcher.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
            "the events thread waiting");
        dispatcher.Thread.Interrupt();
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        Assert.Equal("EventRecoveryCompleted od:match:2 1", await _listener.NextAsync());
    }

    [Fact]
    public async Task AStatusACauseAndAFatalEndReportedAfterStopQueueNothing()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.Stop();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.ProducerCause(new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, 1));
        dispatcher.Fatal("refused", null);
        Assert.Equal(0, dispatcher.Queued);
        Assert.False(_listener.TryRead(out _));
    }
}
