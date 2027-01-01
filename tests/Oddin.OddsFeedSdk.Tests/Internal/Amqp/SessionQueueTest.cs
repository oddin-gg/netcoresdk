using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>What the session queue takes, turns away and refuses.</summary>
public class SessionQueueTest
{
    [Fact]
    public void ALateDeliveryOfAReplacedChannelIsTurnedAwayAndCounted()
    {
        var queue = new SessionQueue(10);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0)));
        queue.RemoveEpochsBefore(1);
        Assert.Equal(0, queue.Size);

        Assert.Equal(Offer.Stale, queue.Offer(Delivery(0)));
        Assert.Equal(0, queue.Size);
        Assert.Equal(1, queue.Stale);
        Assert.Equal(0, queue.Overflowed);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(1)));
    }

    [Fact]
    public void TheDeliveriesAReplacementTakesOutAndTurnsAwayAreEpochDiscards()
    {
        var queue = new SessionQueue(10);
        queue.Offer(Delivery(0));
        queue.Offer(Delivery(0));
        queue.Offer(Delivery(1));
        queue.RemoveEpochsBefore(1);
        Assert.Equal(2, queue.EpochDiscards);
        Assert.Equal(1, queue.Size);

        queue.Offer(Delivery(0));
        Assert.Equal(3, queue.EpochDiscards);
        queue.Offer(Delivery(1));
        queue.RemoveEpochsBefore(1);
        Assert.Equal(3, queue.EpochDiscards);
    }

    [Fact]
    public void TurnAwayCountsOnlyAnEpochOlderThanTheOldestTheQueueKeeps()
    {
        var queue = new SessionQueue(10);
        queue.TurnAway(0);
        Assert.Equal(0, queue.Stale);
        queue.RemoveEpochsBefore(1);
        queue.TurnAway(1);
        Assert.Equal(0, queue.Stale);
        queue.TurnAway(0);
        Assert.Equal(1, queue.Stale);
        Assert.Equal(1, queue.EpochDiscards);
        queue.Close();
        queue.TurnAway(0);
        Assert.Equal(1, queue.Stale);
    }

    [Fact]
    public void AClosedQueueDropsWhatItHeldAndTurnsAwayWhatComesLate()
    {
        var queue = new SessionQueue(10);
        queue.Offer(Delivery(0));
        queue.Offer(Delivery(0));
        queue.Close();
        Assert.Equal(0, queue.Size);
        Assert.Equal(Offer.Closed, queue.Offer(Delivery(0)));
        Assert.Equal(0, queue.Size);
        Assert.Equal(0, queue.EpochDiscards);
        Assert.Equal(0, queue.Overflowed);
    }

    [Fact]
    public void AnOlderEpochDoesNotLetOlderDeliveriesBackIn()
    {
        var queue = new SessionQueue(10);
        queue.RemoveEpochsBefore(3);
        queue.RemoveEpochsBefore(1);
        Assert.Equal(Offer.Stale, queue.Offer(Delivery(2)));
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(3)));
    }

    [Fact]
    public void AFullQueueRefusesWithoutWaiting()
    {
        var queue = new SessionQueue(1);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0)));
        Assert.Equal(Offer.Full, queue.Offer(Delivery(0)));
        Assert.Equal(1, queue.Overflowed);
        Assert.Equal(0, queue.Stale);
        Assert.True(queue.TryTake(out _));
        Assert.False(queue.TryTake(out _));
    }

    /// <summary>I1: the first refusal breaks the epoch; room coming back does not let the epoch in again.</summary>
    [Fact]
    public void ABreakRefusesTheRestOfTheEpochEvenWhenRoomComesBack()
    {
        var queue = new SessionQueue(1);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0)));
        Assert.Equal(Offer.Full, queue.Offer(Delivery(0)));
        Assert.True(queue.TryTake(out _));
        Assert.Equal(Offer.Broken, queue.Offer(Delivery(0)));
        Assert.Equal(0, queue.Size);
        Assert.Equal(1, queue.Overflowed);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(1)));
    }

    [Fact]
    public void BreakRefusesTheEpochFromTheNextDeliveryOn()
    {
        var queue = new SessionQueue(10);
        queue.Break(0);
        Assert.Equal(Offer.Broken, queue.Offer(Delivery(0)));
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(1)));
    }

    [Fact]
    public void TheAliveQueueDoesNotBreakAndDropsWhatItCannotHold()
    {
        var queue = new SessionQueue(1, maxBytes: 5, breaks: false);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0, size: 3)));
        Assert.Equal(Offer.Full, queue.Offer(Delivery(0, size: 3)));
        Assert.Equal(1, queue.Overflowed);
        Assert.True(queue.TryTake(out _));
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0, size: 3)));
        Assert.Equal(Offer.Full, queue.Offer(Delivery(0, size: 6)));
        Assert.Equal(2, queue.Overflowed);
        Assert.Equal(1, queue.Size);
        queue.Break(0);
        Assert.True(queue.TryTake(out _));
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(1, size: 1)));
    }

    [Fact]
    public void AByteLimitRefusesADeliveryThatWouldExceedIt()
    {
        var queue = new SessionQueue(10, maxBytes: 5);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0, size: 3)));
        Assert.Equal(Offer.Full, queue.Offer(Delivery(0, size: 3)));
        Assert.Equal(Offer.Broken, queue.Offer(Delivery(0, size: 1)));
        Assert.Equal(1, queue.Size);
    }

    [Fact]
    public void AByteLimitAdmitsExactlyTheLimitAndRefusesOneMore()
    {
        var queue = new SessionQueue(10, maxBytes: 5);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0, size: 3)));
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0, size: 2)));
        Assert.Equal(Offer.Full, queue.Offer(Delivery(0, size: 1)));
        Assert.Equal(2, queue.Size);
    }

    [Fact]
    public void ADeliveryWithoutItsBodyTakesNothingOfTheByteLimit()
    {
        var queue = new SessionQueue(10, maxBytes: 5);
        var without = new RawDelivery(null, 100, "hi.-.live.alive.-.-.-.-", null, 1, 0, new Stamp(0, 1), null);
        Assert.Equal(Offer.Queued, queue.Offer(without));
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0, size: 5)));
        Assert.True(queue.TryTake(out RawDelivery first));
        Assert.Equal(100, first.Size);
        Assert.Equal(Offer.Queued, queue.Offer(without));
        queue.RemoveEpochsBefore(0);
        Assert.Equal(Offer.Full, queue.Offer(Delivery(0, size: 1)));
        Assert.Equal(2, queue.Size);
    }

    [Fact]
    public void DroppedCountsOnlyWhatAReplacementTookOutAndNotWhatCameLate()
    {
        var queue = new SessionQueue(10);
        queue.Offer(Delivery(0));
        queue.Offer(Delivery(0));
        queue.RemoveEpochsBefore(1);
        Assert.Equal(2, queue.Removed);
        queue.Offer(Delivery(0));
        Assert.Equal(2, queue.Removed);
        Assert.Equal(1, queue.Stale);
        Assert.Equal(3, queue.EpochDiscards);
    }

    [Fact]
    public void AnAliveQueueClosedAsAnAliveComesDropsWhatItHeldAndTakesNoMore()
    {
        var queue = new SessionQueue(1000, maxBytes: 1L << 20, breaks: false);
        Assert.Equal(Offer.Queued, queue.Offer(Delivery(0, size: 3)));
        queue.Close();
        Assert.Equal(0, queue.Size);
        Assert.Equal(Offer.Closed, queue.Offer(Delivery(0, size: 3)));
        Assert.Equal(0, queue.Size);
        Assert.Equal(0, queue.Overflowed);
    }

    [Fact]
    public async Task TakeWaitsForADeliveryAndReturnsNullOnClose()
    {
        var queue = new SessionQueue(10);
        var first = new TakeReader(queue);
        await Wait.UntilAsync(() => first.IsWaiting, "the first reader waiting");
        queue.Offer(Delivery(0));
        RawDelivery? taken = await first.Result.OrHang("the taken delivery");
        Assert.NotNull(taken);
        Assert.Equal(0, taken!.Epoch);

        var second = new TakeReader(queue);
        await Wait.UntilAsync(() => second.IsWaiting, "the second reader waiting");
        queue.Close();
        Assert.Null(await second.Result.OrHang("the take ended by the close"));
    }

    private sealed class TakeReader
    {
        private readonly Thread _thread;
        private readonly TaskCompletionSource<RawDelivery?> _result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TakeReader(SessionQueue queue)
        {
            _thread = new Thread(() => _result.SetResult(queue.Take())) { IsBackground = true };
            _thread.Start();
        }

        internal Task<RawDelivery?> Result => _result.Task;

        internal bool IsWaiting => (_thread.ThreadState & ThreadState.WaitSleepJoin) != 0;
    }

    private static RawDelivery Delivery(long epoch, int size = 0) =>
        new(
            size == 0 ? [] : new byte[size],
            size,
            "hi.-.live.alive.-.-.-.-",
            null,
            1,
            epoch,
            new Stamp(0, 1),
            null);
}
