using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Whether a recovery's completion waits for a session of each kind.</summary>
public class SessionAwaitTest
{
    private readonly Harness _feed = new();

    public static TheoryData<string, MessageInterest, bool> Kinds => new()
    {
        { "all", MessageInterest.AllMessages, true },
        { "live", MessageInterest.LiveMessagesOnly, true },
        { "prematch", MessageInterest.PrematchMessagesOnly, true },
        { "high priority", MessageInterest.HighPriorityMessages, true },
        { "low priority", MessageInterest.LowPriorityMessages, true },
        { "specific events", MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }), true },
        { "alive only", MessageInterest.SystemAliveOnlyMessages, false },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ARecoveryWaitsForTheKindUnlessItIsAliveOnly(string name, MessageInterest interest, bool waits)
    {
        // the producer the kind receives: the live one for a live-only session, the prematch one for the rest
        long producer = interest == MessageInterest.LiveMessagesOnly ? Harness.Live : Harness.Pre;
        _feed.Open(1, interest);
        _feed.Open(2, MessageInterest.AllMessages);
        _feed.Start();
        _feed.Alive(producer);
        var recovery = _feed.LastSnapshot(producer);

        _feed.Complete(recovery, 2);

        if (waits)
        {
            Assert.True(_feed.Producers.IsProducerDown(producer), name);
            Assert.Empty(_feed.StatusesOf(producer));

            _feed.Machine.SnapshotComplete(1, producer, recovery.RequestId);

            Assert.False(_feed.Producers.IsProducerDown(producer), name);
            Assert.Single(_feed.StatusesOf(producer));
            Assert.Equal(0, _feed.Counters.UnknownCompletions());
        }
        else
        {
            Assert.False(_feed.Producers.IsProducerDown(producer), name);
            Assert.Single(_feed.StatusesOf(producer));
        }
    }
}
