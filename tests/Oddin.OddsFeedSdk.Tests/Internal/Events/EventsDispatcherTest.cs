using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Oddin.OddsFeedSdk.Tests.Internal.Session;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Events;

/// <summary>
/// The events dispatcher on its own thread: every event reaches its callback there, a callback that
/// throws breaks nothing, and a client that falls behind costs a bounded queue - with the newest
/// producer status never the one dropped.
/// </summary>
public class EventsDispatcherTest : IAsyncLifetime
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

    public EventsDispatcherTest()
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

    private EventsDispatcher Make()
    {
        var made = new EventsDispatcher(_events, ProducerFor, _clock, NullLogger.Instance);
        _dispatcher = made;
        return made;
    }

    private EventsDispatcher Started()
    {
        EventsDispatcher made = Make();
        made.Start();
        return made;
    }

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
    public async Task AProducerStatusReachesItsCallbackOnTheEventsThread()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.ProducerStatus(
            new ProducerStatusChange(Producer, false, true, StatusCause.FirstRecoveryCompleted, 1_000));

        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        ProducerStatusChangeEventArgs args = await _listener.NextStatusAsync();
        IProducerStatusChange status = args.GetProducerStatusChange();
        Assert.Equal(Producer, status.Producer.Id);
        Assert.False(status.IsDown);
        Assert.True(status.IsDelayed);
        Assert.Equal(ProducerStatusReason.UpFirstRecoveryCompleted, status.ProducerStatusReason);
        Assert.Equal(1_000, status.Timestamps.Created);
        Assert.Equal(1_000, status.Timestamps.Sent);
        Assert.Equal(1_000, status.Timestamps.Received);
        Assert.Equal(1_000, status.Timestamps.Dispatched);
    }

    [Fact]
    public async Task AProducerTheListDoesNotHaveIsReportedWithoutOne()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.ProducerStatus(new ProducerStatusChange(99, true, false, StatusCause.ConnectionLost, 1));
        ProducerStatusChangeEventArgs args = await _listener.NextStatusAsync();
        IProducerStatusChange status = args.GetProducerStatusChange();
        Assert.Equal(99, status.Producer.Id);
        Assert.Equal("unknown", status.Producer.Name);
        Assert.True(status.Producer.IsDisabled);
        Assert.False(status.Producer.IsAvailable);
        Assert.Equal(ProducerStatusReason.DownOther, status.ProducerStatusReason);
    }

    [Fact]
    public async Task AnEventRecoveryCompletionReachesItsCallback()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.EventRecoveryCompleted(Producer, Match1, 7);
        Assert.Equal("EventRecoveryCompleted od:match:2 7", await _listener.NextAsync());
    }

    [Fact]
    public async Task ASessionsFailureReachesTheFailureCallback()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        var session = new OddsFeedSession(1, MessageInterest.AllMessages, new FakeFeed(), NullLogger.Instance);
        var thrown = new ArgumentException("no market");
        DateTimeOffset atReport = _time.GetUtcNow();
        dispatcher.CallbackFailed("build", false, thrown, session);
        _time.StepWall(TimeSpan.FromHours(1));
        _listener.Release();
        Assert.Equal("EventRecoveryCompleted od:match:1 0", await _listener.NextAsync());
        Assert.Equal("CallbackFailed build false no market", await _listener.NextAsync());
        CallbackFailureEventArgs failure = await _listener.NextFailureAsync();
        Assert.Same(session, failure.Session);
        Assert.Same(thrown, failure.Exception);
        Assert.False(failure.IsClientCode);
        Assert.Equal(atReport, failure.At);
    }

    [Fact]
    public async Task ACallbackThatThrowsIsReportedAndTheNextEventStillArrives()
    {
        EventsDispatcher dispatcher = Started();
        _listener.ThrowOn = "EventRecoveryCompleted";
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        Assert.Equal("EventRecoveryCompleted od:match:2 1", await _listener.NextAsync());
        Assert.Equal(
            "CallbackFailed EventRecoveryCompleted true thrown by the client",
            await _listener.NextAsync());
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 2));
        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        Assert.Equal(1, dispatcher.CallbackFailures);
    }

    [Fact]
    public async Task AFailureCallbackThatThrowsIsNotReportedAgain()
    {
        EventsDispatcher dispatcher = Started();
        _listener.ThrowOn = "CallbackFailed";
        dispatcher.CallbackFailed("build", false, new InvalidOperationException("x"), null);
        Assert.Equal("CallbackFailed build false x", await _listener.NextAsync());
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 2));
        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        Assert.Equal(1, dispatcher.CallbackFailures);
    }

    [Fact]
    public async Task AnErrorFromACallbackDoesNotEndTheThread()
    {
        EventsDispatcher dispatcher = Started();
        _listener.ErrorOn = "ProducerUp";
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 1));
        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        Assert.Equal(
            "CallbackFailed ProducerUp true an error of the client's",
            await _listener.NextAsync());
        _listener.ErrorOn = "";
        dispatcher.EventRecoveryCompleted(Producer, Match1, 2);
        Assert.Equal("EventRecoveryCompleted od:match:2 2", await _listener.NextAsync());
    }

    [Fact]
    public async Task AnInterruptACallbackLeavesIsCleared()
    {
        EventsDispatcher dispatcher = Started();
        _listener.InCompletion = () => dispatcher.ProducerStatus(
            new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 2));
        _listener.InterruptOn = "EventRecoveryCompleted";
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        Assert.Equal(
            ["EventRecoveryCompleted od:match:2 1", "ProducerUp oddsfeed-events"],
            await _listener.TakeAsync(2));
        Assert.False(_listener.InterruptedAfter);
    }

    [Fact]
    public async Task WhileACallbackRunsTheWatchdogSeesSinceByTheMonotonicClockNotTheWallClock()
    {
        // a wall clock a day ahead, set back an hour as the callback runs: neither moves the busy-since
        _time.StepWall(TimeSpan.FromDays(1));
        EventsDispatcher dispatcher = Started();
        Assert.Null(dispatcher.BusySince);
        _listener.Wedge();
        long before = _clock.MonoNanos();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 1));
        await _listener.AwaitWedgedAsync();
        _time.StepWall(TimeSpan.FromHours(-1));
        long? since = dispatcher.BusySince;
        Assert.NotNull(since);
        Assert.InRange(since.Value - before, 0, _clock.MonoNanos() - before);
        _listener.Release();
        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        await AssertSentinelNextAsync();
        dispatcher.Stop();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.Null(dispatcher.BusySince);
    }

    [Fact]
    public async Task EventsReportedBeforeTheStartArriveOnceItStarts()
    {
        EventsDispatcher dispatcher = Make();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 2));
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        Assert.False(_listener.TryRead(out _));
        dispatcher.Start();
        Assert.Equal(
            ["ProducerUp oddsfeed-events", "EventRecoveryCompleted od:match:2 1"],
            await _listener.TakeAsync(2));
    }

    [Fact]
    public async Task ACallbackThatClosesTheDispatcherIsNotHeldUpByItsOwnThread()
    {
        EventsDispatcher dispatcher = Started();
        var closedIn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _listener.OnFatal = () =>
        {
            dispatcher.Stop();
#pragma warning disable VSTHRD002 // The callback's own thread waits for its own end, which returns at once without awaiting anything.
            bool ended = dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
                .GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            closedIn.TrySetResult(ended);
        };
        _listener.Wedge();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 1));
        await _listener.AwaitWedgedAsync();
        dispatcher.Fatal("refused", null);
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        _listener.Release();
        Assert.Equal(
            ["ProducerUp oddsfeed-events", "ReconnectingEnded refused null"],
            await _listener.TakeAsync(2));
        Assert.True(await closedIn.Task.OrHang("the close from the callback"));
        await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped");
        Assert.False(_listener.TryRead(out _));
    }

    [Fact]
    public async Task EventsQueuedBehindAWedgedCallbackAreNotDeliveredAfterTheClose()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 1));
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.Down("lost");
        dispatcher.CallbackFailed("build", false, new InvalidOperationException("x"), null);
        dispatcher.Stop();
        _listener.Release();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.Equal(["EventRecoveryCompleted od:match:1 0"], await _listener.TakeAsync(1));
        Assert.False(_listener.TryRead(out _));
    }

    [Fact]
    public async Task ACloseFromTheFirstCallbackOfAnEventLeavesTheSecondUnheard()
    {
        EventsDispatcher dispatcher = Started();
        _listener.OnClosed = dispatcher.Stop;
        var secondCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.Closed += (_, _) => secondCalled.TrySetResult();
        dispatcher.Down("lost");
        Assert.Equal("Closed lost", await _listener.NextAsync());
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.False(secondCalled.Task.IsCompleted);
        Assert.False(_listener.TryRead(out _));
    }

    [Fact]
    public async Task AfterTheCloseNothingIsDelivered()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 1));
        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        dispatcher.Stop();
        await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped");
        dispatcher.Down("late");
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.CallbackFailed("build", false, new InvalidOperationException("x"), null);
        Assert.False(_listener.TryRead(out _));
        Assert.Equal(0, dispatcher.Queued);
    }

    [Fact]
    public async Task AfterAStopNothingIsDeliveredAndTheThreadIsWaitedFor()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 1));
        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        dispatcher.Stop();
        dispatcher.Down("late");
        dispatcher.ProducerCause(new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, 1));
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.False(_listener.TryRead(out _));
    }

    [Fact]
    public async Task TheWaitForAWedgedCallbackEndsAtTheDeadline()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.Stop();
        Task<bool> waiting = dispatcher.AwaitStop(_clock.MonoMillis() + 200, Thread.CurrentThread);
        await _time.WhenTimersAsync(1).OrHang("the deadline timer");
        _time.Advance(TimeSpan.FromMilliseconds(199));
        Assert.False(waiting.IsCompleted);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(await waiting.OrHang("the deadline"));
        Assert.Equal(0, dispatcher.Queued);

        _listener.Release();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.Equal(["EventRecoveryCompleted od:match:1 0"], await _listener.TakeAsync(1));
        Assert.False(_listener.TryRead(out _));
    }

    [Fact]
    public async Task AWaitFromTheEventsThreadItselfReturnsAtOnce()
    {
        EventsDispatcher dispatcher = Started();
        var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _listener.OnFatal = () =>
        {
            dispatcher.Stop();
#pragma warning disable VSTHRD002 // The callback's own thread waits for its own end, which returns at once without awaiting anything.
            bool result = dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
                .GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            ended.TrySetResult(result);
        };
        dispatcher.Fatal("refused", null);
        Assert.Equal("ReconnectingEnded refused null", await _listener.NextAsync());
        Assert.True(await ended.Task.OrHang("the wait from the events thread"));
    }

    [Fact]
    public async Task ADispatcherNeverStartedIsWaitedForAtOnce()
    {
        EventsDispatcher dispatcher = Make();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 1));
        dispatcher.Stop();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis(), Thread.CurrentThread));
        Assert.Equal(0, dispatcher.Queued);
    }

    [Fact]
    public async Task AProducersCauseReachesItsCallbackOnTheEventsThread()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.ProducerCause(new ProducerStatusChange(Producer, true, true, StatusCause.ProcessingDelay, 1_000));

        Assert.Equal("ProducerCauseChanged oddsfeed-events", await _listener.NextAsync());
        ProducerCauseChangeEventArgs change = await _listener.NextCauseAsync();
        Assert.Equal(Producer, change.ProducerId);
        Assert.Equal("pre", change.Producer!.Name);
        Assert.True(change.IsDown);
        Assert.True(change.IsDelayed);
        Assert.Equal(ProducerStatusReason.DownProcessingQueueDelayViolation, change.Reason);
        Assert.Equal(ProducerStatusCause.ProcessingQueueDelayViolation, change.Cause);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_000), change.At);
    }

    [Fact]
    public async Task ACauseOfAProducerTheListDoesNotHaveIsReportedWithoutOne()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.ProducerCause(new ProducerStatusChange(99, true, false, StatusCause.Unsubscribed, 1));
        ProducerCauseChangeEventArgs change = await _listener.NextCauseAsync();
        Assert.Equal(99, change.ProducerId);
        Assert.Equal(99, change.Producer.Id);
        Assert.Equal("unknown", change.Producer.Name);
        Assert.True(change.Producer.IsDisabled);
        Assert.False(change.Producer.IsAvailable);
        Assert.Equal(ProducerStatusCause.Unsubscribed, change.Cause);
    }

    [Fact]
    public async Task ACauseAloneReachesOnlyTheCauseCallbackAndAStatusChangeBoth()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.ProducerCause(new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, 1));
        Assert.Equal("ProducerCauseChanged oddsfeed-events", await _listener.NextAsync());

        var up = new ProducerStatusChange(Producer, false, false, StatusCause.FirstRecoveryCompleted, 2);
        dispatcher.ProducerStatus(up);
        dispatcher.ProducerCause(up);
        Assert.Equal(
            ["ProducerUp oddsfeed-events", "ProducerCauseChanged oddsfeed-events"],
            await _listener.TakeAsync(2));
        Assert.True(_listener.Statuses.TryRead(out _));
        Assert.False(_listener.Statuses.TryRead(out _));
        await AssertSentinelNextAsync();
    }

    [Fact]
    public async Task EachProducersCauseHasASlotApartFromItsStatus()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.ProducerCause(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.ProducerCause(new ProducerStatusChange(99, true, false, StatusCause.AliveIntervalViolation, 2));
        dispatcher.ProducerCause(new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, 3));

        _listener.Release();
        Assert.Equal(
            [
                "EventRecoveryCompleted od:match:1 0",
                "ProducerDown oddsfeed-events",
                "ProducerCauseChanged oddsfeed-events",
                "ProducerCauseChanged oddsfeed-events"
            ],
            await _listener.TakeAsync(4));
        ProducerCauseChangeEventArgs other = await _listener.NextCauseAsync();
        ProducerCauseChangeEventArgs newest = await _listener.NextCauseAsync();
        Assert.Equal(99, other.ProducerId);
        Assert.Equal(ProducerStatusCause.Unsubscribed, newest.Cause);
        Assert.True(_listener.Statuses.TryRead(out _));
        Assert.False(_listener.Statuses.TryRead(out _));
        await AssertSentinelNextAsync();
    }

    [Fact]
    public async Task AFloodOfReportsForOneSlotKeepsOneEntryQueued()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        for (int i = 0; i < 10_000; i++)
        {
            dispatcher.ProducerStatus(
                new ProducerStatusChange(Producer, i % 2 == 0, false, StatusCause.Unsubscribed, i));
            dispatcher.ProducerCause(
                new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, i));
        }

        Assert.Equal(2, dispatcher.Queued);
        _listener.Release();
        Assert.Equal(3, (await _listener.TakeAsync(3)).Count);
        await AssertSentinelNextAsync();
    }

    [Fact]
    public async Task AMarkerTakenWhileItsSlotIsFilledAgainIsSkipped()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 2));

        _listener.Release();
        Assert.Equal(
            ["EventRecoveryCompleted od:match:1 0", "EventRecoveryCompleted od:match:2 1"],
            await _listener.TakeAsync(2));
        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        ProducerStatusChangeEventArgs args = await _listener.NextStatusAsync();
        Assert.False(args.GetProducerStatusChange().IsDown);
        await AssertSentinelNextAsync();
    }

    [Fact]
    public async Task ReportsForOneSlotAtOnceKeepOneEntryQueued()
    {
        // not started: every entry stays queued
        EventsDispatcher dispatcher = Make();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int TellerCount = 4;
        const int Reports = 250;
        Task[] tellers = Enumerable.Range(0, TellerCount).Select(teller => Task.Run(async () =>
        {
            await go.Task;
            for (int i = 0; i < Reports; i++)
            {
                dispatcher.Fatal("teller " + teller + " report " + i, null);
            }
        })).ToArray();
        go.SetResult();
        await Task.WhenAll(tellers).OrHang("the tellers finished");

        Assert.Equal(1, dispatcher.Queued);

        dispatcher.Start();
        Assert.StartsWith("ReconnectingEnded teller ", await _listener.NextAsync());
        await AssertSentinelNextAsync();
    }
}
