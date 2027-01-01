using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;
using AliveSlot = Oddin.OddsFeedSdk.Internal.Recovery.RecoveryActor.AliveSlot;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>What the slot of a producer's waiting alives keeps of a flood, and what it forgets.</summary>
public class AliveSlotTests
{
    [Fact]
    public void OfAlivesThatAllSaySubscribedOnlyTheLatestIsHandedOver()
    {
        var slot = new AliveSlot(1);
        AliveSlot.Seen last = Alive(3, true);
        slot.Add(Alive(1, true), true);
        slot.Add(Alive(2, true), true);
        slot.Add(last, true);

        Assert.Equal(new[] { last }, slot.InOrder());
    }

    [Fact]
    public void TheGapIsHandedOverFromTheLastSubscribedAliveBeforeItToTheLatest()
    {
        var slot = new AliveSlot(1);
        AliveSlot.Seen before = Alive(2, true);
        AliveSlot.Seen unsubscribed = Alive(3, false);
        AliveSlot.Seen last = Alive(6, true);
        slot.Add(Alive(1, true), true);
        slot.Add(before, true);
        slot.Add(unsubscribed, true);
        Assert.Equal(new[] { before, unsubscribed }, slot.InOrder());

        slot.Add(Alive(4, true), true);
        slot.Add(Alive(5, false), true);
        slot.Add(last, true);

        Assert.Equal(new[] { before, unsubscribed, last }, slot.InOrder());
    }

    [Fact]
    public void AnAliveThatDoesNotCountTellsItsOffsetAlone()
    {
        var slot = new AliveSlot(1);
        AliveSlot.Seen alive = Alive(1, false);
        slot.Add(alive, false);

        Assert.Empty(slot.InOrder());
        Assert.Null(slot.First());
        Assert.Null(slot.Lowest());
        Assert.Equal(new[] { alive }, slot.All());
    }

    [Fact]
    public void ASlotStartedAgainForgetsTheStatusAndKeepsTheOffsetsAndTheUnsubscribedOne()
    {
        var slot = new AliveSlot(1);
        AliveSlot.Seen subscribed = Alive(1, true);
        AliveSlot.Seen unsubscribed = Alive(2, false);
        slot.Add(subscribed, true);
        slot.Add(unsubscribed, true);
        slot.Waits();

        slot.StartAgain(2);

        Assert.Equal(2, slot.Id());
        Assert.False(slot.Waiting());
        Assert.Empty(slot.InOrder());
        Assert.Null(slot.First());
        Assert.Null(slot.Lowest());
        Assert.Empty(slot.All());
        Assert.Same(unsubscribed, slot.HeldUnsubscribed());
        Assert.Equal(new[] { subscribed, unsubscribed }, slot.TakeEarlier());
        Assert.Empty(slot.TakeEarlier());

        slot.HoldUnsubscribed(Alive(3, false));
        Assert.Same(unsubscribed, slot.HeldUnsubscribed());

        AliveSlot.Seen again = Alive(4, true);
        slot.Add(again, true);
        Assert.Equal(new[] { again }, slot.InOrder());
        Assert.Same(again, slot.First());
    }

    [Fact]
    public void AFloodKeepsTheNewestOffsets()
    {
        const int Kept = RecoveryMachine.MaxOffsetsKept;
        var slot = new AliveSlot(1);
        for (int i = 1; i <= Kept + 2; i++)
        {
            slot.Add(Alive(i, true), true);
        }

        Assert.Equal(Enumerable.Range(3, Kept).Select(i => (long)i), slot.All().Select(alive => alive.GeneratedAt));

        slot.StartAgain(2);
        slot.Add(Alive(Kept + 3, true), true);
        slot.StartAgain(3);

        Assert.Equal(
            Enumerable.Range(4, Kept).Select(i => (long)i),
            slot.TakeEarlier().Select(alive => alive.GeneratedAt));
    }

    [Fact]
    public void TheLowestIsTheEarliestPointOfTheProducersClockAndTheFirstOfATie()
    {
        var slot = new AliveSlot(1);
        AliveSlot.Seen lowest = Alive(5, true);
        slot.Add(Alive(0, true), true);
        slot.Add(Alive(9, true), true);
        slot.Add(lowest, true);
        slot.Add(lowest with { Received = Stamp.Of(200) }, true);

        Assert.Same(lowest, slot.Lowest());
    }

    [Fact]
    public void TheEarliestReceiptSeesAnAliveKeptOnlyForItsOffset()
    {
        var slot = new AliveSlot(1);
        slot.Add(SeenAt(50, 300), true);
        slot.Add(SeenAt(1_000, 100), true);
        slot.Add(SeenAt(1_000, 200), true);

        Assert.Equal(Stamp.Of(100), slot.EarliestReceipt());
    }

    [Fact]
    public void TheEarliestReceiptSeesTheUnsubscribedAliveHeldAcrossARestart()
    {
        var slot = new AliveSlot(1);
        slot.Add(SeenAt(1_000, 100, subscribed: false), true);
        slot.StartAgain(2);
        slot.Add(SeenAt(1_000, 200), true);

        Assert.Equal(Stamp.Of(100), slot.EarliestReceipt());
    }

    [Fact]
    public void TheEarliestReceiptSeesTheLowestAliveAfterAFloodDropsItFromTheKeptOffsets()
    {
        const int Kept = RecoveryMachine.MaxOffsetsKept;
        var slot = new AliveSlot(1);
        slot.Add(SeenAt(100, 150), true);
        slot.Add(SeenAt(1, 100), true);
        for (int i = 0; i < Kept; i++)
        {
            slot.Add(SeenAt(1_000, 200 + i), true);
        }

        Assert.Equal(Stamp.Of(100), slot.EarliestReceipt());
    }

    [Fact]
    public void TheEarliestReceiptIsTheSmallestReceiptNotTheFirstOneSeen()
    {
        var slot = new AliveSlot(1);
        slot.Add(SeenAt(1_000, 200), true);
        slot.Add(SeenAt(1_000, 100), true);

        Assert.Equal(Stamp.Of(100), slot.EarliestReceipt());
    }

    /// <summary>An alive stamped at the given time, received long after it.</summary>
    private static AliveSlot.Seen Alive(long at, bool subscribed)
        => new(at, at, Stamp.Of(100_000), subscribed, 0);

    /// <summary>An alive generated and received at the given times.</summary>
    private static AliveSlot.Seen SeenAt(long generatedAt, long received, bool subscribed = true)
        => new(generatedAt, generatedAt, Stamp.Of(received), subscribed, 0);
}
