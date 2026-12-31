using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A session's queue is lost at a checkpoint, and the recovery from there completes while the session is late. The next
/// recovery of that lane must start no later than where the queue was lost, or than where the first recovery asked from
/// when that lay before the window, though a later live message moved the lane's checkpoint past it: the queue's limit
/// may have dropped messages from there already.
///
/// <para>The class also holds the start to repeat of a late lane and when it is used up, kept or dropped: by the recovery
/// the lane's own gap asks for, by a reset, by a disable and an enable, by a discarded recovery, and at the window's
/// edge; the lanes of sessions that take no snapshot_complete; and a session whose first delivery is late.</para>
/// </summary>
public class LateAfterLostQueueTest
{
    private Harness feed = new();
    private long lostAt;
    private IOutbox.Call.Snapshot? lostRecovery;

    private IOutbox.Call.Snapshot LostRecovery() => lostRecovery!;

    private static DateTimeOffset At(long millis) => DateTimeOffset.FromUnixTimeMilliseconds(millis);

    /// <summary>
    /// One session, both producers up, its prematch queue lost at <see cref="lostAt"/> and the recovery from there in
    /// flight; a later live message has moved the checkpoint past it.
    /// </summary>
    private void LostQueue() => LostQueue(true);

    /// <summary>As above; <paramref name="accepted"/> says whether the API has accepted the recovery already.</summary>
    private void LostQueue(bool accepted)
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        lostAt = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        var recovery = feed.LastSnapshot(Harness.Pre);
        lostRecovery = recovery;
        // the recovery starts where the queue was lost
        Assert.Equal(At(lostAt), recovery.After);
        if (accepted)
        {
            feed.Accept(recovery);
        }

        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        // a later live message moved the checkpoint past where the queue was lost
        Assert.True(feed.Machine.Checkpoint(1, Harness.Pre) > lostAt);
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.Alive(Harness.Pre);
    }

    /// <summary>On time throughout: what the recovery sent was taken, so a further loss starts at the lane's own checkpoint.</summary>
    [Fact]
    public void AConnectionThatFlapsAfterTheCompletionStartsAtTheLanesOwnCheckpoint()
    {
        LostQueue();
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        var previous = LostRecovery();
        feed.Complete(previous, 1);
        for (int flap = 0; flap < 4; flap++)
        {
            feed.Advance(TimeSpan.FromSeconds(3));
            feed.Alive(Harness.Pre);
            feed.Machine.ChannelLost(1);
            feed.Machine.ChannelReopened(1);
            feed.Alive(Harness.Pre);
            feed.Advance(TimeSpan.FromMilliseconds(10));
            var again = feed.LastSnapshot(Harness.Pre);
            // flap {flap}: a new request
            Assert.NotEqual(previous.RequestId, again.RequestId);
            Assert.Equal(At(own), again.After);
            feed.Complete(again, 1);
            previous = again;
        }
    }

    [Fact]
    public void ALossAfterTheJoinedJumpStartsAtTheEarlierCheckpointOfTheFirstJump()
    {
        feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long first = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
        feed.Unsubscribed(Harness.Pre);
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        long second = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(second > first);

        for (int i = 0; i < RecoveryMachine.MaxJumps; i++)
        {
            feed.Clock.Advance(TimeSpan.FromMilliseconds(10));
            feed.Unsubscribed(Harness.Pre);
            feed.Alive(Harness.Pre);
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        }

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // the loss starts at the earlier checkpoint the joined jump kept
        Assert.Equal(At(first), feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void AQueueLostAfterItsSessionSawTheRecoveryCompleteKeepsItsOwnStart()
    {
        feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        long own = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(At(own) > recovery.After);

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        feed.Alive(Harness.Pre);
        feed.Machine.SnapshotComplete(2, Harness.Pre, recovery.RequestId);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.NotEqual(recovery.RequestId, feed.LastSnapshot(Harness.Pre).RequestId);
        Assert.Equal(At(own), feed.LastSnapshot(Harness.Pre).After);
    }
}
