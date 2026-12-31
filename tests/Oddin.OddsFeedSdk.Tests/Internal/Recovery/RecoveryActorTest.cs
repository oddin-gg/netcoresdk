using System.Collections.Concurrent;
using System.Threading.Channels;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The actor around the state machine, on its own thread with fake workers: facts posted from other
/// threads reach it in order, requests run on the workers and their answers come back, a full queue
/// drops and counts instead of waiting, and closing answers whoever still waits.
/// </summary>
public class RecoveryActorTest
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
