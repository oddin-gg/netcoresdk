using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class RecoveryActorTest
{
    private const long NoProducer = 99;

    public enum AtTheClose
    {
        Handled,
        HandledThenSessionClosed,
        Left
    }

    [Fact]
    public async Task ACloseBetweenTheStartAndItsThreadLeavesNothingToBePublishedAfterItReturns()
    {
        // with an initial snapshot interval the start would publish a point of its own
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(
            WithInactivity(Harness.Settings().MaxInactivity, TimeSpan.FromMinutes(30)), clock: clock);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        var closedOnActor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeMachineClose = () => closedOnActor.TrySetResult();
        harness.Open(1, MessageInterest.AllMessages);
        Task<bool>? close = null;
        harness.Actor.BeforeThreadStart = () => { close = harness.Actor.Close(); };
        harness.Actor.Start();
        Assert.True(await close!.OrHang("the close"));
        Assert.False(harness.Actor.Running());
        Assert.Null(held.GetTimestampForRecovery());

        await closedOnActor.Task.OrHang("the machine closed on the actor");
        Assert.Null(held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ACloseBetweenTheStartAndItsThreadLeavesTheMachineToTheThreadToCloseOnce()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        var closedBy = new List<string?>();
        var closedOnActor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeMachineClose = () =>
        {
            string? thread = Thread.CurrentThread.Name;
            lock (closedBy)
            {
                closedBy.Add(thread);
            }

            if (thread == "oddsfeed-recovery")
            {
                closedOnActor.TrySetResult();
            }
        };
        harness.Open(1, MessageInterest.AllMessages);
        // the close comes once the start has begun, before the thread it starts runs
        Task<bool>? close = null;
        harness.Actor.BeforeThreadStart = () => { close = harness.Actor.Close(); };
        harness.Actor.Start();
        Assert.True(await close!.OrHang("the close"));
        Assert.True(harness.Actor.CloseBegun());
        Assert.False(harness.Actor.Running());

        await closedOnActor.Task.OrHang("the machine closed on the actor");
        Assert.Equal("oddsfeed-recovery", Assert.Single(closedBy));
    }

    [Fact]
    public async Task ACloseIsNoFailureOfTheThreadWhetherItRanOrNot()
    {
        var clock = new HarnessClock(false);
        await using var never = new ActorHarness(Settings(), clock: clock);
        Assert.True(await never.Actor.Close().OrHang("the close"));
        Assert.Null(never.Actor.EndedBy());

        var other = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: other);
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        Assert.Null(harness.Actor.EndedBy());
        Assert.True(await harness.Actor.Close().OrHang("the close"));
        Assert.False(harness.Actor.Running());
        Assert.Null(harness.Actor.EndedBy());
    }

    [Fact]
    public async Task ACloseWhoseDeadlineHasPassedLeavesWhatIsQueuedToTheFallback()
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
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));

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
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await entered.Task.OrHang("the actor held");
        try
        {
            session.ChannelReopened();
            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos());
            Assert.False(close.IsCompleted, "the close waits for the actor");
            await clock.WaitForArmedTimerAsync().OrHang("the close timer");
            clock.Advance(TimeSpan.FromMilliseconds(250));
            Assert.False(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            await harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)))
                .OrHang("the actor ended"));

        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ACloseWhoseDeadlineHasPassedReturnsOnceThePointsAreTakenBack()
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
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));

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
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await entered.Task.OrHang("the actor held");
        try
        {
            session.ChannelReopened();
            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos());
            Assert.False(close.IsCompleted, "the close waits for the actor");
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        // read at once, as a client persisting it after close() does
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ACloseWithADeadlineWaitsForTheActorUntilThenAndNoLonger()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.ChannelLost)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        session.ChannelLost();
        await entered.Task.OrHang("the actor held");
        try
        {
            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromMilliseconds(300)));
            Assert.False(close.IsCompleted, "the close waits for the actor");
            await clock.WaitForArmedTimerAsync().OrHang("the close timer");
            clock.Advance(TimeSpan.FromMilliseconds(299));
            Assert.Equal(1, clock.ArmedTimers());
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.False(await close.OrHang("the close with a deadline of 300 ms"));
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            await harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)))
                .OrHang("the close once let go"));
    }

    [Fact]
    public Task ADiscardLeftQueuedWhenTheTimeToFinishRunsOutTakesThePointBackToWhereItsRecoveryBegan()
        => DiscardLeftAtTheCloseAsync(false);

    [Fact]
    public Task ADiscardWhosePostIsUnderWayWhenTheTimeToFinishRunsOutTakesThePointBackToWhereItsRecoveryBegan()
        => DiscardLeftAtTheCloseAsync(true);

    private static async Task DiscardLeftAtTheCloseAsync(bool postUnderWay)
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts high = harness.Open(1, MessageInterest.HighPriorityMessages, true);
        ISessionFacts low = harness.Open(2, MessageInterest.LowPriorityMessages, false);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        harness.Actor.Alive(Harness.Live, lastSubscribed, Stamp.Of(lastSubscribed), true);
        long recovered = 0;
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        foreach (RecordedRequest request in new[] { first, second })
        {
            Assert.Null(request.After);
            high.SnapshotComplete(request.ProducerId, request.RequestId);
            if (request.ProducerId == Harness.Pre)
            {
                recovered = request.RequestId;
            }
        }

        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));
        high.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        low.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        // while the low priority session is open its queue may still hold what the recovery sent, which keeps the
        // point at the recovery's start; it closes while the feed runs, and no longer counts, with a discard its
        // dispatcher admitted before still to come
        low.Closed();
        await harness.Actor.Barrier().OrHang("the messages processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        // no time for what is queued when the close comes; the actor is held in a fact until the close begins,
        // with the low priority session's discard of the completed recovery queued behind it
        harness.Actor.FinishWait = TimeSpan.Zero;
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
        high.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await entered.Task.OrHang("the actor held");
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var offer = new ManualResetEventSlim(false);
        HoldThePoster(harness, looked, offer);
        var poster = new Thread(() => low.RecoveryDiscarded(Harness.Pre, recovered))
        {
            Name = postUnderWay ? "poster" : "a poster not held",
            IsBackground = true
        };
        poster.Start();
        try
        {
            if (postUnderWay)
            {
                await looked.Task.OrHang("the post looked at the close");
            }
            else
            {
                poster.Join();
            }

            Task<bool> close = harness.Actor.Close();
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
            offer.Set();
            poster.Join();
        }

        Assert.False(harness.Actor.Running());
        Assert.Null(held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AFactLeftQueuedWhenTheTimeToFinishRunsOutTakesThePointBack()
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
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));

        // no time at all for what is queued when the close comes: a fact that, handled, would move
        // no point is left, so only the fallback can take the point back
        harness.Actor.FinishWait = TimeSpan.Zero;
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
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await entered.Task.OrHang("the actor held");
        try
        {
            session.ChannelReopened();
            Task<bool> close = harness.Actor.Close();
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AFactThatFailsAfterItMovedAPointStillPublishesIt()
    {
        var clock = new HarnessClock(false);
        var failing = new FailingTimeProvider(clock);
        // a tick an hour away: no later fact publishes the point in the failed one's place
        RecoverySettings hourly = Settings() with { Tick = TimeSpan.FromHours(1) };
        await using var harness = new ActorHarness(hourly, clock: failing);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, true);
        harness.StartUp();
        await harness.BothUpAsync(session);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        DateTimeOffset? recovered = held.GetTimestampForRecovery();
        Assert.NotNull(recovered);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        int once = 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed && Interlocked.Exchange(ref once, 0) == 1)
            {
                // the message moves the session's checkpoint; the machine's next look at the time fails
                failing.FailNextOnCurrentThread();
            }
        };
        // after the alives, and not in the producer's future
        long processed = harness.Now();
        session.Processed(Harness.Pre, processed, Stamp.Of(processed), 0);
        await harness.Actor.Barrier().OrHang("the message handled");

        Assert.True(DateTimeOffset.FromUnixTimeMilliseconds(processed) > recovered);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(processed), held.GetTimestampForRecovery());
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.True(harness.Actor.Running());
    }

    [Fact]
    public async Task AFactThatFailsIsCountedAndTheActorGoesOn()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        // the session, the start and the connection handled first; the bad fact is the alive, not a tick
        await harness.Actor.Barrier().OrHang("the start handled");
        int once = 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Alives && Interlocked.Exchange(ref once, 0) == 1)
            {
                throw new InvalidOperationException("a bad fact");
            }
        };
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Actor.Barrier().OrHang("the bad fact handled");
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.True(harness.Actor.Running());
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("the next fact's request");
        Assert.Equal("live", request.Producer);
    }

    [Fact]
    public async Task AFreshAliveBetweenTheFeedsClosingAndASessionsClosureKeepsWhereTheLaneTurnedQuietWasLateFrom()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await CheckpointPastTheLastTakeAsync(harness, clock, one, two);

        clock.Advance(TimeSpan.FromSeconds(25));
        harness.Actor.Closing();
        AlivesOfBoth(harness, clock);
        one.Closed();
        await harness.Actor.Barrier().OrHang("the actor handled the facts");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        Assert.True(
            held.GetTimestampForRecovery() <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "with the actor still running");
        Assert.True(
            await harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)))
                .OrHang("the actor ended"));
        Assert.True(
            held.GetTimestampForRecovery() <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "once it has closed");
    }

    [Theory]
    [InlineData(AtTheClose.Handled)]
    [InlineData(AtTheClose.HandledThenSessionClosed)]
    [InlineData(AtTheClose.Left)]
    public async Task AFreshAliveQueuedAtTheCloseKeepsWhereALaneTurnedQuietWasLateFrom(AtTheClose atTheClose)
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await CheckpointPastTheLastTakeAsync(harness, clock, one, two);

        clock.Advance(TimeSpan.FromSeconds(25));
        using var release = await HoldAsync(harness, one);
        try
        {
            if (atTheClose == AtTheClose.Left)
            {
                harness.Actor.FinishWait = TimeSpan.Zero;
            }

            AlivesOfBoth(harness, clock);
            if (atTheClose == AtTheClose.HandledThenSessionClosed)
            {
                one.Closed();
            }

            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the actor ended"));
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery()
                <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "no later than session 1's last take");
    }

    [Fact]
    public async Task AGapQueuedWhenTheCloseComesTakesThePointBackBeforeTheActorEnds()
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
        long processed = lastSubscribed + 100;
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, processed, Stamp.Of(processed), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(processed), held.GetTimestampForRecovery());

        // the actor held in a fact while an unsubscribed alive queues behind it and the close comes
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
        long later = processed + 1_000;
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await entered.Task.OrHang("the actor held");
        int requestsBefore = harness.Requests.Count;
        try
        {
            harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), false);
            Task<bool> close = harness.Actor.Close();
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
        Assert.Equal(requestsBefore, harness.Requests.Count);
    }

    [Fact]
    public async Task ALaneQuietAsTheCloseBeginsKeepsWhereItWasLateFromThoughItsSessionClosesFirst()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await CheckpointPastTheLastTakeAsync(harness, clock, one, two);
        clock.Advance(TimeSpan.FromSeconds(15));
        AlivesOfBoth(harness, clock);
        await harness.Actor.Barrier().OrHang("the alives handled");

        // no tick looks at the time: the lane turns quiet unseen
        clock.Advance(TimeSpan.FromSeconds(10));
        using var release = await HoldAsync(harness, one);
        try
        {
            one.Closed();
            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the actor ended"));
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery()
                <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "no later than session 1's last take");
    }

    [Theory]
    [InlineData("a message still queued")]
    [InlineData("a message taken as the closure came")]
    public Task ALateDeliveryOfASessionTheClosingFeedClosesTakesThePointBackBeforeItsLaneGoes(string where)
        => LateDeliveryOfAClosedSessionAsync(where);

    [Theory]
    [InlineData("an alive still queued")]
    [InlineData("an alive taken as the closure came")]
    public Task ALateAliveOfASessionTheClosingFeedClosesTakesThePointBackBeforeItsLaneGoes(string where)
        => LateDeliveryOfAClosedSessionAsync(where);

    private static async Task LateDeliveryOfAClosedSessionAsync(string where)
    {
        var clock = new HarnessClock(false);
        // one a turn: the delivery behind the fact the actor is held in waits for the turn after
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock, samplesPerTurn: 1);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };

        clock.Advance(TimeSpan.FromSeconds(1));
        using var release = await HoldAsync(harness, one);
        long now = harness.Now();
        if (where.StartsWith("an alive", StringComparison.Ordinal))
        {
            one.Alive(Harness.Pre, now - 25_000, Stamp.Of(now), true);
        }
        else
        {
            one.Processed(Harness.Pre, now - 25_000, Stamp.Of(now), 0);
        }

        bool deliveryHandled = false;
        harness.Actor.BeforeHandle = fact => deliveryHandled |= fact is Fact.Processed or Fact.SessionAlive;
        clock.Advance(TimeSpan.FromSeconds(1));
        foreach (RecordedRequest recovery in recoveries)
        {
            one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
        }

        // the actor closes once it has handled the closure, at its next look at the requests
        var closeStarted = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (where.EndsWith("still queued", StringComparison.Ordinal))
        {
            harness.Actor.Closing();
            one.Closed();
            harness.Actor.BeforeRequestPoll = () =>
            {
                closeStarted.TrySetResult(harness.Actor.Close());
            };
        }
        else
        {
            // the completions are handled first; the closing and the closure come as the delivery is taken
            int once = 1;
            harness.Actor.BeforeSamplePoll = () =>
            {
                if (Interlocked.Exchange(ref once, 0) == 1)
                {
                    harness.Actor.Closing();
                    one.Closed();
                    harness.Actor.BeforeRequestPoll = () =>
                    {
                        closeStarted.TrySetResult(harness.Actor.Close());
                    };
                }
            };
        }

        try
        {
            release.Set();
            Task<bool> close = await closeStarted.Task.OrHang("the close begun");
            Assert.True(await close.OrHang("the actor ended"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.False(deliveryHandled);
        Assert.True(
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery()
                <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "no later than where session 1's lane held from when it took the late delivery");
    }

    [Fact]
    public async Task ALateDeliveryReadAtTheCloseBeforeAFreshAliveTakesThePointBackThoughTheOffsetLapsed()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };

        // no alive meanwhile, and a replayed message of the lane's session: it is not quiet, and its offset has lapsed
        clock.Advance(TimeSpan.FromSeconds(25));
        long replayedAt = harness.Now();
        one.Processed(Harness.Pre, replayedAt, Stamp.Of(replayedAt), recoveries[0].RequestId);
        await harness.Actor.Barrier().OrHang("the replayed message handled");
        clock.Advance(TimeSpan.FromSeconds(1));
        using var release = await HoldAsync(harness, one);
        long now = harness.Now();
        long lateGenerated = now - 25_000;
        Stamp lateStamp = Stamp.Of(now);
        clock.Advance(TimeSpan.FromSeconds(1));
        foreach (RecordedRequest recovery in recoveries)
        {
            one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
        }

        // the completions are handled first; the late delivery, the fresh alive and the close come before it is taken
        var closeStarted = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int armed = 1;
        harness.Actor.BeforeRequestPoll = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                one.Processed(Harness.Pre, lateGenerated, lateStamp, 0);
                AlivesOfBoth(harness, clock);
                closeStarted.TrySetResult(harness.Actor.Close());
            }
        };
        try
        {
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
            $"no later than where session 1's lane held from when it took the late delivery: point {point}, taken {taken}");
    }

    [Theory]
    [InlineData("of the queue lost", false)]
    [InlineData("of the new queue", true)]
    public Task ALateDeliveryReadAtTheCloseCountsOnlyForTheQueueItCameFrom(string delivery, bool counts)
        => LateDeliveryReadAtTheCloseAsync(delivery, counts);

    [Fact]
    public Task ALateDeliveryOfARecoveryReadAtTheCloseDoesNotTakeThePointBack()
        => LateDeliveryReadAtTheCloseAsync("of the new queue, replayed by a recovery", false);

    private static async Task LateDeliveryReadAtTheCloseAsync(string delivery, bool counts)
    {
        var clock = new HarnessClock(false);
        // one a turn: the delivery behind the fact the actor is held in waits for the turn after
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock, samplesPerTurn: 1);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionOnesQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };

        clock.Advance(TimeSpan.FromSeconds(1));
        using var release = await HoldAsync(harness, one);
        long now = harness.Now();
        long generated = now - 25_000;
        long epoch = delivery == "of the queue lost" ? 1 : 2;
        // the two requests come in either order
        long requestId = delivery.EndsWith("by a recovery", StringComparison.Ordinal)
            ? Assert.Single(recoveries, recovery => recovery.ProducerId == Harness.Pre).RequestId
            : 0;
        one.Processed(Harness.Pre, generated, generated, Stamp.Of(now), epoch, requestId, now);
        bool deliveryHandled = false;
        harness.Actor.BeforeHandle = fact => deliveryHandled |= fact is Fact.Processed;
        clock.Advance(TimeSpan.FromSeconds(1));
        foreach (RecordedRequest recovery in recoveries)
        {
            one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
        }

        // the completions are handled first; the close comes before the delivery is taken
        var closeStarted = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int armed = 1;
        harness.Actor.BeforeRequestPoll = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                closeStarted.TrySetResult(harness.Actor.Close());
            }
        };
        try
        {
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
        Assert.NotNull(point);
        Assert.False(deliveryHandled);
        if (counts)
        {
            Assert.True(
                point.Value <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
                "a late live delivery of the new queue: where session 1's lane held from when it took it");
        }
        else
        {
            Assert.True(
                point.Value > DateTimeOffset.FromUnixTimeMilliseconds(taken),
                "no start of the lane: the point stays past the take");
        }
    }

    [Theory]
    [InlineData("a message taken as the close came")]
    [InlineData("a message the close came after the actor decided to handle")]
    [InlineData("a message still queued")]
    [InlineData("a message still queued, its session's closure after it")]
    [InlineData("an alive still queued")]
    public async Task ALateDeliveryReadAtTheCloseTakesThePointBackToWhereItsLaneHeldFrom(string where)
    {
        var clock = new HarnessClock(false);
        // one a turn: the delivery behind the fact the actor is held in waits for the turn after
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock, samplesPerTurn: 1);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest r1 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest r2 = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest[] recoveries = { r1, r2 };

        clock.Advance(TimeSpan.FromSeconds(1));
        using var release = await HoldAsync(harness, one);
        long now = harness.Now();
        long generated = now - 25_000;
        if (where.StartsWith("an alive", StringComparison.Ordinal))
        {
            one.Alive(Harness.Pre, generated, Stamp.Of(now), true);
        }
        else
        {
            one.Processed(Harness.Pre, generated, Stamp.Of(now), 0);
        }

        bool deliveryHandled = false;
        harness.Actor.BeforeHandle = fact => deliveryHandled |= fact is Fact.Processed or Fact.SessionAlive;
        clock.Advance(TimeSpan.FromSeconds(1));
        foreach (RecordedRequest recovery in recoveries)
        {
            one.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
            two.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
        }

        // the completions are handled first; the close comes before the take of the delivery, or as it is taken
        var closeStarted = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int once = 1;
        void CloseFromHook()
        {
            if (Interlocked.Exchange(ref once, 0) != 1)
            {
                return;
            }

            if (where.EndsWith("closure after it", StringComparison.Ordinal))
            {
                one.Closed();
            }

            closeStarted.TrySetResult(harness.Actor.Close());
        }

        if (where.Contains("still queued", StringComparison.Ordinal))
        {
            harness.Actor.BeforeRequestPoll = CloseFromHook;
        }
        else if (where.Contains("decided to handle", StringComparison.Ordinal))
        {
            harness.Actor.BeforeSampleHandled = CloseFromHook;
        }
        else
        {
            harness.Actor.BeforeSamplePoll = CloseFromHook;
        }

        try
        {
            release.Set();
            Task<bool> close = await closeStarted.Task.OrHang("the close begun");
            Assert.True(await close.OrHang("the actor ended"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(where.Contains("decided to handle", StringComparison.Ordinal), deliveryHandled);
        Assert.True(
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery()
                <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "no later than where session 1's lane held from when it took the late delivery");
    }

    [Fact]
    public async Task AListenerThatThrowsDoesNotStopTheActor()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        harness.Told.OnCause = _ => throw new InvalidOperationException("a listener bug");
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the request");
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("the request after the listener threw");
        Assert.Equal("live", second.Producer);
        Assert.Equal(0, harness.Actor.Counters().FactsFailed());
    }

    [Theory]
    [InlineData("channel, handled")]
    [InlineData("channel, left")]
    [InlineData("connection, handled")]
    [InlineData("connection, left")]
    public async Task ALossQueuedAtTheCloseTakesThePointBackToWhereItsGapWouldStart(string loss)
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await CheckpointPastTheLastTakeAsync(harness, clock, one, two);

        using var release = await HoldAsync(harness, one);
        try
        {
            if (loss.EndsWith("left", StringComparison.Ordinal))
            {
                harness.Actor.FinishWait = TimeSpan.Zero;
            }

            if (loss.StartsWith("channel", StringComparison.Ordinal))
            {
                one.ChannelLost();
            }
            else
            {
                harness.Actor.Down("lost");
            }

            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the actor ended"));
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery()
                <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "no later than where session 1's lane held from at its last take");
    }

    /// <summary>
    /// The time to finish runs out while the first of two queued facts is handled: the second is not handled, and its
    /// loss takes the point back all the same.
    /// </summary>
    [Fact]
    public async Task ALossBehindTheFactInWhichTheTimeToFinishRunsOutStillTakesThePointBack()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(UntickedSettings(), clock: clock);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, true);
        long taken = await CheckpointPastTheLastTakeAsync(harness, clock, one, two);

        bool firstHandled = false;
        bool lossHandled = false;
        using var release = await HoldAsync(harness, one);
        try
        {
            harness.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.ChannelReopened)
                {
                    firstHandled = true;
                    clock.Advance(TimeSpan.FromSeconds(3));
                }
                else if (fact is Fact.ChannelLost)
                {
                    lossHandled = true;
                }
            };
            two.ChannelReopened();
            one.ChannelLost();
            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)));
            release.Set();
            Assert.True(await close.OrHang("the actor ended"));
        }
        finally
        {
            release.Set();
        }

        Assert.True(firstHandled);
        Assert.False(lossHandled);
        Assert.True(
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery()
                <= DateTimeOffset.FromUnixTimeMilliseconds(taken),
            "no later than where session 1's lane held from at its last take");
    }

    [Fact]
    public async Task AResetTheClosingActorDecidesOnIsNotMade()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport();
        RecoverySettings settings = Settings() with { StaleWindow = TimeSpan.Zero };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        // the safety net's recoveries, whose answers come once the actor is held in a fact
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = async (_, _) =>
        {
            await answer.Task.ConfigureAwait(false);
            return new RequestOutcome.Accepted(null);
        };
        long later = harness.Now();
        session.Processed(Harness.Pre, later - 300_000, Stamp.Of(later + 1), 0);
        session.Processed(Harness.Pre, later - 300_000, Stamp.Of(later + 2), 0);
        await harness.Requests.NextAsync().OrHang("the net's request");
        await harness.Requests.NextAsync().OrHang("the net's request");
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
        session.Processed(Harness.Pre, later, Stamp.Of(later + 3), 0);
        await entered.Task.OrHang("the actor held");
        var answersPosted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int answers = 0;
        harness.Actor.BeforeEssentialOffer = () =>
        {
            if (Interlocked.Increment(ref answers) == 2)
            {
                answersPosted.TrySetResult();
            }
        };
        answer.SetResult();
        await answersPosted.Task.OrHang("both answers queued");

        // the close comes; the answers, handled as the actor ends, would have the channel replaced
        try
        {
            Task<bool> close = harness.Actor.Close();
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.False(harness.Actor.Running());
        // both answers handled: the reset came up for the decision
        Assert.Contains(
            harness.Log.Lines,
            line => line.EndsWith("The safety net did not reset session 1: the feed is closing", StringComparison.Ordinal));
        Assert.Equal(0, transport.ResetCount);
        Assert.Equal(0, transport.EpochValue);
        Assert.Equal(0, harness.Actor.Counters().Resets());
        Assert.Equal(0, harness.Actor.TrackedTasks());
    }

    [Fact]
    public async Task ASessionsCloseQueuedWhenTheActorClosesMovesThePointNoFurther()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts ahead = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts behind = harness.Open(2, MessageInterest.AllMessages, true);
        DateTimeOffset aheadAt = await TwoSessionsApartAsync(harness, clock, ahead, behind);
        DateTimeOffset behindAt = aheadAt.AddMilliseconds(-100);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;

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
        long later = harness.Now() + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        ahead.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await entered.Task.OrHang("the actor held");
        try
        {
            behind.Closed();
            Task<bool> close = harness.Actor.Close();
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        ahead.Closed();

        Assert.False(harness.Actor.Running());
        Assert.Equal(behindAt, held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ASessionsFactPostedAsTheCloseComesIsHandledBeforeTheActorEnds()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        long lastSubscribed = await LastSubscribedThenProcessedAsync(harness, clock, session);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        DateTimeOffset processed = held.GetTimestampForRecovery()!.Value;

        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var offer = new ManualResetEventSlim(false);
        HoldThePoster(harness, looked, offer);
        int causesBefore = harness.Told.Causes.Count;
        var poster = new Thread(() => session.ChannelLost()) { Name = "poster", IsBackground = true };
        poster.Start();
        await looked.Task.OrHang("the post looked at the close");
        try
        {
            Task<bool> close = harness.Actor.Close();
            await harness.Actor.PostsAwaitedAsync().OrHang("the actor waited for the post");
            offer.Set();
            poster.Join();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            offer.Set();
            poster.Join();
        }

        Assert.False(harness.Actor.Running());
        Assert.Contains(
            harness.Told.Causes.Skip(causesBefore),
            change => change.Cause == StatusCause.ChannelLost);
        Assert.Equal(processed, held.GetTimestampForRecovery());
        Assert.NotEqual(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ASessionsFactPostedPastTheTimeToFinishLeavesThePointAtTheFallback()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        long lastSubscribed = await LastSubscribedThenProcessedAsync(harness, clock, session);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;

        harness.Actor.FinishWait = TimeSpan.FromMilliseconds(100);
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var offer = new ManualResetEventSlim(false);
        HoldThePoster(harness, looked, offer);
        int causesBefore = harness.Told.Causes.Count;
        var poster = new Thread(() => session.ChannelLost()) { Name = "poster", IsBackground = true };
        poster.Start();
        await looked.Task.OrHang("the post looked at the close");
        Task<bool> close = harness.Actor.Close();
        await harness.Actor.PostsAwaitedAsync().OrHang("the actor waited for the post");
        clock.Advance(TimeSpan.FromMilliseconds(150));
        harness.Actor.Wake();
        Assert.True(await close.OrHang("the close"));

        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
        offer.Set();
        poster.Join();
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
        Assert.DoesNotContain(
            harness.Told.Causes.Skip(causesBefore),
            change => change.Cause == StatusCause.ChannelLost);
    }

    [Fact]
    public async Task ASlotThatWaitsForAChangeIsHandedOverWhenTheMachineFailsOnTheChange()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        ProducerView held = await DisabledAfterAMessageAsync(harness, clock, session, lastSubscribed);

        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        Thread client = EnableHeld(harness, Harness.Pre, written, release);
        try
        {
            await written.Task.OrHang("the enable written");
            long now = harness.Now();
            // delivered once the enable's count is raised
            harness.Actor.Alive(Harness.Pre, now, now, Stamp.Of(now), false, harness.Producers.StateChanges() + 1);
            await harness.Actor.Barrier().OrHang("the alive handled");
            harness.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.StateChanged { Enabled: true })
                {
                    // the machine's first look at the time in the enable fails
                    clock.ThrowOnceOnGetUtcNow();
                }
            };
        }
        finally
        {
            release.Set();
            client.Join();
        }

        await harness.Actor.Barrier().OrHang("the enable handled");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
    }

    [Fact]
    public async Task ASlotThatWaitsForAChangePostedAfterTheCloseIsHandedOverByTheClosingActor()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        ProducerView held = await DisabledAfterAMessageAsync(harness, clock, session, lastSubscribed);

        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        Thread client = EnableHeld(harness, Harness.Pre, written, release);
        try
        {
            await written.Task.OrHang("the enable written");
            long now = harness.Now();
            // delivered once the enable's count is raised
            harness.Actor.Alive(Harness.Pre, now, now, Stamp.Of(now), false, harness.Producers.StateChanges() + 1);
            await harness.Actor.Barrier().OrHang("the alive handled");
            Assert.Equal(
                DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed + 100),
                held.GetTimestampForRecovery());

            harness.Actor.Closing();
            Assert.True(await harness.Actor.Close().OrHang("the close"));
        }
        finally
        {
            release.Set();
            client.Join();
        }

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AStartAfterTheCloseOrASecondStartDoesNothing()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        int closes = 0;
        harness.Actor.BeforeMachineClose = () => Interlocked.Increment(ref closes);
        Task<bool> first = harness.Actor.Close();
        Task<bool> second = harness.Actor.Close();
        harness.Actor.Start();
        Assert.False(harness.Actor.ThreadStarted());
        Assert.Equal(1, closes);
        Assert.True(await first.OrHang("the first close"));
        Assert.True(await second.OrHang("the second close"));

        var other = new HarnessClock(false);
        await using var started = new ActorHarness(Settings(), clock: other);
        started.Open(1, MessageInterest.AllMessages);
        started.Actor.Start();
        started.Actor.Start();
        started.Actor.Up();
        long now = started.Now();
        started.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest request = await started.Requests.NextAsync().OrHang("the request after the second start");
        Assert.Equal("pre", request.Producer);
    }

    [Fact]
    public async Task AnActorWhoseLoopEndsWithAnErrorIsClosedAndTurnsEveryoneAway()
    {
        var failing = new FailingTimeProvider(new HarnessClock(false));
        await using var harness = new ActorHarness(Settings(), clock: failing, controlCapacity: 10, sampleCapacity: 10);
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");

        failing.Broken = true;
        harness.Actor.Wake();
        await failing.Thrown.Task.OrHang("the loop to fail");
        await harness.Actor.Barrier().OrHang("the loop ended");
        failing.Broken = false;
        Assert.False(harness.Actor.Running());
        Assert.Equal("System.InvalidOperationException: a broken ticker", harness.Actor.EndedBy());
        var reply = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refused reply"));
        Assert.Equal("the recovery actor is closed", reply.Reason);
        Assert.Equal(0, harness.Requests.Count);
    }

    [Fact]
    public async Task AnErrorFromTheListenerDoesNotStopTheActor()
    {
        var clock = new HarnessClock(false);
        // a tick an hour away: only the transition itself asks for the recovery
        RecoverySettings hourly = Settings() with { Tick = TimeSpan.FromHours(1) };
        await using var harness = new ActorHarness(hourly, clock: clock);
        harness.Told.OnCause = _ => throw new InvalidOperationException("a listener bug");
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        // its request shows the actor's first tick is past, and the next is an hour away
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedRequest live = await harness.Requests.NextAsync().OrHang("the live request");
        Assert.Equal("live", live.Producer);
        // a wide margin for the turn that handled it to end, its tick included
        await harness.Actor.Barrier().OrHang("the turn ended");
        // the status change throws before the recovery is asked for: the transition still finishes
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        RecordedRequest pre = await harness.Requests.NextAsync().OrHang("the request after the listener threw");
        Assert.Equal("pre", pre.Producer);
        Assert.Equal(0, harness.Actor.Counters().FactsFailed());
    }

    [Fact]
    public async Task AnEssentialFactPostedAsTheCloseComesIsHandledBeforeTheActorEnds()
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
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        // the unsubscribed alive has looked at the close, its slot not filled nor its fact queued
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var offer = new ManualResetEventSlim(false);
        HoldThePoster(harness, looked, offer);
        var poster = new Thread(() => harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), false))
        {
            Name = "poster",
            IsBackground = true
        };
        poster.Start();
        await looked.Task.OrHang("the post looked at the close");
        try
        {
            Task<bool> close = harness.Actor.Close();
            // the closing actor waits for the post under way before it looks at the queue
            await harness.Actor.PostsAwaitedAsync().OrHang("the actor waited for the post");
            offer.Set();
            poster.Join();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            offer.Set();
            poster.Join();
        }

        Assert.False(harness.Actor.Running());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AnEssentialPostStillUnderWayWhenTheTimeToFinishRunsOutTakesThePointBack()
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
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        // the post held past the actor's time to finish
        harness.Actor.FinishWait = TimeSpan.FromMilliseconds(100);
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var offer = new ManualResetEventSlim(false);
        HoldThePoster(harness, looked, offer);
        var poster = new Thread(() => harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), false))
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
            Assert.False(harness.Actor.Running());
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
        }
        finally
        {
            offer.Set();
            poster.Join();
        }

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AnEventRecoveryPendingWhenTheCloseGivesUpWaitingForTheActorReadsFailedFromThen()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        EventRecoveryReply answer = await harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false)
            .OrHang("the event reply");
        long requestId = Assert.IsType<EventRecoveryReply.Accepted>(answer).RequestId;
        await harness.Requests.NextAsync().OrHang("the event request");
        Assert.Equal(EventRecoveryStatus.State.Pending, harness.Actor.RecoveryStatus(requestId)!.StateValue);

        // the actor held in a fact for longer than the close waits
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
        long at = harness.Now();
        session.Processed(Harness.Live, at, Stamp.Of(at), 0);
        await entered.Task.OrHang("the actor held");
        try
        {
            Task<bool> close = harness.Actor.Close(
                harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromMilliseconds(300)));
            await clock.WaitForArmedTimerAsync().OrHang("the close timer");
            clock.Advance(TimeSpan.FromMilliseconds(300));
            Assert.False(await close.OrHang("the close while held in a fact"));
            EventRecoveryStatus failed = harness.Actor.RecoveryStatus(requestId)!;
            Assert.Equal(EventRecoveryStatus.State.Failed, failed.StateValue);
            Assert.Equal(EventRecoveryStatuses.FeedClosed, failed.Reason);
            Assert.NotNull(failed.EndedAt);
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            await harness.Actor.Close(harness.FeedClock.MonoNanos() + Nanos(TimeSpan.FromSeconds(10)))
                .OrHang("the close once let go"));
        EventRecoveryStatus ended = harness.Actor.RecoveryStatus(requestId)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, ended.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, ended.Reason);
    }

    [Fact]
    public async Task AnInterruptedCloseStillWaitsUntilThePointsAreTakenBackAndKeepsTheInterrupt()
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
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));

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
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await entered.Task.OrHang("the actor held");
        try
        {
            session.ChannelReopened();
            Task<bool> close = harness.Actor.Close(harness.FeedClock.MonoNanos());
            using var stopWaiting = new CancellationTokenSource();
            Task<bool> waited = close.WaitAsync(stopWaiting.Token);
            await stopWaiting.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waited);
            Assert.False(close.IsCompleted, "the caller stopped waiting, not the close");
            release.Set();
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            release.Set();
        }

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AnUnsubscribedAliveAfterEverySessionClosedAtShutdownTakesThePointBack()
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
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        // the feed's order: closing, every session, then the actor; the alive comes meanwhile
        harness.Actor.Closing();
        session.Closed();
        harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), false);
        Assert.True(await harness.Actor.Close().OrHang("the close"));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ClosingAnswersEveryoneStillWaitingAndTurnsAwayWhatComesAfter()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Harness.Settings(), clock: clock, controlCapacity: 10, sampleCapacity: 10);
        Task<EventRecoveryReply> waiting = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        Assert.True(await harness.Actor.Close().OrHang("the close"));
        var waitingReply = Assert.IsType<EventRecoveryReply.Refused>(await waiting.OrHang("the waiting reply"));
        Assert.Equal("the recovery actor is closed", waitingReply.Reason);
        var refused = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refused reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);

        var other = new HarnessClock(false);
        await using var started = new ActorHarness(Settings(), clock: other);
        started.Open(1, MessageInterest.AllMessages);
        started.StartUp();
        var held = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        started.Requests.OnSend = (_, _) => held.Task;
        Task<EventRecoveryReply> inFlight = started.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        await started.Requests.NextAsync().OrHang("the event request");
        try
        {
            Task<bool> close = started.Actor.Close();
            held.SetResult(new RequestOutcome.Accepted(null));
            Assert.True(await close.OrHang("the close"));
        }
        finally
        {
            held.TrySetResult(new RequestOutcome.Accepted(null));
        }
        var failed = Assert.IsType<EventRecoveryReply.Failed>(await inFlight.OrHang("the in-flight reply"));
        Assert.Equal(EventRecoveryStatuses.FeedClosed, failed.Reason);
    }

    [Fact]
    public async Task TheFeedClosingItsSessionsBeforeTheActorKeepsThePointOfTheOneBehind()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts ahead = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts behind = harness.Open(2, MessageInterest.AllMessages, true);
        DateTimeOffset aheadAt = await TwoSessionsApartAsync(harness, clock, ahead, behind);
        DateTimeOffset behindAt = aheadAt.AddMilliseconds(-100);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;

        harness.Actor.Closing();
        behind.Closed();
        ahead.Closed();
        await harness.Actor.Barrier().OrHang("the sessions closed handled");
        Assert.True(await harness.Actor.Close().OrHang("the close"));
        Assert.Equal(behindAt, held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task WhatEndedTheThreadIsOneShortLine()
    {
        var clock = new BreakingClock();
        await using var harness = new ActorHarness(Settings(), clock: clock, controlCapacity: 10, sampleCapacity: 10);
        harness.Actor.Start();
        clock.Broken = true;
        harness.Actor.Wake();
        await clock.Thrown.Task.OrHang("the loop to fail");
        await harness.Actor.Barrier().OrHang("the loop ended");
        try
        {
            Assert.False(harness.Actor.Running());
            string message = "a broken ticker " + new string('x', 500);
            Assert.Equal(
                "System.InvalidOperationException: " + message[..200] + "...",
                harness.Actor.EndedBy());
        }
        finally
        {
            clock.Broken = false;
        }
    }

    private static long Nanos(TimeSpan span) => span.Ticks * 100;

    private static RecoverySettings UntickedSettings() => Settings() with { Tick = TimeSpan.FromHours(1) };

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

    private static void AlivesOfBoth(ActorHarness harness, HarnessClock clock)
    {
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
    }

    /// <summary>
    /// Two sessions with both producers up, each taking a live message of the prematch producer, at the time this
    /// returns; a subscribed alive a second later; then session 2's queue is lost, and its recoveries go out, a second
    /// after the alive.
    /// </summary>
    private static async Task<long> SessionTwosQueueLostAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts one, ISessionFacts two)
    {
        harness.StartUp();
        AlivesOfBoth(harness, clock);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        foreach (RecordedRequest request in new[] { first, second })
        {
            one.SnapshotComplete(request.ProducerId, request.RequestId);
            two.SnapshotComplete(request.ProducerId, request.RequestId);
        }

        // handled before the clock moves: a take in a completion's millisecond counts as one before it
        await harness.Actor.Barrier().OrHang("the completions handled");
        clock.Advance(TimeSpan.FromSeconds(5));
        long taken = harness.Now();
        one.Processed(Harness.Pre, taken, Stamp.Of(taken), 0);
        two.Processed(Harness.Pre, taken, Stamp.Of(taken), 0);
        await harness.Actor.Barrier().OrHang("the messages handled");
        clock.Advance(TimeSpan.FromSeconds(1));
        AlivesOfBoth(harness, clock);
        clock.Advance(TimeSpan.FromSeconds(1));
        two.ChannelLost();
        two.ChannelReopened();
        return taken;
    }

    /// <summary>
    /// As <see cref="SessionTwosQueueLostAsync"/>, with both sessions' queues bound in epoch 1 and session 1's, not
    /// session 2's, lost and replaced by one of epoch 2, as the transport tells.
    /// </summary>
    private static async Task<long> SessionOnesQueueLostAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts one, ISessionFacts two)
    {
        harness.StartUp();
        one.ChannelReopened(1);
        two.ChannelReopened(1);
        AlivesOfBoth(harness, clock);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        foreach (RecordedRequest request in new[] { first, second })
        {
            one.SnapshotComplete(request.ProducerId, request.RequestId);
            two.SnapshotComplete(request.ProducerId, request.RequestId);
        }

        // handled before the clock moves: a take in a completion's millisecond counts as one before it
        await harness.Actor.Barrier().OrHang("the completions handled");
        clock.Advance(TimeSpan.FromSeconds(5));
        long taken = harness.Now();
        one.Processed(Harness.Pre, taken, taken, Stamp.Of(taken), 1, 0);
        two.Processed(Harness.Pre, taken, Stamp.Of(taken), 0);
        await harness.Actor.Barrier().OrHang("the messages handled");
        clock.Advance(TimeSpan.FromSeconds(1));
        AlivesOfBoth(harness, clock);
        clock.Advance(TimeSpan.FromSeconds(1));
        one.ChannelLost(1);
        one.ChannelReopened(2);
        return taken;
    }

    /// <summary>
    /// As above, with the recoveries of session 2's lost queue completed a second later, seen by both sessions:
    /// session 1's checkpoint is past its last take, at the time this returns, and so is the point published.
    /// </summary>
    private static async Task<long> CheckpointPastTheLastTakeAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts one, ISessionFacts two)
    {
        long taken = await SessionTwosQueueLostAsync(harness, clock, one, two);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        clock.Advance(TimeSpan.FromSeconds(1));
        foreach (RecordedRequest recovery in new[] { first, second })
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

    /// <summary>
    /// Both producers up on the session, then a message of the prematch producer processed ten
    /// seconds after their alives: returns those alives' time, the point now the message's.
    /// </summary>
    private static async Task<long> LastSubscribedThenProcessedAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts session)
    {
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
        long later = lastSubscribed + 100;
        // a point is never published past the producer's now
        long wait = later + 1 - harness.Now();
        if (wait > 0)
        {
            clock.Advance(TimeSpan.FromMilliseconds(wait));
        }

        session.Processed(Harness.Pre, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message processed");
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(later),
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery());
        return lastSubscribed;
    }

    /// <summary>Holds the essential post of the thread named poster after its look at the close.</summary>
    private static void HoldThePoster(ActorHarness harness, TaskCompletionSource looked, ManualResetEventSlim offer)
    {
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeEssentialOffer = () =>
        {
            if (Thread.CurrentThread.Name == "poster")
            {
                looked.TrySetResult();
                offer.Wait(cancellation);
            }
        };
    }

    /// <summary>
    /// Enables <paramref name="producer"/> on a thread of its own, held once the state is written until
    /// <paramref name="release"/>, before the count of changes is raised and the change's fact posted;
    /// <paramref name="written"/> is completed there.
    /// </summary>
    private static Thread EnableHeld(
        ActorHarness harness, long producer, TaskCompletionSource written, ManualResetEventSlim release)
    {
        var cancellation = TestContext.Current.CancellationToken;
        harness.Producers.AfterStateWritten = () =>
        {
            written.TrySetResult();
            release.Wait(cancellation);
        };
        var client = new Thread(() =>
        {
            try
            {
                harness.Producers.SetProducerState(producer, true);
            }
            finally
            {
                harness.Producers.AfterStateWritten = () => { };
            }
        })
        {
            IsBackground = true
        };
        client.Start();
        return client;
    }

    private sealed class BreakingClock : TimeProvider
    {
        private readonly HarnessClock _inner = new(false);

        internal volatile bool Broken;

        internal TaskCompletionSource Thrown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow()
        {
            if (Broken)
            {
                Thrown.TrySetResult();
                throw new InvalidOperationException("a broken\n   ticker " + new string('x', 500));
            }

            return _inner.GetUtcNow();
        }

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => _inner.CreateTimer(callback, state, dueTime, period);
    }
}
