using System.Reflection;
using System.Threading.Channels;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The actor's reset: the safety net's order replaces the session's channel on the actor's thread, and
/// the report waits for an open channel again. No worker, no timer.
/// </summary>
public class RecoveryActorResetTests
{
    [Fact]
    public async Task BothRecoveriesAcceptedResetOnceAndReportTheEpochs()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { DroppedValue = 5 };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        (RecordedRequest netPre, RecordedRequest netLive) = await NetRequestsAsync(harness);
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");

        Assert.Equal(1, transport.ResetCount);
        Assert.Equal("oddsfeed-recovery", transport.ResetThread);
        Assert.Equal(1, harness.Actor.Counters().Resets());
        Assert.Equal(3, harness.Actor.Counters().ResetDropped());
        Assert.True(done.Replaced);
        Assert.Equal(0, done.Ended);
        Assert.Equal(1, done.QueueEpoch);
        RecordedRequest againPre = await harness.Requests.NextForAsync(Harness.Pre).OrHang("pre asked again");
        RecordedRequest againLive = await harness.Requests.NextForAsync(Harness.Live).OrHang("live asked again");
        Assert.NotEqual(netPre.RequestId, againPre.RequestId);
        Assert.NotEqual(netLive.RequestId, againLive.RequestId);
        await harness.Actor.Barrier().OrHang("everything handled");
        Assert.False(reports.TryRead(out _));
    }

    [Fact]
    public async Task AResetThatThrowsBeforeTheEpochMovedIsReportedNotReplaced()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { FailWith = new InvalidOperationException("a broken channel") };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");

        Assert.False(done.Replaced);
        Assert.Equal(0, done.Ended);
        Assert.Equal(0, done.QueueEpoch);
        Assert.Equal(1, transport.ResetAttempts);
        Assert.Equal(0, transport.ResetCount);
        Assert.Equal(0, harness.Actor.Counters().Resets());
        Assert.Equal(0, harness.Actor.Counters().ResetDropped());
        Assert.Equal(0, harness.Actor.Counters().FactsFailed());
        Assert.DoesNotContain(
            harness.Told.Others,
            line => line.Contains("reset for producer", StringComparison.Ordinal));
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("pre asked again");
        await harness.Requests.NextForAsync(Harness.Live).OrHang("live asked again");
    }

    [Fact]
    public async Task AResetThatThrowsLogsOneWarningWithTheException()
    {
        var clock = new HarnessClock(false);
        var failure = new InvalidOperationException("a broken channel");
        var transport = new FakeTransport { FailWith = failure };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");

        Assert.False(done.Replaced);
        string line = Assert.Single(
            harness.Log.Lines,
            l => l.StartsWith("WARN The safety net could not reset session 1", StringComparison.Ordinal));
        Assert.Equal("WARN The safety net could not reset session 1", line);
        int at = harness.Log.Lines.ToList().IndexOf(line);
        Assert.Same(failure, harness.Log.Exceptions[at]);
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("pre asked again");
        await harness.Requests.NextForAsync(Harness.Live).OrHang("live asked again");
    }

    [Fact]
    public async Task AResetThatThrowsBeforeTheEpochMovedWithAClosedChannelIsReportedNotReplacedAtOnce()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport
        {
            FailWith = new InvalidOperationException("a broken channel"),
            Open = false
        };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");

        Assert.False(done.Replaced);
        Assert.Equal(0, done.Ended);
        Assert.Equal(0, done.QueueEpoch);
        Assert.Equal(1, transport.ResetAttempts);
        Assert.Equal(0, transport.ResetCount);
        Assert.Equal(0, harness.Actor.Counters().Resets());
        Assert.Equal(0, harness.Actor.Counters().ResetDropped());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith("WARN The safety net could not reset session 1", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.Log.Lines,
            line => line.StartsWith("WARN The safety net could not look at the reset of session 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AResetThatThrowsAfterTheEpochMovedIsReplaced()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { FailAfterMoving = new InvalidOperationException("broken after moving") };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");

        Assert.True(done.Replaced);
        Assert.Equal(0, done.Ended);
        Assert.Equal(1, done.QueueEpoch);
        Assert.Equal(1, transport.ResetCount);
        Assert.Equal(1, harness.Actor.Counters().Resets());
        Assert.Equal(3, harness.Actor.Counters().ResetDropped());
        Assert.Contains(
            harness.Told.Others,
            line => line.StartsWith("session 1 reset for producer ", StringComparison.Ordinal));
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("pre asked again");
        await harness.Requests.NextForAsync(Harness.Live).OrHang("live asked again");
    }

    [Fact]
    public async Task AResetWaitsForTheChannelToOpenAndReportsTheEpochReadThen()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { EpochValue = 4, ReopenLater = true };
        // the epoch moves between the look that finds the channel open and the read after it; set before the actor
        // runs, so that no look under way misses it
        transport.SeenOpen = () =>
        {
            if (transport.ResetCount > 0)
            {
                transport.EpochValue = 7;
            }
        };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        int ticks = 0;
        Action<Fact> hook = harness.Actor.BeforeHandle;
        harness.Actor.BeforeHandle = fact =>
        {
            hook(fact);
            if (fact is Fact.Tick)
            {
                Interlocked.Increment(ref ticks);
            }
        };
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        await transport.ResetCalled.OrHang("the reset called");
        Assert.Equal(1, transport.ResetCount);
        Assert.Equal(5, transport.EpochValue);
        Assert.False(transport.IsOpen());
        int asked = harness.Requests.Count;
        int ticksBefore = Volatile.Read(ref ticks);
        for (int i = 0; i < 3; i++)
        {
            await TickAsync(harness, clock);
            Assert.False(reports.TryRead(out _));
            Assert.Equal(asked, harness.Requests.Count);
            Assert.Equal(1, transport.ResetCount);
        }

        Assert.True(Volatile.Read(ref ticks) > ticksBefore, "ticks go on while the reset waits");

        // the dropped count grows while the reset waits, but what this reset dropped is counted once
        transport.DroppedValue = 8;
        // a reconnect opens it, on a channel of its own: the epoch is read once the session reads again
        transport.Open = true;
        harness.Actor.Wake();
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");

        Assert.True(done.Replaced);
        Assert.Equal(4, done.Ended);
        Assert.Equal(7, done.QueueEpoch);
        Assert.Equal(3, harness.Actor.Counters().ResetDropped());
        Assert.Equal(1, harness.Actor.Counters().Resets());
        await TickAsync(harness, clock);
        Assert.False(reports.TryRead(out _));
        Assert.Equal(3, harness.Actor.Counters().ResetDropped());
    }

    [Fact]
    public async Task ASnapshotCompleteWhileTheResetWaitsCompletesNothingAndBothAreAskedAgain()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { ReopenLater = true };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);
        Assert.Equal(2, harness.Actor.Counters().Completed());

        Stale(harness, session);
        (RecordedRequest netPre, RecordedRequest netLive) = await NetRequestsAsync(harness);
        await transport.ResetCalled.OrHang("the reset called");
        long asked = harness.Actor.Counters().Requested();
        session.SnapshotComplete(Harness.Pre, netPre.RequestId);
        session.SnapshotComplete(Harness.Live, netLive.RequestId);
        await TickAsync(harness, clock);
        Assert.Equal(2, harness.Actor.Counters().Completed());
        Assert.Equal(asked, harness.Actor.Counters().Requested());
        Assert.True(harness.Producers.IsProducerDown(Harness.Pre));
        Assert.True(harness.Producers.IsProducerDown(Harness.Live));
        Assert.False(reports.TryRead(out _));

        transport.Open = true;
        harness.Actor.Wake();
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");
        Assert.True(done.Replaced);
        RecordedRequest againPre = await harness.Requests.NextForAsync(Harness.Pre).OrHang("pre asked again");
        RecordedRequest againLive = await harness.Requests.NextForAsync(Harness.Live).OrHang("live asked again");
        long[] given = [netPre.RequestId, netLive.RequestId];
        Assert.DoesNotContain(againPre.RequestId, given);
        Assert.DoesNotContain(againLive.RequestId, given);
        session.SnapshotComplete(Harness.Pre, againPre.RequestId);
        session.SnapshotComplete(Harness.Live, againLive.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");
        await harness.Actor.Barrier().OrHang("everything handled");
        Assert.Equal(4, harness.Actor.Counters().Completed());
        Assert.Equal(2, harness.Actor.Counters().Abandoned());
    }

    [Fact]
    public async Task ASessionThatClosesWhileTheResetWaitsGetsNoReportAndIsNotLookedAt()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { ReopenLater = true };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        await transport.ResetCalled.OrHang("the reset called");
        session.Closed();
        await harness.Actor.Barrier().OrHang("the close handled");
        int looked = transport.LookCalls;
        long asked = harness.Actor.Counters().Requested();

        transport.Open = true;
        harness.Actor.Wake();
        await TickAsync(harness, clock);

        Assert.Equal(looked, transport.LookCalls);
        Assert.False(reports.TryRead(out _));
        Assert.Equal(asked, harness.Actor.Counters().Requested());
        Assert.Equal(1, transport.ResetCount);
    }

    [Fact]
    public async Task ASessionThatClosesWhileTwoResetsWaitLeavesTheOtherSessionItsReport()
    {
        var clock = new HarnessClock(false);
        var first = new FakeTransport { ReopenLater = true };
        var second = new FakeTransport { ReopenLater = true };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts preSession = harness.Open(1, MessageInterest.PrematchMessagesOnly, first);
        ISessionFacts liveSession = harness.Open(2, MessageInterest.LiveMessagesOnly, second);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedRequest pre = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the first request of pre");
        RecordedRequest live = await harness.Requests.NextForAsync(Harness.Live).OrHang("the first request of live");
        preSession.SnapshotComplete(Harness.Pre, pre.RequestId);
        liveSession.SnapshotComplete(Harness.Live, live.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");
        await harness.Actor.Barrier().OrHang("both up");

        Stale(harness, preSession, Harness.Pre);
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("the net's request of pre");
        await first.ResetCalled.OrHang("the first reset called");
        Stale(harness, liveSession, Harness.Live);
        await harness.Requests.NextForAsync(Harness.Live).OrHang("the net's request of live");
        await second.ResetCalled.OrHang("the second reset called");

        liveSession.Closed();
        await harness.Actor.Barrier().OrHang("the close handled");
        int lookedSecond = second.LookCalls;

        first.EpochValue = 7;
        first.Open = true;
        harness.Actor.Wake();
        Fact.ResetDone done = await NextReportAsync(reports, "the first reset's report");
        await harness.Actor.Barrier().OrHang("the first report handled");

        Assert.Equal(1, done.Session);
        Assert.True(done.Replaced);
        Assert.Equal(0, done.Ended);
        Assert.Equal(7, done.QueueEpoch);
        Assert.Equal(lookedSecond, second.LookCalls);
        Assert.Equal(1, first.ResetCount);
        Assert.Equal(1, second.ResetCount);
        Assert.Equal(1, harness.Actor.Counters().Resets());
        Assert.False(reports.TryRead(out _));
    }

    [Fact]
    public async Task AResetWaitingWhenTheActorClosesGetsNoReportAndTheCloseEnds()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { ReopenLater = true };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        await transport.ResetCalled.OrHang("the reset called");
        long asked = harness.Actor.Counters().Requested();
        await harness.Actor.Close().OrHang("the actor's close");

        Assert.False(harness.Actor.Running());
        Assert.Equal(asked, harness.Actor.Counters().Requested());
        Assert.False(reports.TryRead(out _));
    }

    [Theory]
    [InlineData("Epoch")]
    [InlineData("Dropped")]
    [InlineData("IsOpen")]
    public async Task ALookThatThrowsIsLoggedAndTriedAgainWhileTheActorGoesOn(string failing)
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport();
        bool throwLook = true;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.FailLook = which =>
        {
            if (which == failing && transport.ResetCount > 0 && Volatile.Read(ref throwLook))
            {
                failed.TrySetResult();
                return new InvalidOperationException("the look failed");
            }

            return null;
        };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        await transport.ResetCalled.OrHang("the reset called");
        await failed.Task.OrHang("the look failed");

        harness.Actor.Up();
        await TickAsync(harness, clock);
        Assert.True(harness.Actor.Running());
        Assert.Equal(0, harness.Actor.Counters().FactsFailed());
        Assert.False(reports.TryRead(out _));
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith(
                "WARN The safety net could not look at the reset of session 1",
                StringComparison.Ordinal));

        Volatile.Write(ref throwLook, false);
        harness.Actor.Wake();
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");
        Assert.True(done.Replaced);
        Assert.Equal(3, harness.Actor.Counters().ResetDropped());
        Assert.Equal(1, harness.Actor.Counters().Resets());
        Assert.Equal(1, transport.ResetCount);
    }

    [Fact]
    public async Task ALookThatKeepsThrowingLogsOneWarningAndTheRestAtDebug()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport();
        bool throwLook = true;
        var failures = Channel.CreateUnbounded<bool>();
        transport.FailLook = which =>
        {
            if (which == "Epoch" && transport.ResetCount > 0 && Volatile.Read(ref throwLook))
            {
                failures.Writer.TryWrite(true);
                return new InvalidOperationException("the look failed");
            }

            return null;
        };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        await transport.ResetCalled.OrHang("the reset called");
        for (int i = 0; i < 4; i++)
        {
            await failures.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a failed look");
            harness.Actor.Wake();
        }

        await harness.Actor.Barrier().OrHang("the fourth failed look logged");
        Assert.Single(
            harness.Log.Lines,
            line => line.StartsWith(
                "WARN The safety net could not look at the reset of session 1",
                StringComparison.Ordinal));
        Assert.Contains(
            "WARN The safety net could not look at the reset of session 1; it looks again, 1 so far",
            harness.Log.Lines);
        Assert.Contains(
            "DEBUG The safety net could not look at the reset of session 1; it looks again",
            harness.Log.Lines);
        Assert.True(
            harness.Log.Lines.Count(line => line.StartsWith(
                "DEBUG The safety net could not look at the reset of session 1",
                StringComparison.Ordinal)) >= 3,
            "the failed looks after the first are logged at DEBUG");
        Assert.True(harness.Actor.Running());
        Assert.False(reports.TryRead(out _));

        Volatile.Write(ref throwLook, false);
        harness.Actor.Wake();
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");
        Assert.True(done.Replaced);
        Assert.Equal(3, harness.Actor.Counters().ResetDropped());
        Assert.Equal(1, harness.Actor.Counters().Resets());
        Assert.Equal(1, transport.ResetCount);
    }

    [Fact]
    public async Task AnEpochReadThatThrowsAfterTheChannelReadOpenLeavesTheResetWaitingAndIsCountedOnce()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { ReopenLater = true };
        bool throwOpenEpoch = true;
        bool armed = false;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.FailLook = which =>
        {
            if (which == "Epoch" && Volatile.Read(ref armed) && Volatile.Read(ref throwOpenEpoch))
            {
                Volatile.Write(ref armed, false);
                failed.TrySetResult();
                return new InvalidOperationException("the open epoch read failed");
            }

            return null;
        };
        transport.SeenOpen = () => Volatile.Write(ref armed, transport.ResetCount > 0);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        await transport.ResetCalled.OrHang("the reset called");

        transport.EpochValue = 7;
        transport.Open = true;
        harness.Actor.Wake();
        await failed.Task.OrHang("the open epoch read failed");
        await harness.Actor.Barrier().OrHang("the failed look handled");

        Assert.False(reports.TryRead(out _));
        Assert.Equal(3, harness.Actor.Counters().ResetDropped());
        Assert.Equal(0, harness.Actor.Counters().Resets());
        Assert.Equal(1, transport.ResetCount);
        Assert.Single(
            harness.Log.Lines,
            line => line.StartsWith(
                "WARN The safety net could not look at the reset of session 1",
                StringComparison.Ordinal));

        Volatile.Write(ref throwOpenEpoch, false);
        harness.Actor.Wake();
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");
        Assert.True(done.Replaced);
        Assert.Equal(0, done.Ended);
        Assert.Equal(7, done.QueueEpoch);
        Assert.Equal(3, harness.Actor.Counters().ResetDropped());
        Assert.Equal(1, harness.Actor.Counters().Resets());
        Assert.Equal(1, transport.ResetCount);
        Assert.False(reports.TryRead(out _));
    }

    [Theory]
    [InlineData("Epoch", 0)]
    [InlineData("Dropped", 4)]
    public async Task AChannelThatThrowsBeforeTheResetIsNotResetAndIsReportedNotReplaced(
        string failing, long expectedEpoch)
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { EpochValue = 4 };
        transport.FailLook = which => which == failing ? new InvalidOperationException("the channel failed") : null;
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        await harness.Actor.Barrier().OrHang("the reset report handled");

        Assert.False(done.Replaced);
        Assert.Equal(expectedEpoch, done.Ended);
        Assert.Equal(expectedEpoch, done.QueueEpoch);
        Assert.Equal(0, transport.ResetAttempts);
        Assert.Equal(0, harness.Actor.Counters().Resets());
        Assert.Equal(0, harness.Actor.Counters().ResetDropped());
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith(
                "WARN The safety net could not read the channel of session 1 before the reset",
                StringComparison.Ordinal));
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("pre asked again");
        await harness.Requests.NextForAsync(Harness.Live).OrHang("live asked again");
    }

    [Fact]
    public async Task TwoSessionsWaitingAtOnceEachGetTheirOwnReport()
    {
        var clock = new HarnessClock(false);
        var first = new FakeTransport { ReopenLater = true };
        var second = new FakeTransport { ReopenLater = true };
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts preSession = harness.Open(1, MessageInterest.PrematchMessagesOnly, first);
        ISessionFacts liveSession = harness.Open(2, MessageInterest.LiveMessagesOnly, second);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedRequest pre = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the first request of pre");
        RecordedRequest live = await harness.Requests.NextForAsync(Harness.Live).OrHang("the first request of live");
        preSession.SnapshotComplete(Harness.Pre, pre.RequestId);
        liveSession.SnapshotComplete(Harness.Live, live.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");
        await harness.Actor.Barrier().OrHang("both up");

        Stale(harness, preSession, Harness.Pre);
        await harness.Requests.NextForAsync(Harness.Pre).OrHang("the net's request of pre");
        await first.ResetCalled.OrHang("the first reset called");
        Stale(harness, liveSession, Harness.Live);
        await harness.Requests.NextForAsync(Harness.Live).OrHang("the net's request of live");
        await second.ResetCalled.OrHang("the second reset called");

        second.EpochValue = 7;
        second.Open = true;
        harness.Actor.Wake();
        Fact.ResetDone secondDone = await NextReportAsync(reports, "the second reset's report");
        await harness.Actor.Barrier().OrHang("the second report handled");
        Assert.Equal(2, secondDone.Session);
        Assert.True(secondDone.Replaced);
        Assert.Equal(0, secondDone.Ended);
        Assert.Equal(7, secondDone.QueueEpoch);
        Assert.False(reports.TryRead(out _));

        first.Open = true;
        harness.Actor.Wake();
        Fact.ResetDone firstDone = await NextReportAsync(reports, "the first reset's report");
        await harness.Actor.Barrier().OrHang("the first report handled");
        Assert.Equal(1, firstDone.Session);
        Assert.True(firstDone.Replaced);
        Assert.Equal(0, firstDone.Ended);
        Assert.Equal(1, firstDone.QueueEpoch);
        Assert.Equal(2, harness.Actor.Counters().Resets());
        Assert.Equal(6, harness.Actor.Counters().ResetDropped());
    }

    [Fact]
    public void TheWaitIsAtMostTheReopenPollWhileAResetWaitsAndOtherwiseUntilTheTick()
    {
        Assert.Equal(100, RecoveryActor.ReopenPollMillis);
        Assert.Equal(100, RecoveryActor.WaitMillis(5_000_000_000L, true));
        Assert.Equal(5_000, RecoveryActor.WaitMillis(5_000_000_000L, false));
        Assert.Equal(30, RecoveryActor.WaitMillis(30_000_000L, true));
        Assert.Equal(30, RecoveryActor.WaitMillis(30_000_000L, false));
        Assert.Equal(1, RecoveryActor.WaitMillis(1, true));
        Assert.Equal(1, RecoveryActor.WaitMillis(1, false));
    }

    /// <summary>
    /// A reset waiting for its channel is looked at again by the actor itself, with a tick far longer than
    /// the wait: nothing else wakes it. The real wait is the 100 ms the actor sleeps per look; no assertion
    /// depends on it.
    /// </summary>
    [Fact]
    public async Task AWaitingResetIsLookedAtAgainByTheActorItselfWithNoWake()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport { ReopenLater = true };
        int counting = 0;
        int looks = 0;
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.FailLook = which =>
        {
            if (which == "IsOpen" && Volatile.Read(ref counting) == 1
                && Interlocked.Increment(ref looks) == 5)
            {
                looked.TrySetResult();
            }

            return null;
        };
        await using var harness = new ActorHarness(
            Settings() with { Tick = TimeSpan.FromHours(1) }, clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages, transport);
        harness.StartUp();
        await harness.BothUpAsync(session);

        Stale(harness, session);
        await NetRequestsAsync(harness);
        await transport.ResetCalled.OrHang("the reset called");
        await harness.Actor.Barrier().OrHang("the actor parked");
        Volatile.Write(ref counting, 1);

        await looked.Task.OrHang("the actor looked at the waiting reset five times");

        Assert.True(Volatile.Read(ref looks) >= 5);
        Assert.True(harness.Actor.Running());
        Assert.Equal(1, transport.ResetCount);
        Assert.False(reports.TryRead(out _));
    }

    [Fact]
    public async Task AResetForASessionWithNoTransportIsReportedNotReplaced()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        IOutbox work = Work(harness.Actor);
        Action<Fact> hook = harness.Actor.BeforeHandle;
        harness.Actor.BeforeHandle = fact =>
        {
            hook(fact);
            if (fact is Fact.Connection)
            {
                work.Reset(9, 5);
            }
        };
        harness.Actor.Start();
        harness.Actor.Up();

        Fact.ResetDone done = await NextReportAsync(reports, "the reset report");
        Assert.Equal(9, done.Session);
        Assert.Equal(5, done.Number);
        Assert.False(done.Replaced);
        Assert.Equal(0, done.Ended);
        Assert.Equal(0, done.QueueEpoch);
        Assert.Contains(
            harness.Log.Lines,
            line => line.StartsWith(
                "WARN The safety net could not reset session 9: the session has no channel",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task AResetOrderedAfterTheActorClosedDoesNothing()
    {
        var clock = new HarnessClock(false);
        var transport = new FakeTransport();
        await using var harness = new ActorHarness(Settings(), clock: clock);
        ChannelReader<Fact.ResetDone> reports = Reports(harness);
        harness.Open(1, MessageInterest.AllMessages, transport);
        harness.Actor.Start();
        await harness.Actor.Barrier().OrHang("the session opened");
        await harness.Actor.Close().OrHang("the actor's close");

        Work(harness.Actor).Reset(1, 1);
        await harness.Actor.Barrier().OrHang("nothing");

        Assert.Equal(0, transport.ResetCount);
        Assert.False(reports.TryRead(out _));
    }

    private static RecoverySettings Settings()
        => Harness.Settings() with { StaleWindow = TimeSpan.Zero, Tick = TimeSpan.FromMilliseconds(10) };

    private static ChannelReader<Fact.ResetDone> Reports(ActorHarness harness)
    {
        var reports = Channel.CreateUnbounded<Fact.ResetDone>();
        Action<Fact> hook = harness.Actor.BeforeHandle;
        harness.Actor.BeforeHandle = fact =>
        {
            hook(fact);
            if (fact is Fact.ResetDone done)
            {
                reports.Writer.TryWrite(done);
            }
        };
        return reports.Reader;
    }

    private static async Task<Fact.ResetDone> NextReportAsync(ChannelReader<Fact.ResetDone> reports, string what)
        => await reports.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang(what);

    private static async Task<(RecordedRequest Pre, RecordedRequest Live)> NetRequestsAsync(ActorHarness harness)
    {
        RecordedRequest pre = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the net's request of pre");
        RecordedRequest live = await harness.Requests.NextForAsync(Harness.Live).OrHang("the net's request of live");
        return (pre, live);
    }

    private static void Stale(ActorHarness harness, ISessionFacts session, long producerId = Harness.Pre)
    {
        long later = harness.Now();
        session.Processed(producerId, later - 300_000, Stamp.Of(later + 1), 0);
        session.Processed(producerId, later - 300_000, Stamp.Of(later + 2), 0);
    }

    private static async Task TickAsync(ActorHarness harness, HarnessClock clock)
    {
        clock.Advance(TimeSpan.FromMilliseconds(10));
        harness.Actor.Wake();
        await harness.Actor.Barrier().OrHang("the tick handled");
    }

    private static IOutbox Work(RecoveryActor actor)
        => (IOutbox)typeof(RecoveryActor)
            .GetField("_work", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(actor)!;
}
