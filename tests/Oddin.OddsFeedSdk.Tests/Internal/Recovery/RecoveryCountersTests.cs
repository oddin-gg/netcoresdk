using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoveryCountersTests
{
    [Fact]
    public void EveryCounterStartsAtZero()
    {
        var counters = new RecoveryCounters();
        Assert.Equal(0, counters.Requested());
        Assert.Equal(0, counters.Reissued());
        Assert.Equal(0, counters.Failed());
        Assert.Equal(0, counters.TimedOut());
        Assert.Equal(0, counters.Abandoned());
        Assert.Equal(0, counters.Completed());
        Assert.Equal(0, counters.UnknownCompletions());
        Assert.Equal(0, counters.UnknownProducers());
        Assert.Equal(0, counters.EventRequested());
        Assert.Equal(0, counters.EventRefused());
        Assert.Equal(0, counters.EventExpired());
        Assert.Equal(0, counters.EventAbandoned());
        Assert.Equal(0, counters.EventCallerGone());
        Assert.Equal(0, counters.EventStatusesDropped());
        Assert.Equal(0, counters.Resets());
        Assert.Equal(0, counters.ResetDropped());
        Assert.Equal(0, counters.ResetRequestsFailed());
        Assert.Equal(0, counters.FactsDropped());
        Assert.Equal(0, counters.FactsFailed());
    }

    [Fact]
    public void EveryCounterSets()
    {
        var counters = new RecoveryCounters();
        counters.SetRequested(2);
        counters.SetReissued(3);
        counters.SetFailed(4);
        counters.SetTimedOut(5);
        counters.SetAbandoned(6);
        counters.SetCompleted(7);
        counters.SetUnknownCompletions(8);
        counters.SetUnknownProducers(9);
        counters.SetEventRequested(10);
        counters.SetEventRefused(11);
        counters.SetEventExpired(12);
        counters.SetEventAbandoned(13);
        counters.SetEventCallerGone(14);
        counters.SetEventStatusesDropped(15);
        counters.SetResets(16);
        counters.SetResetDropped(17);
        counters.SetResetRequestsFailed(18);
        counters.SetFactsDropped(19);
        counters.SetFactsFailed(20);

        Assert.Equal(2, counters.Requested());
        Assert.Equal(3, counters.Reissued());
        Assert.Equal(4, counters.Failed());
        Assert.Equal(5, counters.TimedOut());
        Assert.Equal(6, counters.Abandoned());
        Assert.Equal(7, counters.Completed());
        Assert.Equal(8, counters.UnknownCompletions());
        Assert.Equal(9, counters.UnknownProducers());
        Assert.Equal(10, counters.EventRequested());
        Assert.Equal(11, counters.EventRefused());
        Assert.Equal(12, counters.EventExpired());
        Assert.Equal(13, counters.EventAbandoned());
        Assert.Equal(14, counters.EventCallerGone());
        Assert.Equal(15, counters.EventStatusesDropped());
        Assert.Equal(16, counters.Resets());
        Assert.Equal(17, counters.ResetDropped());
        Assert.Equal(18, counters.ResetRequestsFailed());
        Assert.Equal(19, counters.FactsDropped());
        Assert.Equal(20, counters.FactsFailed());
    }

    [Fact]
    public void AnIncrementMovesItsOwnCounterOnly()
    {
        var counters = new RecoveryCounters();
        (Func<long> Increment, Func<long> Read)[] all =
        {
            (counters.IncrementRequested, counters.Requested),
            (counters.IncrementReissued, counters.Reissued),
            (counters.IncrementFailed, counters.Failed),
            (counters.IncrementTimedOut, counters.TimedOut),
            (counters.IncrementAbandoned, counters.Abandoned),
            (counters.IncrementCompleted, counters.Completed),
            (counters.IncrementUnknownCompletions, counters.UnknownCompletions),
            (counters.IncrementUnknownProducers, counters.UnknownProducers),
            (counters.IncrementEventRequested, counters.EventRequested),
            (counters.IncrementEventRefused, counters.EventRefused),
            (counters.IncrementEventExpired, counters.EventExpired),
            (counters.IncrementEventAbandoned, counters.EventAbandoned),
            (counters.IncrementEventCallerGone, counters.EventCallerGone),
            (counters.IncrementEventStatusesDropped, counters.EventStatusesDropped),
            (counters.IncrementResets, counters.Resets),
            (counters.IncrementResetDropped, counters.ResetDropped),
            (counters.IncrementResetRequestsFailed, counters.ResetRequestsFailed),
            (counters.IncrementFactsDropped, counters.FactsDropped),
            (counters.IncrementFactsFailed, counters.FactsFailed)
        };

        for (var i = 0; i < all.Length; i++)
        {
            Assert.Equal(1, all[i].Increment());
            Assert.Equal(2, all[i].Increment());

            var expected = all.Select((_, index) => index <= i ? 2L : 0L);
            Assert.Equal(expected, all.Select(counter => counter.Read()));
        }
    }
}
