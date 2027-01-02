using System.Reflection;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The actor's close end to end: nothing is left behind, the deadline holds, and a fact posted as the
/// close comes is handled or taken back.
/// </summary>
public class ActorCloseTests
{
    private const long NoProducer = 99;

    [Fact]
    public async Task CloseLeavesNoTaskOrTimerAndNoPointOrCounterChangesAfterAnHour()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { ReopenLater = true };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        harness.Requests.OnSend = (_, token) =>
        {
            var tcs = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => tcs.TrySetCanceled(token));
            return tcs.Task;
        };
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("the producer recovery request");
        Task<EventRecoveryReply> eventInFlight = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        await harness.Requests.NextAsync().OrHang("the event request");
        await harness.Actor.Barrier().OrHang("the requests handled");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        IOutbox work = Work(harness.Actor);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed)
            {
                work.Reset(1, 1);
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
        await entered.Task.OrHang("the actor held");
        Task<EventRecoveryReply> queued;
        try
        {
            queued = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
            // a tick is due behind the waiting reset
            clock.Advance(TimeSpan.FromMilliseconds(50));
            Task<bool> close = harness.Actor.Close();
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(0, harness.Actor.TrackedTasks());
        Assert.Equal(0, clock.ArmedTimers());
        Assert.Equal(0, harness.Actor.Pending());
        Assert.IsType<EventRecoveryReply.Failed>(await eventInFlight.OrHang("the in-flight reply"));
        Assert.IsType<EventRecoveryReply.Refused>(await queued.OrHang("the queued reply"));
        Assert.Equal(1, transport.ResetCount);
        Assert.Equal(0, WaitingResets(harness.Actor));
        Assert.Equal(0, Transports(harness.Actor));
        Assert.DoesNotContain(
            harness.Told.Others,
            line => line.Contains("reset for producer", StringComparison.Ordinal));

        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        DateTimeOffset? point = held.GetTimestampForRecovery();
        RecoveryCounters counters = harness.Actor.Counters();
        long requested = counters.Requested();
        long factsFailed = counters.FactsFailed();
        long factsDropped = counters.FactsDropped();
        long resets = counters.Resets();
        long eventAbandoned = counters.EventAbandoned();
        long eventRequested = counters.EventRequested();
        clock.Advance(TimeSpan.FromHours(1));
        harness.Actor.Wake();
        Assert.Equal(point, held.GetTimestampForRecovery());
        Assert.Equal(requested, counters.Requested());
        Assert.Equal(factsFailed, counters.FactsFailed());
        Assert.Equal(factsDropped, counters.FactsDropped());
        Assert.Equal(resets, counters.Resets());
        Assert.Equal(eventAbandoned, counters.EventAbandoned());
        Assert.Equal(eventRequested, counters.EventRequested());
        Assert.Equal(0, clock.ArmedTimers());
    }

    [Fact]
    public async Task ACloseWhoseCallIgnoresItsCancellationReturnsFalseWithTheSecondWarningAndNoAbandon()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        var releaseCall = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => releaseCall.Task;
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("the producer recovery request");
        Task<EventRecoveryReply> eventReply = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        RecordedRequest eventRequest = await harness.Requests.NextAsync().OrHang("the event request");
        await harness.Actor.Barrier().OrHang("the requests handled");
        Assert.Equal(
            EventRecoveryStatus.State.Pending,
            harness.Actor.RecoveryStatus(eventRequest.RequestId)!.StateValue);
        DateTimeOffset beforeAdvance = clock.GetUtcNow();
        try
        {
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromMilliseconds(300)));
            await harness.Actor.Barrier().OrHang("the loop ended");
            // the reply is handed over on the thread pool, and is counted until that has ended
            await eventReply.OrHang("the event reply");
            await Task.Run(
                () => SpinWait.SpinUntil(() => harness.Actor.TrackedTasks() == 2),
                TestContext.Current.CancellationToken).OrHang("the reply ended");
            await clock.WaitForArmedTimerAsync().OrHang("the close timer");
            clock.Advance(TimeSpan.FromMilliseconds(300));
            Assert.False(await close.OrHang("the close"));

            Assert.False(harness.Actor.Running());
            Assert.Equal(0, clock.ArmedTimers());
            Assert.Contains(
                "WARN The recovery actor has ended, but 2 of its calls or replies have not",
                harness.Log.Lines);
            Assert.DoesNotContain("WARN The recovery actor did not stop in time", harness.Log.Lines);
            EventRecoveryStatus status = harness.Actor.RecoveryStatus(eventRequest.RequestId)!;
            Assert.Equal(EventRecoveryStatus.State.Failed, status.StateValue);
            Assert.Equal(EventRecoveryStatuses.FeedClosed, status.Reason);
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(beforeAdvance.ToUnixTimeMilliseconds()),
                status.EndedAt);
            Assert.Equal(2, harness.Actor.TrackedTasks());
        }
        finally
        {
            releaseCall.TrySetResult(new RequestOutcome.Accepted(null));
        }

        Assert.True(
            await harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)))
                .OrHang("the close after the call ended"));
        Assert.Equal(0, harness.Actor.TrackedTasks());
        Assert.Equal(0, clock.ArmedTimers());
        Assert.IsType<EventRecoveryReply.Failed>(await eventReply.OrHang("the event reply"));
    }

    [Fact]
    public async Task AWedgedActorIsAbandonedAtTheDeadlineAndTakesThePointsBackOnceFreed()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        harness.Actor.Alive(Harness.Live, lastSubscribed, Stamp.Of(lastSubscribed), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(ProducerOf(first), first.RequestId);
        session.SnapshotComplete(ProducerOf(second), second.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        Task<EventRecoveryReply> eventReply = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        RecordedRequest eventRequest = await harness.Requests.NextAsync().OrHang("the event request");
        await harness.Actor.Barrier().OrHang("the event request handled");
        Assert.Equal(
            EventRecoveryStatus.State.Pending,
            harness.Actor.RecoveryStatus(eventRequest.RequestId)!.StateValue);
        // before the actor is wedged: an answer a worker posts late would find it closed
        Assert.IsType<EventRecoveryReply.Accepted>(await eventReply.OrHang("the event reply"));
        long later = lastSubscribed + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        long next = later + 1_000;
        session.Processed(Harness.Pre, next, Stamp.Of(next), 0);
        await entered.Task.OrHang("the actor wedged");
        DateTimeOffset abandonedAt;
        EventRecoveryStatus.State? atTheWarning = null;
        harness.Log.OnLine = line =>
        {
            if (line == "WARN The recovery actor did not stop in time")
            {
                atTheWarning = harness.Actor.RecoveryStatus(eventRequest.RequestId)!.StateValue;
            }
        };
        try
        {
            harness.Actor.Alive(Harness.Pre, next, Stamp.Of(next), false);
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromMilliseconds(300)));
            await clock.WaitForArmedTimerAsync().OrHang("the close timer");
            clock.Advance(TimeSpan.FromMilliseconds(300));
            Assert.False(await close.OrHang("the close"));
            Assert.Equal(0, clock.ArmedTimers());
            Assert.Contains("WARN The recovery actor did not stop in time", harness.Log.Lines);
            // abandoned before the client's logger runs, which may throw
            Assert.Equal(EventRecoveryStatus.State.Failed, atTheWarning);
            abandonedAt = DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds());
            EventRecoveryStatus abandoned = harness.Actor.RecoveryStatus(eventRequest.RequestId)!;
            Assert.Equal(EventRecoveryStatus.State.Failed, abandoned.StateValue);
            Assert.Equal(EventRecoveryStatuses.FeedClosed, abandoned.Reason);
            Assert.Equal(abandonedAt, abandoned.EndedAt);
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            await harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)))
                .OrHang("the close once freed"));
        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
        EventRecoveryStatus ended = harness.Actor.RecoveryStatus(eventRequest.RequestId)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, ended.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, ended.Reason);
        Assert.Equal(abandonedAt, ended.EndedAt);
        Assert.Equal(0, clock.ArmedTimers());
    }

    [Fact]
    public async Task TheUnsubscribedAliveLeftAtTheCloseTakesThePointBackAsFarAsAHandledOne()
    {
        DateTimeOffset? handled = await RunAliveAtCloseAsync(false, 0);
        DateTimeOffset? left = await RunAliveAtCloseAsync(true, 0);
        Assert.NotNull(handled);
        Assert.NotNull(left);
        Assert.True(left.Value <= handled.Value, "the alive left is not later than the alive handled");

        DateTimeOffset? firstHandled = await RunAliveAtCloseAsync(false, 1);
        DateTimeOffset? firstLeft = await RunAliveAtCloseAsync(true, 1);
        Assert.NotNull(firstHandled);
        Assert.NotNull(firstLeft);
        Assert.True(firstLeft.Value <= firstHandled.Value, "the first alive left is not later than handled");

        DateTimeOffset? twoHandled = await RunAliveAtCloseAsync(false, 2);
        DateTimeOffset? twoLeft = await RunAliveAtCloseAsync(true, 2);
        Assert.NotNull(twoHandled);
        Assert.NotNull(twoLeft);
        Assert.True(twoLeft.Value < twoHandled.Value, "the two alives left are earlier than handled");
    }

    [Theory]
    [InlineData("channel", false)]
    [InlineData("channel", true)]
    [InlineData("closed", false)]
    [InlineData("closed", true)]
    [InlineData("alive", false)]
    [InlineData("alive", true)]
    public async Task APostUnderWayAsTheCloseComesIsHandledOrTakenBack(string which, bool timeUp)
    {
        (bool handled, DateTimeOffset? point) = await RunPostAtCloseAsync(which, timeUp);
        Assert.Equal(!timeUp, handled);
        Assert.NotNull(point);
        if (!timeUp)
        {
            (_, DateTimeOffset? left) = await RunPostAtCloseAsync(which, true);
            Assert.NotNull(left);
            Assert.True(left.Value <= point.Value, "the post left is not later than the post handled");
        }
    }

    [Fact]
    public async Task ALateSampleOfASessionClosedAfterClosingIsReadBeforeTheOtherSessionsSamplesInOrder()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };
        // the answers of the API queued before the actor is held: a late one would count as a fact waiting
        await Task.Run(
            () => SpinWait.SpinUntil(() => harness.Actor.TrackedTasks() == 0),
            TestContext.Current.CancellationToken).OrHang("the answers queued");

        clock.Advance(TimeSpan.FromSeconds(1));
        using var release = await HoldAsync(harness, one);
        long now = harness.Now();
        long lateGenerated = now - 25_000;
        long firstGenerated = now - 500;
        long secondGenerated = now - 400;
        var handled = new List<long>();
        int pendingAtClosure = -1;
        try
        {
            one.Processed(Harness.Pre, lateGenerated, Stamp.Of(now), 0);
            two.Processed(Harness.Pre, firstGenerated, Stamp.Of(now), 0);
            two.Processed(Harness.Pre, secondGenerated, Stamp.Of(now), 0);
            clock.Advance(TimeSpan.FromSeconds(1));
            foreach (RecordedRequest recovery in recoveries)
            {
                one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
                two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            }

            harness.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.Processed processed && processed.Session == 2)
                {
                    lock (handled)
                    {
                        handled.Add(processed.GeneratedAt);
                    }
                }
                else if (fact is Fact.ChannelReopened)
                {
                    pendingAtClosure = harness.Actor.Pending();
                }
            };
            harness.Actor.Closing();
            one.Closed();
            two.ChannelReopened();
            release.Set();
            await harness.Actor.Barrier().OrHang("the facts handled");
        }
        finally
        {
            release.Set();
        }

        DateTimeOffset? latePoint = harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery();
        Assert.True(
            latePoint <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            $"the late sample of session 1 takes the point back: point {latePoint}, taken {taken}");
        Assert.Equal(new[] { firstGenerated, secondGenerated }, handled);
        Assert.Equal(2, pendingAtClosure);
    }

    [Fact]
    public async Task TheDeadlineLetsTheActorHandleOnlyUntilItAndASecondCloseDoesNotLengthenIt()
    {
        (bool result, bool handled, DateTimeOffset? point) = await RunDeadlineAsync(
            TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(50), false);
        Assert.True(result);
        Assert.True(handled, "with 80 ms left the actor handles within 80 ms");
        Assert.NotNull(point);

        (result, handled, _) = await RunDeadlineAsync(
            TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(90), false);
        Assert.True(result);
        Assert.False(handled, "past the 80 ms left the actor handles nothing");

        (result, handled, _) = await RunDeadlineAsync(
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(850), false);
        Assert.True(result);
        Assert.True(handled, "with 1 s left the actor handles before 900 ms");

        (result, handled, _) = await RunDeadlineAsync(
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(950), false);
        Assert.True(result);
        Assert.False(handled, "with 1 s left the actor stops at 900 ms");

        (result, handled, point) = await RunDeadlineAsync(null, TimeSpan.Zero, false);
        Assert.True(result);
        Assert.False(handled, "past the deadline the actor handles nothing");
        Assert.NotNull(point);

        (result, handled, point) = await RunDeadlineAsync(
            TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(150), true);
        Assert.True(result);
        Assert.False(handled, "a second close with a later deadline does not lengthen the first");
        Assert.NotNull(point);
    }

    [Fact]
    public async Task TheDefaultCloseWaitsFiveSeconds()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        using var release = await HoldAsync(harness, session);
        try
        {
            Task<bool> close = harness.Actor.Close();
            await clock.WaitForArmedTimerAsync().OrHang("the default close timer");
            clock.Advance(TimeSpan.FromMilliseconds(4_900));
            Assert.Equal(1, clock.ArmedTimers());
            clock.Advance(TimeSpan.FromMilliseconds(200));
            Assert.False(await close.OrHang("the default close at its deadline"));
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            await harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)))
                .OrHang("the close once freed"));
        Assert.Equal(0, clock.ArmedTimers());
    }

    [Fact]
    public async Task CloseBeforeStartEmptiesTheEssentialQueue()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        harness.Open(1, MessageInterest.AllMessages);
        Assert.True(harness.Actor.Pending() > 0, "the opened session is queued");
        Assert.True(await harness.Actor.Close().OrHang("the close"));
        Assert.Equal(0, harness.Actor.Pending());
    }

    [Fact]
    public async Task APostAfterTheCloseDoesNotRunThePostHooks()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        Assert.True(await harness.Actor.Close().OrHang("the close"));
        int writes = 0;
        harness.Actor.BeforePostWrite = _ => Interlocked.Increment(ref writes);
        session.Processed(Harness.Pre, 1, Stamp.Of(1), 0);
        Assert.Equal(0, writes);
        Assert.Equal(0, harness.Actor.Pending());
    }

    [Fact]
    public async Task AnAliveAfterTheCloseIsDroppedBeforeItTouchesItsSlot()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        harness.Open(1, MessageInterest.AllMessages);
        Assert.True(await harness.Actor.Close().OrHang("the close"));
        int offers = 0;
        harness.Actor.BeforeEssentialOffer = () => Interlocked.Increment(ref offers);
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        Assert.Equal(0, offers);
        Assert.Equal(0, AliveSlots(harness.Actor));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("discarded")]
    public async Task APostHeldWhenTheCloseEndsIsRefusedAndTakesBackWhatItNoted(string which)
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest request = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the request");
        await harness.Actor.Barrier().OrHang("the request handled");

        harness.Actor.FinishWait = TimeSpan.FromMilliseconds(100);
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var offer = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeEssentialOffer = () =>
        {
            if (Thread.CurrentThread.Name == "poster")
            {
                looked.TrySetResult();
                offer.Wait(cancellation);
            }
        };
        var poster = new Thread(() =>
        {
            if (which == "complete")
            {
                session.SnapshotComplete(Harness.Pre, request.RequestId);
            }
            else
            {
                session.RecoveryDiscarded(Harness.Pre, request.RequestId);
            }
        })
        {
            Name = "poster",
            IsBackground = true
        };
        poster.Start();
        await looked.Task.OrHang("the post looked at the close");
        try
        {
            Task<bool> close = harness.Actor.Close();
            await harness.Actor.PostsAwaitedAsync().OrHang("the actor waited for the post");
            clock.Advance(TimeSpan.FromMilliseconds(150));
            harness.Actor.Wake();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            offer.Set();
            poster.Join();
        }

        Assert.Equal(0, harness.Actor.Pending());
        Assert.Equal(
            0,
            Noted(harness.Actor, which == "complete" ? "_completesQueued" : "_discardsQueued"));
    }

    [Fact]
    public async Task CloseReadsTheSamplesSetAsideByASessionsClosure()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };

        clock.Advance(TimeSpan.FromSeconds(1));
        long now = harness.Now();
        var handled = new List<long>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed processed && processed.Session == 2)
            {
                lock (handled)
                {
                    handled.Add(processed.GeneratedAt);
                }
            }
            else if (fact is Fact.Closed)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            foreach (RecordedRequest recovery in recoveries)
            {
                one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
                two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            }

            harness.Actor.Closing();
            one.Closed();
            await entered.Task.OrHang("the closure held");
            var closeStarted = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Actor.BeforeRequestPoll = () =>
            {
                closeStarted.TrySetResult(harness.Actor.Close());
            };
            two.Processed(Harness.Pre, now - 25_000, Stamp.Of(now), 0);
            release.Set();
            Task<bool> close = await closeStarted.Task.OrHang("the close begun");
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Empty(handled);
        Assert.Equal(0, harness.Actor.Pending());
        DateTimeOffset? point = harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery();
        Assert.True(
            point <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            $"the set aside sample read at the close takes the point back: point {point}, taken {taken}");
    }

    [Fact]
    public async Task CloseWithADeadlineBeyondWhatATimerCanTake()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        using var release = await HoldAsync(harness, session);
        try
        {
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromDays(100)));
            await clock.WaitForArmedTimerAsync().OrHang("the close timer");
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(0, clock.ArmedTimers());
    }

    [Fact]
    public async Task AStepOfTheEndThatThrowsLeavesNoLaterStepOut()
    {
        // the machine's listener throws while an essential fact is handled at the close
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        harness.Actor.Alive(Harness.Live, lastSubscribed, Stamp.Of(lastSubscribed), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(ProducerOf(first), first.RequestId);
        session.SnapshotComplete(ProducerOf(second), second.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");
        var held = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => held.Task;
        Task<EventRecoveryReply> inFlight = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        RecordedRequest eventRequest = await harness.Requests.NextForAsync(Harness.Live).OrHang("the event request");
        await harness.Actor.Barrier().OrHang("the event request handled");
        harness.Told.OnCause = _ => throw new InvalidOperationException("a listener bug");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        long now = harness.Now();
        session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
        await entered.Task.OrHang("the actor held");
        Task<EventRecoveryReply> queued;
        try
        {
            queued = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
            Task<bool> close = harness.Actor.Close();
            held.SetResult(new RequestOutcome.Accepted(null));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            held.TrySetResult(new RequestOutcome.Accepted(null));
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        var queuedReply = Assert.IsType<EventRecoveryReply.Refused>(await queued.OrHang("the queued reply"));
        Assert.Equal("the recovery actor is closed", queuedReply.Reason);
        var inFlightReply = Assert.IsType<EventRecoveryReply.Failed>(await inFlight.OrHang("the in-flight reply"));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, inFlightReply.Reason);
        Assert.Equal(
            EventRecoveryStatus.State.Failed,
            harness.Actor.RecoveryStatus(eventRequest.RequestId)!.StateValue);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed),
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith("ERROR The recovery events listener threw on producerCause", StringComparison.Ordinal));

        // a clock that fails once as the closing is handled
        var otherClock = new HarnessClock(false);
        var failing = new FailingTimeProvider(otherClock);
        await using var other = new ActorHarness(Settings(), clock: failing);
        ISessionFacts otherSession = other.Open(1, MessageInterest.AllMessages);
        other.StartUp();
        long lastSubscribedOther = other.Now();
        other.Actor.Alive(Harness.Pre, lastSubscribedOther, Stamp.Of(lastSubscribedOther), true);
        other.Actor.Alive(Harness.Live, lastSubscribedOther, Stamp.Of(lastSubscribedOther), true);
        RecordedRequest otherFirst = await other.Requests.NextAsync().OrHang("a request");
        RecordedRequest otherSecond = await other.Requests.NextAsync().OrHang("a request");
        otherSession.SnapshotComplete(ProducerOf(otherFirst), otherFirst.RequestId);
        otherSession.SnapshotComplete(ProducerOf(otherSecond), otherSecond.RequestId);
        await other.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await other.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");
        var otherHeld = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        other.Requests.OnSend = (_, _) => otherHeld.Task;
        Task<EventRecoveryReply> otherInFlight = other.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        RecordedRequest otherEvent = await other.Requests.NextForAsync(Harness.Live).OrHang("the event request");
        await other.Actor.Barrier().OrHang("the event request handled");

        var otherEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var otherRelease = new ManualResetEventSlim(false);
        other.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed)
            {
                otherEntered.TrySetResult();
                otherRelease.Wait(cancellation);
            }
        };
        long otherNow = other.Now();
        otherSession.Processed(Harness.Pre, otherNow, Stamp.Of(otherNow), 0);
        await otherEntered.Task.OrHang("the actor held");
        Task<EventRecoveryReply> otherQueued;
        try
        {
            otherQueued = other.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
            other.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.Closing)
                {
                    // on the actor's thread only: the worker whose call ends now reads the clock too
                    failing.FailNextOnCurrentThread();
                }
            };
            Task<bool> otherClose = other.Actor.Close();
            otherHeld.SetResult(new RequestOutcome.Accepted(null));
            otherRelease.Set();
            Assert.True(await otherClose.OrHang("the close"));
        }
        finally
        {
            otherHeld.TrySetResult(new RequestOutcome.Accepted(null));
            otherRelease.Set();
        }

        Assert.False(other.Actor.Running());
        var otherQueuedReply = Assert.IsType<EventRecoveryReply.Refused>(
            await otherQueued.OrHang("the queued reply"));
        Assert.Equal("the recovery actor is closed", otherQueuedReply.Reason);
        var otherInFlightReply = Assert.IsType<EventRecoveryReply.Failed>(
            await otherInFlight.OrHang("the in-flight reply"));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, otherInFlightReply.Reason);
        Assert.Equal(
            EventRecoveryStatus.State.Failed,
            other.Actor.RecoveryStatus(otherEvent.RequestId)!.StateValue);
        Assert.Equal(1, other.Actor.Counters().FactsFailed());
        Assert.Contains(
            other.Log.Lines,
            line => line.StartsWith("ERROR The recovery actor failed on Closing", StringComparison.Ordinal));
        Assert.Equal(0, otherClock.ArmedTimers());
    }

    /// <summary>
    /// The first step of the machine's end throws: the steps after it still answer the caller whose event recovery is
    /// queued and the one whose is in flight.
    /// </summary>
    [Fact]
    public async Task AStepOfTheMachinesEndThatThrowsStillAnswersEveryCaller()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        var answer = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => answer.Task;
        Task<EventRecoveryReply> inFlight = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        RecordedRequest request = await harness.Requests.NextForAsync(Harness.Live).OrHang("the event request");
        harness.Actor.BeforeMachineClose = () => throw new InvalidOperationException("a step that fails");
        using var release = await HoldAsync(harness, session);
        Task<EventRecoveryReply> queued;
        try
        {
            queued = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
            Task<bool> close = harness.Actor.Close();
            answer.SetResult(new RequestOutcome.Accepted(null));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            answer.TrySetResult(new RequestOutcome.Accepted(null));
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        var refused = Assert.IsType<EventRecoveryReply.Refused>(await queued.OrHang("the queued reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
        var failed = Assert.IsType<EventRecoveryReply.Failed>(await inFlight.OrHang("the in-flight reply"));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, failed.Reason);
        Assert.Equal(
            EventRecoveryStatus.State.Failed,
            harness.Actor.RecoveryStatus(request.RequestId)!.StateValue);
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
    }

    /// <summary>
    /// The API's yes is queued as the close comes: the actor still hands the caller the request's id, and the recovery,
    /// whose snapshot can no longer complete, ends as failed.
    /// </summary>
    [Fact]
    public async Task AnAcceptedEventRecoveryQueuedAtTheCloseStillTellsItsRequestsId()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        var answer = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => answer.Task;
        Task<EventRecoveryReply> asked = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        RecordedRequest request = await harness.Requests.NextForAsync(Harness.Live).OrHang("the event request");
        using var release = await HoldAsync(harness, session);
        try
        {
            answer.SetResult(new RequestOutcome.Accepted(null));
            await Task.Run(
                () => SpinWait.SpinUntil(() => harness.Actor.TrackedTasks() == 0),
                TestContext.Current.CancellationToken).OrHang("the answer queued");
            Task<bool> close = harness.Actor.Close();
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            answer.TrySetResult(new RequestOutcome.Accepted(null));
            release.Set();
        }

        var accepted = Assert.IsType<EventRecoveryReply.Accepted>(await asked.OrHang("the reply"));
        Assert.Equal(request.RequestId, accepted.RequestId);
        Assert.Equal(
            EventRecoveryStatus.State.Failed,
            harness.Actor.RecoveryStatus(request.RequestId)!.StateValue);
    }

    /// <summary>
    /// A failure outside any fact ends the loop, with an unsubscribed alive queued: the actor finishes as at a close,
    /// so the point published past the last subscribed alive goes back to it.
    /// </summary>
    [Fact]
    public async Task ALoopEndedByAFailureStillHandlesWhatIsQueued()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        await harness.BothUpAsync(session);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        harness.Actor.BeforeSamplePoll = () =>
        {
            harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), false);
            throw new InvalidOperationException("a loop that fails");
        };
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the loop ended");

        Assert.Equal("System.InvalidOperationException: a loop that fails", harness.Actor.EndedBy());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
        Assert.True(await harness.Actor.Close().OrHang("the close"));
    }

    /// <summary>The close comes once the actor has begun to handle the ask: nothing goes out, so it is refused too.</summary>
    [Fact]
    public async Task AnEventRecoveryHandledAsTheCloseComesIsRefusedNotFailed()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        var closeStarted = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.RecoverEvent)
            {
                closeStarted.TrySetResult(harness.Actor.Close());
            }
        };
        Task<EventRecoveryReply> asked = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        Task<bool> close = await closeStarted.Task.OrHang("the close begun");
        Assert.True(await close.OrHang("the close"));

        var refused = Assert.IsType<EventRecoveryReply.Refused>(await asked.OrHang("the reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
        Assert.Equal(1, harness.Actor.Counters().EventRequested());
        Assert.DoesNotContain(harness.Requests.Recorded, request => request.Call is IOutbox.Call.Event);
    }

    /// <summary>
    /// An event recovery waits for the session's lost channel, whose new queue is reported as the close comes: the
    /// actor handles the report with its workers stopped, so the request never goes out and its caller hears a refusal.
    /// </summary>
    [Fact]
    public async Task AnEventRecoveryWhoseChannelComesBackAtTheCloseIsRefusedNotFailed()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        session.ChannelLost();
        Task<EventRecoveryReply> waiting = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        await harness.Actor.Barrier().OrHang("the event recovery waits for the channel");
        Assert.False(waiting.IsCompleted);

        bool reopened = false;
        using var release = await HoldAsync(harness, session);
        try
        {
            harness.Actor.BeforeHandle = fact => reopened |= fact is Fact.ChannelReopened;
            session.ChannelReopened();
            Task<bool> close = harness.Actor.Close();
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.True(reopened);
        var refused = Assert.IsType<EventRecoveryReply.Refused>(await waiting.OrHang("the reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
        Assert.Equal(1, harness.Actor.Counters().EventRequested());
        Assert.DoesNotContain(harness.Requests.Recorded, request => request.Call is IOutbox.Call.Event);
    }

    [Fact]
    public async Task AnUnsubscribedAliveOfTheEnabledTimeLeftAfterADisableAndEnableTakesThePointBack()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, true);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        harness.Actor.Alive(Harness.Live, lastSubscribed, Stamp.Of(lastSubscribed), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(ProducerOf(first), first.RequestId);
        session.SnapshotComplete(ProducerOf(second), second.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        long oldChanges = harness.Producers.StateChanges();
        long heldMark = lastSubscribed - 5_000;
        using var release = await HoldAsync(harness, session);
        try
        {
            harness.Producers.SetProducerState(Harness.Pre, false);
            harness.Producers.SetProducerState(Harness.Pre, true);
            long now = harness.Now();
            // it came while the producer was enabled, and the disable and the enable came before it was delivered
            harness.Actor.Alive(Harness.Pre, heldMark, heldMark, Stamp.Of(now), false, oldChanges);
            // a subscribed alive of the enabled time starts the slot again and keeps the held one
            harness.Actor.Alive(Harness.Pre, now, now, Stamp.Of(now), true);
            harness.Actor.FinishWait = TimeSpan.Zero;
            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(heldMark), held.GetTimestampForRecovery());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateSampleStillQueuedWhenASessionClosesAfterClosingIsReadBeforeItsLaneGoes(bool withOtherSession)
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };

        clock.Advance(TimeSpan.FromSeconds(1));
        using var release = await HoldAsync(harness, one);
        long now = harness.Now();
        long lateGenerated = now - 25_000;
        long otherGenerated = now - 100;
        var handled = new List<long>();
        try
        {
            foreach (RecordedRequest recovery in recoveries)
            {
                one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
                two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            }

            harness.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.Processed processed && processed.Session == 2)
                {
                    lock (handled)
                    {
                        handled.Add(processed.GeneratedAt);
                    }
                }
                else if (fact is Fact.Closing)
                {
                    one.Processed(Harness.Pre, lateGenerated, Stamp.Of(now), 0);
                    if (withOtherSession)
                    {
                        two.Processed(Harness.Pre, otherGenerated, Stamp.Of(now), 0);
                    }
                }
            };
            harness.Actor.Closing();
            one.Closed();
            release.Set();
            await harness.Actor.Barrier().OrHang("the facts handled");
        }
        finally
        {
            release.Set();
        }

        DateTimeOffset? point = harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery();
        Assert.True(
            point <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            $"the late sample read before the closure takes the point back: point {point}, taken {taken}");
        if (withOtherSession)
        {
            Assert.Equal(new[] { otherGenerated }, handled);
        }
        else
        {
            Assert.Empty(handled);
        }
    }

    [Fact]
    public async Task ALateSampleSetAsideByAnotherSessionsClosureIsReadBeforeItsOwnClosure()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };

        clock.Advance(TimeSpan.FromSeconds(1));
        using var release = await HoldAsync(harness, one);
        long now = harness.Now();
        long lateGenerated = now - 25_000;
        long onTimeGenerated = now - 100;
        try
        {
            foreach (RecordedRequest recovery in recoveries)
            {
                one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
                two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            }

            harness.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.Closing)
                {
                    one.Processed(Harness.Pre, lateGenerated, Stamp.Of(now), 0);
                    two.Processed(Harness.Pre, onTimeGenerated, Stamp.Of(now), 0);
                }
            };
            harness.Actor.Closing();
            two.Closed();
            one.Closed();
            release.Set();
            await harness.Actor.Barrier().OrHang("the facts handled");
        }
        finally
        {
            release.Set();
        }

        DateTimeOffset? point = harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery();
        Assert.True(
            point <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            $"the sample set aside and read at its own closure takes the point back: point {point}, taken {taken}");
    }

    [Fact]
    public async Task ASampleTakenAsTheCloseCameTakesThePointBackToWhereItsLaneHeldFrom()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };

        clock.Advance(TimeSpan.FromSeconds(1));
        using var release = await HoldAsync(harness, one);
        long now = harness.Now();
        long lateGenerated = now - 25_000;
        var closeStarted = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int posted = 1;
        int closing = 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.SnapshotComplete && Interlocked.Exchange(ref posted, 0) == 1)
            {
                // taken before the completion moves the checkpoint on, so the sample's start is the old one
                one.Processed(Harness.Pre, lateGenerated, Stamp.Of(now), 0);
                harness.Actor.BeforeSamplePoll = () =>
                {
                    if (Interlocked.Exchange(ref closing, 0) == 1)
                    {
                        closeStarted.TrySetResult(harness.Actor.Close());
                    }
                };
            }
        };
        try
        {
            foreach (RecordedRequest recovery in recoveries)
            {
                one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
                two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            }

            release.Set();
            Task<bool> close = await closeStarted.Task.OrHang("the close begun");
            Assert.True(await close.OrHang("the actor ended"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        DateTimeOffset? point = harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery();
        Assert.True(
            point <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            $"the sample taken as the close came takes the point back: point {point}, taken {taken}");
    }

    [Fact]
    public async Task AClockFailureWhileWaitingForAPostAtTheCloseStillTakesThePointsBack()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        await harness.BothUpAsync(session);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        harness.Actor.FinishWait = TimeSpan.FromMilliseconds(100);
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var offer = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeEssentialOffer = () =>
        {
            if (Thread.CurrentThread.Name == "poster")
            {
                looked.TrySetResult();
                offer.Wait(cancellation);
            }
        };
        var poster = new Thread(() => session.ChannelLost()) { Name = "poster", IsBackground = true };
        poster.Start();
        try
        {
            await looked.Task.OrHang("the post looked at the close");
            Task<bool> close = harness.Actor.Close();
            await harness.Actor.PostsAwaitedAsync().OrHang("the actor waited for the post");
            clock.ThrowOnceOnGetUtcNow();
            clock.Advance(TimeSpan.FromMilliseconds(150));
            harness.Actor.Wake();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            offer.Set();
            poster.Join();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith(
                "ERROR The recovery actor failed on the essential facts at the close",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADiscardAtTheCloseThatFailsStillLeavesTheAlivesToTakeThePointBack()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        await harness.BothUpAsync(session);
        RecordedRequest pre = Assert.Single(
            harness.Requests.Recorded, request => ProducerOf(request) == Harness.Pre);
        long later = lastSubscribed + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        ProducerView live = harness.Producers.GetProducer(Harness.Live)!;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), live.GetTimestampForRecovery());

        using var release = await HoldAsync(harness, session);
        long mark = lastSubscribed - 5_000;
        try
        {
            session.RecoveryDiscarded(Harness.Pre, pre.RequestId);
            harness.Actor.Alive(Harness.Live, mark, mark, Stamp.Of(lastSubscribed), false);
            harness.Actor.FinishWait = TimeSpan.Zero;
            harness.Log.OnLine = line =>
            {
                if (line.Contains("was discarded as the feed closed", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("a logger bug");
                }
            };
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(mark), live.GetTimestampForRecovery());
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith(
                "ERROR The recovery actor failed on the discards left at the close",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAliveAtTheCloseFailingOnTheClockStillLeavesTheLossToTakeThePointBack()
    {
        var clock = new HarnessClock(false);
        var failing = new FailingTimeProvider(clock);
        long interval = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        RecoverySettings settings = UntickedSettings() with { InitialSnapshotInterval = TimeSpan.FromMinutes(1) };
        await using var harness = new ActorHarness(settings, clock: failing);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        await harness.BothUpAsync(session);
        RecordedRequest pre = Assert.Single(
            harness.Requests.Recorded, request => ProducerOf(request) == Harness.Pre);
        // taken in the millisecond of the completions: the lanes may still hold from before them
        session.Processed(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        ProducerView preView = harness.Producers.GetProducer(Harness.Pre)!;
        ProducerView liveView = harness.Producers.GetProducer(Harness.Live)!;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), preView.GetTimestampForRecovery());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), liveView.GetTimestampForRecovery());

        using var release = await HoldAsync(harness, session);
        try
        {
            session.RecoveryDiscarded(Harness.Pre, pre.RequestId);
            session.ChannelLost();
            harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
            harness.Actor.FinishWait = TimeSpan.Zero;
            harness.Log.OnLine = line =>
            {
                if (line.Contains("was discarded as the feed closed", StringComparison.Ordinal))
                {
                    failing.FailNextOnCurrentThread();
                }
            };
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed - interval),
            liveView.GetTimestampForRecovery());
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith(
                "ERROR The recovery actor failed on the alives left at the close",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAliveAtTheCloseGatheredBeforeTheClockFailsStillTakesThePointBack()
    {
        var clock = new HarnessClock(false);
        var failing = new FailingTimeProvider(clock);
        long interval = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        long behind = (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
        RecoverySettings settings = UntickedSettings() with { InitialSnapshotInterval = TimeSpan.FromMinutes(1) };
        await using var harness = new ActorHarness(settings, clock: failing);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        await harness.BothUpAsync(session);
        RecordedRequest pre = Assert.Single(
            harness.Requests.Recorded, request => ProducerOf(request) == Harness.Pre);
        session.Processed(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        ProducerView preView = harness.Producers.GetProducer(Harness.Pre)!;
        ProducerView liveView = harness.Producers.GetProducer(Harness.Live)!;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), preView.GetTimestampForRecovery());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), liveView.GetTimestampForRecovery());

        using var release = await HoldAsync(harness, session);
        long now = harness.Now();
        long liveMark = now - behind - 5_000;
        long preMark = now - behind - 10_000;
        try
        {
            session.RecoveryDiscarded(Harness.Pre, pre.RequestId);
            harness.Actor.Alive(Harness.Pre, preMark, Stamp.Of(now), false);
            harness.Actor.Alive(Harness.Live, liveMark, Stamp.Of(now), false);
            harness.Actor.FinishWait = TimeSpan.Zero;
            harness.Log.OnLine = line =>
            {
                if (line.Contains("was discarded as the feed closed", StringComparison.Ordinal))
                {
                    // one alive reads the clock twice, as the latest and as the lowest: the third read is the
                    // first for the other producer's
                    failing.FailAfterOnCurrentThread(2);
                }
            };
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        // the producer whose alive was gathered goes back to its mark, the other one only as far as it does without
        // its alive; the actor walks the producers in no fixed order
        (long Pre, long Live) points = (
            preView.GetTimestampForRecovery()!.Value.ToUnixTimeMilliseconds(),
            liveView.GetTimestampForRecovery()!.Value.ToUnixTimeMilliseconds());
        Assert.Contains(points, new[] { (preMark, lastSubscribed), (lastSubscribed - interval, liveMark) });
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith(
                "ERROR The recovery actor failed on the alives left at the close",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePointsTakenBackAtTheCloseFailingOnTheirLogStillEndTheClose()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        await harness.BothUpAsync(session);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        using var release = await HoldAsync(harness, session);
        Task<EventRecoveryReply> queued;
        try
        {
            queued = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
            session.ChannelLost();
            harness.Actor.FinishWait = TimeSpan.Zero;
            harness.Log.OnLine = line =>
            {
                if (line.StartsWith(
                        "WARN The recovery actor closed with facts it could not handle",
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("a logger bug");
                }
            };
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        // the machine's end, which comes after the points
        var refused = Assert.IsType<EventRecoveryReply.Refused>(await queued.OrHang("the queued reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith(
                "ERROR The recovery actor failed on the points taken back at the close",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASampleReadAtTheCloseFailingOnTheClockStillHandlesTheEssentialFacts()
    {
        var clock = new HarnessClock(false);
        var failing = new FailingTimeProvider(clock);
        await using var harness = new ActorHarness(UntickedSettings(), clock: failing);
        ISessionFacts session = harness.Open(1, MessageInterest.PrematchMessagesOnly, true);
        harness.StartUp();
        bool closedHandled = false;
        using var release = await HoldAsync(harness, session);
        try
        {
            long now = harness.Now();
            session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            session.Closed();
            harness.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.Closing)
                {
                    // the closing reads the clock once; the sample read after it is the next
                    failing.FailAfterOnCurrentThread(1);
                }
                else if (fact is Fact.Closed)
                {
                    closedHandled = true;
                }
            };
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.True(closedHandled, "the essential fact queued was handled");
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith("ERROR The recovery actor failed on Processed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TakeBackPassesTheEarliestReceiptOfTheAlivesLeft()
    {
        var clock = new HarnessClock(false);
        long interval = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        long behind = (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
        RecoverySettings settings = UntickedSettings() with { InitialSnapshotInterval = TimeSpan.FromMinutes(1) };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.PrematchMessagesOnly, true);
        harness.StartUp();
        clock.Advance(TimeSpan.FromSeconds(5));
        long moved = harness.Now() - 30_000;
        session.Processed(Harness.Pre, moved, Stamp.Of(harness.Now()), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        Assert.NotNull(held.GetTimestampForRecovery());

        using var release = await HoldAsync(harness, session);
        long t0;
        try
        {
            harness.Producers.SetProducerState(Harness.Pre, false);
            long disabledChanges = harness.Producers.StateChanges();
            harness.Producers.SetProducerState(Harness.Pre, true);
            long enabledChanges = harness.Producers.StateChanges();
            clock.Advance(TimeSpan.FromMilliseconds(100));
            t0 = harness.Now();
            clock.Advance(TimeSpan.FromMilliseconds(100));
            long t1 = harness.Now();
            // the counting alive first, so the slot starts again before the disabled-time one joins it
            harness.Actor.Alive(Harness.Pre, t1 - behind, t1 - behind, Stamp.Of(t1), true, enabledChanges);
            harness.Actor.Alive(Harness.Pre, t0 - behind, t0 - behind, Stamp.Of(t0), true, disabledChanges);
            harness.Actor.FinishWait = TimeSpan.Zero;
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(t0 - behind - interval),
            held.GetTimestampForRecovery());
    }

    private static long Nanos(TimeSpan span) => span.Ticks * 100;

    private static RecoverySettings Settings()
        => Harness.Settings() with { Tick = TimeSpan.FromMilliseconds(10) };

    private static RecoverySettings UntickedSettings()
        => Settings() with { Tick = TimeSpan.FromHours(1) };

    private static long ProducerOf(RecordedRequest request)
        => request.Producer == "pre" ? Harness.Pre : Harness.Live;

    private static IOutbox Work(RecoveryActor actor)
        => (IOutbox)typeof(RecoveryActor)
            .GetField("_work", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(actor)!;

    private static int WaitingResets(RecoveryActor actor)
        => ((System.Collections.ICollection)typeof(RecoveryActor)
            .GetField("_waitingResets", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(actor)!).Count;

    private static int Transports(RecoveryActor actor)
        => ((System.Collections.ICollection)typeof(RecoveryActor)
            .GetField("_transports", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(actor)!).Count;

    private static int Noted(RecoveryActor actor, string field)
        => ((System.Collections.ICollection)typeof(RecoveryActor)
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(actor)!).Count;

    private static int AliveSlots(RecoveryActor actor)
        => ((System.Collections.ICollection)typeof(RecoveryActor)
            .GetField("_alives", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(actor)!).Count;

    private static bool OfNoProducer(Fact fact)
        => fact is Fact.Processed message && message.ProducerId == NoProducer;

    private static async Task<ManualResetEventSlim> HoldAsync(ActorHarness harness, ISessionFacts session)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        int once = 1;
        Action<Fact> previous = harness.Actor.BeforeHandle;
        harness.Actor.BeforeHandle = fact =>
        {
            previous(fact);
            if (OfNoProducer(fact) && Interlocked.Exchange(ref once, 0) == 1)
            {
                held.TrySetResult();
                release.Wait(cancellation);
            }
        };
        session.Processed(NoProducer, 1, Stamp.Of(1), 0);
        await held.Task.OrHang("the actor held");
        return release;
    }

    private static void AlivesOfBoth(ActorHarness harness)
    {
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
    }

    private static async Task<long> SessionTwosQueueLostAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts one, ISessionFacts two)
    {
        harness.StartUp();
        AlivesOfBoth(harness);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        foreach (RecordedRequest request in new[] { first, second })
        {
            one.SnapshotComplete(request.ProducerId, request.RequestId);
            two.SnapshotComplete(request.ProducerId, request.RequestId);
        }

        await harness.Actor.Barrier().OrHang("the completions handled");
        clock.Advance(TimeSpan.FromSeconds(5));
        long taken = harness.Now();
        one.Processed(Harness.Pre, taken, Stamp.Of(taken), 0);
        two.Processed(Harness.Pre, taken, Stamp.Of(taken), 0);
        await harness.Actor.Barrier().OrHang("the messages handled");
        clock.Advance(TimeSpan.FromSeconds(1));
        AlivesOfBoth(harness);
        clock.Advance(TimeSpan.FromSeconds(1));
        two.ChannelLost();
        two.ChannelReopened();
        return taken;
    }

    private static async Task<long> CheckpointPastTheLastTakeAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts one, ISessionFacts two)
    {
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        clock.Advance(TimeSpan.FromSeconds(1));
        foreach (RecordedRequest recovery in new[] { r1, r2 })
        {
            one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
        }

        await harness.Actor.Barrier().OrHang("the completions handled");
        Assert.True(
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery()
                > DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "the point once the completion moved session 1's checkpoint on");
        return taken;
    }

    private static async Task<DateTimeOffset?> RunAliveAtCloseAsync(bool left, int variant)
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = UntickedSettings() with { InitialSnapshotInterval = TimeSpan.FromMinutes(1) };
        await using var harness = new ActorHarness(settings, clock: clock);
        long behind = (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
        long start = harness.Now();
        if (variant == 1)
        {
            // no alive handled yet: the alive at the close is the producer's first
            ISessionFacts session = harness.Open(1, MessageInterest.PrematchMessagesOnly, true);
            harness.StartUp();
            clock.Advance(TimeSpan.FromSeconds(5));
            long moved = harness.Now() - 30_000;
            session.Processed(Harness.Pre, moved, Stamp.Of(harness.Now()), 0);
            await harness.Actor.Barrier().OrHang("the message processed");
        }
        else
        {
            ISessionFacts session = harness.Open(1, MessageInterest.PrematchMessagesOnly, true);
            harness.StartUp();
            harness.Actor.Alive(Harness.Pre, start - behind, Stamp.Of(start), false);
            RecordedRequest request = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the first recovery");
            session.SnapshotComplete(Harness.Pre, request.RequestId);
            await harness.Actor.Barrier().OrHang("the recovery completed");
            clock.Advance(TimeSpan.FromSeconds(5));
            long moved = harness.Now() - behind - 3_000;
            session.Processed(Harness.Pre, moved, Stamp.Of(harness.Now()), 0);
            await harness.Actor.Barrier().OrHang("the message processed");
        }

        return await FinishAliveAtCloseAsync(harness, clock, left, behind, variant);
    }

    private static async Task<DateTimeOffset?> FinishAliveAtCloseAsync(
        ActorHarness harness, HarnessClock clock, bool left, long behind, int variant)
    {
        ISessionFacts session = harness.Open(2, MessageInterest.PrematchMessagesOnly, true);
        using var release = await HoldAsync(harness, session);
        try
        {
            if (left)
            {
                harness.Actor.FinishWait = TimeSpan.Zero;
            }

            long now = harness.Now();
            if (variant == 2)
            {
                harness.Actor.Alive(Harness.Pre, now - behind - 5_000, Stamp.Of(now), true);
                harness.Actor.Alive(Harness.Pre, now - behind - 2_000, Stamp.Of(now), true);
            }
            else
            {
                harness.Actor.Alive(Harness.Pre, now - behind - 5_000, Stamp.Of(now), false);
            }

            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        return harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery();
    }

    private static async Task<(bool Handled, DateTimeOffset? Point)> RunPostAtCloseAsync(string which, bool timeUp)
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        harness.Actor.Alive(Harness.Live, lastSubscribed, Stamp.Of(lastSubscribed), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(ProducerOf(first), first.RequestId);
        session.SnapshotComplete(ProducerOf(second), second.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        if (timeUp)
        {
            harness.Actor.FinishWait = TimeSpan.FromMilliseconds(100);
        }

        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var offer = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        // the poster's thread only: a late answer of the API posts on a tracked task, which the close waits for
        harness.Actor.BeforeEssentialOffer = () =>
        {
            if (Thread.CurrentThread.Name == "poster")
            {
                looked.TrySetResult();
                offer.Wait(cancellation);
            }
        };
        var poster = new Thread(() =>
        {
            switch (which)
            {
                case "channel":
                    session.ChannelLost();
                    break;
                case "closed":
                    session.Closed();
                    break;
                default:
                    harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), false);
                    break;
            }
        })
        {
            Name = "poster",
            IsBackground = true
        };
        poster.Start();
        await looked.Task.OrHang("the post looked at the close");
        bool handled = false;
        harness.Actor.BeforeHandle = fact =>
        {
            if ((which == "channel" && fact is Fact.ChannelLost)
                || (which == "closed" && fact is Fact.Closed)
                || (which == "alive" && fact is Fact.Alives))
            {
                handled = true;
            }
        };
        Task<bool> close;
        try
        {
            close = harness.Actor.Close();
            await harness.Actor.PostsAwaitedAsync().OrHang("the actor waited for the post");
            if (timeUp)
            {
                clock.Advance(TimeSpan.FromMilliseconds(150));
                harness.Actor.Wake();
            }
            else
            {
                offer.Set();
            }

            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            offer.Set();
            poster.Join();
        }

        Assert.False(harness.Actor.Running());
        return (handled, held.GetTimestampForRecovery());
    }

    private static async Task<(bool Result, bool Handled, DateTimeOffset? Point)> RunDeadlineAsync(
        TimeSpan? left, TimeSpan advance, bool secondClose)
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        harness.Actor.Alive(Harness.Live, lastSubscribed, Stamp.Of(lastSubscribed), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(ProducerOf(first), first.RequestId);
        session.SnapshotComplete(ProducerOf(second), second.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        using var release = await HoldAsync(harness, session);
        bool handled = false;
        bool result;
        try
        {
            harness.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.Alives)
                {
                    handled = true;
                }
            };
            harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), false);
            long deadline = left == null
                ? harness.FeedClock.MonoNanos() - Nanos(TimeSpan.FromMilliseconds(50))
                : harness.FeedClock.MonoNanos() + Nanos(left.Value);
            Task<bool> close = harness.Actor.Close(deadline);
            Task<bool>? secondCloseTask = secondClose
                ? harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)))
                : null;
            if (advance > TimeSpan.Zero)
            {
                clock.Advance(advance);
            }

            release.Set();
            result = await close.OrHang("the close");
            if (secondCloseTask != null)
            {
                Assert.True(await secondCloseTask.OrHang("the second close"));
            }
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(0, clock.ArmedTimers());
        Assert.False(harness.Actor.Running());
        return (result, handled, held.GetTimestampForRecovery());
    }
}
