using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A recovery made for one session does not use up the start to repeat (X) of another that was late while what it sent
/// arrived: that session asks from X for itself once it is on time again, and once only.
/// </summary>
public class RepeatForAnotherSessionTest
{
    private static readonly TimeSpan LateBy = TimeSpan.FromSeconds(25);
    private static readonly int[] None = Array.Empty<int>();
    private static readonly int[] One = { 1 };
    private static readonly int[] Two = { 2 };
    private static readonly int[] Both = { 1, 2 };
    private static readonly int[] AllThree = { 1, 2, 3 };

    private Harness feed = new();
    private long x;
    private IOutbox.Call.Snapshot? completedLast;

    /// <summary>Where a window of ten minutes started as <see cref="Drain"/> saw its last request.</summary>
    private long drainedFrom;

    private void Done(IOutbox.Call call, params int[] sessions)
    {
        if (call is IOutbox.Call.Snapshot snapshot && call.ProducerId == Harness.Pre)
        {
            completedLast = snapshot;
        }

        feed.Complete(call, sessions);
    }

    /// <summary>Sessions late as the recovery of the producer's own gap completes: each has its start X to repeat.</summary>
    private void AllHaveX(params int[] sessions)
    {
        feed = new Harness();
        foreach (int s in sessions)
        {
            feed.Open(s, MessageInterest.AllMessages);
        }

        feed.Start();
        feed.BothUp(sessions);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        x = recovery.After!.Value.ToUnixTimeMilliseconds();
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        foreach (int s in sessions)
        {
            feed.LiveMessage(s, Harness.Pre, TimeSpan.Zero);
        }

        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        foreach (int s in sessions)
        {
            feed.LiveMessage(s, Harness.Pre, LateBy);
        }

        Done(recovery, sessions);
        foreach (int s in sessions)
        {
            Assert.Equal<long?>(x, feed.Machine.LateRepeat(s, Harness.Pre));
        }

        feed.Advance(TimeSpan.FromMilliseconds(10));
    }

    private void Lose(int session)
    {
        feed.Machine.ChannelLost(session);
        feed.Machine.ChannelReopened(session);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
    }

    /// <summary>One second: an alive every ten, a message of each session as old as told.</summary>
    private void Second(int[] onTime, int[] late)
    {
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        if ((long)(feed.Clock.GetUtcNow() - Harness.StartAt).TotalSeconds % 10 == 0)
        {
            feed.Alive(Harness.Pre);
        }

        foreach (int s in onTime)
        {
            feed.LiveMessage(s, Harness.Pre, TimeSpan.FromSeconds(1));
        }

        foreach (int s in late)
        {
            feed.LiveMessage(s, Harness.Pre, LateBy);
        }

        feed.Machine.Tick();
    }

    private void Seconds(int n, int[] onTime, int[] late)
    {
        for (int i = 0; i < n; i++)
        {
            Second(onTime, late);
        }
    }

    /// <summary>All on time, every request accepted and completed for all: the starts asked from in the next minutes.</summary>
    private List<DateTimeOffset> Drain(int seconds, params int[] sessions)
    {
        var starts = new List<DateTimeOffset>();
        int seen = feed.Snapshots(Harness.Pre).IndexOf(completedLast!) + 1;
        Assert.True(seen > 0);
        for (int i = 0; i < seconds; i++)
        {
            Second(sessions, None);
            while (feed.Snapshots(Harness.Pre).Count > seen)
            {
                var call = feed.Snapshots(Harness.Pre)[seen++];
                starts.Add(call.After!.Value);
                Assert.True(starts.Count <= seconds, "each completed recovery asks for another one at once");
                drainedFrom = WindowStart();
                Second(sessions, None);
                Done(call, sessions);
            }
        }

        return starts;
    }

    /// <summary>
    /// Session 1's queue lost: a recovery from X for it. Session 2 is late while the replay arrives, then catches up
    /// before the snapshot_complete.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(40)]
    [InlineData(90)]
    public void SessionOnTimeJustBeforeAnotherSessionsRecoveryCompletesStillAsksFromX(int lateSeconds)
    {
        AllHaveX(1, 2);
        Lose(1);
        var forOne = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(x), forOne.After);
        feed.Accept(forOne);
        Seconds(lateSeconds, One, Two);
        Seconds(1, Both, None);
        Done(forOne, 1, 2);

        // session 2 asks from X for itself once on time
        Assert.Equal(1, Drain(300, 1, 2).Count(s => s == At(x)));
    }

    /// <summary>The same, but session 2 is still late at the completion.</summary>
    [Fact]
    public void SessionStillLateAtAnotherSessionsCompletionAsksFromX()
    {
        AllHaveX(1, 2);
        Lose(1);
        var forOne = feed.LastSnapshot(Harness.Pre);
        feed.Accept(forOne);
        Seconds(40, One, Two);
        Done(forOne, 1, 2);
        Assert.Equal(1, Drain(300, 1, 2).Count(s => s == At(x)));
    }

    /// <summary>Session 2 permanently late while session 1 keeps losing its queue: X is asked once by 1 and once by 2.</summary>
    [Fact]
    public void ASlowSessionKeepsXThroughManyLossesOfAnotherAndAsksOnce()
    {
        AllHaveX(1, 2);
        var starts = new List<DateTimeOffset>();
        for (int cycle = 0; cycle < 8; cycle++)
        {
            Lose(1);
            var call = feed.LastSnapshot(Harness.Pre);
            starts.Add(call.After!.Value);
            feed.Accept(call);
            Seconds(8, One, Two);
            Done(call, 1, 2);
            Seconds(8, One, Two);
        }

        Assert.Equal(1, starts.Count(s => s == At(x)));
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(2, Harness.Pre));
        Assert.True(feed.TimestampForRecovery(Harness.Pre) <= At(x));
        Assert.Equal(1, Drain(300, 1, 2).Count(s => s == At(x)));
    }

    /// <summary>Three sessions taking turns on time: each asks from X once.</summary>
    [Fact]
    public void ThreeSessionsTakingTurnsAskFromXOnceEach()
    {
        AllHaveX(1, 2, 3);
        var starts = new List<DateTimeOffset>();
        for (int cycle = 0; cycle < 9; cycle++)
        {
            int on = 1 + cycle % 3;
            int[] late = AllThree.Where(s => s != on).ToArray();
            Lose(on);
            var call = feed.LastSnapshot(Harness.Pre);
            starts.Add(call.After!.Value);
            feed.Accept(call);
            Seconds(8, new[] { on }, late);
            Done(call, 1, 2, 3);
            Seconds(8, new[] { on }, late);
        }

        starts.AddRange(Drain(400, 1, 2, 3));
        Assert.Equal(3, starts.Count(s => s == At(x)));
    }

    public enum Trouble
    {
        Refused,
        TimedOut,
        GivenUp,
        Unsubscribed,
        NewSession
    }

    /// <summary>Another session's recovery from X ends badly, or other recoveries go out: session 2, late, keeps X.</summary>
    [Theory]
    [InlineData(Trouble.Refused)]
    [InlineData(Trouble.TimedOut)]
    [InlineData(Trouble.GivenUp)]
    [InlineData(Trouble.Unsubscribed)]
    [InlineData(Trouble.NewSession)]
    public void ALateSessionKeepsXThroughTroubleOfOthers(Trouble trouble)
    {
        AllHaveX(1, 2);
        Lose(1);
        var call = feed.LastSnapshot(Harness.Pre);
        if (trouble != Trouble.Refused)
        {
            feed.Accept(call);
        }

        Seconds(3, One, Two);
        int[] both = { 1, 2 };
        switch (trouble)
        {
            case Trouble.Refused:
                feed.Refuse(call);
                Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
                Assert.Equal(1, feed.Counters.Failed());
                break;
            case Trouble.TimedOut:
                Seconds(400, One, Two);
                Assert.Contains(call.RequestId, feed.Cancelled);
                Assert.NotEqual(call.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
                Assert.Equal(1, feed.Counters.TimedOut());
                break;
            case Trouble.GivenUp:
                Lose(1);
                Assert.Contains(call.RequestId, feed.Cancelled);
                Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Pre));
                Assert.NotEqual(call.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
                break;
            case Trouble.Unsubscribed:
                feed.Unsubscribed(Harness.Pre);
                feed.Alive(Harness.Pre);
                Assert.Contains(call.RequestId, feed.Cancelled);
                Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Pre));
                Assert.NotEqual(call.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
                break;
            case Trouble.NewSession:
                feed.Open(3, MessageInterest.AllMessages);
                both = AllThree;
                Assert.Equal(call.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
                break;
        }

        for (int n = 0; n < 4; n++)
        {
            Seconds(5, One, Two);
            Done(feed.LastSnapshot(Harness.Pre), both);
        }

        Assert.Equal<long?>(x, feed.Machine.LateRepeat(2, Harness.Pre));
        Assert.True(feed.TimestampForRecovery(Harness.Pre) <= At(x));
        Assert.Contains(At(x), Drain(300, both));
    }

    /// <summary>
    /// A late start that is not genuine (the replay explains the wait), an enable's gap without a repeat, and another
    /// session's earlier start: the recovery was not asked for with a start to repeat of session 2's own.
    /// </summary>
    [Fact]
    public void ANonGenuineLateLaneWithAGapWithoutARepeatKeepsX()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        x = first.After!.Value.ToUnixTimeMilliseconds();
        feed.Accept(first);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        // session 2 spends 40 s on the replay, one message a second
        for (int i = 0; i < 40; i++)
        {
            Stamp took = feed.FeedClock.Stamp();
            Second(One, None);
            feed.Machine.Processed(
                2,
                Harness.Pre,
                took.Wall,
                took.Wall,
                took,
                RecoveryMachine.NewestQueue,
                first.RequestId,
                feed.FeedClock.MonoMillis());
        }

        feed.LiveMessage(2, Harness.Pre, LateBy);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Done(first, 1, 2);
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(2, Harness.Pre));
        Assert.False(feed.Machine.GenuinelyLate(2, Harness.Pre));

        feed.Machine.ProducerDisabled(Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.ProducerEnabled(Harness.Pre);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var enabled = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(x), enabled.After);
        Assert.Equal(-1, feed.Machine.GapRepeat(2, Harness.Pre));
        Assert.True(feed.Machine.GapFrom(2, Harness.Pre) > x);
        Done(enabled, 1, 2);

        // not asked for with a start to repeat of its own
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(2, Harness.Pre));
    }

    /// <summary>On time during the flight and late again before the completion: X is kept.</summary>
    [Fact]
    public void SessionOnTimeThenLateAgainBeforeTheCompletionKeepsX()
    {
        AllHaveX(1, 2);
        Lose(1);
        var forOne = feed.LastSnapshot(Harness.Pre);
        feed.Accept(forOne);
        Seconds(40, One, Two);
        Seconds(1, Both, None);
        Seconds(1, One, Two);
        Done(forOne, 1, 2);
        Assert.Equal(1, Drain(300, 1, 2).Count(s => s == At(x)));
    }

    /// <summary>The late session closed and opened again while another's recovery from X is in flight.</summary>
    [Fact]
    public void TheLateSessionReopenedAsksFromNoLaterThanX()
    {
        AllHaveX(1, 2);
        Lose(1);
        var forOne = feed.LastSnapshot(Harness.Pre);
        feed.Accept(forOne);
        feed.Close(2);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Alive(Harness.Pre);
        Done(forOne, 1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // a new request
        Assert.NotEqual(forOne.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
        Assert.True(feed.LastSnapshot(Harness.Pre).After <= At(x));
    }

    /// <summary>A delivery taken before the recovery for another session completes, handled after it.</summary>
    [Fact]
    public void ALateDeliveryTakenBeforeAnotherSessionsCompletionKeepsX()
    {
        AllHaveX(1, 2);
        Lose(1);
        var forOne = feed.LastSnapshot(Harness.Pre);
        feed.Accept(forOne);
        Seconds(8, One, Two);
        Stamp taken = feed.FeedClock.Stamp();
        Done(forOne, 1, 2);
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(2, Harness.Pre, generated, generated, taken, 0);
        Assert.Equal(1, Drain(300, 1, 2).Count(s => s == At(x)));
    }

    /// <summary>
    /// Session 2's late delivery taken before the completion that left X, handled after another session's recovery
    /// from X completed: it finds X still.
    /// </summary>
    [Fact]
    public void DeliveryTakenBeforeXsCompletionHandledAfterAnothersCompletion()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        x = recovery.After!.Value.ToUnixTimeMilliseconds();
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        Stamp taken = feed.FeedClock.Stamp();
        feed.Complete(recovery, 1, 2);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Seconds(2, One, None);
        var forOne = feed.LastSnapshot(Harness.Pre);
        // a new request
        Assert.NotEqual(recovery.RequestId, forOne.RequestId);
        Assert.Equal(At(x), forOne.After);
        feed.Complete(forOne, 1, 2);
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(2, Harness.Pre, generated, generated, taken, 0);
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(2, Harness.Pre));
    }

    /// <summary>
    /// A window of ten minutes and an outage longer than it: X is the window's edge, and both sessions are late as the
    /// recovery from it completes. Two minutes on X has left the window, session 2's queue is lost, and its recovery asks
    /// from the edge of then. It uses up only what has left the window: session 1 asks once for the part still inside it.
    /// </summary>
    /// <param name="takes">how session 1 takes what session 2's recovery sends, a letter a second: late (L) or on time (T)</param>
    [Theory]
    [InlineData("L")]
    [InlineData("LT")]
    [InlineData("TLT")]
    // on time for longer than the interval of the delay recoveries: the start is in a gap by then
    [InlineData("LTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTT")]
    public void AStartThatLeftTheWindowIsAskedFromTheEdge(string takes)
    {
        feed = new Harness(Harness.Settings(), false, 10);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        int[] both = { 1, 2 };
        // the producer's alives are missing, the messages come on time
        for (int i = 0; i < 12 * 60; i++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Live);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
        }

        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        x = recovery.After!.Value.ToUnixTimeMilliseconds();
        // setup: X is the window's edge
        Assert.InRange(x, WindowStart(), WindowStart() + 61_000);
        feed.Accept(recovery);
        Seconds(5, None, both);
        Done(recovery, 1, 2);
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(1, Harness.Pre));
        Seconds(120, None, both);
        // setup: X has left the window
        Assert.True(x < WindowStart());

        int asked = feed.Snapshots(Harness.Pre).Count;
        Seconds(1, Two, One);
        Lose(2);
        // setup: session 2 asks for itself
        Assert.Equal(asked + 1, feed.Snapshots(Harness.Pre).Count);
        var forTwo = feed.LastSnapshot(Harness.Pre);
        long edge = forTwo.After!.Value.ToUnixTimeMilliseconds();
        // setup: from the window's edge
        Assert.InRange(edge, WindowStart(), WindowStart() + 61_000);
        feed.Accept(forTwo);
        for (int i = 0; i < takes.Length; i++)
        {
            bool late = takes[i] == 'L';
            Seconds(1, late ? Two : both, late ? One : None);
        }

        Done(forTwo, 1, 2);
        if (takes.EndsWith('L'))
        {
            // what is left of X
            Assert.Equal<long?>(edge, feed.Machine.LateRepeat(1, Harness.Pre));
        }
        else if (feed.Machine.GapRepeat(1, Harness.Pre) != -1)
        {
            // what is left of X in the gap of the lane on time again
            Assert.Equal(edge, feed.Machine.GapRepeat(1, Harness.Pre));
        }
        else
        {
            // what is left of X, the lane on time again before its gap opens
            Assert.Equal<long?>(edge, feed.Machine.LateRepeat(1, Harness.Pre));
        }

        var starts = Drain(300, 1, 2);
        // asked for session 1
        Assert.Single(starts);
        // from no later than where session 2's recovery asked, or the edge once that has left the window
        Assert.True(starts[0].ToUnixTimeMilliseconds() <= Math.Max(edge, drainedFrom + 60_000));
        if (edge >= drainedFrom)
        {
            // the edge still inside the window when session 1 asks
            Assert.Equal(edge, starts[0].ToUnixTimeMilliseconds());
        }
    }

    /// <summary>
    /// An outage a little shorter than the window of ten minutes. Session 1's late delivery, taken before the recovery
    /// from X completes, is still with the client when X leaves the window and session 2's recovery completes too:
    /// once handled, it finds the part of X still inside the window.
    /// </summary>
    [Fact]
    public void ADeliveryHandledAfterXLeftTheWindowFindsTheEdge()
    {
        feed = new Harness(Harness.Settings(), false, 10);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        for (int i = 0; i < 9 * 60 + 50; i++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            feed.Alive(Harness.Live);
            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
        }

        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        x = recovery.After!.Value.ToUnixTimeMilliseconds();
        feed.Accept(recovery);
        feed.LiveMessage(2, Harness.Pre, LateBy);
        Stamp taken = feed.FeedClock.Stamp();
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        Done(recovery, 1, 2);
        int waited = 0;
        while (x >= WindowStart())
        {
            // setup: X leaves the window before session 1 is quiet
            Assert.True(waited++ < 15);
            Seconds(1, None, Two);
        }

        Seconds(1, Two, None);
        Lose(2);
        var forTwo = feed.LastSnapshot(Harness.Pre);
        // a new request
        Assert.NotEqual(recovery.RequestId, forTwo.RequestId);
        long edge = forTwo.After!.Value.ToUnixTimeMilliseconds();
        // setup: X has left the window
        Assert.True(edge > x);
        Done(forTwo, 1, 2);
        // setup: not late yet
        Assert.Null(feed.Machine.LateRepeat(1, Harness.Pre));
        feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 0);
        Assert.Equal<long?>(edge, feed.Machine.LateRepeat(1, Harness.Pre));
    }

    private long WindowStart() => feed.Now() - (long)TimeSpan.FromMinutes(10).TotalMilliseconds;

    private static DateTimeOffset At(long millis) => DateTimeOffset.FromUnixTimeMilliseconds(millis);

    /// <summary>Where a start to repeat X lies beside a recovery from the window's edge, whose start is the edge E.</summary>
    public enum BesideEdge
    {
        /// <summary>X before the window's start W: used up, what is left being the part inside the window, E.</summary>
        BeforeNetAfter,

        /// <summary>X at W: kept.</summary>
        AtNetAfter,

        /// <summary>X between W and E: kept.</summary>
        BetweenNetAfterAndAfter
    }

    /// <summary>How far the window's start W lies after X.</summary>
    private static long WindowStartAfterX(BesideEdge beside) => beside switch
    {
        BesideEdge.BeforeNetAfter => 1_000,
        BesideEdge.AtNetAfter => 0,
        BesideEdge.BetweenNetAfterAndAfter => -30_000,
        _ => throw new ArgumentOutOfRangeException(nameof(beside))
    };

    private static bool UsedUp(BesideEdge beside) => beside == BesideEdge.BeforeNetAfter;

    /// <summary>
    /// Session 1 is late with its start to repeat X, and session 2's recovery from the window's edge completes: X
    /// before the window's start is used up by it, what is left being the edge; X at the window's start or between it
    /// and the edge is kept. The window is ten minutes, the edge a minute past its start.
    /// </summary>
    [Theory]
    [InlineData(BesideEdge.BeforeNetAfter)]
    [InlineData(BesideEdge.AtNetAfter)]
    [InlineData(BesideEdge.BetweenNetAfterAndAfter)]
    public void AStartToRepeatBesideARecoveryFromTheWindowsEdge(BesideEdge beside)
    {
        feed = new Harness(Harness.Settings(), false, 10);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        // session 2 takes a message at s2 and nothing after: its late start is s2, two minutes before X
        long s2 = feed.Now();
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        Stamp taken2 = feed.FeedClock.Stamp();
        feed.Clock.Advance(TimeSpan.FromMinutes(2));
        long x = feed.Now();
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var own = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(x), own.After);
        feed.LiveMessage(1, Harness.Pre, LateBy);
        feed.Complete(own, 1, 2);
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(1, Harness.Pre));
        // session 2's late delivery, taken at s2 before the completion, is handled after it
        long generated2 = taken2.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(2, Harness.Pre, generated2, generated2, taken2, 0);
        Assert.Equal<long?>(s2, feed.Machine.LateFrom(2, Harness.Pre));

        long t2 = x + (long)TimeSpan.FromMinutes(10).TotalMilliseconds + WindowStartAfterX(beside);
        while (feed.Now() < t2)
        {
            feed.Advance(TimeSpan.FromMilliseconds(Math.Min(10_000, t2 - feed.Now())));
            feed.Alive(Harness.Pre);
        }

        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        var edge = feed.LastSnapshot(Harness.Pre);
        long e = x + WindowStartAfterX(beside) + 60_000;
        // setup: from the window's edge
        Assert.Equal(At(e), edge.After);
        feed.Complete(edge, 1, 2);
        // used up by the recovery, the part inside the window left / kept
        Assert.Equal<long?>(UsedUp(beside) ? e : x, feed.Machine.LateRepeat(1, Harness.Pre));
    }

    /// <summary>A live delivery of producer 1 taken at <paramref name="taken"/>, old enough to make the lane late.</summary>
    private void LateDelivery(Stamp taken)
    {
        long generated = taken.Wall - (long)LateBy.TotalMilliseconds;
        feed.Machine.Processed(1, Harness.Pre, generated, generated, taken, 0);
    }

    /// <summary>
    /// The start to repeat X at the edge itself: the lane late with X, then on time again with a gap from before the
    /// window whose repeat is X, so the recovery from the edge is asked with X in the lane's gap. Its completion uses
    /// X up: the jump for a delivery taken before the earlier completion keeps nothing to repeat.
    /// </summary>
    [Fact]
    public void AStartToRepeatAtTheWindowsEdgeIsUsedUpByARecoveryFromTheEdge()
    {
        feed = new Harness(Harness.Settings(), false, 10);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        long t0 = feed.Now();
        // the producer's own gap from X opens two minutes on, while the lane is late from its checkpoint t0
        long x = t0 + (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
        while (feed.Now() < x)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        feed.Unsubscribed(Harness.Pre);
        var own = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(At(x), own.After);
        feed.Complete(own, 1);
        Assert.Equal<long?>(x, feed.Machine.LateRepeat(1, Harness.Pre));
        Stamp taken = feed.FeedClock.Stamp();
        LateDelivery(taken);
        Assert.Equal<long?>(t0, feed.Machine.LateFrom(1, Harness.Pre));

        // nine minutes on, the window's start is x less a minute and its edge is x
        long t2 = x + (long)TimeSpan.FromMinutes(9).TotalMilliseconds;
        while (feed.Now() < t2)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
        }

        // a message of the live producer first settles the session, so the jump of X stays
        feed.LiveMessage(1, Harness.Live, TimeSpan.Zero);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.Tick();
        var edge = feed.LastSnapshot(Harness.Pre);
        // setup: the window's edge
        Assert.Equal(At(x), edge.After);
        // X in the lane's gap
        Assert.Equal(x, feed.Machine.GapRepeat(1, Harness.Pre));
        feed.Complete(edge, 1);
        LateDelivery(taken);
        // late again
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        // used up by the recovery from the edge
        Assert.Null(feed.Machine.LateRepeat(1, Harness.Pre));
    }

    /// <summary>The safety net resets session 1 while session 2 is late: session 2 keeps X through both recoveries.</summary>
    [Fact]
    public void ASafetyNetResetOfAnotherSessionLeavesXToTheLateOne()
    {
        AllHaveX(1, 2);
        int before = feed.Calls.Count;
        for (int i = 1; i <= 600 && feed.Calls.Count == before; i++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (i % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromMinutes(3));
            feed.LiveMessage(2, Harness.Pre, LateBy);
            feed.Machine.Tick();
        }

        var preflight = feed.Calls.GetRange(before, feed.Calls.Count - before);
        Assert.NotEmpty(preflight);
        preflight.ForEach(feed.Accept);
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        int asked = feed.Calls.Count;
        feed.ResetDone();
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        foreach (var call in feed.Calls.GetRange(asked, feed.Calls.Count - asked))
        {
            Seconds(3, One, Two);
            Done(call, 1, 2);
        }

        Assert.Equal<long?>(x, feed.Machine.LateRepeat(2, Harness.Pre));
        Assert.Equal(1, Drain(300, 1, 2).Count(s => s == At(x)));
    }
}
