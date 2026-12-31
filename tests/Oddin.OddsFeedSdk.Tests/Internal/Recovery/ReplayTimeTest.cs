using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The time a session spent on replayed messages, as the dispatcher reports each: from its take to the end of its
/// handling, one second at most, kept in a few episodes. All times are millis on the monotonic clock.
/// </summary>
public class ReplayTimeTest
{
    private readonly ReplayTime replayed = new();

    [Fact]
    public void AReplayedMessageCountsFromItsTakeToTheEndOfItsHandling()
    {
        replayed.Message(10_000, true, 10_400);
        Assert.Equal(400, replayed.Within(0, 20_000));
    }

    [Fact]
    public void ALiveMessageCountsNothing()
    {
        replayed.Message(10_000, false, 10_900);
        Assert.Equal(0, replayed.Within(0, 20_000));
        Assert.Equal(0, replayed.Episodes());
    }

    /// <summary>A session that takes one replayed message and then stalls in the callback is stalled, not replaying.</summary>
    [Fact]
    public void OneReplayedMessageCountsNoMoreThanASecond()
    {
        replayed.Message(10_000, true, 70_000);
        Assert.Equal(1_000L, ReplayTime.MaxSpan);
        Assert.Equal(ReplayTime.MaxSpan, replayed.Within(0, 100_000));
    }

    /// <summary>A message reported with no end known counts no time: the record errs toward a delivery that is late.</summary>
    [Fact]
    public void AMessageWithNoEndKnownCountsNothing()
    {
        replayed.Message(10_000, true, 10_000);
        replayed.Message(11_000, true, 9_000);
        Assert.Equal(0, replayed.Within(0, 20_000));
    }

    /// <summary>Go's TestReplay_ReplayWithLiveMessagesBetweenItsOwnIsOneEpisode, on the record alone.</summary>
    [Fact]
    public void AReplayWithLiveMessagesBetweenItsOwnIsOneEpisode()
    {
        long at = 10_000;
        for (int i = 0; i < 30; i++)
        {
            replayed.Message(at, true, at + 900);
            replayed.Message(at + 900, false, at + 1_000);
            at += 1_000;
        }

        Assert.Equal(1, replayed.Episodes());
        Assert.Equal(27_000, replayed.Within(10_000, at));
    }

    /// <summary>Go's TestReplay_EpisodesAreBounded.</summary>
    [Fact]
    public void TheOldestEpisodeIsForgottenBeyondTheBound()
    {
        long at = 10_000;
        for (int i = 0; i < ReplayTime.MaxEpisodes + 3; i++)
        {
            replayed.Message(at, true, at + 500);
            at += 4_000;
        }

        Assert.Equal(ReplayTime.MaxEpisodes, replayed.Episodes());
        Assert.Equal(ReplayTime.MaxEpisodes * 500L, replayed.Within(0, at));
        Assert.Equal(0, replayed.Within(0, 10_000 + 3 * 4_000));
    }

    /// <summary>Go's TestReplay_EpisodePartlyBeforeTheWaitCountsWhatMustLieInsideIt, on the record alone.</summary>
    [Fact]
    public void AnEpisodePartlyOutsideTheWaitCountsOnlyWhatMustLieInsideIt()
    {
        // half replay, half live, for 30 s: 15 s of replay in one episode
        long at = 10_000;
        for (int i = 0; i < 30; i++)
        {
            replayed.Message(at, true, at + 500);
            at += 1_000;
        }

        Assert.Equal(1, replayed.Episodes());
        // a wait that holds the last 10 s of it: 20 s of it outside, which may hold all 15 s
        Assert.Equal(0, replayed.Within(30_000, 60_000));
        // a wait that holds the last 20 s: 10 s outside, so 5 s must lie inside
        Assert.Equal(5_000, replayed.Within(20_000, 60_000));
        Assert.Equal(15_000, replayed.Within(0, 60_000));
    }

    [Fact]
    public void SpansAMergeGapApartAreSeparateEpisodes()
    {
        replayed.Message(10_000, true, 10_500);
        replayed.Message(10_500 + ReplayTime.MergeGap, true, 11_600 + ReplayTime.MergeGap - 100);
        Assert.Equal(2, replayed.Episodes());
        Assert.Equal(1_000, replayed.Within(10_600, 20_000));
    }
}
