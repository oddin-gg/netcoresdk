using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Mutants of the ladder that the other tests of the steps of a rejected start did not tell apart.</summary>
public class RejectedLadderMutantTest
{
    private Harness feed = new();

    private IOutbox.Call.Snapshot ReissuedAfter(IOutbox.Call.Snapshot previous)
    {
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        for (int i = 0; i < 12 && feed.LastSnapshot(Harness.Pre).RequestId == previous.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    [Fact]
    public void ARejectedFullSnapshotLeavesNoLadderForALaterOldStart()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var full = feed.LastSnapshot(Harness.Pre);
        Assert.Null(full.After);
        feed.Refuse(full, 404);
        feed.Close(1);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Open(2, MessageInterest.AllMessages);
        feed.SessionAlive(2, Harness.Pre);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(full.RequestId, next.RequestId);
        Assert.NotNull(next.After);
        // its own start, ten days back, as with no rejection
        Assert.True(feed.Now() - next.After!.Value.ToUnixTimeMilliseconds()
                    > (long)TimeSpan.FromDays(9).TotalMilliseconds);
    }

    [Fact]
    public void ARejectedFullSnapshotIsNotTheFirstStepOfALaterGapsLadder()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var full = feed.LastSnapshot(Harness.Pre);
        Assert.Null(full.After);
        feed.Refuse(full, 404);
        feed.Close(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.Open(2, MessageInterest.AllMessages);
        feed.SessionAlive(2, Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        feed.Machine.ChannelLost(2);
        feed.Machine.ChannelReopened(2);
        var x = feed.LastSnapshot(Harness.Pre);
        for (int i = 0; i < 12 && (x.RequestId == full.RequestId || x.After == null); i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
            x = feed.LastSnapshot(Harness.Pre);
        }

        Assert.NotEqual(full.RequestId, x.RequestId);
        // from a start
        Assert.NotNull(x.After);
        feed.Refuse(x, 404);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        for (int i = 0; i < 12 && feed.LastSnapshot(Harness.Pre).RequestId == x.RequestId; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(5));
            feed.Alive(Harness.Pre);
        }

        var y = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(x.RequestId, y.RequestId);
        // the first rejection of a start: a full snapshot
        Assert.Null(y.After);
    }

    private IOutbox.Call.Snapshot FullSnapshotAfter(IOutbox.Call.Snapshot first)
    {
        // a start, ten days back
        Assert.NotNull(first.After);
        feed.Refuse(first, 404);
        var second = ReissuedAfter(first);
        feed.Refuse(second, 404);
        var full = ReissuedAfter(second);
        // the second rejection: a full snapshot
        Assert.Null(full.After);
        return full;
    }

    [Fact]
    public void AFullSnapshotOfTheStepsThatACompletedSessionDiscardsLaterIsAskedForAgainAsOneFromWhatIsOutstanding()
    {
        feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(new SessionInfo(2, MessageInterest.AllMessages, false));
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        var full = FullSnapshotAfter(first);
        feed.Complete(full, 1);

        feed.Machine.RecoveryDiscarded(2, Harness.Pre, full.RequestId);
        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(full.RequestId, again.RequestId);
        // a full snapshot again
        Assert.Null(again.After);
        var timestamp = feed.TimestampForRecovery(Harness.Pre);
        // the resume point is what is outstanding or earlier, not a cold start
        Assert.NotNull(timestamp);
        Assert.True(timestamp.Value <= first.After!.Value);
    }

    [Fact]
    public void ARejectedFullSnapshotCountsNoStepWhenAGapOpensBeforeTheTickThatClearsThem()
    {
        feed = new Harness(Harness.Settings(), false, 0);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        var full = feed.LastSnapshot(Harness.Pre);
        Assert.Null(full.After);
        feed.Refuse(full, 404);
        feed.Close(1);
        feed.Open(2, MessageInterest.AllMessages);
        var start = ReissuedAfter(full);
        // the new lane's gap asks from a start
        Assert.NotNull(start.After);
        feed.Refuse(start, 404);
        var next = ReissuedAfter(start);
        // the first rejection of a start: a full snapshot
        Assert.Null(next.After);
    }
}
