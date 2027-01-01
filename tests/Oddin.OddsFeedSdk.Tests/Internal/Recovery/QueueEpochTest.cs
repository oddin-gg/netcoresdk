using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The epoch of the queue each session fact came from. A fact of a queue that is gone - lost, or replaced by a
/// reconnect or a reset - still moves the session's checkpoint, but says nothing of how late the session reads
/// the queue that took its place: it moves no last take and is no sample. Session 1 receives both producers, and
/// its first queue is bound in epoch 1, as the transport tells at the first connect.
/// </summary>
public class QueueEpochTest
{
    private static readonly TimeSpan Late = TimeSpan.FromSeconds(30);

    private readonly Harness feed = new();

    /// <summary>Session 1 open on the queue of epoch 1, both producers up.</summary>
    private void UpOnTheFirstQueue()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ChannelReopened(1, 1);
        feed.BothUp(1);
    }

    /// <summary>A live message of producer 1 generated <paramref name="agedBy"/> ago, taken now from the queue of <paramref name="epoch"/>.</summary>
    private void Live(long epoch, TimeSpan agedBy)
    {
        long generatedAt = feed.Now() - agedBy.Ticks / TimeSpan.TicksPerMillisecond;
        feed.Machine.Processed(1, Harness.Pre, generatedAt, generatedAt, feed.FeedClock.Stamp(), epoch, 0);
    }

    /// <summary>What the loss of session 1's queue asked for, completed on the new queue.</summary>
    private void RecoveredFromTheLoss()
    {
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
    }

    private StatusCause PreCause()
    {
        var status = feed.LastStatus(Harness.Pre);
        Assert.NotNull(status);
        return status.Cause;
    }

    [Fact]
    public void ADeliveryOfALostQueueMovesTheCheckpointButNotTheSessionsLastTake()
    {
        UpOnTheFirstQueue();
        feed.Machine.ChannelLost(1, 1);
        feed.Machine.ChannelReopened(1, 2);
        RecoveredFromTheLoss();
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));

        // the dispatcher finishes a delivery of the lost queue: the client processed it
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        long processedAt = feed.Now();
        Live(1, TimeSpan.Zero);
        Assert.Equal(processedAt, feed.Machine.Checkpoint(1, Harness.Pre));

        // nothing more on the new queue while the alives say the producer sends: a session that has taken
        // nothing of its queue counts as on time, and the lost queue's last take is not its own
        for (int second = 1; second <= 21; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.Machine.Tick();
        }

        Assert.False(
            feed.Producers.IsProducerDown(Harness.Pre),
            "no processing delay from the last take of a queue that is gone");

        // the next loss starts where the delivery of the lost queue moved the checkpoint
        feed.Machine.ChannelLost(1, 2);
        feed.Machine.ChannelReopened(1, 3);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(processedAt),
            feed.LastSnapshot(Harness.Pre).After);
    }

    [Fact]
    public void ALateDeliveryOfTheLostQueueHandledAfterTheLossIsNoEvidence()
    {
        UpOnTheFirstQueue();
        feed.Machine.ChannelLost(1, 1);
        // the dispatcher had it in hand as the queue went, and posts it after the loss
        Live(1, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Machine.ChannelReopened(1, 2);
        RecoveredFromTheLoss();
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(StatusCause.RecoveryCompleted, PreCause());

        // and another one after the new queue is bound
        Live(1, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));

        // a delivery of the new queue as late is
        Live(2, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(StatusCause.ProcessingDelay, PreCause());
    }

    [Fact]
    public void ADeliveryOfTheNewQueueHandledBeforeItsBindIsToldIsEvidence()
    {
        UpOnTheFirstQueue();
        feed.Machine.ChannelLost(1, 1);
        // the new queue's first delivery overtakes the transport's word that it is bound
        Live(2, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Machine.ChannelReopened(1, 2);
        RecoveredFromTheLoss();
        Assert.Equal(StatusCause.ProcessingDelay, PreCause()); // "recovered, but its session reads the new queue late"
    }

    [Fact]
    public void ALateDeliveryOfTheQueueAResetIsReplacingKeepsNoLateStartWhileTheResetIsUnderWay()
    {
        UpOnTheFirstQueue();
        // messages three minutes old, second by second, with the alives, until the net asks for both producers
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            Live(1, TimeSpan.FromMinutes(3));
            feed.Machine.Tick();
        }

        Assert.Equal(before + 2, feed.Calls.Count);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(1, Assert.Single(feed.Resets));
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre)); // "what the lane was late from goes with the queue the reset replaces"

        Live(1, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));

        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre)); // "a late delivery of the queue being replaced, taken while the reset is under way"
    }

    [Fact]
    public void AReconnectTellsTheNewQueueAndTheOldConnectionsQueueIsNoEvidence()
    {
        UpOnTheFirstQueue();
        feed.Machine.ConnectionDown();
        // the reconnect binds a new queue, told whether a loss of the channel was told or not
        feed.Machine.ChannelReopened(1, 2);
        feed.Machine.ConnectionUp();
        RecoveredFromTheLoss();
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));

        Live(1, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(
            feed.Producers.IsProducerDown(Harness.Pre),
            "a delivery of the queue the lost connection took");

        Live(2, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(StatusCause.ProcessingDelay, PreCause());
    }

    [Fact]
    public void AResetEndsTheQueueItClosedAndRaisesTheEpochTheSessionReads()
    {
        UpOnTheFirstQueue();
        // messages three minutes old, second by second, with the alives, until the net asks for both producers
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            Live(1, TimeSpan.FromMinutes(3));
            feed.Machine.Tick();
        }

        Assert.Equal(before + 2, feed.Calls.Count);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(1, Assert.Single(feed.Resets));

        // while the reset is under way, a delivery of the queue it replaces says nothing of the session
        Live(1, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Machine.ResetDone(1, feed.ResetNumbers[^1], true, 1, 2);
        RecoveredFromTheLoss();
        // "recovered: how late the session was went with the queue the reset replaced, and the recovery after the reset asked from where it was late"
        Assert.Equal(StatusCause.RecoveryCompleted, PreCause());

        // the queue the reset bound
        Live(2, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        // the queue it closed
        Live(1, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));

        // the connection takes the queue the reset bound, which no fact but the reset's own told
        feed.Machine.ConnectionDown();
        feed.Machine.ChannelReopened(1, 3);
        feed.Machine.ConnectionUp();
        RecoveredFromTheLoss();
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        Live(2, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(
            feed.Producers.IsProducerDown(Harness.Pre),
            "a delivery of the queue the reset bound, which the lost connection took");

        Live(3, Late);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(StatusCause.ProcessingDelay, PreCause());
    }
}
