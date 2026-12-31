using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Cases that try to make a recovery complete, or the producer come up, before every session awaited
/// for the request has run what it took of the replay: the markers in every order, duplicates among
/// them.
/// </summary>
public class MarkerAwaitBreakerTest
{
    private const int High = 1;
    private const int Low = 2;

    private readonly Harness _feed = new();

    private void Sessions()
    {
        _feed.Open(High, MessageInterest.HighPriorityMessages);
        _feed.Open(Low, MessageInterest.LowPriorityMessages);
        _feed.Start();
    }

    private static int Session(char name) => name switch
    {
        'H' => High,
        'L' => Low,
        _ => throw new ArgumentException(name.ToString())
    };

    /// <summary>The sessions' markers, one letter each: H for the high priority session, L for the low priority one.</summary>
    [Theory]
    [InlineData("HL")]
    [InlineData("LH")]
    [InlineData("HHL")]
    [InlineData("LLH")]
    [InlineData("HLH")]
    [InlineData("LHL")]
    [InlineData("HHHLL")]
    [InlineData("LHHL")]
    [InlineData("LLLLH")]
    public void ASnapshotRecoveryCompletesOnTheMarkerThatMakesBothSessionsSeen(string order)
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        bool high = false;
        bool low = false;
        for (int index = 0; index < order.Length; index++)
        {
            char name = order[index];
            _feed.Machine.SnapshotComplete(Session(name), Harness.Pre, recovery.RequestId);
            high |= name == 'H';
            low |= name == 'L';
            Assert.Equal(!(high && low), _feed.Producers.IsProducerDown(Harness.Pre));
        }

        Assert.Single(_feed.StatusesOf(Harness.Pre));
    }

    /// <summary>
    /// The low priority session discards a message of the recovery, the producer is enabled again, the rest of the
    /// replay is delivered after the high priority session's marker. The producer is not up on the recovery that the
    /// low priority session has not finished.
    /// </summary>
    [Fact]
    public void AProducerIsNotUpOnARecoveryWhoseReplayASessionTakenOutByADiscardStillRuns()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        _feed.Producers.SetProducerState(Harness.Pre, false);
        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, recovery.RequestId, false);
        _feed.Producers.SetProducerState(Harness.Pre, true);

        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);
        // a message of the replay the low priority session took after the enable
        _feed.Machine.Processed(Low, Harness.Pre, _feed.Now(), _feed.FeedClock.Stamp(), recovery.RequestId);

        // no up on the recovery the low priority session has not run to its marker
        Assert.DoesNotContain(_feed.StatusesOf(Harness.Pre), change => !change.Down);
    }

    [Fact]
    public void AMarkerTheDispatcherTakesAfterADiscardNamingTheSameRequestCompletesNothingForTheDiscardingSession()
    {
        Sessions();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        _feed.Machine.SnapshotComplete(High, Harness.Pre, recovery.RequestId);
        _feed.Producers.SetProducerState(Harness.Pre, false);

        // as the dispatcher tells a marker of a disabled producer: the discard, then the marker
        _feed.Machine.RecoveryDiscarded(Low, Harness.Pre, recovery.RequestId);
        _feed.Machine.SnapshotComplete(Low, Harness.Pre, recovery.RequestId);
        _feed.Producers.SetProducerState(Harness.Pre, true);

        // no up on a recovery the session discarded
        Assert.All(_feed.StatusesOf(Harness.Pre), change => Assert.True(change.Down));
        Assert.True(_feed.Producers.IsProducerDown(Harness.Pre));
    }
}
