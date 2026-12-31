using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Rules of a late start in the safety net's gap, and of what the gap asks for, that no test of the Java SDK notices
/// when they are broken.
/// </summary>
public class LateStartRulesTests
{
    private const long Old = 180_000;

    /// <summary>One second: the clock, an alive of both producers every ten on the alive channel only, what the sessions take, a tick.</summary>
    private static void Second(Harness h, Action? take = null)
    {
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        if ((h.FeedClock.MonoMillis() / 1000) % 10 == 0)
        {
            h.Alive(Harness.Pre);
            h.Alive(Harness.Live);
        }

        take?.Invoke();
        h.Machine.Tick();
    }

    private static void Seconds(Harness h, int count, Action? take = null)
    {
        for (int i = 0; i < count; i++)
        {
            Second(h, take);
        }
    }

    private static void Take(Harness h, int session, long producer, long agedMillis = 0)
        => h.LiveMessage(session, producer, TimeSpan.FromMilliseconds(agedMillis));

    /// <summary>
    /// The session takes a stale message of the producer each second until the net asks. Right before the sample that
    /// makes it ask, <paramref name="justBefore"/> runs, with no tick between: the second of the window is the last one.
    /// </summary>
    private static void StaleUntilAsked(Harness h, int session, long stale, Action? justBefore = null, Action? each = null)
    {
        int before = h.Calls.Count;
        for (int second = 0; second < 90 && h.Calls.Count == before; second++)
        {
            Second(h, () =>
            {
                each?.Invoke();
                if (second == 60)
                {
                    justBefore?.Invoke();
                }

                Take(h, session, stale, Old);
            });
        }

        Assert.True(h.Calls.Count == before + 2, $"the net asked for both: {h.Calls.Count - before}");
    }

    private static Harness WithASecondSessionThatSeesNoComplete(TimeSpan maxInactivity)
    {
        var h = new Harness(Harness.Settings(maxInactivity));
        h.Open(1, MessageInterest.AllMessages);
        h.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        h.Start();
        h.BothUp(1);
        return h;
    }

    private static void SeenBySessionOne(Harness h, params IOutbox.Call.Snapshot[] calls)
    {
        foreach (var call in calls)
        {
            h.Machine.SnapshotComplete(1, call.ProducerId, call.RequestId);
        }
    }

    [Fact]
    public void AResetStartsTheNetsGapWhereTheQueueMayStillHoldARecovery()
    {
        Harness h = WithASecondSessionThatSeesNoComplete(TimeSpan.FromMinutes(5));
        // past the first full snapshot, which session 2 may hold until it has taken something sent after it
        Seconds(h, 360);
        Take(h, 2, Harness.Pre);
        Take(h, 2, Harness.Live);
        Seconds(h, 30);
        Take(h, 2, Harness.Pre);
        Seconds(h, 5);
        h.Unsubscribed(Harness.Pre);
        var recovery = h.LastSnapshot(Harness.Pre);
        h.Complete(recovery, 1);
        // session 2 sees no snapshot complete: it may still hold what the recovery sent
        Seconds(h, 5);
        Take(h, 2, Harness.Pre);
        StaleUntilAsked(h, 2, Harness.Live);
        var pre = h.LastSnapshot(Harness.Pre);
        var live = h.LastSnapshot(Harness.Live);
        h.Accept(pre);
        h.Accept(live);
        Assert.Equal(new List<int> { 2 }, h.Resets);
        SeenBySessionOne(h, pre, live);
        // the old queue's place has been passed by the time the reset is done, so the loss adds nothing
        Seconds(h, 360, () =>
        {
            Take(h, 2, Harness.Pre);
            Take(h, 2, Harness.Live);
        });
        int before = h.Snapshots(Harness.Pre).Count;
        h.ResetDone();
        Seconds(h, 30);

        Assert.True(h.Snapshots(Harness.Pre).Count > before, "a recovery after the reset");
        Assert.Equal(recovery.After, h.Snapshots(Harness.Pre)[before].After);
    }

    [Fact]
    public void TheRecoveryAfterAResetIsAFullOneWhenTheQueueHeldAPartOfOne()
    {
        // with an initial snapshot interval, a gap from "everything" starts that long ago: only what it asked says full
        var h = new Harness(Harness.Settings(TimeSpan.FromMinutes(5)) with { InitialSnapshotInterval = TimeSpan.FromMinutes(30) });
        h.Open(1, MessageInterest.AllMessages);
        h.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        h.Start();
        h.Alive(Harness.Pre);
        h.Alive(Harness.Live);
        h.Complete(h.LastSnapshot(Harness.Live), 1);
        // two starts refused: the third request of the prematch producer is a full snapshot
        for (int refused = 0; refused < 2; refused++)
        {
            int asked = h.Snapshots(Harness.Pre).Count;
            h.Refuse(h.LastSnapshot(Harness.Pre), 404);
            for (int second = 0; second < 300 && h.Snapshots(Harness.Pre).Count == asked; second++)
            {
                Second(h);
            }
        }

        var full = h.LastSnapshot(Harness.Pre);
        Assert.Null(full.After);
        h.Complete(full, 1);
        Seconds(h, 360);
        Take(h, 2, Harness.Pre);
        Take(h, 2, Harness.Live);
        StaleUntilAsked(h, 2, Harness.Live);
        var pre = h.LastSnapshot(Harness.Pre);
        var live = h.LastSnapshot(Harness.Live);
        Assert.NotNull(pre.After);
        // a late part of the full snapshot: the queue still holds some of it
        h.Machine.Processed(2, Harness.Pre, h.Now(), h.FeedClock.Stamp(), full.RequestId);
        h.Accept(pre);
        h.Accept(live);
        Assert.Equal(new List<int> { 2 }, h.Resets);
        SeenBySessionOne(h, pre, live);
        Seconds(h, 360, () =>
        {
            Take(h, 2, Harness.Pre);
            Take(h, 2, Harness.Live);
        });
        int before = h.Snapshots(Harness.Pre).Count;
        h.ResetDone();
        Seconds(h, 30);

        Assert.True(h.Snapshots(Harness.Pre).Count > before, "a recovery after the reset");
        Assert.Null(h.Snapshots(Harness.Pre)[before].After);
    }

    [Fact]
    public void ALateStartLeftToTheRecoveryThatCoversItKeepsTheCountOfRefusedStarts()
    {
        var h = new Harness();
        h.Open(1, MessageInterest.AllMessages);
        h.Start();
        h.BothUp(1);
        Action both = () =>
        {
            Take(h, 1, Harness.Pre);
            Take(h, 1, Harness.Live);
        };
        Seconds(h, 30, both);
        StaleUntilAsked(h, 1, Harness.Pre, () =>
        {
            Take(h, 1, Harness.Live, 25_000);
            Take(h, 1, Harness.Live);
        }, () => Take(h, 1, Harness.Live));
        var pre = h.LastSnapshot(Harness.Pre);
        var live = h.LastSnapshot(Harness.Live);
        // the net fails: the lane's late start stays with the recovery in flight, which covers it
        h.Refuse(pre);
        Assert.Empty(h.Resets);
        h.Refuse(live, 404);
        int before = h.Snapshots(Harness.Live).Count;
        for (int second = 0; second < 300 && h.Snapshots(Harness.Live).Count == before; second++)
        {
            Second(h, both);
        }

        var again = h.LastSnapshot(Harness.Live);
        Assert.NotNull(again.After);
        h.Refuse(again, 404);
        before = h.Snapshots(Harness.Live).Count;
        for (int second = 0; second < 300 && h.Snapshots(Harness.Live).Count == before; second++)
        {
            Second(h, both);
        }

        Assert.True(h.Snapshots(Harness.Live).Count > before, "asked a third time");
        // two starts refused, nothing recovered between: a full snapshot
        Assert.Null(h.LastSnapshot(Harness.Live).After);
    }

    [Fact]
    public void ALateStartGivenBackIsAskedForInFullWhenTheNetAskedInFull() => GivenBackFullSnapshot(heldAsTheNetAsks: true);

    [Fact]
    public void ALateStartGivenBackIsAskedForInFullWhenTheQueueHoldsAPartOfAFullSnapshotByThen() => GivenBackFullSnapshot(heldAsTheNetAsks: false);

    /// <summary>
    /// The queue of a late lane holds a part of the first full snapshot: only while the net asks, or only after it has
    /// asked. The net's request fails, the late start goes back to the lane, and the recovery asked once it has caught
    /// up is a full one.
    /// </summary>
    private static void GivenBackFullSnapshot(bool heldAsTheNetAsks)
    {
        Harness h = WithASecondSessionThatSeesNoComplete(TimeSpan.FromSeconds(20));
        var first = h.Snapshots(Harness.Live)[0];
        Assert.Null(first.After);
        Seconds(h, 30);
        Take(h, 2, Harness.Pre);
        Take(h, 2, Harness.Live);
        Second(h, () => Take(h, 2, Harness.Live, 25_000));
        Action latePart = () => h.Machine.Processed(2, Harness.Live, h.Now(), h.FeedClock.Stamp(), first.RequestId);
        StaleUntilAsked(h, 2, Harness.Pre, () =>
        {
            if (heldAsTheNetAsks)
            {
                latePart();
            }

            Take(h, 2, Harness.Live);
        });
        var pre = h.LastSnapshot(Harness.Pre);
        var live = h.LastSnapshot(Harness.Live);
        if (heldAsTheNetAsks)
        {
            Assert.Null(live.After);
            // the lane takes what was sent after the part: it holds nothing of the full snapshot any more
            Seconds(h, 30, () => Take(h, 2, Harness.Live));
        }
        else
        {
            Assert.NotNull(live.After);
            latePart();
        }

        h.Refuse(live);
        Assert.Empty(h.Resets);
        int before = h.Snapshots(Harness.Live).Count;
        for (int second = 0; second < 300 && h.Snapshots(Harness.Live).Count == before; second++)
        {
            Second(h, () =>
            {
                Take(h, 2, Harness.Pre);
                Take(h, 2, Harness.Live);
            });
        }

        Assert.True(h.Snapshots(Harness.Live).Count > before, "asked again once on time");
        Assert.Null(h.LastSnapshot(Harness.Live).After);
    }
}
