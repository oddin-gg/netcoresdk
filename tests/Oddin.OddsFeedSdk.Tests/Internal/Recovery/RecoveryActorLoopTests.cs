using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The actor's loop: the tick under sustained traffic, the order of essential facts and samples,
/// full inboxes, a starved thread pool, failures, close, the issued ids and the replies.
/// </summary>
public class RecoveryActorLoopTests
{
    private static readonly string[] QueueFullSampleLog =
    {
        "WARN The recovery actor's queue is full; Processed dropped, 1 so far",
        "WARN The recovery actor's queue is full; Processed dropped, 1000 so far"
    };

    private static readonly string[] QueueFullSampleAndControlLog =
    {
        "WARN The recovery actor's queue is full; Processed dropped, 1 so far",
        "WARN The recovery actor's queue is full; Processed dropped, 1000 so far",
        "WARN The recovery actor's queue is full; RecoverEvent dropped, 2000 so far"
    };

    /// <summary>
    /// The producers fall silent while an inbox gets a new fact for each one the loop takes: the silence is
    /// found all the same, and the tick comes right after the facts of one turn.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTickComesInItsTurnUnderSustainedTraffic(bool samples)
    {
        var clock = new HarnessClock(false);
        var settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: clock, samplesPerTurn: 2);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        // the loop is held in an essential fact while the clock moves, so the traffic is there when the tick is due
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        var facts = new List<Fact>();
        bool streaming = true;
        bool held = false;
        void Post()
        {
            if (!Volatile.Read(ref streaming))
            {
                return;
            }

            if (samples)
            {
                long now = harness.Now();
                session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            }
            else
            {
                harness.Actor.Up();
            }
        }

        harness.Actor.BeforeHandle = fact =>
        {
            facts.Add(fact);
            if (!held)
            {
                held = true;
                entered.TrySetResult();
                release.Wait(cancellation);
            }

            if (fact is Fact.Processed or Fact.Connection)
            {
                Post();
            }
        };
        harness.Actor.Up();
        await entered.Task.OrHang("the loop held");
        try
        {
            clock.Advance(TimeSpan.FromSeconds(21));
            Post();
            release.Set();
        }
        finally
        {
            release.Set();
        }

        ProducerStatusChange silent = await harness.Told.WaitForCauseAsync(Harness.Pre, true).OrHang("the silence found");
        Volatile.Write(ref streaming, false);
        await harness.Actor.Barrier().OrHang("the stream stopped");

        Assert.Equal(StatusCause.AliveIntervalViolation, silent.Cause);
        // samples: the held fact, two of them, the tick; essential facts: the held one, the two posted meanwhile
        Assert.Equal(3, facts.FindIndex(fact => fact is Fact.Tick));
    }

    [Fact]
    public async Task AnAliveThatWaitsWhenTheTickIsDueIsHandledBeforeTheTick()
    {
        var clock = new HarnessClock(false);
        var settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        var facts = new List<Fact>();
        harness.Actor.BeforeHandle = fact =>
        {
            facts.Add(fact);
            if (fact is Fact.Processed)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        long now = harness.Now();
        session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
        await entered.Task.OrHang("the sample held");
        long later = now + 21_000;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(21));
            harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), true);
            harness.Actor.Alive(Harness.Live, later, Stamp.Of(later), true);
            release.Set();
        }
        finally
        {
            release.Set();
        }
        await harness.Actor.Barrier().OrHang("the facts handled");

        // the session took nothing for 21 s: down for the processing delay, not for silence
        Assert.Contains(
            harness.Told.Causes,
            change => change.ProducerId == Harness.Pre && change.Cause == StatusCause.ProcessingDelay);
        Assert.DoesNotContain(harness.Told.Causes, change => change.Cause == StatusCause.AliveIntervalViolation);
        int aliveAt = facts.FindIndex(fact => fact is Fact.Alives);
        int tickAt = facts.FindIndex(fact => fact is Fact.Tick);
        Assert.True(aliveAt >= 0 && tickAt > aliveAt, "the alive handled before the tick");
    }

    /// <summary>
    /// The actor stalls past the silence limit in the last facts before the tick, or as the tick begins, and
    /// alives come meanwhile: the tick judges by the time before those facts, so the stall is no silence.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStallRightBeforeTheTickIsNoSilence(bool inTheTick)
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        int told = harness.Told.Causes.Count;

        // the sample makes the tick due and leaves one essential fact, which the drain before the tick takes
        bool stalled = false;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                harness.Actor.Up();
            }
            else if (!stalled && (inTheTick ? fact is Fact.Tick : fact is Fact.Connection))
            {
                stalled = true;
                clock.Advance(TimeSpan.FromSeconds(25));
                long now = harness.Now();
                harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
                harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
                // the session keeps working while the actor stalls: the stall is no processing delay either
                session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
                session.Processed(Harness.Live, now, Stamp.Of(now), 0);
            }
        };
        long start = harness.Now();
        session.Processed(Harness.Pre, start, Stamp.Of(start), 0);
        await harness.Actor.Barrier().OrHang("the stall over");

        Assert.True(stalled);
        Assert.Equal(told, harness.Told.Causes.Count);
    }

    /// <summary>
    /// The actor stalls in an essential fact while the alives and the sessions keep coming, on time: the tick that
    /// follows judges the sessions by the samples that waited, so the stall is no processing delay and asks for
    /// nothing. The alives that wait beside the samples do not keep them from being read before the tick.
    /// </summary>
    [Theory]
    [InlineData(12)]
    [InlineData(25)]
    public async Task AStallInAnEssentialFactIsNoProcessingDelay(int seconds)
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        void OnTime()
        {
            long now = harness.Now();
            session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            session.Processed(Harness.Live, now, Stamp.Of(now), 0);
        }

        OnTime();
        await harness.Actor.Barrier().OrHang("the first samples");
        // the last delivery is some seconds old already
        clock.Advance(TimeSpan.FromSeconds(9));
        await harness.Actor.Barrier().OrHang("nine seconds on");
        int told = harness.Told.Causes.Count;
        int requests = harness.Requests.Count;

        bool stalled = false;
        harness.Actor.BeforeHandle = fact =>
        {
            if (!stalled && fact is Fact.Connection)
            {
                stalled = true;
                clock.Advance(TimeSpan.FromSeconds(seconds));
                long now = harness.Now();
                harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
                harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
                OnTime();
            }
        };
        harness.Actor.Up();
        await harness.Actor.Barrier().OrHang("the stall over");
        for (int i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            OnTime();
            await harness.Actor.Barrier().OrHang("on time after the stall");
        }

        Assert.True(stalled);
        Assert.Equal(told, harness.Told.Causes.Count);
        Assert.Equal(requests, harness.Requests.Count);
    }

    /// <summary>
    /// An idle actor wakes by itself for the next tick: nothing else wakes it. The real wait is the 10 ms
    /// the actor sleeps; no assertion depends on it.
    /// </summary>
    [Fact]
    public async Task AnIdleActorWakesByItselfForTheNextTick()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with { Tick = TimeSpan.FromMilliseconds(10) };
        await using var harness = new ActorHarness(settings, clock: clock);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the actor parked");

        var ticked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Tick)
            {
                ticked.TrySetResult();
            }
        };
        clock.Advance(TimeSpan.FromMilliseconds(10));

        await ticked.Task.OrHang("the tick the actor woke for");
    }

    /// <summary>The tick judges by the time before a stall, but a recovery it sends has its deadlines from the sending.</summary>
    [Fact]
    public async Task ARecoverySentByATickAfterAStallHasItsWholeDeadline()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: clock);
        harness.Open(1, MessageInterest.AllMessages);
        harness.Requests.OnSend = (_, _) => Task.FromResult<RequestOutcome>(new RequestOutcome.Failed(null, "no"));
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                failed.TrySetResult();
            }
        };
        harness.StartUp();
        long start = harness.Now();
        harness.Actor.Alive(Harness.Pre, start, Stamp.Of(start), true);
        await harness.Requests.NextAsync().OrHang("the first request");
        await failed.Task.OrHang("the first request failed");
        await harness.Actor.Barrier().OrHang("the failure handled");

        var ended = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => ended.Task;
        bool stalled = false;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Tick && !stalled)
            {
                stalled = true;
                clock.Advance(settings.MaxRecoveryTime + settings.MaxRecoveryTime);
                long now = harness.Now();
                harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
            }
        };
        // past the backoff, and the producer is not silent yet
        clock.Advance(TimeSpan.FromSeconds(15));
        harness.Actor.Wake();
        await harness.Requests.NextAsync().OrHang("the request after the backoff");
        await harness.Actor.Barrier().OrHang("the stall over");

        clock.Advance(TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the next tick");
        Assert.True(stalled);
        Assert.Equal(0, harness.Actor.Counters().TimedOut());

        ended.SetResult(new RequestOutcome.Accepted(null));
    }

    /// <summary>
    /// The actor stalls between the API's answer and its handling, and an unsubscribed alive received
    /// meanwhile gives the recovery up: the alive is at or after the moment the answer reached the worker.
    /// </summary>
    [Fact]
    public async Task AnUnsubscribedAliveReceivedAfterTheAnswerGivesTheRecoveryUpHoweverLateItIsHandled()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(clock: clock, split: true);
        harness.Open(1, MessageInterest.AllMessages);
        var response = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => response.Task;
        harness.StartUp();
        Stamp start = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, start.Wall, start, true);
        await harness.Requests.NextAsync().OrHang("the first request");

        Stamp answeredAt = harness.FeedClock.Stamp();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stalled = false;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered && !stalled)
            {
                stalled = true;
                answered.TrySetResult();
                clock.Advance(TimeSpan.FromSeconds(5));
                var aliveAt = new Stamp(answeredAt.Wall + 1_000, answeredAt.Mono + 1_000);
                harness.Actor.Alive(Harness.Pre, aliveAt.Wall, aliveAt, false);
            }
        };
        response.SetResult(new RequestOutcome.Accepted(null));
        await answered.Task.OrHang("the answer held");
        await harness.Actor.Barrier().OrHang("the answer and the alive handled");

        Assert.Equal(1, harness.Actor.Counters().Abandoned());

        var second = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => second.Task;
        Stamp aliveNow = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, aliveNow.Wall, aliveNow, true);
        await harness.Requests.NextAsync().OrHang("the request after the alive");
        second.SetResult(new RequestOutcome.Accepted(null));
        await harness.Actor.Barrier().OrHang("the second answer handled");
    }

    /// <summary>
    /// An unsubscribed alive received during the call, before the API's answer reached the worker, leaves
    /// the recovery in flight.
    /// </summary>
    [Fact]
    public async Task AnUnsubscribedAliveReceivedBeforeTheAnswerLeavesTheRecoveryInFlight()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(clock: clock, split: true);
        harness.Open(1, MessageInterest.AllMessages);
        var response = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => response.Task;
        harness.StartUp();
        Stamp start = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, start.Wall, start, true);
        await harness.Requests.NextAsync().OrHang("the first request");

        clock.Advance(TimeSpan.FromSeconds(2));
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
                var aliveAt = new Stamp(start.Wall + 1_000, start.Mono + 1_000);
                harness.Actor.Alive(Harness.Pre, aliveAt.Wall, aliveAt, false);
            }
        };
        response.SetResult(new RequestOutcome.Accepted(null));
        await answered.Task.OrHang("the answer handled");
        await harness.Actor.Barrier().OrHang("the answer and the alive handled");

        Assert.Equal(0, harness.Actor.Counters().Abandoned());
        Assert.Equal(1, harness.Actor.Counters().Requested());
    }

    /// <summary>
    /// An unsubscribed alive received in the very millisecond the answer reached the worker gives the
    /// recovery up: the comparison is at or after.
    /// </summary>
    [Fact]
    public async Task AnUnsubscribedAliveReceivedInTheMillisecondOfTheAnswerGivesTheRecoveryUp()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(clock: clock, split: true);
        harness.Open(1, MessageInterest.AllMessages);
        var response = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => response.Task;
        harness.StartUp();
        Stamp start = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, start.Wall, start, true);
        await harness.Requests.NextAsync().OrHang("the first request");

        Stamp answeredAt = harness.FeedClock.Stamp();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stalled = false;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered && !stalled)
            {
                stalled = true;
                answered.TrySetResult();
                clock.Advance(TimeSpan.FromSeconds(5));
                harness.Actor.Alive(Harness.Pre, answeredAt.Wall, answeredAt, false);
            }
        };
        response.SetResult(new RequestOutcome.Accepted(null));
        await answered.Task.OrHang("the answer held");
        await harness.Actor.Barrier().OrHang("the answer and the alive handled");

        Assert.Equal(1, harness.Actor.Counters().Abandoned());
    }

    /// <summary>A call that throws carries the time of the throw, not of the sending.</summary>
    [Fact]
    public async Task AnAnswerThatThrowsCarriesTheTimeOfTheThrow()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(clock: clock, split: true);
        harness.Open(1, MessageInterest.AllMessages);
        harness.Requests.OnSend = (_, _) =>
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException("boom");
        };
        var answered = new TaskCompletionSource<Fact.Answered>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered answer)
            {
                answered.TrySetResult(answer);
            }
        };
        harness.StartUp();
        Stamp start = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, start.Wall, start, true);
        Fact.Answered seen = await answered.Task.OrHang("the answer handled");
        await harness.Actor.Barrier().OrHang("the answer handled");

        Assert.IsType<RequestOutcome.Failed>(seen.Outcome);
        Assert.Equal(start.Mono + 3_000, seen.At);
    }

    /// <summary>
    /// A recovery whose snapshot complete no session takes is complete with the answer: its duration
    /// counts to the handling, not to the moment the answer reached the worker.
    /// </summary>
    [Fact]
    public async Task ARecoveryCompletedByItsAnswerCountsItsDurationToTheHandling()
    {
        var clock = new HarnessClock(true);
        await using var harness = new ActorHarness(clock: clock, split: true);
        harness.Open(1, MessageInterest.LowPriorityMessages, false);
        var response = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => response.Task;
        harness.StartUp();
        Stamp start = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, start.Wall, start, true);
        await harness.Requests.NextAsync().OrHang("the request");

        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered && answered.TrySetResult())
            {
                clock.Advance(TimeSpan.FromSeconds(5));
            }
        };
        response.SetResult(new RequestOutcome.Accepted(null));
        await answered.Task.OrHang("the answer held");
        await harness.Actor.Barrier().OrHang("the answer handled");

        Assert.Equal(1, harness.Actor.Counters().Completed());
        Assert.Contains(harness.Log.Lines, line => line.Contains("completed in 5000 ms", StringComparison.Ordinal));
    }

    /// <summary>A refused answer counts its backoff from the handling, not from the answer.</summary>
    [Fact]
    public async Task ARefusedAnswerCountsItsBackoffFromTheHandlingNotTheAnswer()
    {
        var clock = new HarnessClock(true);
        RecoverySettings settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: clock, split: true);
        harness.Open(1, MessageInterest.AllMessages);
        var response = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => response.Task;
        harness.StartUp();
        Stamp start = harness.FeedClock.Stamp();
        harness.Actor.Alive(Harness.Pre, start.Wall, start, true);
        await harness.Requests.NextAsync().OrHang("the first request");

        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stalled = false;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered && !stalled)
            {
                stalled = true;
                answered.TrySetResult();
                clock.Advance(TimeSpan.FromSeconds(5));
            }
        };
        response.SetResult(new RequestOutcome.Failed(null, "503"));
        await answered.Task.OrHang("the answer held");
        await harness.Actor.Barrier().OrHang("the refusal handled");

        // the backoff is 5 s from the handling: 4 s later nothing goes out
        clock.Advance(TimeSpan.FromSeconds(4));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick 4 s later");
        // counted by the actor as it asks: the worker that sends it may be late
        Assert.Equal(1, harness.Actor.Counters().Requested());

        var second = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => second.Task;
        clock.Advance(TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Requests.NextAsync().OrHang("the request after the backoff");
        second.SetResult(new RequestOutcome.Accepted(null));
        await harness.Actor.Barrier().OrHang("the second answer handled");
    }

    /// <summary>
    /// A turn that closes the actor ends without its tick: the drain before the tick leaves the alives
    /// of a closed actor, and the tick would tell the listener of a silence there was not.
    /// </summary>
    [Fact]
    public async Task NoTickRunsInTheTurnThatClosesTheActor()
    {
        var clock = new HarnessClock(false);
        RecoverySettings settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        int told = -1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Processed)
            {
                clock.Advance(TimeSpan.FromSeconds(25));
                told = harness.Told.Causes.Count;
                _ = harness.Actor.Close();
            }
        };

        session.Processed(Harness.Pre, harness.Now(), Stamp.Of(harness.Now()), 0);
        await harness.Actor.Barrier().OrHang("the sample's turn");
        await harness.Actor.Close().OrHang("the close");

        Assert.NotEqual(-1, told);
        Assert.Equal(told, harness.Told.Causes.Count);
    }

    [Fact]
    public async Task AnEssentialFactPostedWhileASampleIsHeldIsHandledFirstAndNoneLost()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        var facts = new List<Fact>();
        harness.Actor.BeforeHandle = fact => facts.Add(fact);
        int once = 0;
        harness.Actor.BeforeSamplePoll = () =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                session.ChannelReopened();
                long now = harness.Now();
                session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            }
        };
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the facts handled");

        int essentialAt = facts.FindIndex(fact => fact is Fact.ChannelReopened);
        int sampleAt = facts.FindIndex(fact => fact is Fact.Processed);
        Assert.True(essentialAt >= 0 && sampleAt > essentialAt, "the essential fact handled before the held sample");
        Assert.Single(facts.OfType<Fact.Processed>());
        Assert.Equal(0, harness.Actor.Counters().FactsDropped());
        Assert.Equal(0, harness.Actor.Pending());
    }

    [Fact]
    public async Task NoSampleOvertakesAnEssentialFactItsThreadPostedBeforeItWhileOtherThreadsPost()
    {
        const int Posters = 4;
        const int Pairs = 2_000;
        await using var harness = new ActorHarness();
        var sessions = new ISessionFacts[Posters];
        for (int i = 0; i < Posters; i++)
        {
            sessions[i] = harness.Open(i, MessageInterest.AllMessages);
        }

        // the actor's thread alone writes these, and the barrier publishes them
        var reopened = new long[Posters];
        int samples = 0;
        int overtaken = 0;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.ChannelReopened bound)
            {
                reopened[bound.Session] = bound.QueueEpoch;
            }
            else if (fact is Fact.Processed processed)
            {
                samples++;
                if (reopened[processed.Session] < processed.QueueEpoch)
                {
                    overtaken++;
                }
            }
        };
        harness.StartUp();
        long now = harness.Now();
        var threads = new List<Task>();
        for (int i = 0; i < Posters; i++)
        {
            ISessionFacts session = sessions[i];
            threads.Add(Task.Factory.StartNew(
                () =>
                {
                    for (int epoch = 1; epoch <= Pairs; epoch++)
                    {
                        session.ChannelReopened(epoch);
                        session.Processed(Harness.Pre, now, now, Stamp.Of(now), epoch, 0);
                    }
                },
                TestContext.Current.CancellationToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default));
        }

        await Task.WhenAll(threads).OrHang("the posters");
        await harness.Actor.Barrier().OrHang("the facts handled");

        Assert.Equal(Posters * Pairs, samples);
        Assert.Equal(0, overtaken);
        Assert.Equal(0, harness.Actor.Pending());
    }

    [Fact]
    public async Task AFullSampleAndControlInboxDropsOrRefusesAndLogsTheFirstAndEveryThousandth()
    {
        await using var harness = new ActorHarness(controlCapacity: 2, sampleCapacity: 2);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        for (int i = 0; i < 1_002; i++)
        {
            session.Processed(Harness.Pre, i + 1, Stamp.Of(i + 1), 0);
        }

        Assert.Equal(1_000, harness.Actor.Counters().FactsDropped());
        Assert.Equal(
            QueueFullSampleLog,
            harness.Log.Lines.Where(line => line.StartsWith("WARN ", StringComparison.Ordinal)));

        var refused = new List<Task<EventRecoveryReply>>();
        for (int i = 0; i < 3; i++)
        {
            refused.Add(harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false));
        }

        var refusedReply = Assert.IsType<EventRecoveryReply.Refused>(await refused[2].OrHang("the refused reply"));
        Assert.Equal("the recovery actor's queue is full", refusedReply.Reason);
        Assert.Equal(1_001, harness.Actor.Counters().FactsDropped());
        for (int i = 0; i < 999; i++)
        {
            _ = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        }

        Assert.Equal(2_000, harness.Actor.Counters().FactsDropped());
        Assert.Equal(
            QueueFullSampleAndControlLog,
            harness.Log.Lines.Where(line => line.StartsWith("WARN ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheLoopHandlesFactsAndTicksWhileEveryThreadPoolThreadIsBlocked()
    {
        var clock = new HarnessClock(false);
        var settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        var tickSeen = new ManualResetEventSlim(false);
        var sampleSeen = new ManualResetEventSlim(false);
        bool onOwnThread = true;
        harness.Actor.BeforeHandle = fact =>
        {
            onOwnThread &= !Thread.CurrentThread.IsThreadPoolThread;
            if (fact is Fact.Tick)
            {
                tickSeen.Set();
            }
            else if (fact is Fact.Processed)
            {
                sampleSeen.Set();
            }
        };

        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        ThreadPool.GetMinThreads(out int workers, out _);
        var blocked = new Task[workers];
        try
        {
            for (int i = 0; i < workers; i++)
            {
                var started = new ManualResetEventSlim(false);
                blocked[i] = Task.Run(
                    () =>
                    {
                        started.Set();
                        release.Wait(cancellation);
                    },
                    cancellation);
                started.Wait(cancellation);
            }

            long now = harness.Now();
            session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            clock.Advance(TimeSpan.FromSeconds(1));
            harness.Actor.Wake();
            sampleSeen.Wait(cancellation);
            tickSeen.Wait(cancellation);
            Assert.True(onOwnThread, "the loop runs on its own thread");
        }
        finally
        {
            release.Set();
            await Task.WhenAll(blocked).OrHang("the blocking tasks");
        }
    }

    [Fact]
    public async Task AnExceptionInAFactATickAndPublishIsCountedAndTheLoopGoesOn()
    {
        var clock = new HarnessClock(false);
        var failing = new FailingTimeProvider(clock);
        var settings = Harness.Settings() with { Tick = TimeSpan.FromSeconds(1) };
        await using var harness = new ActorHarness(settings, clock: failing);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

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
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith("ERROR The recovery actor failed on", StringComparison.Ordinal));

        once = 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Tick && Interlocked.Exchange(ref once, 0) == 1)
            {
                throw new InvalidOperationException("a bad tick");
            }
        };
        clock.Advance(TimeSpan.FromSeconds(1));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the bad tick handled");
        Assert.Equal(2, harness.Actor.Counters().FactsFailed());
        Assert.True(harness.Actor.Running());

        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.ChannelReopened)
            {
                failing.FailNextOnCurrentThread();
            }
        };
        session.ChannelReopened();
        await harness.Actor.Barrier().OrHang("the failed publish handled");
        Assert.Equal(3, harness.Actor.Counters().FactsFailed());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith("ERROR The recovery actor failed to publish", StringComparison.Ordinal));
        Assert.True(harness.Actor.Running());

        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Connection)
            {
                handled.TrySetResult();
            }
        };
        harness.Actor.Up();
        await handled.Task.OrHang("the next fact handled");
    }

    [Fact]
    public void EveryRecoveryEventsMethodIsGuardedAndLogged()
    {
        var log = new CapturingLogger();
        var guarded = new RecoveryActor.Guarded(new ThrowingEvents(), new RecoveryActorLog(log));
        var change = new ProducerStatusChange(Harness.Pre, true, false, StatusCause.Starting, 0);
        var eventId = new URN("od:match:1");

        guarded.ProducerStatus(change);
        guarded.ProducerCause(change);
        guarded.EventRecoveryCompleted(Harness.Pre, eventId, 1);
        Assert.Equal(0, guarded.UndeliveredCompletions());
        guarded.SafetyNetReset(1, Harness.Pre, 0);
        guarded.SafetyNetRequestFailed(1, Harness.Pre, "reason");
        guarded.Lagging(1, true);

        Assert.Contains(log.Lines, line => line == "ERROR The recovery events listener threw on producerStatus; the actor goes on, 1 so far");
        Assert.Contains(log.Lines, line => line == "DEBUG The recovery events listener threw on producerCause; the actor goes on");
        Assert.Contains(log.Lines, line => line == "DEBUG The recovery events listener threw on eventRecoveryCompleted; the actor goes on");
        Assert.Contains(log.Lines, line => line == "DEBUG The recovery events listener threw on undeliveredCompletions; none are counted");
        Assert.Contains(log.Lines, line => line == "DEBUG The recovery events listener threw on safetyNetReset; the actor goes on");
        Assert.Contains(log.Lines, line => line == "DEBUG The recovery events listener threw on safetyNetRequestFailed; the actor goes on");
        Assert.Contains(log.Lines, line => line == "DEBUG The recovery events listener threw on lagging; the actor goes on");

        for (int i = 0; i < 994; i++)
        {
            guarded.ProducerCause(change);
        }

        Assert.Contains(log.Lines, line => line == "ERROR The recovery events listener threw on producerCause; the actor goes on, 1000 so far");
    }

    [Fact]
    public async Task AListenerThatThrowsOnACauseOrAStatusDoesNotStopTheRuleOrTheActor()
    {
        await using (var harness = new ActorHarness())
        {
            ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
            harness.StartUp();
            await harness.BothUpAsync(session);
            harness.Told.OnCause = _ => throw new InvalidOperationException("a listener bug");
            harness.Actor.Down("lost");
            await harness.Actor.Barrier().OrHang("the change handled");
            Assert.True(harness.Producers.IsProducerDown(Harness.Pre));
            Assert.Equal(0, harness.Actor.Counters().FactsFailed());
            Assert.Contains(
                harness.Log.Lines,
                line => line.StartsWith("ERROR The recovery events listener threw on producerCause", StringComparison.Ordinal));
        }

        await using (var harness = new ActorHarness())
        {
            ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
            harness.StartUp();
            harness.Told.OnStatus = _ => throw new InvalidOperationException("a listener bug");
            long now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
            RecordedRequest request = await harness.Requests.NextAsync().OrHang("a request");
            session.SnapshotComplete(Harness.Pre, request.RequestId);
            await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
            Assert.False(harness.Producers.IsProducerDown(Harness.Pre));
            Assert.Equal(0, harness.Actor.Counters().FactsFailed());
            Assert.Contains(
                harness.Log.Lines,
                line => line.StartsWith("ERROR The recovery events listener threw on producerStatus", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AnExceptionThatEscapesTheLoopEndsTheActorAsClosedAndCloseCompletes()
    {
        var clock = new HarnessClock(false);
        var failing = new FailingTimeProvider(clock);
        await using var harness = new ActorHarness(clock: failing);
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");

        failing.Broken = true;
        harness.Actor.Wake();
        await failing.Thrown.Task.OrHang("the loop to fail");
        failing.Broken = false;
        await harness.Actor.Close().OrHang("the close");

        Assert.False(harness.Actor.Running());
        Assert.Equal("System.InvalidOperationException: a broken ticker", harness.Actor.EndedBy());
        var refused = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refused reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
        Assert.Contains(harness.Log.Lines, line => line == "ERROR The recovery actor stopped");
    }

    [Fact]
    public async Task AnExceptionThatEndsTheLoopRefusesPostsBeforeAnyClose()
    {
        var clock = new HarnessClock(false);
        var failing = new FailingTimeProvider(clock);
        await using var harness = new ActorHarness(clock: failing);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");
        long now = harness.Now();
        Stamp stamp = harness.FeedClock.Stamp();

        failing.Broken = true;
        harness.Actor.Wake();
        await failing.Thrown.Task.OrHang("the loop to fail");
        await harness.Actor.Barrier().OrHang("the loop ended");
        failing.Broken = false;

        var refused = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refused reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
        session.Processed(Harness.Pre, now, stamp, 0);
        harness.Actor.Up();
        harness.Actor.Alive(Harness.Pre, now, stamp, true);
        Assert.Equal(0, harness.Actor.Queued());
        Assert.Equal(0, harness.Actor.Pending());
    }

    [Fact]
    public async Task ALoggerThatThrowsAsTheLoopEndsHoldsUpNeitherTheCloseNorItsCause()
    {
        var failing = new FailingTimeProvider(new HarnessClock(false));
        await using var harness = new ActorHarness(clock: failing);
        harness.Log.OnLine = line =>
        {
            if (line == "ERROR The recovery actor stopped")
            {
                throw new InvalidOperationException("a logger bug");
            }
        };
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");

        failing.Broken = true;
        harness.Actor.Wake();
        await failing.Thrown.Task.OrHang("the loop to fail");
        failing.Broken = false;
        await harness.Actor.Close().OrHang("the close");

        Assert.Contains("ERROR The recovery actor stopped", harness.Log.Lines);
        Assert.Equal("System.InvalidOperationException: a broken ticker", harness.Actor.EndedBy());
    }

    [Fact]
    public async Task TheLoopDoesNotKeepTheContextOfWhoeverStartedIt()
    {
        var context = new AsyncLocal<string?> { Value = "the caller's" };
        await using var harness = new ActorHarness();
        string? seen = "none handled";
        harness.Actor.BeforeHandle = _ => seen = context.Value;

        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");

        Assert.Equal("the caller's", context.Value);
        Assert.Null(seen);
    }

    [Fact]
    public async Task CloseBeforeStartAnswersWaitingEventsAndRefusesPosts()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        Task<EventRecoveryReply> waiting = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        Assert.False(waiting.IsCompleted);

        await harness.Actor.Close().OrHang("the close");

        var waitingReply = Assert.IsType<EventRecoveryReply.Refused>(await waiting.OrHang("the waiting reply"));
        Assert.Equal("the recovery actor is closed", waitingReply.Reason);
        var refused = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refused reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
        Assert.False(harness.Actor.Running());
        Assert.False(harness.Actor.ThreadStarted());
        int pending = harness.Actor.Pending();
        session.Processed(Harness.Pre, 1, Stamp.Of(1), 0);
        harness.Actor.Up();
        harness.Actor.Alive(Harness.Pre, 1, Stamp.Of(1), true);
        Assert.Equal(pending, harness.Actor.Pending());
        Assert.Equal(0, harness.Actor.Counters().FactsDropped());
    }

    [Fact]
    public async Task CloseTwiceAndFromTwoThreadsAtOnceWithStart()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);

        var cancellation = TestContext.Current.CancellationToken;
        Task start = Task.Run(harness.Actor.Start, cancellation);
        Task close1 = Task.Run(harness.Actor.Close, cancellation);
        Task close2 = Task.Run(harness.Actor.Close, cancellation);
        await Task.WhenAll(start, close1, close2).OrHang("the start and the closes");
        await harness.Actor.Close().OrHang("the close");

        Assert.False(harness.Actor.Running());
        var refused = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refused reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
    }

    [Fact]
    public async Task CloseCompletesWhenACallInFlightHonoursItsCancellation()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, cancellation) =>
        {
            started.TrySetResult();
            var tcs = new TaskCompletionSource<RequestOutcome>();
            cancellation.Register(() =>
            {
                cancelled.TrySetResult();
                tcs.TrySetCanceled(cancellation);
            });
            return tcs.Task;
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await started.Task.OrHang("the call started");

        await harness.Actor.Close().OrHang("the close");

        await cancelled.Task.OrHang("the cancellation");
        Assert.False(harness.Actor.Running());
    }

    [Fact]
    public async Task CloseWaitsForACallThatIgnoresItsCancellationUntilItEnds()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, cancellation) =>
        {
            started.TrySetResult();
            cancellation.Register(() => cancelled.TrySetResult());
            return release.Task;
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await started.Task.OrHang("the call started");

        Task close = harness.Actor.Close();
        try
        {
            await cancelled.Task.OrHang("the cancellation");
            Assert.False(close.IsCompleted);
        }
        finally
        {
            release.TrySetResult(new RequestOutcome.Accepted(null));
        }

        await close.OrHang("the close after the call ended");
        Assert.False(harness.Actor.Running());
    }

    [Fact]
    public async Task CloseAnswersAHeldRecoverEventAsRefused()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        // the request is posted by the hook too: posted from here, a poll begun before the hook could take it
        Task<EventRecoveryReply>? reply = null;
        harness.Actor.BeforeRequestPoll = () =>
        {
            if (reply == null)
            {
                reply = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
                harness.Actor.Up();
            }
        };
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Connection)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        harness.Actor.Wake();
        await entered.Task.OrHang("the essential fact handled");

        try
        {
            Task close = harness.Actor.Close();
            release.Set();
            await close.OrHang("the close");
        }
        finally
        {
            release.Set();
        }

        var refused = Assert.IsType<EventRecoveryReply.Refused>(await reply!.OrHang("the held reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
    }

    /// <summary>The close comes between the look at the queue and the take, so the queue it answers has the request no more.</summary>
    [Fact]
    public async Task CloseAnswersARecoverEventTakenAsItCame()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");

        Task<EventRecoveryReply>? reply = null;
        int waited = -1;
        harness.Actor.BeforeRequestPoll = () =>
        {
            if (reply == null)
            {
                reply = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
                _ = harness.Actor.Close();
                waited = harness.Actor.Pending();
            }
        };
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the closing turn");
        await harness.Actor.Close().OrHang("the close");

        Assert.Equal(1, waited);
        Assert.True(reply!.IsCompleted, "answered by the time the close completes");
        var refused = Assert.IsType<EventRecoveryReply.Refused>(await reply);
        Assert.Equal("the recovery actor is closed", refused.Reason);
    }

    /// <summary>The close comes between the look at the queue and the take: the sample taken is not handled any more.</summary>
    [Fact]
    public async Task ASampleTakenAsTheCloseCameIsNotHandled()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        var facts = new List<Fact>();
        harness.Actor.BeforeHandle = fact => facts.Add(fact);
        int waited = -1;
        harness.Actor.BeforeSamplePoll = () =>
        {
            if (waited == -1)
            {
                long now = harness.Now();
                session.Processed(Harness.Pre, now, Stamp.Of(now), 0);
                waited = harness.Actor.Pending();
                _ = harness.Actor.Close();
            }
        };
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the closing turn");
        await harness.Actor.Close().OrHang("the close");

        Assert.Equal(1, waited);
        Assert.Equal(0, harness.Actor.Pending());
        Assert.Empty(facts.OfType<Fact.Processed>());
    }

    /// <summary>
    /// The reply of a caller whose continuation blocks is under way as the actor ends: the close waits
    /// for it, so whoever awaited the close finds every event recovery answered.
    /// </summary>
    [Fact]
    public async Task CloseWaitsForTheRepliesUnderWay()
    {
        await using var harness = new ActorHarness();
        using var release = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        Task<EventRecoveryReply> reply = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task chained = reply.ContinueWith(
            _ =>
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            InlineScheduler.Instance);

        // never started, so the actor is ended by the close itself, before it returns
        Task close;
        try
        {
            close = await Task.Factory
                .StartNew(harness.Actor.Close, cancellation, TaskCreationOptions.None, TaskScheduler.Default)
                .OrHang("the actor's end");
            // not the reply itself: an await of it could be queued behind the continuation held here
            await entered.Task.OrHang("the reply continuation");
            Assert.True(reply.IsCompletedSuccessfully);
            Assert.False(close.IsCompleted, "closed with a reply under way");
        }
        finally
        {
            release.Set();
        }

        await close.OrHang("the close");
        await chained.OrHang("the chained continuation");
    }

    /// <summary>
    /// A recovery given up ends its call: the call's own callbacks run off the actor, which goes on while
    /// one of them blocks, and the close waits for them.
    /// </summary>
    [Fact]
    public async Task AGivenUpRecoveryCancelsItsCallOffTheActor()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        using var release = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        var cancelledOn = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, token) =>
        {
            token.Register(() =>
            {
                cancelledOn.TrySetResult(Thread.CurrentThread.Name);
                release.Wait(cancellation);
            });
            return ended.Task;
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Requests.NextAsync().OrHang("a request");
        await harness.Actor.Barrier().OrHang("the request handled");

        try
        {
            harness.Actor.Down("lost");

            Assert.NotEqual("oddsfeed-recovery", await cancelledOn.Task.OrHang("the cancellation"));
            await harness.Actor.Barrier().OrHang("the actor going on");
            ended.SetResult(new RequestOutcome.Failed(null, "cancelled"));
            Task close = harness.Actor.Close();
            await harness.Actor.Barrier().OrHang("the loop's end");
            Assert.False(close.IsCompleted, "closed with a cancellation under way");
        }
        finally
        {
            release.Set();
        }

        await harness.Actor.Close().OrHang("the close");
    }

    [Fact]
    public async Task AStartThatFailsEndsTheActorAndItsCloseCompletes()
    {
        var failing = new FailingTimeProvider(new HarnessClock(false));
        await using var harness = new ActorHarness(clock: failing);
        Task<EventRecoveryReply> waiting = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        failing.Broken = true;

        Assert.Throws<InvalidOperationException>(harness.Actor.Start);
        failing.Broken = false;

        await harness.Actor.Close().OrHang("the close");
        var waitingReply = Assert.IsType<EventRecoveryReply.Refused>(await waiting.OrHang("the waiting reply"));
        Assert.Equal("the recovery actor is closed", waitingReply.Reason);
        var refused = Assert.IsType<EventRecoveryReply.Refused>(
            await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refused reply"));
        Assert.Equal("the recovery actor is closed", refused.Reason);
        Assert.False(harness.Actor.ThreadStarted());
    }

    [Fact]
    public async Task ABarrierAfterTheEndCompletesAtOnce()
    {
        await using var harness = new ActorHarness();
        harness.StartUp();
        await harness.Actor.Close().OrHang("the close");

        Assert.True(harness.Actor.Barrier().IsCompletedSuccessfully);
    }

    /// <summary>A discard waits once, however often it is told, and is handled again once it was taken.</summary>
    [Fact]
    public async Task ARepeatedDiscardIsQueuedOnceWhileItWaits()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("a request");
        int handled = 0;
        harness.Actor.BeforeHandle = fact => handled += fact is Fact.RecoveryDiscarded ? 1 : 0;

        await harness.PostedTogetherAsync(() =>
        {
            for (int i = 0; i < 1_000; i++)
            {
                session.RecoveryDiscarded(Harness.Pre, request.RequestId);
            }
        });
        Assert.Equal(1, handled);

        session.RecoveryDiscarded(Harness.Pre, request.RequestId);
        await harness.Actor.Barrier().OrHang("the later discard handled");
        Assert.Equal(2, handled);
    }

    [Fact]
    public async Task TwoCallsThatNeverEndDoNotHoldUpAThirdProducersRequest()
    {
        var list = new List<ProducerDescription>(Harness.List(4320))
        {
            new(3, "third", "third feed", "https://api.example.invalid/v1/third", true, "live", 4320)
        };
        await using var harness = new ActorHarness(producerList: list);
        harness.Open(1, MessageInterest.AllMessages);
        var release = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        int firstTwo = 0;
        var bothCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (call, _) =>
        {
            if (call.ProducerId != 3)
            {
                if (Interlocked.Increment(ref firstTwo) == 2)
                {
                    bothCalled.TrySetResult();
                }

                return release.Task;
            }

            return Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(null));
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(1, now, Stamp.Of(now), true);
        harness.Actor.Alive(2, now, Stamp.Of(now), true);
        await bothCalled.Task.OrHang("the first two calls");
        harness.Actor.Alive(3, now, Stamp.Of(now), true);
        try
        {
            RecordedRequest third = await harness.Requests.NextForAsync(3).OrHang("the third producer's request");
            Assert.Equal("third", third.Producer);
            Assert.Equal(2, Volatile.Read(ref firstTwo));
        }
        finally
        {
            release.SetResult(new RequestOutcome.Accepted(null));
        }
    }

    [Fact]
    public async Task ARequestWhoseSendThrowsFaultsOrIsCancelledIsAnsweredFailedOnce()
    {
        var list = new List<ProducerDescription>(Harness.List(4320))
        {
            new(3, "third", "third feed", "https://api.example.invalid/v1/third", true, "live", 4320)
        };
        await using var harness = new ActorHarness(producerList: list);
        harness.Open(1, MessageInterest.AllMessages);
        int calls = 0;
        harness.Requests.OnSend = (_, _) =>
        {
            int call = Interlocked.Increment(ref calls);
            return call switch
            {
                1 => throw new InvalidOperationException("throws at once"),
                2 => Task.FromException<RequestOutcome>(new InvalidOperationException("faulted")),
                _ => Task.FromCanceled<RequestOutcome>(new CancellationToken(true))
            };
        };
        var answers = new List<Fact.Answered>();
        var allAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int answeredCount = 0;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered answer)
            {
                lock (answers)
                {
                    answers.Add(answer);
                }

                if (Interlocked.Increment(ref answeredCount) == 3)
                {
                    allAnswered.TrySetResult();
                }
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(1, now, Stamp.Of(now), true);
        harness.Actor.Alive(2, now, Stamp.Of(now), true);
        harness.Actor.Alive(3, now, Stamp.Of(now), true);
        await allAnswered.Task.OrHang("the three answers handled");
        await harness.Actor.Barrier().OrHang("the answers handled");

        Fact.Answered[] seen;
        lock (answers)
        {
            seen = answers.ToArray();
        }

        Assert.Equal(3, seen.Length);
        Assert.All(seen, answer => Assert.IsType<RequestOutcome.Failed>(answer.Outcome));
        Assert.Contains(seen, answer => answer.Outcome is RequestOutcome.Failed { Message: "throws at once" });
        Assert.Contains(seen, answer => answer.Outcome is RequestOutcome.Failed { Message: "faulted" });
        Assert.Contains(
            seen,
            answer => answer.Outcome is RequestOutcome.Failed failed
                      && failed.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, harness.Actor.Counters().Failed());
    }

    [Fact]
    public async Task IssuedIdsAreCappedTheOldestEndedGoesFirstAndAnInFlightOneNeverGoes()
    {
        await using var harness = new ActorHarness(issuedKept: 4);
        ISessionFacts pre = harness.Open(1, MessageInterest.PrematchMessagesOnly, true);
        ISessionFacts live = harness.Open(2, MessageInterest.LiveMessagesOnly, true);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedRequest preFirst = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery of pre");
        RecordedRequest liveFirst = await harness.Requests.NextForAsync(Harness.Live).OrHang("the recovery of live");
        pre.SnapshotComplete(Harness.Pre, preFirst.RequestId);
        live.SnapshotComplete(Harness.Live, liveFirst.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");

        var handled = new List<Fact.SnapshotComplete>();
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.SnapshotComplete complete)
            {
                lock (handled)
                {
                    handled.Add(complete);
                }
            }
        };

        // a recovery of pre stays in flight while live ends more recoveries than the cap keeps
        pre.ChannelLost();
        pre.ChannelReopened();
        RecordedRequest inFlight = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery in flight");
        var ended = new List<long>();
        for (int i = 0; i < 10; i++)
        {
            live.ChannelLost();
            live.ChannelReopened();
            RecordedRequest request = await harness.Requests.NextForAsync(Harness.Live).OrHang("a recovery of live");
            ended.Add(request.RequestId);
            live.SnapshotComplete(Harness.Live, request.RequestId);
        }

        await harness.Actor.Barrier().OrHang("the cycles handled");
        Assert.Equal(4, harness.Actor.IssuedSize());

        // the oldest ended id was evicted: its snapshot complete is a stray and never reaches the machine
        lock (handled)
        {
            handled.Clear();
        }

        long oldest = ended[0];
        live.SnapshotComplete(Harness.Live, oldest);
        await harness.Actor.Barrier().OrHang("the stray handled");
        lock (handled)
        {
            Assert.DoesNotContain(handled, complete => complete.RequestId == oldest);
        }

        long newest = ended[^1];
        live.SnapshotComplete(Harness.Live, newest);
        await harness.Actor.Barrier().OrHang("the newest ended handled");
        lock (handled)
        {
            Assert.Contains(handled, complete => complete.RequestId == newest);
        }

        // the id in flight was never evicted: its snapshot complete is admitted and completes the recovery
        pre.SnapshotComplete(Harness.Pre, inFlight.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        lock (handled)
        {
            Assert.Contains(handled, complete => complete.RequestId == inFlight.RequestId);
        }
    }

    [Fact]
    public async Task AnAnswerIsAdmittedWhileTheControlInboxIsFull()
    {
        // the actor takes no request, so their inbox stays full until the close
        await using var harness = new ActorHarness(controlCapacity: 2, requestsPerTurn: 0);
        harness.Open(1, MessageInterest.AllMessages);
        var held = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => held.Task;
        var answered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered answer)
            {
                answered.TrySetResult(answer.RequestId);
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("a request");

        Task<EventRecoveryReply> first = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        Task<EventRecoveryReply> second = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        try
        {
            Assert.IsType<EventRecoveryReply.Refused>(await harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false).OrHang("the refused reply"));
            Assert.Equal(1, harness.Actor.Counters().FactsDropped());
        }
        finally
        {
            held.TrySetResult(new RequestOutcome.Accepted(null));
        }

        Assert.Equal(request.RequestId, await answered.Task.OrHang("the answer handled"));
        Assert.False(first.IsCompleted || second.IsCompleted, "the requests still wait");

        await harness.Actor.Close().OrHang("the close");
        Assert.IsType<EventRecoveryReply.Refused>(await first.OrHang("the first waiting reply"));
        Assert.IsType<EventRecoveryReply.Refused>(await second.OrHang("the second waiting reply"));
    }

    [Fact]
    public async Task WhatACallerChainsToItsReplyNeverRunsOnTheActor()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.Actor.Barrier().OrHang("the start handled");

        // the actor is held until the caller has chained, so the reply cannot be there before
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.RecoverEvent)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        bool onPool = false;
        Task<EventRecoveryReply> reply = harness.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
        await entered.Task.OrHang("the request held");
        Task chained = reply.ContinueWith(
            _ => onPool = Thread.CurrentThread.IsThreadPoolThread,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            InlineScheduler.Instance);
        try
        {
            release.Set();
            await chained.OrHang("the chained continuation");
        }
        finally
        {
            release.Set();
        }

        Assert.True(onPool, "the continuation ran on the thread pool");
    }

    private sealed class ThrowingEvents : IRecoveryEvents
    {
        public void ProducerStatus(ProducerStatusChange change) => throw new InvalidOperationException("listener");

        public void ProducerCause(ProducerStatusChange change) => throw new InvalidOperationException("listener");

        public void EventRecoveryCompleted(long producerId, URN eventId, long requestId)
            => throw new InvalidOperationException("listener");

        public int UndeliveredCompletions() => throw new InvalidOperationException("listener");

        public void SafetyNetReset(int session, long producerId, long ageMillis)
            => throw new InvalidOperationException("listener");

        public void SafetyNetRequestFailed(int session, long producerId, string reason)
            => throw new InvalidOperationException("listener");

        public void Lagging(int session, bool lagging) => throw new InvalidOperationException("listener");
    }

}
