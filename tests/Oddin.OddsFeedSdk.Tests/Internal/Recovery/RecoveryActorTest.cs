using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using AliveSlot = Oddin.OddsFeedSdk.Internal.Recovery.RecoveryActor.AliveSlot;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The actor around the state machine, on its own thread with fake workers: facts posted from other
/// threads reach it in order, requests run on the workers and their answers come back, a full queue
/// drops and counts instead of waiting, and closing answers whoever still waits.
/// </summary>
public partial class RecoveryActorTest
{
    private static readonly string[] StrayLogLines =
    {
        "DEBUG A snapshot complete of request 53059000, which this feed did not ask for, is dropped, 1 so far",
        "INFO A snapshot complete of request 53059000 arrived which this feed did not ask for: another instance of this bookmaker asked for it. A feed without a node id takes the completions of the others: set a distinct node id on every instance (SetNodeId). They are dropped and counted (recovery.unknown_completions), and logged at DEBUG",
        "DEBUG A snapshot complete of request 53059001, which this feed did not ask for, is dropped, 2 so far",
        "DEBUG A snapshot complete of request 53059002, which this feed did not ask for, is dropped, 3 so far",
        "DEBUG A snapshot complete of request 53059003, which this feed did not ask for, is dropped, 4 so far",
        "DEBUG A snapshot complete of request 53059004, which this feed did not ask for, is dropped, 5 so far"
    };

    private static readonly string[] NodeStrayLogLines =
    {
        "INFO A snapshot complete of request 11 arrived which this feed did not ask for: another instance of this bookmaker asked for it, one with this feed's node id 7 or, for a session of message interest ALL, one without a node id. Set a distinct node id on every instance (SetNodeId). They are dropped and counted (recovery.unknown_completions), and logged at DEBUG"
    };

    private static readonly string[] CompleteThenMessage = { "complete", "message" };
    private static readonly string[] LaggedThenCaughtUp = { "session 1 lagging", "session 1 caught up" };
    private static readonly string[] RequestLostReopenedSample = { "request", "lost", "reopened", "sample" };

    [Fact]
    public async Task AnAliveLeadsToARequestOnAWorkerAndItsSnapshotCompleteToTheProducerUp()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        long started = harness.FeedClock.MonoNanos();
        harness.Actor.Start();
        harness.Actor.Up();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);

        RecordedRequest request = await harness.Requests.NextAsync().OrHang("a request");
        Assert.Equal("pre", request.Producer);
        Assert.Null(request.After);
        Assert.NotEqual("oddsfeed-recovery", request.Thread);
        session.SnapshotComplete(Harness.Pre, request.RequestId);

        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);
        Assert.False(harness.Producers.IsProducerDown(Harness.Pre));
        Assert.InRange(harness.Actor.TurnedAt() - started, 0, harness.FeedClock.MonoNanos() - started);
    }

    /// <summary>
    /// A low priority session, which takes no snapshot completes and is still behind the payload of the producer's
    /// first recovery, discards the payload of an event recovery that completed on the high priority marker, while
    /// the client has the producer disabled: as when it discards that of an event recovery in flight, nothing is
    /// asked for, and the producer is not put down for it, once the client enables it again either: the enable asks
    /// for the disabled time alone, and puts the producer down for that alone. Once that is recovered, the session
    /// discards the payload of one more such event recovery, with the producer enabled: nothing is asked for and the
    /// producer stays up.
    /// </summary>
    [Fact]
    public async Task ALowPrioritySessionsDiscardOfACompletedEventRecoveryAsksForNothing()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts high = harness.Open(1, MessageInterest.HighPriorityMessages, true);
        ISessionFacts low = harness.Open(2, MessageInterest.LowPriorityMessages, false);
        var discardTaken = false;
        int ticksAfter = 0;
        var ticksAfterHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.RecoveryDiscarded)
            {
                discardTaken = true;
            }
            else if (fact is Fact.Tick && discardTaken && Interlocked.Increment(ref ticksAfter) == 3)
            {
                ticksAfterHandled.TrySetResult();
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        high.SnapshotComplete(Harness.Pre, first.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        long eventId = await EndedEventRecoveryAsync(harness, high);
        long requested = harness.Actor.Counters().Requested();
        int statusesBefore = harness.Told.Statuses.Count;

        harness.Producers.SetProducerState(Harness.Pre, false);
        low.RecoveryDiscarded(Harness.Pre, eventId);
        for (int i = 0; i < 3 && !ticksAfterHandled.Task.IsCompleted; i++)
        {
            await TickAsync(harness, clock);
        }

        await ticksAfterHandled.Task.OrHang("ticks after the discard was handled");

        var enabledTicks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ticksAfterEnable = 0;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Tick && Interlocked.Increment(ref ticksAfterEnable) == 3)
            {
                enabledTicks.TrySetResult();
            }
        };
        harness.Producers.SetProducerState(Harness.Pre, true);
        for (int i = 0; i < 3 && !enabledTicks.Task.IsCompleted; i++)
        {
            await TickAsync(harness, clock);
        }

        await enabledTicks.Task.OrHang("ticks after the enabling");

        // the recovery of the disabled time alone
        Assert.Equal(requested + 1, harness.Actor.Counters().Requested());
        // the producer put down for the enable alone
        var down = harness.Told.Statuses.Skip(statusesBefore)
            .Where(change => change.ProducerId == Harness.Pre && change.Down)
            .Select(change => change.Cause)
            .ToList();
        Assert.Equal(new[] { StatusCause.EnabledAgain }, down);

        RecordedRequest disabledTime = await harness.Requests.NextAsync().OrHang("the request of the disabled time");
        high.SnapshotComplete(Harness.Pre, disabledTime.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        long nextEventId = await EndedEventRecoveryAsync(harness, high);
        requested = harness.Actor.Counters().Requested();
        statusesBefore = harness.Told.Statuses.Count;
        var nextDiscardTaken = false;
        int ticksAfterNext = 0;
        var ticksAfterNextHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.RecoveryDiscarded)
            {
                nextDiscardTaken = true;
            }
            else if (fact is Fact.Tick && nextDiscardTaken && Interlocked.Increment(ref ticksAfterNext) == 3)
            {
                ticksAfterNextHandled.TrySetResult();
            }
        };
        low.RecoveryDiscarded(Harness.Pre, nextEventId);
        for (int i = 0; i < 3 && !ticksAfterNextHandled.Task.IsCompleted; i++)
        {
            await TickAsync(harness, clock);
        }

        await ticksAfterNextHandled.Task.OrHang("ticks after the next discard was handled");

        // no recovery asked for
        Assert.Equal(requested, harness.Actor.Counters().Requested());
        // the producer not put down
        Assert.DoesNotContain(
            harness.Told.Statuses.Skip(statusesBefore),
            change => change.ProducerId == Harness.Pre && change.Down);
    }

    [Fact]
    public async Task ALowPrioritySessionsDiscardOfAForgottenRecoveryOfTheProducerAsksForItAgain()
    {
        var settings = Harness.Settings() with { InitialSnapshotInterval = TimeSpan.FromHours(1) };
        await using var harness = new ActorHarness(settings);
        ISessionFacts high = harness.Open(1, MessageInterest.HighPriorityMessages, true);
        ISessionFacts low = harness.Open(2, MessageInterest.LowPriorityMessages, false);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        Assert.NotNull(first.After);
        high.SnapshotComplete(Harness.Pre, first.RequestId);
        for (int more = 0; more < 8; more++)
        {
            high.ChannelLost();
            high.ChannelReopened();
            RecordedRequest again = await harness.Requests.NextAsync().OrHang("a request");
            Assert.Equal("recovery", again.Path);
            high.SnapshotComplete(Harness.Pre, again.RequestId);
        }

        long requested = harness.Actor.Counters().Requested();
        Assert.Equal(9, requested);

        // a discard of a request this feed never asked for, on the same lane, which still owes the first's
        // payload: the machine would ask for it again as for a forgotten one, so the actor marks nothing with
        // it. An alive of the other session posted after an essential fact, as a discard and a completion are,
        // shows when the actor has had it: the samples wait for the essential facts, and are not joined as the
        // alives of the channel are
        var discards = new ConcurrentQueue<Fact.RecoveryDiscarded>();
        Channel<Fact.SessionAlive> alivesHandled = Channel.CreateUnbounded<Fact.SessionAlive>();
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.RecoveryDiscarded discard)
            {
                discards.Enqueue(discard);
            }
            else if (fact is Fact.SessionAlive alive)
            {
                alivesHandled.Writer.TryWrite(alive);
            }
        };
        long beforeDiscard = harness.Now();
        high.Alive(Harness.Pre, beforeDiscard, Stamp.Of(beforeDiscard), true);
        await alivesHandled.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .OrHang("the alive after the last completion handled");
        Assert.False(harness.Producers.IsProducerDown(Harness.Pre));
        low.RecoveryDiscarded(Harness.Pre, first.RequestId + 1_000_000);
        long afterDiscard = harness.Now();
        high.Alive(Harness.Pre, afterDiscard, Stamp.Of(afterDiscard), true);
        await alivesHandled.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .OrHang("the alive after the discard handled");
        Assert.Equal(requested, harness.Actor.Counters().Requested());
        Assert.False(harness.Producers.IsProducerDown(Harness.Pre));
        Assert.Empty(discards);

        low.RecoveryDiscarded(Harness.Pre, first.RequestId);

        RecordedRequest retry = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the retry");
        Assert.Equal("recovery", retry.Path);
        Assert.Equal("pre", retry.Producer);
        Assert.Equal(first.After, retry.After);
        Assert.Equal(requested + 1, harness.Actor.Counters().Requested());
        Assert.Contains(
            harness.Told.Causes,
            change => change.ProducerId == Harness.Pre && change.Down && change.Cause == StatusCause.RecoveryDiscarded);
    }

    [Fact]
    public async Task WhatWaitsForTheActorIsCountedForTheWatchdogUntilItIsTaken()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        int before = harness.Actor.Pending();
        harness.Actor.Up();
        harness.Actor.Down("the broker went away");
        Assert.Equal(before + 2, harness.Actor.Pending());
        Assert.Equal(0, harness.Actor.Turns());
        Assert.Equal(0, harness.Actor.TurnedAt());

        harness.Actor.Start();
        await harness.Actor.Barrier().OrHang("the facts handled");
        Assert.Equal(0, harness.Actor.Pending());
        Assert.True(harness.Actor.Turns() >= 2);
    }

    [Fact]
    public async Task TheActorTakesTheSessionsCheckpointFromTheMarkAnAliveOfTheSessionStampedAheadIsGiven()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        harness.StartUp();
        await harness.BothUpAsync(session);

        long mark = harness.Now() + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Alive(Harness.Pre, mark + 600_000, mark, Stamp.Of(mark), true);
        await harness.Actor.Barrier().OrHang("the alive handled");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(mark), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task TheActorTakesAnAliveSafePointFromTheMarkAnAliveStampedAheadIsGiven()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        long mark = harness.Now() + 100;
        clock.Advance(TimeSpan.FromMilliseconds(150));
        harness.Actor.Alive(Harness.Pre, mark + 600_000, mark, Stamp.Of(mark), true);
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        RecordedRequest request = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(mark), request.After);
    }

    [Fact]
    public async Task TheActorTakesTheSessionsCheckpointFromTheMarkAMessageStampedAheadIsGiven()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        harness.StartUp();
        await harness.BothUpAsync(session);

        long mark = harness.Now() + 100;
        // the producer's now is past the mark, so the cap would not hide a stamp taken as it is
        clock.Advance(TimeSpan.FromMilliseconds(150));
        long tenMinutesAhead = mark + 600_000;
        session.Processed(Harness.Pre, tenMinutesAhead, mark, Stamp.Of(mark), 0);
        await harness.Actor.Barrier().OrHang("the message handled");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(mark), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AFloodOfSnapshotCompletesQueuesOneOfEachTheFeedAskedForAndNoneOfTheRest()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        // the answer to the first request is an essential fact too: it is taken before the hold
        Channel<long> answers = Channel.CreateUnbounded<long>();
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered answer)
            {
                answers.Writer.TryWrite(answer.RequestId);
            }
        };
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        Assert.Equal(
            first.RequestId,
            await answers.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
                .OrHang("the first request answered"));

        // the actor held, so nothing it is posted is taken meanwhile
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.ChannelReopened)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        session.ChannelReopened();
        await entered.Task.OrHang("the actor held");
        try
        {
            for (int i = 0; i < 100_000; i++)
            {
                session.SnapshotComplete(Harness.Pre, first.RequestId + 1 + i);
                session.SnapshotComplete(Harness.Pre, first.RequestId);
            }

            Assert.Equal(1, harness.Actor.Queued());
            Assert.Equal(100_000, harness.Actor.Counters().UnknownCompletions());
        }
        finally
        {
            release.Set();
        }

        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
    }

    [Fact]
    public async Task StrayCompletionsOfAFeedWithoutANodeIdAreCountedAndLoggedAtDebugWithOneInfoToSetANodeId()
    {
        var settings = Harness.Settings() with { NodeId = null };
        await using var harness = new ActorHarness(settings);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);

        for (int i = 0; i < 5; i++)
        {
            session.SnapshotComplete(Harness.Pre, 53_059_000L + i);
        }

        Assert.Equal(5, harness.Actor.Counters().UnknownCompletions());
        Assert.Equal(StrayLogLines, harness.Log.Lines);
    }

    [Fact]
    public async Task AStrayCompletionOfAFeedWithANodeIdIsToldOnceAtInfoWithTheNodeId()
    {
        var settings = Harness.Settings() with { NodeId = 7 };
        await using var harness = new ActorHarness(settings);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);

        session.SnapshotComplete(Harness.Pre, 11);
        session.SnapshotComplete(Harness.Pre, 12);

        Assert.Equal(2, harness.Actor.Counters().UnknownCompletions());
        Assert.Equal(
            NodeStrayLogLines,
            harness.Log.Lines.Where(line => !line.StartsWith("DEBUG ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AFloodOfStrayCompletionsLogsNothingAtWarn()
    {
        var settings = Harness.Settings() with { NodeId = null };
        await using var harness = new ActorHarness(settings);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);

        for (int i = 0; i < 3_000; i++)
        {
            session.SnapshotComplete(Harness.Pre, 53_059_000L + i);
        }

        Assert.Equal(3_000, harness.Actor.Counters().UnknownCompletions());
        Assert.DoesNotContain(
            harness.Log.Lines,
            line => line.StartsWith("WARN ", StringComparison.Ordinal)
                    || line.StartsWith("ERROR ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFloodOfAlivesTakesOneSlotPerProducerAndAnUnsubscribedOneInItStillOpensTheGap()
    {
        await using var harness = new ActorHarness();
        var wedge = new ManualResetEventSlim(false);
        var wedged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int wedging = 0;
        var cancellation = TestContext.Current.CancellationToken;
        harness.Told.OnCause = _ =>
        {
            if (Interlocked.CompareExchange(ref wedging, 0, 1) == 1)
            {
                wedged.TrySetResult();
                wedge.Wait(cancellation);
            }
        };
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        // the producers' clocks run 200 s behind the SDK's, so the flood's stamps, each a millisecond
        // apart, lie after the first alives and before the SDK's clock, where points are placed at most
        long behind = 200_000;
        await harness.BothUpAsync(session, behind);

        // the actor held in a status change of the live producer, and a flood of prematch alives
        Interlocked.Exchange(ref wedging, 1);
        long now = harness.Now();
        harness.Actor.Alive(Harness.Live, now - behind, Stamp.Of(now), false);
        await wedged.Task.OrHang("the actor wedged");
        long baseStamp = now - behind + 1_000;
        for (int i = 0; i < 100_000; i++)
        {
            harness.Actor.Alive(Harness.Pre, baseStamp + i, Stamp.Of(now), i != 50_000);
        }

        int queued = harness.Actor.Queued();
        wedge.Set();
        Assert.True(queued <= 1);

        RecordedRequest recovery = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery of pre");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(baseStamp + 49_999), recovery.After);
    }

    [Fact]
    public async Task AlivesOfAProducerTheListDoesNotHaveQueueNothing()
    {
        await using var harness = new ActorHarness();
        var wedge = new ManualResetEventSlim(false);
        var wedged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Told.OnCause = _ =>
        {
            wedged.TrySetResult();
            wedge.Wait(cancellation);
        };
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        await wedged.Task.OrHang("the actor wedged");
        for (int i = 0; i < 100_000; i++)
        {
            harness.Actor.Alive(9 + i % 1_000, now, Stamp.Of(now), i % 2 == 0);
        }

        int queued = harness.Actor.Queued();
        wedge.Set();
        Assert.Equal(0, queued);
        Assert.Equal(100_000, harness.Actor.Counters().UnknownProducers());
    }

    [Fact]
    public async Task AStreamOfSamplesHoldsUpNoTurn()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        // each sample taken posts the next, so the samples' queue is never empty
        var turnsSeen = new HashSet<long>();
        int left = 2_500;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeSamplePoll = () =>
        {
            if (Volatile.Read(ref left) > 0)
            {
                turnsSeen.Add(harness.Actor.Turns());
            }

            if (Interlocked.Decrement(ref left) >= 0)
            {
                long now = harness.Now();
                session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            }
            else
            {
                done.TrySetResult();
            }
        };
        long start = harness.Now();
        session.Processed(Harness.Pre, start, Stamp.Of(start), 0);
        await done.Task.OrHang("the stream's end");
        Assert.True(turnsSeen.Count >= 3, "turns the stream ran through");
    }

    [Fact]
    public async Task TheActorRunsOnItsOwnNamedThread()
    {
        await using var harness = new ActorHarness();
        bool onActor = false;
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Told.OnCause = _ =>
        {
            onActor = Thread.CurrentThread.Name == "oddsfeed-recovery";
            seen.TrySetResult();
        };
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        await seen.Task.OrHang("a cause");
        Assert.True(onActor);
    }

    [Fact]
    public async Task TheStatusEventIsToldWhenTheDownFlagOrPublicReasonChangesAndTheCauseEventOnEveryChange()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.PrematchMessagesOnly);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        Assert.Equal(StatusCause.Unsubscribed, (await harness.Told.NextCauseAsync().OrHang("a cause")).Cause);
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("the request");
        session.SnapshotComplete(Harness.Pre, request.RequestId);
        Assert.Equal(
            StatusCause.FirstRecoveryCompleted,
            (await harness.Told.NextCauseAsync().OrHang("a cause")).Cause);

        // down for the connection, a public change; then for the channel too, the same public reason
        harness.Actor.Down("lost");
        Assert.Equal(StatusCause.ConnectionLost, (await harness.Told.NextCauseAsync().OrHang("a cause")).Cause);
        session.ChannelLost();
        Assert.Equal(StatusCause.ChannelLost, (await harness.Told.NextCauseAsync().OrHang("a cause")).Cause);

        // the status event of a change is told before its cause event, so every one is in by now
        var preStatuses = harness.Told.Statuses.Where(change => change.ProducerId == Harness.Pre).ToList();
        Assert.Equal(
            new[] { (StatusCause.FirstRecoveryCompleted, false), (StatusCause.ConnectionLost, true) },
            preStatuses.Select(change => (change.Cause, change.Down)));
    }

    [Fact]
    public async Task ASnapshotCompleteHandledAheadOfAMessageOfItsSnapshotPostedBeforeItLeavesTheSessionHoldingNothing()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        Assert.Null(first.After);

        // the actor is held in a live message while the dispatcher posts the snapshot's last message and then its
        // snapshot complete: the complete, an essential fact, is handled ahead of the message
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var order = new List<string>();
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed processed && processed.RequestId == 0)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
            else if (fact is Fact.Processed)
            {
                order.Add("message");
            }
            else if (fact is Fact.SnapshotComplete)
            {
                order.Add("complete");
            }
        };
        try
        {
            session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            await entered.Task.OrHang("the live message handled");
            session.Processed(Harness.Pre, now, Stamp.Of(now), first.RequestId);
            session.SnapshotComplete(Harness.Pre, first.RequestId);
        }
        finally
        {
            release.Set();
        }

        await harness.Actor.Barrier().OrHang("the facts handled");
        Assert.Equal(CompleteThenMessage, order);
        Assert.NotNull(harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ASampleTakenAfterAnEssentialFactWasPostedIsHandledAfterIt()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        // between the actor's look at the essential queue and its take from the samples: the
        // channel is lost, and the new one delivers at once
        long newer = harness.Now() + 60_000;
        int once = 0;
        var order = new List<Fact>();
        harness.Actor.BeforeHandle = order.Add;
        harness.Actor.BeforeSamplePoll = () =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                session.ChannelLost();
                session.ChannelReopened();
                session.Processed(Harness.Pre, newer, Stamp.Of(newer), 0);
            }
        };
        long later = harness.Now();
        harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), true);

        RecordedRequest recovery = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery of pre");
        Assert.Equal(1, Volatile.Read(ref once));
        await harness.Actor.Barrier().OrHang("the facts handled");
        int lostAt = order.FindIndex(fact => fact is Fact.ChannelLost);
        int sampleAt = order.FindIndex(fact => fact is Fact.Processed);
        Assert.True(lostAt >= 0 && sampleAt > lostAt, "the loss handled before the new channel's sample");
        // the session took nothing since its first recoveries completed: what it took before their snapshot
        // completes may not have been handled yet, so the loss may start before them, at a full snapshot
        Assert.True(recovery.After == null || recovery.After.Value.ToUnixTimeMilliseconds() < newer);
    }

    [Fact]
    public async Task NothingIsAskedForBeforeTheTransportsFirstUp()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.Actor.Start();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Actor.Barrier().OrHang("the alive handled");
        Assert.Equal(0, harness.Actor.Counters().Requested());

        harness.Actor.Up();
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("the request");
        Assert.Equal("pre", request.Producer);
        session.SnapshotComplete(Harness.Pre, request.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
    }

    [Fact]
    public async Task ARequestTheApiRefusedIsAskedForAgain()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with
        {
            FirstReissueBackoff = TimeSpan.FromMilliseconds(50),
            Tick = TimeSpan.FromMilliseconds(10)
        };
        await using var harness = new ActorHarness(settings, clock: clock);
        harness.Open(1, MessageInterest.AllMessages);
        harness.Requests.OnSend = (_, _) =>
            Task.FromResult<RequestOutcome>(new RequestOutcome.Failed(null, "503"));
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        await answered.Task.OrHang("the refusal handled");
        await harness.Actor.Barrier().OrHang("the refusal handled");

        clock.Advance(TimeSpan.FromMilliseconds(50));
        harness.Actor.Wake();
        RecordedRequest again = await harness.Requests.NextAsync().OrHang("the request asked for again");
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.True(harness.Actor.Counters().Reissued() > 0);
    }

    [Fact]
    public async Task AStartRejectedThroughTheActorEndsInARequestPastTheRejectedStart()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with
        {
            FirstReissueBackoff = TimeSpan.FromMilliseconds(50),
            Tick = TimeSpan.FromMilliseconds(10)
        };
        await using var harness = new ActorHarness(settings, Harness.List(60), clock);
        long start = harness.Now() - 60_000;
        harness.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, start);
        harness.Open(1, MessageInterest.AllMessages);
        int calls = 0;
        harness.Requests.OnSend = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return Task.FromResult<RequestOutcome>(new RequestOutcome.StartRejected(404, "answered 404"));
            }

            return Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(null));
        };
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(start), first.After);
        await answered.Task.OrHang("the rejection handled");
        await harness.Actor.Barrier().OrHang("the rejection handled");

        clock.Advance(TimeSpan.FromMilliseconds(50));
        harness.Actor.Wake();
        RecordedRequest again = await harness.Requests.NextAsync().OrHang("the request asked for again");
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.NotNull(again.After);
        Assert.True(again.After!.Value > first.After!.Value);
        Assert.Equal(first.After!.Value.AddMilliseconds(1), again.After);
    }

    [Fact]
    public async Task ARequestThatFailsWithAnErrorCountsAsFailedAndIsAskedForAgain()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with
        {
            FirstReissueBackoff = TimeSpan.FromMilliseconds(50),
            Tick = TimeSpan.FromMilliseconds(10)
        };
        await using var harness = new ActorHarness(settings, clock: clock);
        harness.Open(1, MessageInterest.AllMessages);
        int calls = 0;
        harness.Requests.OnSend = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("a broken client");
            }

            return Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(null));
        };
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        await answered.Task.OrHang("the failure handled");
        await harness.Actor.Barrier().OrHang("the failure handled");

        clock.Advance(TimeSpan.FromMilliseconds(50));
        harness.Actor.Wake();
        RecordedRequest again = await harness.Requests.NextAsync().OrHang("the request asked for again");
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(1, harness.Actor.Counters().Failed());
    }

    // The client's start is 59 s ahead, and the first alive of a producer half a minute behind the SDK's
    // clock: the first recovery starts at the producer's clock as that alive shows it at its receipt.
    // Handled alone at once; joined in one slot with the second, ten seconds later, while the actor
    // was busy with the slot's fact; or handled alone ten seconds after its receipt.
    [Theory]
    [InlineData("alone")]
    [InlineData("joined")]
    [InlineData("late")]
    public async Task TheFirstRecoveryStartsAtTheProducersClockAsTheFirstAliveShowsItAtItsReceipt(string how)
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        harness.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, harness.Now() + 59_000);
        harness.Open(1, MessageInterest.AllMessages, true);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        int holds = how == "alone" ? 0 : 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Alives && Interlocked.CompareExchange(ref holds, 0, 1) == 1)
            {
                taken.TrySetResult();
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long behind = 30_000;
        Stamp first = harness.FeedClock.Stamp();
        RecordedRequest? request = null;
        try
        {
            harness.Actor.Alive(Harness.Pre, first.Wall - behind, first, true);
            if (how == "alone")
            {
                request = await harness.Requests.NextAsync().OrHang("the first request");
            }
            else
            {
                // the actor has taken the slot's fact and holds it, the slot still open to join
                await taken.Task.OrHang("the slot's fact taken");
            }

            clock.Advance(TimeSpan.FromSeconds(10));
            if (how != "late")
            {
                Stamp second = harness.FeedClock.Stamp();
                harness.Actor.Alive(Harness.Pre, second.Wall - behind, second, true);
            }
        }
        finally
        {
            release.Set();
        }

        RecordedRequest result = request ?? await harness.Requests.NextAsync().OrHang("the first request");
        // the first recovery's start, the first alive handled as the case says
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(first.Wall - behind), result.After);
    }

    // The client's start 59 s ahead; three alives joined in one slot while the actor is busy with the slot's fact:
    // the first on time, the second ten seconds later stamped half a minute behind, the third on time again. The
    // slot's earliest showing of the producer's clock is its second alive's, which the machine is told of besides
    // the first and the latest it is handed: the first recovery starts there.
    [Fact]
    public async Task TheFirstRecoveryStartsAtTheEarliestClockOfTheSlotWhenThatAliveIsInItsMiddle()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        harness.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, harness.Now() + 59_000);
        harness.Open(1, MessageInterest.AllMessages, true);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        int holds = 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Alives && Interlocked.CompareExchange(ref holds, 0, 1) == 1)
            {
                taken.TrySetResult();
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long behind = 30_000;
        Stamp second;
        try
        {
            Stamp first = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, first.Wall, first, true);
            // the actor has taken the slot's fact and holds it, the slot still open to join
            await taken.Task.OrHang("the slot's fact taken");
            clock.Advance(TimeSpan.FromSeconds(10));
            second = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, second.Wall - behind, second, true);
            clock.Advance(TimeSpan.FromSeconds(10));
            Stamp third = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, third.Wall, third, true);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest request = await harness.Requests.NextAsync().OrHang("the first request");
        // the first recovery's start: the second alive's clock
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(second.Wall - behind), request.After);
    }

    [Fact]
    public async Task TheActorPublishesTheResumePointAsTheFactsMoveIt()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, true);
        long from = harness.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        harness.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, from);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        harness.StartUp();
        await harness.BothUpAsync(session);
        // past the client's start
        Assert.NotNull(held.GetTimestampForRecovery());
        Assert.True(held.GetTimestampForRecovery()!.Value.ToUnixTimeMilliseconds() > from);

        long processed = harness.Now() + 100;
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(150));
        session.Processed(Harness.Pre, processed, Stamp.Of(processed), 0);
        await harness.Actor.Barrier().OrHang("the message handled");
        // the message processed
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(processed), held.GetTimestampForRecovery());

        // an alive on the SDK's alive channel ahead of the session moves nothing
        long later = processed + 1_000;
        harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), true);
        await harness.Actor.Barrier().OrHang("the alive handled");
        // the session's checkpoint, not the later alive
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(processed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ATickThatFindsTheProducerSilentTakesThePointBackToItsLastSubscribedAlive()
    {
        // the actor's clock moves only when the test moves it, so nothing goes silent before then
        var clock = new HarnessClock(false);
        var settings = Harness.Settings() with { Tick = TimeSpan.FromMilliseconds(10) };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, true);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        clock.Advance(TimeSpan.FromSeconds(1));
        long processed = harness.Now();
        session.Processed(Harness.Pre, processed, Stamp.Of(processed), 0);
        await harness.Actor.Barrier().OrHang("the message handled");
        // the message processed
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(processed), held.GetTimestampForRecovery());

        // nothing more is posted: only the actor's ticks see the producer silent
        clock.Advance(Harness.Settings().MaxInactivity + TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the silent tick handled");
        // the producer's gap from its last subscribed alive
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed), held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ASessionClosedWhileTheFeedRunsNoLongerHoldsThePointBack()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts ahead = harness.Open(1, MessageInterest.AllMessages, true);
        ISessionFacts behind = harness.Open(2, MessageInterest.AllMessages, true);
        DateTimeOffset aheadAt = await TwoSessionsApartAsync(harness, clock, ahead, behind);
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        behind.Closed();
        await harness.Actor.Barrier().OrHang("the session closed handled");
        // the session ahead's checkpoint
        Assert.Equal(aheadAt, held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AnAliveOfADisabledProducerFailsNothingInTheHandOver()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages, true);
        harness.StartUp();
        harness.Producers.SetProducerState(Harness.Pre, false);
        await harness.Actor.Barrier().OrHang("the disable handled");
        long failedBefore = harness.Actor.Counters().FactsFailed();
        long now = harness.Now();

        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Actor.Barrier().OrHang("the alive handled");

        Assert.Equal(failedBefore, harness.Actor.Counters().FactsFailed());
        Assert.Equal(0, harness.Actor.Counters().Requested());
    }

    [Fact]
    public async Task TheFirstRecoveryStartsAtTheFirstReceiptByTheClockALaterAliveOfTheSlotShows()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        harness.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, harness.Now() + 59_000);
        harness.Open(1, MessageInterest.AllMessages, true);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        int holds = 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Alives && Interlocked.CompareExchange(ref holds, 0, 1) == 1)
            {
                taken.TrySetResult();
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        Stamp first = harness.FeedClock.Stamp();
        try
        {
            // stamped ahead of a producer thirty seconds behind, as only the second alive shows
            harness.Actor.Alive(Harness.Pre, first.Wall + 20_000, first.Wall, first, true);
            await taken.Task.OrHang("the slot's fact taken");
            clock.Advance(TimeSpan.FromSeconds(10));
            Stamp second = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, second.Wall - 30_000, second.Wall - 30_000, second, true);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest request = await harness.Requests.NextAsync().OrHang("the first request");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(first.Wall - 30_000), request.After);
    }

    // Three alives joined in one slot, each stamped ahead of the mark the dispatcher took from it: the start is the
    // lowest mark, the second alive's, not its stamp.
    [Fact]
    public async Task TheFirstRecoveryStartsAtTheLowestMarkOfTheSlotNotAtItsStamp()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        harness.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, harness.Now() + 59_000);
        harness.Open(1, MessageInterest.AllMessages, true);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        int holds = 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Alives && Interlocked.CompareExchange(ref holds, 0, 1) == 1)
            {
                taken.TrySetResult();
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long lowest;
        try
        {
            Stamp first = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, first.Wall + 5_000, first.Wall - 1_000, first, true);
            await taken.Task.OrHang("the slot's fact taken");
            clock.Advance(TimeSpan.FromSeconds(1));
            Stamp second = harness.FeedClock.Stamp();
            lowest = second.Wall - 30_000;
            harness.Actor.Alive(Harness.Pre, second.Wall + 5_000, lowest, second, true);
            clock.Advance(TimeSpan.FromSeconds(1));
            Stamp third = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, third.Wall + 5_000, third.Wall - 1_000, third, true);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest request = await harness.Requests.NextAsync().OrHang("the first request");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(lowest), request.After);
    }

    [Fact]
    public async Task ADisableAndAnEnableReachTheMachineThroughTheActorAndAskForTheDisabledPeriod()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.False(up.Down);
        // a millisecond after the completion: a take in its millisecond counts as one before it
        clock.Advance(TimeSpan.FromMilliseconds(1));
        long taken = harness.Now();
        session.Processed(Harness.Pre, taken, taken, Stamp.Of(taken), 0);
        await harness.Actor.Barrier().OrHang("the message handled");
        long checkpoint = Math.Max(taken, now);

        harness.Producers.SetProducerState(Harness.Pre, false);
        harness.Producers.SetProducerState(Harness.Pre, true);

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.NotNull(second.After);
        Assert.True(
            second.After <= DateTimeOffset.FromUnixTimeMilliseconds(checkpoint),
            "from where the session had got to at the disable, or earlier");
        ProducerStatusChange down = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.True(down.Down);
        Assert.Equal(StatusCause.EnabledAgain, down.Cause);
        session.SnapshotComplete(Harness.Pre, second.RequestId);
        ProducerStatusChange back = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.False(back.Down);
        Assert.Equal(StatusCause.RecoveryCompleted, back.Cause);
    }

    [Fact]
    public async Task ARecoveryDiscardedWhileItsProducerWasDisabledIsAskedAgainOnceEnabledAndOnlyThatOneBringsItUp()
    {
        await using var harness = new ActorHarness(Settings());
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        Assert.Null(first.After);

        harness.Producers.SetProducerState(Harness.Pre, false);
        // a request this feed never asked for marks nothing; the discard of the one it did is queued once
        session.RecoveryDiscarded(Harness.Pre, first.RequestId + 1_000_000);
        session.RecoveryDiscarded(Harness.Pre, first.RequestId);
        session.RecoveryDiscarded(Harness.Pre, first.RequestId);
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        // handled while the producer is disabled; the next test has them handled after the client's enable
        await harness.Actor.Barrier().OrHang("the facts handled");
        harness.Producers.SetProducerState(Harness.Pre, true);

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Null(second.After);
        Assert.Equal(
            new[] { StatusCause.EnabledAgain },
            harness.Told.Causes.Select(change => change.Cause));
        Assert.Equal(StatusCause.EnabledAgain, (await harness.Told.NextCauseAsync().OrHang("a status change")).Cause);
        Assert.True(harness.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(0, harness.Actor.Counters().Failed());

        session.SnapshotComplete(Harness.Pre, second.RequestId);
        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);
        Assert.False(harness.Producers.IsProducerDown(Harness.Pre));
    }

    /// <summary>
    /// The client disabled and enabled the producer before the feed built the actor: those changes reach no listener,
    /// and the actor starts from the epoch they left, so the producer is not taken for one changed since.
    /// </summary>
    [Fact]
    public async Task ChangesMadeBeforeTheActorIsBuiltHoldNothingBack()
    {
        var clock = new HarnessClock(false);
        var producers = new ProducersType(Harness.List(4320), clock);
        producers.SetProducerState(Harness.Pre, false);
        producers.SetProducerState(Harness.Pre, true);
        await using var harness = new ActorHarness(Settings(), clock: clock, producers: producers);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);

        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.False(up.Down);
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);
    }

    /// <summary>
    /// The discard and the completion of a recovery the producer was disabled through, which the actor handles after
    /// the client has enabled the producer again but before the enable's fact: the producer still counts as disabled
    /// then, so nothing is asked for and nothing told before the enable. The enable's recovery is the one asked, and
    /// its completion brings the producer up; a recovery asked before the enable's gaps were open would have covered
    /// none of them, and the producer would have stayed down after it.
    /// </summary>
    [Fact]
    public async Task ADiscardHandledAfterTheClientsEnableButBeforeItsFactAsksForNothingBeforeTheEnable()
    {
        await using var harness = new ActorHarness(Settings());
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.RecoveryDiscarded && taken.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");

        harness.Producers.SetProducerState(Harness.Pre, false);
        try
        {
            session.RecoveryDiscarded(Harness.Pre, first.RequestId);
            session.SnapshotComplete(Harness.Pre, first.RequestId);
            await taken.Task.OrHang("the discard's fact taken");
            // the producer reads enabled now; the enable's fact is queued behind the discard and the completion
            harness.Producers.SetProducerState(Harness.Pre, true);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Null(second.After);
        Assert.Equal(
            new[] { StatusCause.EnabledAgain },
            harness.Told.Causes.Select(change => change.Cause));
        Assert.Equal(StatusCause.EnabledAgain, (await harness.Told.NextCauseAsync().OrHang("a status change")).Cause);
        session.SnapshotComplete(Harness.Pre, second.RequestId);
        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);
        Assert.False(harness.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(2, harness.Requests.Count);
    }

    /// <summary>
    /// The client disables and enables the producer, then sets a later recovery start, while the first recovery is
    /// in flight. The start is read as the feed opens and a later one is refused, so nothing moves a session's gap or
    /// checkpoint to it, and the recovery that follows the first asks
    /// from no later than what the producer sent while disabled: from the start the session had at the disable.
    /// </summary>
    [Fact]
    public async Task AStartTheClientSetsAfterADisableAndAnEnableMovesNoGapPastTheDisabledTime()
    {
        var clock = new HarnessClock(false);
        var producers = new ProducersType(Harness.List(4320), clock);
        long seed = clock.GetUtcNow().ToUnixTimeMilliseconds() - 30_000;
        producers.SetProducerRecoveryFromTimestamp(Harness.Pre, seed);
        // as the feed does as it opens, before it builds the actor
        producers.Opened();
        await using var harness = new ActorHarness(Settings(), clock: clock, producers: producers);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), first.After);

        harness.Producers.SetProducerState(Harness.Pre, false);
        // what the producer sends now the session's dispatcher drops, with no word to the actor
        long dropped = harness.Now();
        harness.Producers.SetProducerState(Harness.Pre, true);
        // the feed has opened: the later start is refused, and the start the session had stays
        Assert.Throws<InvalidOperationException>(
            () => harness.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, harness.Now()));
        session.SnapshotComplete(Harness.Pre, first.RequestId);

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.NotNull(second.After);
        Assert.True(second.After <= DateTimeOffset.FromUnixTimeMilliseconds(dropped));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(seed), second.After);
        Assert.Equal(seed, harness.Producers.RecoveryFrom(Harness.Pre));
    }

    /// <summary>
    /// The client's start an hour ahead of the producer's clock, and the producer disabled before its first alive
    /// while the actor is busy: the actor handles the disable after the client has enabled the producer again, half a
    /// minute later. The disable is placed where the client made it, so the first recovery, asked at the first alive
    /// after the enable, skips nothing the session dropped meanwhile.
    /// </summary>
    [Fact]
    public async Task ADisableTheActorHandlesLateIsPlacedWhereTheClientMadeIt()
    {
        var clock = new HarnessClock(false);
        var producers = new ProducersType(Harness.List(4320), clock);
        producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre,
            clock.GetUtcNow().ToUnixTimeMilliseconds() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        await using var harness = new ActorHarness(Settings(), clock: clock, producers: producers);
        harness.Open(1, MessageInterest.AllMessages);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.StateChanged && taken.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long disabledAt = harness.Now();
        harness.Producers.SetProducerState(Harness.Pre, false);
        try
        {
            await taken.Task.OrHang("the disable's fact taken");
            clock.Advance(TimeSpan.FromSeconds(30));
            harness.Producers.SetProducerState(Harness.Pre, true);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        finally
        {
            release.Set();
        }

        Stamp now = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, now.Wall, now, true);
        RecordedRequest request = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.NotNull(request.After);
        Assert.True(
            request.After <= DateTimeOffset.FromUnixTimeMilliseconds(disabledAt),
            "from no later than the disable the client made");
    }

    /// <summary>
    /// The client's thread is held at its reading of the clock for a disable, half a minute, while a session's
    /// dispatcher takes a live message of the producer, and drops it if the producer reads disabled. The clock is read
    /// before the disable is made, so whatever the session drops comes after that reading. With the client's start an
    /// hour ahead of the producer's clock and no alive before the disable, the disable is what places the first
    /// recovery's start, asked at the first alive after the enable: it skips nothing the session dropped.
    /// </summary>
    [Fact]
    public async Task AClientHeldAtItsReadingOfTheClockForADisableLetsTheRecoverySkipNothingDropped()
    {
        var wall = new HarnessClock(false);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var held = new HeldClock(wall, reading, release);
        var producers = new ProducersType(Harness.List(4320), held);
        producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre,
            wall.GetUtcNow().ToUnixTimeMilliseconds() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        await using var harness = new ActorHarness(Settings(), clock: held, producers: producers);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        var dropped = new List<long>();
        var disabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Thread(() =>
        {
            try
            {
                harness.Producers.SetProducerState(Harness.Pre, false);
            }
            finally
            {
                disabled.TrySetResult();
            }
        })
        {
            IsBackground = true
        };
        held.Hold(client);
        client.Start();
        try
        {
            await reading.Task.OrHang("the client at its reading of the clock");
            TakeOrDrop(session, harness.FeedClock, harness.Producers, dropped);
            wall.Advance(TimeSpan.FromSeconds(30));
        }
        finally
        {
            release.Set();
        }

        await disabled.Task.OrHang("the disable made");
        TakeOrDrop(session, harness.FeedClock, harness.Producers, dropped);
        wall.Advance(TimeSpan.FromSeconds(1));
        harness.Producers.SetProducerState(Harness.Pre, true);
        wall.Advance(TimeSpan.FromSeconds(1));

        Stamp now = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, now.Wall, now, true);
        RecordedRequest request = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.NotNull(request.After);
        Assert.True(
            request.After <= DateTimeOffset.FromUnixTimeMilliseconds(dropped[0]),
            $"from no later than the first message dropped, at {dropped[0]}");
    }

    /// <summary>
    /// The client disables and enables a producer just after the feed started, before the actor has handled the
    /// start, and a session drops what the producer sends meanwhile; the actor handles the start half a minute later,
    /// after both changes were made. The start counts from when the feed made it, before its transport opened, not
    /// from when the actor handled it, so the first recovery, with the client's start an hour ahead of the producer's
    /// clock, skips nothing the session dropped.
    /// </summary>
    [Fact]
    public async Task AStartTheActorHandlesAfterADisableAndAnEnableCountsFromWhenTheFeedStarted()
    {
        var clock = new HarnessClock(false);
        var producers = new ProducersType(Harness.List(4320), clock);
        producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre,
            clock.GetUtcNow().ToUnixTimeMilliseconds() + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        await using var harness = new ActorHarness(Settings(), clock: clock, producers: producers);
        harness.Open(1, MessageInterest.AllMessages);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Start && taken.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        harness.Actor.Start();
        long droppedAt;
        try
        {
            await taken.Task.OrHang("the start's fact taken");
            harness.Producers.SetProducerState(Harness.Pre, false);
            // what the producer sends now the session drops
            droppedAt = harness.Now();
            clock.Advance(TimeSpan.FromSeconds(30));
            harness.Producers.SetProducerState(Harness.Pre, true);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        finally
        {
            release.Set();
        }

        harness.Actor.Up();
        Stamp now = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, now.Wall, now, true);
        RecordedRequest request = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.NotNull(request.After);
        Assert.True(
            request.After <= DateTimeOffset.FromUnixTimeMilliseconds(droppedAt),
            "from no later than what the session dropped");
    }

    [Theory]
    [InlineData(404)]
    public async Task AStartTheApiAnsweredWithAStatusOfRejectionIsNotAskedAgain(int status)
    {
        (RecordedRequest first, RecordedRequest again) = await AskedAgainAfterARefusalWithAsync(status);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.NotNull(first.After);
        Assert.NotNull(again.After);
        Assert.True(
            again.After > first.After,
            "from the edge as it is five seconds on, not from the start the API rejected");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(400)]
    [InlineData(503)]
    public async Task AStartTheApiDidNotRejectIsAskedAgainFromTheSameStart(int status)
    {
        (RecordedRequest first, RecordedRequest again) = await AskedAgainAfterARefusalWithAsync(status);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.NotNull(first.After);
        Assert.Equal(first.After, again.After);
    }

    /// <summary>
    /// An alive that came while the client had the producer disabled tells the producer's clock alone: handed over
    /// after the client has enabled the producer again, it is no alive read since the enabling. The producer, whose
    /// first recovery completed while it was disabled, stays down at the ticks after the enable, and comes up once the
    /// recovery of what it dropped while it was disabled completes.
    /// </summary>
    [Fact]
    public async Task AnAliveThatCameWhileTheProducerWasDisabledReachesNothingAndBringsNothingUp()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        int counting = 0;
        int alivesHandled = 0;
        int released = 0;
        int ticks = 0;
        var ticksAfter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Alives && Volatile.Read(ref counting) == 1)
            {
                Interlocked.Increment(ref alivesHandled);
            }
            else if (fact is Fact.Tick && Volatile.Read(ref released) == 1)
            {
                if (Interlocked.Increment(ref ticks) == 3)
                {
                    ticksAfter.TrySetResult();
                }
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        // the marker was taken while the producer was enabled; the actor completes the recovery once it is disabled
        harness.Producers.SetProducerState(Harness.Pre, false);
        session.SnapshotComplete(Harness.Pre, first.RequestId);

        Volatile.Write(ref counting, 1);
        now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Actor.Barrier().OrHang("the alive handled");
        Assert.Equal(1, Volatile.Read(ref alivesHandled));
        Assert.Equal(0, harness.Actor.Counters().FactsFailed());
        harness.Producers.SetProducerState(Harness.Pre, true);
        Volatile.Write(ref released, 1);
        for (int i = 0; i < 3; i++)
        {
            await TickAsync(harness, clock);
        }

        await ticksAfter.Task.OrHang("ticks after the enable");
        Assert.DoesNotContain(
            harness.Told.Causes,
            change => change.ProducerId == Harness.Pre && !change.Down);
        Assert.True(harness.Producers.IsProducerDown(Harness.Pre));

        harness.Told.ForgetCauses();
        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery of the disabled time");
        Assert.NotEqual(first.RequestId, second.RequestId);
        session.SnapshotComplete(Harness.Pre, second.RequestId);
        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.False(up.Down);
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);
    }

    /// <summary>
    /// An alive the broker delivered while the client had the producer disabled, which the alive channel decodes and
    /// hands to the actor only once the client has enabled the producer again, counts in the enable epoch it was
    /// delivered in: it tells the producer's clock alone, so it is no alive read since the enabling. The producer,
    /// whose first recovery completed while it was disabled, stays down at the ticks after it, and comes up once the
    /// recovery of what it dropped while it was disabled completes.
    /// </summary>
    [Fact]
    public async Task AnAliveDeliveredWhileTheProducerWasDisabledBringsNothingUpWhenItIsDecodedAfterTheEnabling()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        int completeTaken = 0;
        var completeHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int counting = 0;
        int alivesHandled = 0;
        int handedOver = 0;
        int ticks = 0;
        var ticksAfter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.SnapshotComplete)
            {
                Volatile.Write(ref completeTaken, 1);
            }
            else if (fact is Fact.Tick && Volatile.Read(ref completeTaken) == 1)
            {
                // the actor's one thread took the tick after the snapshot complete: that is handled
                completeHandled.TrySetResult();
            }

            if (fact is Fact.Alives && Volatile.Read(ref counting) == 1)
            {
                Interlocked.Increment(ref alivesHandled);
            }
            else if (fact is Fact.Tick && Volatile.Read(ref handedOver) == 1)
            {
                if (Interlocked.Increment(ref ticks) == 3)
                {
                    ticksAfter.TrySetResult();
                }
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        // the marker was taken while the producer was enabled; the actor completes the recovery once it is disabled
        harness.Producers.SetProducerState(Harness.Pre, false);
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        harness.Actor.Wake();
        await completeHandled.Task.OrHang("the snapshot complete handled");
        long afterFirst = harness.Producers.GetProducer(Harness.Pre)!.GetLastMessageTimestamp();

        // delivered while the producer is disabled and decoded later: the alive dispatcher reads the count of
        // changes at the delivery and hands it over with the alive
        var queue = new SessionQueue(1000, 1L << 20, breaks: false);
        var handed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new AliveDispatcher(
            queue,
            1 << 20,
            new ClockOffsets(harness.Producers.IsKnown),
            new DelegateAliveFacts((producerId, generatedAt, markAt, received, subscribed, changes) =>
            {
                Volatile.Write(ref counting, 1);
                harness.Actor.Alive(producerId, generatedAt, markAt, received, subscribed, changes);
                Volatile.Write(ref handedOver, 1);
                handed.TrySetResult();
            }),
            harness.FeedClock);
        try
        {
            now = harness.Now();
            Stamp received = Stamp.Of(now);
            byte[] body = Encoding.UTF8.GetBytes(string.Create(
                CultureInfo.InvariantCulture,
                $"<alive product=\"1\" timestamp=\"{now}\" subscribed=\"1\"/>"));
            var delivery = new RawDelivery(
                body,
                body.Length,
                "-.-.-.alive.-.-.-.-",
                null,
                0,
                0,
                received,
                null,
                harness.Producers.StateChanges());
            Assert.Equal(Offer.Queued, queue.Offer(delivery));
            harness.Producers.SetProducerState(Harness.Pre, true);
            dispatcher.Start();
            await handed.Task.OrHang("the alive handed to the actor");
            await harness.Actor.Barrier().OrHang("the alive handed to the actor");
            for (int i = 0; i < 3; i++)
            {
                await TickAsync(harness, clock);
            }

            await ticksAfter.Task.OrHang("ticks after the alive was handed over");
            Assert.Equal(1, Volatile.Read(ref alivesHandled));
            Assert.Equal(0, harness.Actor.Counters().FactsFailed());
            Assert.DoesNotContain(
                harness.Told.Causes,
                change => change.ProducerId == Harness.Pre && !change.Down);
            Assert.True(harness.Producers.IsProducerDown(Harness.Pre));

            harness.Told.ForgetCauses();
            RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery of the disabled time");
            Assert.NotEqual(first.RequestId, second.RequestId);
            session.SnapshotComplete(Harness.Pre, second.RequestId);
            ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("a status change");
            Assert.False(up.Down);
            Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);

            // the late alive is no alive of the producer as it is now: what the machine notes of a current alive is
            // unchanged by it, and a current alive then moves it
            Assert.Equal(afterFirst, harness.Producers.GetProducer(Harness.Pre)!.GetLastMessageTimestamp());
            long current = harness.Now();
            harness.Actor.Alive(Harness.Pre, current, Stamp.Of(current), true);
            await harness.Actor.Barrier().OrHang("the current alive handled");
            Assert.Equal(current, harness.Producers.GetProducer(Harness.Pre)!.GetLastMessageTimestamp());
        }
        finally
        {
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the alive dispatcher ended");
        }
    }

    /// <summary>
    /// Alives of one producer the actor has not taken yet share a slot, which keeps only some of them. One the alive
    /// channel received while the client had the producer disabled tells the producer's clock alone, so it takes no
    /// place among those received after the enable: the first unsubscribed alive since the enable is handed over and
    /// gives up the recovery the producer accepted before and lost, and the next is asked for.
    /// </summary>
    [Fact]
    public async Task AnAliveReceivedWhileTheProducerWasDisabledTakesNoPlaceAmongTheAlivesReceivedAfterTheEnable()
    {
        await using var harness = new ActorHarness(Settings());
        harness.Open(1, MessageInterest.AllMessages);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
            else if (fact is Fact.StateChanged && taken.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        // the API's acceptance handled
        await answered.Task.OrHang("the answer handled");
        await harness.Actor.Barrier().OrHang("the answer handled");

        harness.Producers.SetProducerState(Harness.Pre, false);
        try
        {
            await taken.Task.OrHang("the disable's fact taken");
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
            harness.Producers.SetProducerState(Harness.Pre, true);
            // the producer lost the recovery it accepted, and says so; then something else subscribed it again
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("a request");
        Assert.NotEqual(first.RequestId, second.RequestId);
    }

    /// <summary>
    /// An unsubscribed alive received before the client disabled the producer waits in its slot while the actor holds
    /// the slot's fact; the client disables and enables the producer, and an unsubscribed alive and a subscribed one
    /// come. The machine ignores the alive from before the disable, so it takes no place among those received after
    /// the enable: the first unsubscribed alive since the enable is handed over, gives up the recovery the producer
    /// accepted before and lost, and the next is asked for.
    /// </summary>
    [Fact]
    public async Task AnAliveFromBeforeADisableAndAnEnableTakesNoPlaceAmongTheAlivesReceivedAfterTheEnable()
    {
        await using var harness = new ActorHarness(Settings());
        harness.Open(1, MessageInterest.AllMessages);
        int holds = 0;
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
            else if (fact is Fact.Alives && Volatile.Read(ref holds) == 1 && taken.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        // the API's acceptance handled
        await answered.Task.OrHang("the answer handled");
        await harness.Actor.Barrier().OrHang("the answer handled");

        Volatile.Write(ref holds, 1);
        try
        {
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
            // the actor has taken the slot's fact and holds it, the slot still open to join
            await taken.Task.OrHang("the slot's fact taken");
            harness.Producers.SetProducerState(Harness.Pre, false);
            harness.Producers.SetProducerState(Harness.Pre, true);
            // the producer lost the recovery it accepted, and says so; then something else subscribed it again
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("a request");
        Assert.NotEqual(first.RequestId, second.RequestId);
    }

    /// <summary>
    /// An alive's slot and its fact wait while the actor is busy with a tick; the client disables and enables the
    /// producer, and an unsubscribed alive comes, which starts the slot again. The slot's fact, queued before both
    /// changes, does not hand that alive over before their facts: the machine handles it after the enable, with the
    /// producer's state heard, and tells the producer down for it, after the enable's cause.
    /// </summary>
    [Fact]
    public async Task AnAliveThatStartsItsSlotAgainAfterADisableAndAnEnableIsHandledAfterTheirFacts()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.False(up.Down);

        int holds = 1;
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Tick && Interlocked.CompareExchange(ref holds, 0, 1) == 1)
            {
                taken.TrySetResult();
                release.Wait(cancellation);
            }
        };
        try
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            harness.Actor.Wake();
            await taken.Task.OrHang("the actor busy with a tick");
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
            harness.Producers.SetProducerState(Harness.Pre, false);
            harness.Producers.SetProducerState(Harness.Pre, true);
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        }
        finally
        {
            release.Set();
        }

        await harness.Actor.Barrier().OrHang("the facts handled");

        var causes = harness.Told.Causes.Select(change => change.Cause).ToList();
        int enabledAgain = causes.IndexOf(StatusCause.EnabledAgain);
        int unsubscribed = enabledAgain < 0 ? -1 : causes.IndexOf(StatusCause.Unsubscribed, enabledAgain + 1);
        Assert.True(
            enabledAgain >= 0 && unsubscribed > enabledAgain,
            "the enable's cause, then the unsubscribed alive's");
    }

    /// <summary>
    /// While the actor is busy with a tick, the client disables and enables the producer, the recovery the producer
    /// accepted before completes, and then an unsubscribed alive comes, in a slot of its own. The enable's fact does
    /// not hand that slot over ahead of the completion queued before it: the completion is handled first, and the
    /// recovery of the disabled time follows it at once. Handed over ahead of it, the alive gave up the recovery the
    /// completion was for, and the next waited for another alive.
    /// </summary>
    [Fact]
    public async Task AChangeOfTheProducersStateHandsNoAliveOverAheadOfACompletionQueuedBeforeIt()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int holds = 0;
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
            else if (fact is Fact.Tick && Volatile.Read(ref holds) == 1 && taken.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        // the API's acceptance handled
        await answered.Task.OrHang("the answer handled");
        await harness.Actor.Barrier().OrHang("the answer handled");

        Volatile.Write(ref holds, 1);
        try
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            harness.Actor.Wake();
            await taken.Task.OrHang("the actor busy with a tick");
            harness.Producers.SetProducerState(Harness.Pre, false);
            harness.Producers.SetProducerState(Harness.Pre, true);
            session.SnapshotComplete(Harness.Pre, first.RequestId);
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery of the disabled time");
        Assert.NotEqual(first.RequestId, second.RequestId);
    }

    /// <summary>
    /// As above, with the unsubscribed alive starting the slot of an alive from before the disable again: the actor
    /// holds that slot's fact, taken before the client disables and enables the producer and the completion is queued.
    /// The slot started again is handed over in the place of the alive that started it, after the completion, not in
    /// the place of the fact the actor holds, nor at the enable's fact.
    /// </summary>
    [Fact]
    public async Task AnAliveThatStartsItsSlotAgainIsHandedOverAfterACompletionQueuedBeforeIt()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int holds = 0;
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
            else if (fact is Fact.Alives && Volatile.Read(ref holds) == 1 && taken.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        // the API's acceptance handled
        await answered.Task.OrHang("the answer handled");
        await harness.Actor.Barrier().OrHang("the answer handled");

        Volatile.Write(ref holds, 1);
        try
        {
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
            // the actor has taken the slot's fact and holds it, the slot still open to join
            await taken.Task.OrHang("the slot's fact taken");
            harness.Producers.SetProducerState(Harness.Pre, false);
            harness.Producers.SetProducerState(Harness.Pre, true);
            session.SnapshotComplete(Harness.Pre, first.RequestId);
            now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery of the disabled time");
        Assert.NotEqual(first.RequestId, second.RequestId);
    }

    /// <summary>
    /// Prematch is up after a recovery from an hour back, its last two alives stamped four days ahead, two minutes apart and
    /// after the on-time one, so the offsets of the last minute say the producer's clock is four days ahead. The actor
    /// is held on the disable's fact: an on-time alive comes while the producer is disabled and the client enables it,
    /// and another on-time alive comes after. The disable's recovery is asked for when the enable's fact is handled,
    /// before the slot the second alive restarted: the offset of the on-time alive of the disabled time is not told
    /// yet, so the stateful recovery window, by the offsets the machine has, starts a day ahead of the producer's
    /// clock and the recovery asks from there, after what the producer sent during the disable.
    /// </summary>
    [Fact]
    public async Task AnAliveOnTimeDuringADisableCorrectsTheWindowBeforeTheRecoveryOfTheDisabledTimeIsAsked()
    {
        var clock = new HarnessClock(false);
        var producers = new ProducersType(Harness.List(4320), clock);
        producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre,
            clock.GetUtcNow().ToUnixTimeMilliseconds() - (long)TimeSpan.FromHours(1).TotalMilliseconds);
        await using var harness = new ActorHarness(
            WithInactivity(TimeSpan.FromMinutes(10), null),
            clock: clock,
            producers: producers);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
        };
        harness.StartUp();
        Stamp onTime = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, onTime.Wall, onTime, true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        await answered.Task.OrHang("the answer handled");
        await harness.Actor.Barrier().OrHang("the answer handled");
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        // twice, so that the on-time alive's offset, which a lone alive keeps, is no longer among the minute's
        for (int i = 0; i < 2; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(2));
            Stamp ahead = harness.FeedClock.Stamp();
            harness.Actor.Alive(
                Harness.Pre,
                ahead.Wall + (long)TimeSpan.FromDays(4).TotalMilliseconds,
                ahead.Wall,
                ahead,
                true);
            await harness.Actor.Barrier().OrHang("the alive handled");
        }

        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.StateChanged && taken.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        long disabledAt = harness.Now();
        try
        {
            harness.Producers.SetProducerState(Harness.Pre, false);
            await taken.Task.OrHang("the disable's fact taken");
            clock.Advance(TimeSpan.FromSeconds(1));
            Stamp whileDisabled = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, whileDisabled.Wall, whileDisabled, true);
            clock.Advance(TimeSpan.FromSeconds(1));
            harness.Producers.SetProducerState(Harness.Pre, true);
            clock.Advance(TimeSpan.FromSeconds(1));
            Stamp afterEnable = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, afterEnable.Wall, afterEnable, true);
        }
        finally
        {
            release.Set();
        }

        RecordedRequest second = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery of the disabled time");
        Assert.NotNull(second.After);
        Assert.True(
            second.After <= DateTimeOffset.FromUnixTimeMilliseconds(disabledAt),
            "the recovery of the disabled time asks from inside the window by the producer's real clock");
    }

    /// <summary>
    /// An unsubscribed alive was delivered while the producer was enabled, and reaches the actor once the client has
    /// disabled and enabled it: it counts for its offset alone, but it says the producer had stopped sending after the
    /// last subscribed alive, and a session took a message after that. The recovery of the disabled time asks from that
    /// message, and one more follows it from the last subscribed alive.
    /// </summary>
    [Fact]
    public async Task AnUnsubscribedAliveDeliveredBeforeADisableAndAnEnableStillTakesTheGapFromTheLastSubscribedAlive()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        await DisabledAfterAMessageAsync(harness, clock, session, lastSubscribed);
        // delivered before the disable, which is the last change
        long delivered = harness.Producers.StateChanges() - 1;
        harness.Producers.SetProducerState(Harness.Pre, true);
        await harness.Actor.Barrier().OrHang("the enable handled");
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, now, Stamp.Of(now), false, delivered);

        DateTimeOffset? lastAsked = null;
        for (int i = 0; i < 4; i++)
        {
            RecordedRequest asked = await harness.Requests.NextAsync().OrHang("a request");
            if (asked.Producer != "pre")
            {
                continue;
            }

            lastAsked = asked.After;
            if (lastAsked == null || lastAsked <= DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed))
            {
                break;
            }

            session.SnapshotComplete(Harness.Pre, asked.RequestId);
        }

        Assert.True(
            lastAsked == null || lastAsked <= DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed),
            $"a recovery from the last subscribed alive {lastSubscribed}, asked from {lastAsked}");
    }

    /// <summary>
    /// An unsubscribed alive is queued while the producer is enabled, and the actor is held while the client disables
    /// and enables the producer and a subscribed alive comes: the subscribed alive counts in the new epoch and starts
    /// the slot again, which forgets the unsubscribed one that counted when it came. It still says the producer had
    /// stopped sending after the last subscribed alive, and a session took a message after that: a recovery from the
    /// last subscribed alive follows the one of the disabled time.
    /// </summary>
    [Fact]
    public async Task AnUnsubscribedAliveQueuedBeforeADisableAndAnEnableStillTakesTheGapOnceASubscribedAliveRestartsItsSlot()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        harness.Actor.Alive(Harness.Live, lastSubscribed, Stamp.Of(lastSubscribed), true);
        RecordedRequest one = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest two = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(ProducerOf(one), one.RequestId);
        session.SnapshotComplete(ProducerOf(two), two.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        // a point is never published past the producer's now
        long wait = later + 1 - harness.Now();
        if (wait > 0)
        {
            clock.Advance(TimeSpan.FromMilliseconds(wait));
        }

        session.Processed(Harness.Pre, later + 60_000, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message handled");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed message && message.ProducerId == 99 && entered.TrySetResult())
            {
                release.Wait(cancellation);
            }
        };
        session.Processed(99, 1, Stamp.Of(1), 0);
        await entered.Task.OrHang("the actor held");
        try
        {
            long unsubscribedAt = harness.Now();
            harness.Actor.Alive(Harness.Pre, unsubscribedAt, unsubscribedAt, Stamp.Of(unsubscribedAt), false);
            harness.Producers.SetProducerState(Harness.Pre, false);
            harness.Producers.SetProducerState(Harness.Pre, true);
            long subscribedAt = harness.Now();
            harness.Actor.Alive(Harness.Pre, subscribedAt, subscribedAt, Stamp.Of(subscribedAt), true);
        }
        finally
        {
            release.Set();
        }

        DateTimeOffset? lastAsked = null;
        for (int i = 0; i < 4; i++)
        {
            RecordedRequest asked = await harness.Requests.NextAsync().OrHang("a request");
            if (asked.Producer != "pre")
            {
                continue;
            }

            lastAsked = asked.After;
            if (lastAsked == null || lastAsked <= DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed))
            {
                break;
            }

            session.SnapshotComplete(Harness.Pre, asked.RequestId);
        }

        Assert.True(
            lastAsked == null || lastAsked <= DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed),
            $"a recovery from the last subscribed alive {lastSubscribed}, asked from {lastAsked}");
    }

    /// <summary>
    /// An unsubscribed alive comes as the client enables the producer, after the enable is written and before its fact
    /// is posted, so the fact of its slot finds it waiting for the enable. The enable's fact hands the slot over, and
    /// the alive takes the resume point back to the last subscribed alive.
    /// </summary>
    [Fact]
    public async Task AnAliveBetweenAChangeAndItsFactWaitsForTheChangeAndIsHandedOverAfterIt()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        ProducerView held = await DisabledAfterAMessageAsync(harness, clock, session, lastSubscribed);

        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Producers.AfterStateWritten = () =>
        {
            written.TrySetResult();
            release.Wait(cancellation);
        };
        var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Thread(() =>
        {
            try
            {
                harness.Producers.SetProducerState(Harness.Pre, true);
            }
            finally
            {
                enabled.TrySetResult();
            }
        })
        {
            IsBackground = true
        };
        client.Start();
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
        }
        finally
        {
            release.Set();
        }

        await enabled.Task.OrHang("the enable made");
        harness.Producers.AfterStateWritten = () => { };
        await harness.Actor.Barrier().OrHang("the enable handled");
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed),
            held.GetTimestampForRecovery());
    }

    /// <summary>
    /// As <see cref="AnAliveBetweenAChangeAndItsFactWaitsForTheChangeAndIsHandedOverAfterIt"/>, but the machine fails
    /// while it handles the enable's fact, after it has stored the epoch: one fact failed, and the waiting alive is
    /// handed over all the same.
    /// </summary>
    [Fact]
    public async Task AnAliveBetweenAChangeAndItsFactIsHandedOverAllTheSameWhenTheMachineFailsOnTheChange()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        ProducerView held = await DisabledAfterAMessageAsync(harness, clock, session, lastSubscribed);

        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.StateChanged { Enabled: true })
            {
                clock.ThrowOnceOnGetUtcNow();
            }
        };
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Producers.AfterStateWritten = () =>
        {
            written.TrySetResult();
            release.Wait(cancellation);
        };
        var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Thread(() =>
        {
            try
            {
                harness.Producers.SetProducerState(Harness.Pre, true);
            }
            finally
            {
                enabled.TrySetResult();
            }
        })
        {
            IsBackground = true
        };
        client.Start();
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
        }
        finally
        {
            release.Set();
        }

        await enabled.Task.OrHang("the enable made");
        harness.Producers.AfterStateWritten = () => { };
        await harness.Actor.Barrier().OrHang("the enable handled");
        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(lastSubscribed),
            held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AWallClockSetBackStopsNeitherTheTicksNorTheTurns()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(Settings(), clock: clock, split: true);
        Channel<long> ticks = Channel.CreateUnbounded<long>();
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Tick)
            {
                ticks.Writer.TryWrite(harness.Actor.Turns());
            }
        };
        harness.Actor.Start();
        await ticks.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the first tick");

        // an hour back, with nothing posted to wake the actor: its ticks of 10 ms go on
        clock.StepWall(TimeSpan.FromHours(-1));
        long stepped = harness.FeedClock.MonoNanos();
        for (int i = 0; i < 5; i++)
        {
            clock.AdvanceMono(TimeSpan.FromMilliseconds(10));
            await ticks.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a tick");
        }

        Assert.InRange(harness.Actor.TurnedAt(), stepped + 1, harness.FeedClock.MonoNanos());
    }

    [Fact]
    public async Task ASessionsFactsAreHandledWithTheStampsTheyWerePostedWithNotOnesReadWhenHandled()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(Settings(), clock: clock, split: true);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, true);
        var processedAt = new Stamp(2_000_000, 17);
        var aliveAt = new Stamp(3_000_000, 23);
        session.Processed(Harness.Pre, 1_900_000, processedAt, 0);
        session.Alive(Harness.Pre, 2_900_000, aliveAt, true);
        var handled = new ConcurrentBag<Stamp>();
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed processed)
            {
                handled.Add(processed.Taken);
                if (Interlocked.Increment(ref count) == 2)
                {
                    posted.TrySetResult();
                }
            }
            else if (fact is Fact.SessionAlive alive)
            {
                handled.Add(alive.Taken);
                if (Interlocked.Increment(ref count) == 2)
                {
                    posted.TrySetResult();
                }
            }
        };

        // both clocks an hour on by the time the actor handles them
        clock.Advance(TimeSpan.FromHours(1));
        harness.Actor.Start();
        await posted.Task.OrHang("both handled");

        Assert.Equal(2, handled.Count);
        Assert.Contains(processedAt, handled);
        Assert.Contains(aliveAt, handled);
    }

    [Fact]
    public async Task TheProducerAndCheckpointTakeThePostedStampsOfQueuedSessionFactsNotTheHandlingClock()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(Settings(), clock: clock, split: true);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, true);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the session opened");

        long posted = harness.Now();
        Stamp processedTaken = harness.FeedClock.Stamp();
        long processedGenerated = posted - 5_000;
        // the clock moves between the two takes, so the last message timestamp tells their stamps apart
        clock.Advance(TimeSpan.FromSeconds(1));
        Stamp aliveTaken = harness.FeedClock.Stamp();
        long aliveGenerated = posted - 3_000;
        // ahead of the SDK's clock when it was taken, so the checkpoint stops at that reading
        long aheadGenerated = posted + 2_000;
        ProducerView producer = harness.Producers.GetProducer(Harness.Pre)!;
        long checkpointAfterProcessed = -1;
        long generatedAfterProcessed = -1;
        long messageAfterProcessed = -1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.SessionAlive { ProducerId: Harness.Pre })
            {
                checkpointAfterProcessed = harness.Machine.Checkpoint(1, Harness.Pre);
                generatedAfterProcessed = producer.GetLastProcessedMessageGenTimestamp();
                messageAfterProcessed = producer.GetLastMessageTimestamp();
            }
        };

        await harness.PostedTogetherAsync(() =>
        {
            session.Processed(Harness.Pre, processedGenerated, processedTaken, 0);
            session.Alive(Harness.Pre, aliveGenerated, aliveTaken, true);
            session.Alive(Harness.Live, aheadGenerated, aliveTaken, true);
            clock.Advance(TimeSpan.FromHours(1));
        });

        Assert.Equal(processedTaken.Wall, messageAfterProcessed);
        Assert.Equal(processedGenerated, generatedAfterProcessed);
        Assert.Equal(processedGenerated, checkpointAfterProcessed);
        Assert.Equal(processedTaken.Wall, producer.GetLastMessageTimestamp());
        Assert.Equal(aliveGenerated, producer.GetLastProcessedMessageGenTimestamp());
        Assert.Equal(aliveGenerated, harness.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(aliveTaken.Wall, harness.Machine.Checkpoint(1, Harness.Live));
    }

    [Fact]
    public async Task AnAliveIsHandledWithTheStampItWasPostedWithNotOneReadWhenHandled()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(Settings(), clock: clock, split: true);
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Alives)
            {
                posted.TrySetResult();
            }
        };
        harness.Actor.Start();
        harness.Actor.Up();
        harness.Actor.Alive(Harness.Pre, 1_900_000, new Stamp(2_000_000, 17), true);
        clock.Advance(TimeSpan.FromHours(1));
        await posted.Task.OrHang("the alive handled");
        // closing waits for the actor's thread, which has taken the alive: it is done with it
        await harness.Actor.Close().OrHang("the close");

        Assert.True(
            harness.Producers.GetProducer(Harness.Pre)!.GetLastMessageTimestamp() == 2_000_000,
            "the posted stamp's wall reading, not the clock's now");
    }

    /// <summary>
    /// Seventy alives of a producer joined in one slot while the actor is busy: the slot keeps the newest sixty-four
    /// for their offsets, as the machine keeps no more, and the first apart. The machine's own cap hides the slot's
    /// from anything the machine does, so the slot is looked at directly: it bounds what a flood holds.
    /// </summary>
    [Fact]
    public void AnAliveSlotKeepsTheNewestSixtyFourAlivesOfAFlood()
    {
        var first = new AliveSlot.Seen(1, 1, Stamp.Of(1), true, 0);
        var slot = new AliveSlot(1);
        slot.Add(first, true);
        for (long stamp = 2; stamp <= 70; stamp++)
        {
            slot.Add(new AliveSlot.Seen(stamp, stamp, Stamp.Of(stamp), true, 0), true);
        }

        Assert.Equal(
            Enumerable.Range(7, 64).Select(stamp => (long)stamp),
            slot.All().Select(alive => alive.GeneratedAt));
        Assert.Equal(first, slot.First());
    }

    /// <summary>
    /// An alive delivered while the client had the producer disabled joins its slot for its offset alone: the offsets
    /// have it, but it is not among what the slot hands the machine as alives, nor what the closing actor reads to
    /// find a lane that turned quiet, so it is no evidence that a session is late; nor does it place the producer's
    /// clock before the first alive.
    /// </summary>
    [Fact]
    public void AnAliveOfADisabledEpochIsInTheSlotForItsOffsetAlone()
    {
        var disabled = new AliveSlot.Seen(1, 1, Stamp.Of(1), true, 1);
        var enabled = new AliveSlot.Seen(2, 2, Stamp.Of(2), false, 2);
        var slot = new AliveSlot(1);

        slot.Add(disabled, false);
        Assert.Equal(new[] { disabled }, slot.All());
        Assert.Empty(slot.InOrder());
        Assert.Null(slot.First());
        Assert.Null(slot.Lowest());

        slot.Add(enabled, true);
        Assert.Equal(new[] { disabled, enabled }, slot.All());
        Assert.Equal(new[] { enabled }, slot.InOrder());
        Assert.Equal(enabled, slot.First());
        Assert.Equal(enabled, slot.Lowest());
    }

    /// <summary>
    /// The enable's fact fails on its first read of the clock. The disabled time's gaps are open all the same, and the
    /// producer is no longer disabled for the machine: the next alive asks for the recovery. Before, the change was
    /// half made: the producer stayed disabled for the machine, and nothing was asked for again.
    /// </summary>
    [Fact]
    public async Task AFailedReadOfTheClockAtTheEnableLeavesTheGapsToTheNextAlive()
    {
        var clock = new HarnessClock(false);
        var failing = new FailingTimeProvider(clock);
        await using var harness = new ActorHarness(Settings(), clock: failing);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, true);
        harness.StartUp();
        long lastSubscribed = harness.Now();
        await DisabledAfterAMessageAsync(harness, clock, session, lastSubscribed);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.StateChanged { Enabled: true })
            {
                failing.FailNextOnCurrentThread();
            }
        };
        harness.Producers.SetProducerState(Harness.Pre, true);
        await harness.Actor.Barrier().OrHang("the enable handled");
        Assert.True(harness.Actor.Counters().FactsFailed() == 1, "the enable's fact failed");
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, now, Stamp.Of(now), true);

        RecordedRequest asked = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.True(asked.Producer == "pre", "the disabled time recovered at the next alive");
    }

    [Fact]
    public async Task ASessionThatLagsWithTheResetsSpentAndCatchesUpIsTold()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Settings() with { StaleWindow = TimeSpan.Zero, Resets = 0 };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.PrematchMessagesOnly);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("producer pre up");
        Assert.False(up.Down);
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);

        long asked = harness.Actor.Counters().Requested();
        Stale(harness, session);
        Assert.Equal("session 1 lagging", await harness.Told.NextOtherAsync().OrHang("the lag told"));
        clock.Advance(TimeSpan.FromMilliseconds(10));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick handled");
        Assert.True(harness.Producers.IsProducerDown(Harness.Pre), "down while the session is late");
        Assert.Equal(asked, harness.Actor.Counters().Requested());

        long later = harness.Now();
        session.Processed(Harness.Pre, later, Stamp.Of(later + 3), 0);
        Assert.Equal("session 1 caught up", await harness.Told.NextOtherAsync().OrHang("the catch-up told"));
        clock.Advance(TimeSpan.FromMilliseconds(10));
        harness.Actor.Wake();
        RecordedRequest recovery = await harness.Requests.NextAsync().OrHang("the recovery after the delay");
        session.SnapshotComplete(Harness.Pre, recovery.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        clock.Advance(TimeSpan.FromMilliseconds(10));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("everything handled");
        Assert.Equal(asked + 1, harness.Actor.Counters().Requested());
        Assert.False(harness.Producers.IsProducerDown(Harness.Pre), "up after the recovery");
        Assert.Equal(LaggedThenCaughtUp, harness.Told.Others);
    }

    [Fact]
    public async Task ASafetyNetRequestTheApiRefusedIsToldAndResetsNothing()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Settings() with { StaleWindow = TimeSpan.Zero };
        var transport = new FakeTransport();
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.PrematchMessagesOnly, transport);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("the first request");
        session.SnapshotComplete(Harness.Pre, first.RequestId);
        ProducerStatusChange up = await harness.Told.NextCauseAsync().OrHang("producer pre up");
        Assert.False(up.Down);
        Assert.Equal(StatusCause.FirstRecoveryCompleted, up.Cause);

        harness.Requests.OnSend = (_, _) =>
            Task.FromResult<RequestOutcome>(new RequestOutcome.Failed(null, "503"));
        Stale(harness, session);
        await harness.Requests.NextAsync().OrHang("the net's request");
        string told = await harness.Told.NextOtherAsync().OrHang("the refusal told");
        Assert.StartsWith("session 1 not reset for producer 1: ", told);
        await harness.Actor.Barrier().OrHang("the refusal handled");
        Assert.Equal(0, transport.ResetAttempts);
        Assert.Equal(1, harness.Actor.Counters().ResetRequestsFailed());
    }

    [Fact]
    public async Task ARecoveryInFlightKeepsItsIdWhileMoreEndedOnesThanTheFilterKeepsAreIssued()
    {
        await using var harness = new ActorHarness(Settings(), issuedKept: 8);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest recovery = await harness.Requests.NextAsync().OrHang("the producer's recovery");

        // far more requests than the filter keeps, each ended, while the recovery's snapshot is on its way
        for (int i = 0; i < 20; i++)
        {
            await EndedEventRecoveryAsync(harness, session);
        }

        session.SnapshotComplete(recovery.ProducerId, recovery.RequestId);

        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Actor.Barrier().OrHang("everything handled");
        // recoveries completed
        Assert.Equal(1, harness.Actor.Counters().Completed());
        // snapshot completes dropped as strays
        Assert.Equal(0, harness.Actor.Counters().UnknownCompletions());
        // no recovery asked for again
        Assert.Equal(21, harness.Requests.Count);
    }

    [Fact]
    public async Task AnEventRecoveryIsRefusedWhileTheEventsSinkHasTheBoundOfCompletionsUndelivered()
    {
        await using var harness = new ActorHarness(Settings());
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Requests.NextAsync().OrHang("the producer's request");

        harness.Told.Undelivered = RecoveryMachine.MaxPendingCompletions;
        // refused: the sink's completions count, through the actor's guard
        Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refusal"));

        harness.Told.Undelivered = RecoveryMachine.MaxPendingCompletions - 1;
        // room for one
        Assert.IsType<EventRecoveryReply.Accepted>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the acceptance"));
    }

    /// <summary>A sink that throws on the count, even an error, is counted as holding none: it does not stop the machine.</summary>
    [Fact]
    public async Task AnEventsSinkThatThrowsOnTheCountOfUndeliveredCompletionsIsTakenToHoldNone()
    {
        await using var harness = new ActorHarness(Settings());
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Requests.NextAsync().OrHang("the producer's request");

        harness.Told.UndeliveredFails = new InvalidOperationException("the sink is broken");
        // accepted: the failing count is none
        Assert.IsType<EventRecoveryReply.Accepted>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the acceptance"));

        harness.Told.UndeliveredFails = new NotSupportedException("the sink is broken, even an error");
        // accepted: an error is none as well
        Assert.IsType<EventRecoveryReply.Accepted>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the acceptance"));
        // both reached the API
        Assert.Equal(2, harness.Actor.Counters().EventRequested());
    }

    [Fact]
    public async Task TheIdsOfEventRecoveriesInFlightAreKeptToo()
    {
        await using var harness = new ActorHarness(Settings(), issuedKept: 8);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest recovery = await harness.Requests.NextAsync().OrHang("the producer's recovery");
        var open = new List<long>();
        for (int i = 0; i < 3; i++)
        {
            EventRecoveryReply answer = await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false)
                .OrHang("the event reply");
            long requestId = Assert.IsType<EventRecoveryReply.Accepted>(answer).RequestId;
            open.Add(requestId);
            RecordedRequest call = await harness.Requests.NextAsync().OrHang("the event request");
            Assert.Equal(requestId, call.RequestId);
        }

        for (int i = 0; i < 20; i++)
        {
            await EndedEventRecoveryAsync(harness, session);
        }

        foreach (long requestId in open)
        {
            session.SnapshotComplete(Harness.Pre, requestId);
            Assert.Equal(
                "event recovery " + requestId + " completed",
                await harness.Told.NextOtherAsync().OrHang("event recovery " + requestId));
        }

        session.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        // snapshot completes dropped as strays
        Assert.Equal(0, harness.Actor.Counters().UnknownCompletions());
    }

    [Fact]
    public async Task TheIdsOfRecoveriesThatEndedAreStillCapped()
    {
        await using var harness = new ActorHarness(Settings(), issuedKept: 8);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest recovery = await harness.Requests.NextAsync().OrHang("the producer's recovery");
        long first = await EndedEventRecoveryAsync(harness, session);
        for (int i = 0; i < 40; i++)
        {
            await EndedEventRecoveryAsync(harness, session);
        }

        await harness.Actor.Barrier().OrHang("everything handled");
        // the recovery in flight and the ended ones the filter keeps
        Assert.Equal(8, harness.Actor.IssuedSize());

        // the recovery ends, and is forgotten with the next ones as any ended id is
        session.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        for (int i = 0; i < 20; i++)
        {
            await EndedEventRecoveryAsync(harness, session);
        }

        await harness.Actor.Barrier().OrHang("everything handled");
        // the ended ones the filter keeps
        Assert.Equal(8, harness.Actor.IssuedSize());
        long strays = harness.Actor.Counters().UnknownCompletions();
        session.SnapshotComplete(Harness.Pre, first);
        session.SnapshotComplete(Harness.Pre, recovery.RequestId);
        // completes of the ids it forgot
        Assert.Equal(strays + 2, harness.Actor.Counters().UnknownCompletions());
    }

    [Fact]
    public async Task TheIdsOfRecoveriesInFlightAreKeptEvenWhenThereAreMoreThanTheCap()
    {
        await using var harness = new ActorHarness(Settings(), issuedKept: 8);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest recovery = await harness.Requests.NextAsync().OrHang("the producer's recovery");
        var open = new List<long>();
        for (int i = 0; i < 10; i++)
        {
            EventRecoveryReply answer = await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false)
                .OrHang("the event reply");
            long requestId = Assert.IsType<EventRecoveryReply.Accepted>(answer).RequestId;
            open.Add(requestId);
            RecordedRequest call = await harness.Requests.NextAsync().OrHang("the event request");
            Assert.Equal(requestId, call.RequestId);
        }

        await harness.Actor.Barrier().OrHang("everything handled");
        // the recovery and the ten event recoveries in flight, none of them forgotten for the cap of 8
        Assert.Equal(11, harness.Actor.IssuedSize());

        foreach (long requestId in open)
        {
            session.SnapshotComplete(Harness.Pre, requestId);
            Assert.Equal(
                "event recovery " + requestId + " completed",
                await harness.Told.NextOtherAsync().OrHang("event recovery " + requestId));
        }

        session.SnapshotComplete(recovery.ProducerId, recovery.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        // snapshot completes dropped as strays
        Assert.Equal(0, harness.Actor.Counters().UnknownCompletions());
    }

    [Fact]
    public async Task AnEventRecoveryAnswersOnTheCallersFutureAndCompletesOnItsSnapshotComplete()
    {
        await using var harness = new ActorHarness(Settings());
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        Task<EventRecoveryReply> reply = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, true);
        EventRecoveryReply answer = await reply.OrHang("the reply");
        long requestId = Assert.IsType<EventRecoveryReply.Accepted>(answer).RequestId;
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("the request");
        Assert.Equal("stateful " + Harness.Match, request.Path);
        Assert.Equal(request.RequestId, requestId);
        session.SnapshotComplete(Harness.Live, request.RequestId);
        Assert.Equal(
            "event recovery " + requestId + " completed",
            await harness.Told.NextOtherAsync().OrHang("the completion"));
    }

    [Fact]
    public async Task AnEventRecoverysStatusIsReadFromAnotherThreadAsTheActorMovesIt()
    {
        await using var harness = new ActorHarness(Settings());
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        Task<EventRecoveryReply> reply = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        EventRecoveryReply answer = await reply.OrHang("the reply");
        long requestId = Assert.IsType<EventRecoveryReply.Accepted>(answer).RequestId;
        EventRecoveryStatus? pending = harness.Actor.RecoveryStatus(requestId);
        Assert.NotNull(pending);
        Assert.Equal(EventRecoveryStatus.State.Pending, pending.StateValue);
        Assert.Equal(Harness.Match, pending.EventId);
        // an id never asked for
        Assert.Null(harness.Actor.RecoveryStatus(requestId + 1));

        session.SnapshotComplete(Harness.Live, requestId);
        await harness.Actor.Barrier().OrHang("the snapshot complete handled");
        EventRecoveryStatus? completed = harness.Actor.RecoveryStatus(requestId);
        Assert.NotNull(completed);
        Assert.Equal(EventRecoveryStatus.State.Completed, completed.StateValue);
    }

    /// <summary>
    /// In Java the send task is held in the executor and run by the test, and the actor is held in a slow listener.
    /// Here the REST call is held by a task the fake API returns, and the actor is held in its cause hook. The answer
    /// is completed on a thread of the pool, where what awaits it runs inside the completion: once that returns, the
    /// worker has handed the answer over, and the actor is still held.
    /// </summary>
    [Fact]
    public async Task AnAnswerReachesTheActorEvenWithItsControlQueueFull()
    {
        await using var harness = new ActorHarness(Settings(), controlCapacity: 4, sampleCapacity: 4);
        var answerHold = new TaskCompletionSource<RequestOutcome>();
        harness.Requests.OnSend = (call, _) => call is IOutbox.Call.Event
            ? answerHold.Task
            : Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(null));
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        Task<EventRecoveryReply> reply = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        RecordedRequest eventRequest = await harness.Requests.NextAsync().OrHang("the event request");

        var wedged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wedge = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        int once = 0;
        harness.Told.OnCause = _ =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                wedged.TrySetResult();
                wedge.Wait(cancellation);
            }
        };
        long now = harness.Now();
        // a status change the listener holds the actor's thread in, then a full control queue
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        await wedged.Task.OrHang("the actor wedged");
        while (harness.Actor.Counters().FactsDropped() == 0)
        {
            _ = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        }

        long dropped = harness.Actor.Counters().FactsDropped();
        await Task.Run(() => answerHold.SetResult(new RequestOutcome.Accepted(null)), cancellation)
            .OrHang("the answer handed over");
        // the answer not among the dropped
        Assert.Equal(dropped, harness.Actor.Counters().FactsDropped());
        Assert.False(reply.IsCompleted);
        wedge.Set();
        EventRecoveryReply answer = await reply.OrHang("the reply");
        Assert.Equal(eventRequest.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(answer).RequestId);
    }

    /// <summary>
    /// In Java the send task is held until the caller has chained. Here the API's answer is held. The chained step
    /// runs on the thread that completes the reply, and blocks it.
    /// </summary>
    [Fact]
    public async Task WhatACallerChainsToItsReplyNeverRunsOnTheActor()
    {
        await using var harness = new ActorHarness(Settings());
        var answerHold = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (call, _) => call is IOutbox.Call.Event
            ? answerHold.Task
            : Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(null));
        using var up = new ManualResetEventSlim(false);
        harness.Told.OnCause = change =>
        {
            if (change.ProducerId == Harness.Pre && !harness.Producers.IsProducerDown(Harness.Pre))
            {
                up.Set();
            }
        };
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        // a caller that waits, in what it chains to its reply, for the actor to handle a later fact
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool sawUp = false;
        Task chained = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false).ContinueWith(
            _ =>
            {
                entered.TrySetResult();
                up.Wait(cancellation);
                sawUp = !harness.Producers.IsProducerDown(Harness.Pre);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            InlineScheduler.Instance);
        await harness.Requests.NextAsync().OrHang("the event request");
        try
        {
            answerHold.SetResult(new RequestOutcome.Accepted(null));
            await entered.Task.OrHang("the caller's step");

            long now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
            RecordedRequest recovery = await harness.Requests.NextAsync().OrHang("the producer's recovery");
            session.SnapshotComplete(Harness.Pre, recovery.RequestId);
            await chained.OrHang("the chained step");
        }
        finally
        {
            up.Set();
        }

        // the actor went on while the caller waited
        Assert.True(sawUp, "the actor went on while the caller waited");
    }

    [Fact]
    public async Task AnAliveIsNeverDroppedForWantOfRoom()
    {
        // not started: nothing takes from the queues, and the requests' queue holds two
        await using var harness = new ActorHarness(Settings(), controlCapacity: 2, sampleCapacity: 2);
        harness.Open(1, MessageInterest.AllMessages);
        Assert.False(harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).IsCompleted);
        Assert.False(harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).IsCompleted);
        // the third, with no room
        var refused = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refusal"));
        Assert.Equal("the recovery actor's queue is full", refused.Reason);
        // the only word of a gap
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), false);
        Assert.Equal(1, harness.Actor.Counters().FactsDropped());
        harness.StartUp();
        ProducerStatusChange status = await harness.Told.NextCauseAsync().OrHang("a status change");
        Assert.Equal(StatusCause.Unsubscribed, status.Cause);
    }

    /// <summary>
    /// In Java the actor is held while it hands the event recovery request to the executor. Here it is held at the
    /// start of handling that request fact, with BeforeHandle, since there is no executor to hold.
    /// </summary>
    [Fact]
    public async Task ASamplePostedAfterAnEssentialFactIsNotHandledBeforeIt()
    {
        await using var harness = new ActorHarness(Settings());
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedRequest first = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(first.ProducerId, first.RequestId);
        session.SnapshotComplete(second.ProducerId, second.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");

        // the actor held inside a request, partway through a turn
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        var order = new List<Fact>();
        harness.Actor.BeforeHandle = fact =>
        {
            lock (order)
            {
                order.Add(fact);
            }

            if (fact is Fact.RecoverEvent)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        Task<EventRecoveryReply> reply = harness.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        Assert.False(reply.IsCompleted);
        await entered.Task.OrHang("the actor held in the request");
        // the channel is lost, and the new one delivers at once
        long newer = harness.Now() + 60_000;
        session.ChannelLost();
        session.ChannelReopened();
        session.Processed(Harness.Pre, newer, Stamp.Of(newer), 0);
        release.Set();

        RecordedRequest recovery = await harness.Requests.NextAsync().OrHang("a request");
        while (!(recovery.Path == "recovery" && recovery.Producer == "pre"))
        {
            recovery = await harness.Requests.NextAsync().OrHang("a request");
        }

        await harness.Actor.Barrier().OrHang("the facts handled");
        List<string> seen;
        lock (order)
        {
            seen = order
                .Where(fact => fact is Fact.RecoverEvent or Fact.ChannelLost or Fact.ChannelReopened or Fact.Processed)
                .Select(fact => fact switch
                {
                    Fact.RecoverEvent => "request",
                    Fact.ChannelLost => "lost",
                    Fact.ChannelReopened => "reopened",
                    _ => "sample"
                })
                .ToList();
        }

        Assert.Equal(RequestLostReopenedSample, seen);

        // the session took nothing since its first recoveries completed: what it took before their snapshot
        // completes may not have been handled yet, so the loss may start before them, at a full snapshot
        DateTimeOffset? after = recovery.After;
        Assert.True(
            after == null || after.Value.ToUnixTimeMilliseconds() < newer,
            "from before the new channel's message, which came after the loss: " + after);
    }

    [Fact]
    public async Task AStreamOfEventRecoveryRequestsHoldsUpNoTurn()
    {
        await using var harness = new ActorHarness(Settings());
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        // each request taken posts the next, so the requests' queue is never empty
        var turnsSeen = new HashSet<long>();
        int left = 2_500;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeRequestPoll = () =>
        {
            if (Volatile.Read(ref left) > 0)
            {
                turnsSeen.Add(harness.Actor.Turns());
            }

            if (Interlocked.Decrement(ref left) >= 0)
            {
                _ = harness.Actor.RecoverEvent(9, Harness.Match, false);
            }
            else
            {
                done.TrySetResult();
            }
        };
        _ = harness.Actor.RecoverEvent(9, Harness.Match, false);
        await done.Task.OrHang("the stream's end");
        // turns the stream ran through
        Assert.True(turnsSeen.Count >= 3, "turns the stream ran through");
    }

    [Fact]
    public async Task AFullQueueDropsAndCountsInsteadOfWaiting()
    {
        // not started: nothing takes from the queues
        await using var harness = new ActorHarness(Settings(), controlCapacity: 2, sampleCapacity: 2);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        session.Processed(Harness.Pre, 1, Stamp.Of(1), 0);
        session.Processed(Harness.Pre, 2, Stamp.Of(2), 0);
        session.Processed(Harness.Pre, 3, Stamp.Of(3), 0);
        // a sample with no room
        Assert.Equal(1, harness.Actor.Counters().FactsDropped());
        Assert.False(harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).IsCompleted);
        Assert.False(harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).IsCompleted);
        // an event recovery with no room
        var refused = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refusal"));
        Assert.Equal("the recovery actor's queue is full", refused.Reason);
        Assert.Equal(2, harness.Actor.Counters().FactsDropped());

        // what would leave the state wrong for good is never dropped, and keeps its order
        harness.Actor.Down("lost");
        session.SnapshotComplete(Harness.Pre, 1);
        session.ChannelLost();
        session.ChannelReopened();
        harness.Open(2, MessageInterest.AllMessages);
        Assert.Equal(2, harness.Actor.Counters().FactsDropped());
        harness.StartUp();
        ProducerStatusChange first = await harness.Told.NextCauseAsync().OrHang("a status change");
        // the lost connection, first
        Assert.Equal(StatusCause.ConnectionLost, first.Cause);
    }

    [Fact]
    public async Task AResetIsReportedDoneOnlyOnceTheSessionHasAChannelAgain()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { ReopenLater = true };
        await using var harness = new ActorHarness(Settings() with { StaleWindow = TimeSpan.Zero }, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);
        // the new channel cannot be opened at once: the transport opens it later
        Stale(harness, session);
        RecordedRequest netPre = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the net's request of pre");
        RecordedRequest netLive = await harness.Requests.NextForAsync(Harness.Live).OrHang("the net's request of live");
        long asked = harness.Actor.Counters().Requested();
        await transport.ResetCalled.OrHang("the reset called");
        await harness.Actor.Barrier().OrHang("the reset waits for its channel");
        Assert.Equal(asked, harness.Actor.Counters().Requested());
        await TickAsync(harness, clock);
        Assert.Equal(asked, harness.Actor.Counters().Requested()); // "asked for while no one reads the session"
        transport.Open = true;
        harness.Actor.Wake();
        RecordedRequest againPre = await harness.Requests.NextForAsync(Harness.Pre).OrHang("pre asked again");
        RecordedRequest againLive = await harness.Requests.NextForAsync(Harness.Live).OrHang("live asked again");
        Assert.NotEqual(netPre.RequestId, againPre.RequestId);
        Assert.NotEqual(netLive.RequestId, againLive.RequestId);
        Assert.Equal(asked + 2, harness.Actor.Counters().Requested());
    }

    [Fact]
    public async Task ADeferredEventRecoveryDoesNotMakeTheCloseWait()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { ReopenLater = true };
        await using var harness = new ActorHarness(Settings() with { StaleWindow = TimeSpan.Zero }, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);
        // the reset never gets its channel back: the session awaits one, so an event recovery waits
        Stale(harness, session);
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("the net's request of pre");
        await harness.Requests.NextForAsync(Harness.Live).OrHang("the net's request of live");
        await transport.ResetCalled.OrHang("the reset called");

        long requested = harness.Actor.Counters().EventRequested();
        Task<EventRecoveryReply> reply = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        await harness.Actor.Barrier().OrHang("the event recovery waits for the channel");
        Assert.False(reply.IsCompleted, "deferred: waiting for the session's channel");
        Assert.Equal(requested, harness.Actor.Counters().EventRequested()); // "no request made for it"
        Assert.DoesNotContain(harness.Requests.Recorded, request => request.Call is IOutbox.Call.Event);

        Assert.True(await harness.Actor.Close().OrHang("the close"));
        var refused = Assert.IsType<EventRecoveryReply.Refused>(await reply.OrHang("the reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason); // "a deferred recovery has no id"
        Assert.Equal(requested, harness.Actor.Counters().EventRequested());
        Assert.DoesNotContain(harness.Requests.Recorded, request => request.Call is IOutbox.Call.Event);
        Assert.False(harness.Actor.Running());
    }

    /// <summary>An event recovery asked for, accepted and completed by its snapshot complete; its request id.</summary>
    private static async Task<long> EndedEventRecoveryAsync(ActorHarness harness, ISessionFacts session)
    {
        EventRecoveryReply answer = await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false)
            .OrHang("the event reply");
        long requestId = Assert.IsType<EventRecoveryReply.Accepted>(answer).RequestId;
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("the event request");
        Assert.Equal(requestId, request.RequestId);
        session.SnapshotComplete(Harness.Pre, requestId);
        Assert.Equal(
            "event recovery " + requestId + " completed",
            await harness.Told.NextOtherAsync().OrHang("event recovery " + requestId));
        return requestId;
    }

    private static void Stale(ActorHarness harness, ISessionFacts session)
    {
        long later = harness.Now();
        session.Processed(Harness.Pre, later - 300_000, Stamp.Of(later + 1), 0);
        session.Processed(Harness.Pre, later - 300_000, Stamp.Of(later + 2), 0);
    }

    private static RecoverySettings Settings()
        => Harness.Settings() with { Tick = TimeSpan.FromMilliseconds(10) };

    private static RecoverySettings WithInactivity(TimeSpan maxInactivity, TimeSpan? initialSnapshotInterval)
        => Settings() with { MaxInactivity = maxInactivity, InitialSnapshotInterval = initialSnapshotInterval };

    private static long ProducerOf(RecordedRequest request)
        => request.Producer == "pre" ? Harness.Pre : Harness.Live;

    private static async Task TickAsync(ActorHarness harness, HarnessClock clock)
    {
        clock.Advance(TimeSpan.FromMilliseconds(10));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("a tick");
    }

    private static void TakeOrDrop(
        ISessionFacts session, FeedClock clock, ProducersType producers, List<long> dropped)
    {
        Stamp now = clock.Stamp();
        if (producers.IsProducerEnabled(Harness.Pre))
        {
            session.Processed(Harness.Pre, now.Wall, now.Wall, now, 0);
        }
        else
        {
            dropped.Add(now.Wall);
        }
    }

    private static async Task<ProducerView> DisabledAfterAMessageAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts session, long lastSubscribed)
    {
        harness.Actor.Alive(Harness.Pre, lastSubscribed, Stamp.Of(lastSubscribed), true);
        harness.Actor.Alive(Harness.Live, lastSubscribed, Stamp.Of(lastSubscribed), true);
        RecordedRequest one = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest two = await harness.Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(ProducerOf(one), one.RequestId);
        session.SnapshotComplete(ProducerOf(two), two.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        ProducerView held = harness.Producers.GetProducer(Harness.Pre)!;
        long later = lastSubscribed + 100;
        // a point is never published past the producer's now
        long wait = later + 1 - harness.Now();
        if (wait > 0)
        {
            clock.Advance(TimeSpan.FromMilliseconds(wait));
        }

        session.Processed(Harness.Pre, later + 60_000, later, Stamp.Of(later), 0);
        await harness.Actor.Barrier().OrHang("the message handled");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());
        harness.Producers.SetProducerState(Harness.Pre, false);
        await harness.Actor.Barrier().OrHang("the disable handled");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(later), held.GetTimestampForRecovery());
        return held;
    }

    private static RequestOutcome RefusalOutcome(int status)
        => status == 404
            ? new RequestOutcome.StartRejected(404, "answered 404")
            : new RequestOutcome.Failed(status == 0 ? null : status, status == 0 ? "503" : $"answered {status}");

    private static async Task<(RecordedRequest First, RecordedRequest Again)> AskedAgainAfterARefusalWithAsync(int status)
    {
        var clock = new HarnessClock(false);
        var producers = new ProducersType(Harness.List(4320), clock);
        producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre,
            clock.GetUtcNow().ToUnixTimeMilliseconds() - (long)TimeSpan.FromHours(70).TotalMilliseconds);
        await using var harness = new ActorHarness(
            Settings() with { FirstReissueBackoff = TimeSpan.FromMilliseconds(50) },
            clock: clock,
            producers: producers);
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        clock.Advance(TimeSpan.FromHours(5));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = async (_, _) =>
        {
            await held.Task;
            return RefusalOutcome(status);
        };
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
        };
        try
        {
            Stamp first = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, first.Wall, first, true);
            RecordedRequest asked = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the first request");
            harness.Producers.SetProducerState(Harness.Pre, false);
            await harness.Actor.Barrier().OrHang("the disable handled");
            harness.Producers.SetProducerState(Harness.Pre, true);
            await harness.Actor.Barrier().OrHang("the enable handled");
            clock.Advance(TimeSpan.FromSeconds(5));
            held.SetResult();
            await answered.Task.OrHang("the answer handled");
            await harness.Actor.Barrier().OrHang("the answer handled");
            // an alive five seconds on, which the reissue's window counts back from, before its backoff has passed
            Stamp later = harness.FeedClock.Stamp();
            harness.Actor.Alive(Harness.Pre, later.Wall, later, true);
            await harness.Actor.Barrier().OrHang("the alive handled");
            clock.Advance(TimeSpan.FromMilliseconds(100));
            harness.Actor.Wake();
            RecordedRequest again = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the request asked for again");
            return (asked, again);
        }
        finally
        {
            held.TrySetResult();
        }
    }

    /// <summary>A clock that holds one thread at its first reading, until the test lets it go.</summary>
    private sealed class HeldClock : TimeProvider
    {
        private readonly HarnessClock _inner;
        private readonly TaskCompletionSource _reading;
        private readonly ManualResetEventSlim _release;
        private Thread? _held;

        internal HeldClock(HarnessClock inner, TaskCompletionSource reading, ManualResetEventSlim release)
        {
            _inner = inner;
            _reading = reading;
            _release = release;
        }

        public override long TimestampFrequency => _inner.TimestampFrequency;

        internal void Hold(Thread thread) => Volatile.Write(ref _held, thread);

        public override DateTimeOffset GetUtcNow()
        {
            Thread? held = Volatile.Read(ref _held);
            if (held != null
                && held == Thread.CurrentThread
                && Interlocked.CompareExchange(ref _held, null, held) == held)
            {
                _reading.TrySetResult();
                _release.Wait(TestContext.Current.CancellationToken);
            }

            return _inner.GetUtcNow();
        }

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => _inner.CreateTimer(callback, state, dueTime, period);
    }

    /// <summary>
    /// Both producers up on two sessions, then a message of the prematch producer processed on each,
    /// the second's a tenth of a second older, neither in the producer's future: the point is the
    /// second's now. Gives the first's.
    /// </summary>
    private static async Task<DateTimeOffset> TwoSessionsApartAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts first, ISessionFacts second)
    {
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedRequest one = await harness.Requests.NextAsync().OrHang("a request");
        RecordedRequest two = await harness.Requests.NextAsync().OrHang("a request");
        foreach (RecordedRequest request in new[] { one, two })
        {
            first.SnapshotComplete(request.ProducerId, request.RequestId);
            second.SnapshotComplete(request.ProducerId, request.RequestId);
        }

        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");
        long ahead = now + 200;
        long behind = ahead - 100;
        // a point is never published past the producer's now
        clock.Advance(TimeSpan.FromMilliseconds(250));
        first.Processed(Harness.Pre, ahead, Stamp.Of(ahead), 0);
        second.Processed(Harness.Pre, behind, Stamp.Of(behind), 0);
        await harness.Actor.Barrier().OrHang("the messages handled");
        // the session behind's checkpoint
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(behind),
            harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery());
        return DateTimeOffset.FromUnixTimeMilliseconds(ahead);
    }
}
