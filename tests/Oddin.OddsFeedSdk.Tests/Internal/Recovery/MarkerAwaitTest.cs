using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A recovery's completion waits for the snapshot complete of every session that was awaited for it: a
/// high priority session and the low priority one beside it, each of which takes its own copy, queued
/// behind the replay of its own queue.
/// </summary>
public class MarkerAwaitTest
{
    private const int High = 1;
    private const int Low = 2;

    private readonly Harness _feed = new();

    /// <summary>A high priority session and a low priority one beside it, both taking the snapshot completes.</summary>
    private void Sessions()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        _feed.Start();
    }

    [Fact]
    public void TheProducerStaysDownAfterTheHighPriorityMarkerUntilTheLowPriorityOnesIsTaken()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Complete(recovery, High);

        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Empty(_feed.StatusesOf(Harness.Pre));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Single(_feed.StatusesOf(Harness.Pre));
        Assert.Equal(0, _feed.Counters.UnknownCompletions());
    }

    [Fact]
    public void ASessionThatClosesBeforeItsMarkerLeavesTheRecoveryToTheRest()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High);
        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));

        _feed.Close(Low);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }

    [Fact]
    public void AMarkerTakenTwiceBySessionsCountsOncePerSession()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);

        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);

        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));

        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Single(_feed.StatusesOf(Harness.Pre));
    }

    [Fact]
    public void ASessionBoundToTheAlivesAloneIsNotAwaited()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        // a specified matches session with an event, which takes no snapshot complete, and the alives' own session
        _feed.Open(new SessionInfo(
            3,
            MessageInterest.SpecificEventsOnly(new[] { new URN("od:match:1") }),
            false));
        _feed.Open(4, MessageInterest.SystemAliveOnlyMessages);
        _feed.Start();
        _feed.Alive(Harness.Pre);

        _feed.Complete(_feed.LastSnapshot(Harness.Pre), High, Low);

        Assert.False(_feed.Producers.IsProducerDown(Harness.Pre));
    }
}
