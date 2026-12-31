using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The setter refuses a point older than the producer's stateful recovery window: the producer's first recovery is a
/// full snapshot, whether the client then passes 0 or nothing, with an initial snapshot interval or not.
/// </summary>
public class RefusedStartFullSnapshotTest
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private const int FourDays = 4 * 24 * 60;

    private static readonly TimeSpan Range = TimeSpan.FromDays(3);

    private static RecoverySettings Settings() => Harness.WithInitialSnapshotInterval(Interval);

    /// <summary>What the API does: takes a start inside its range, and answers one before it with its 404.</summary>
    private static void Api(Harness feed, IOutbox.Call.Snapshot call)
    {
        if (call.After != null && call.After.Value.ToUnixTimeMilliseconds() < feed.Now() - (long)Range.TotalMilliseconds)
        {
            feed.Refuse(call, 404);
        }
        else
        {
            feed.Complete(call, 1);
        }
    }

    private static IOutbox.Call.Snapshot Reissued(Harness feed, IOutbox.Call.Snapshot previous, int seconds)
    {
        feed.Advance(TimeSpan.FromSeconds(seconds));
        feed.Alive(Harness.Pre);
        var next = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(previous.RequestId, next.RequestId);
        return next;
    }

    /// <summary>The published point and the clock it was read at.</summary>
    private sealed record Persisted(DateTimeOffset Point, long At);

    /// <summary>
    /// A 4-day producer window, a 3-day API range, an initial snapshot interval and a 10-day gap: both timed attempts
    /// are rejected, and the third request is a full snapshot; the point published while it is owed stays timed.
    /// </summary>
    private static Persisted PersistedPointOfAFullSnapshotOwed()
    {
        var feed = new Harness(Settings(), false, FourDays);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromDays(10));
        feed.Alive(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        // a timed start, clamped to the four-day window
        Assert.NotNull(first.After);
        Api(feed, first);
        var second = Reissued(feed, first, 5);
        // a timed start again
        Assert.NotNull(second.After);
        Api(feed, second);
        var full = Reissued(feed, second, 10);
        // both timed attempts rejected: a full snapshot is owed
        Assert.Null(full.After);
        // no refused point in this feed
        Assert.False(feed.Producers.FullSnapshotAtStart(Harness.Pre));
        var persisted = feed.TimestampForRecovery(Harness.Pre);
        // with an initial snapshot interval the owed point stays timed
        Assert.NotNull(persisted);
        return new Persisted(persisted.Value, feed.Now());
    }

    private static Harness FreshFeedAt(long epochMillis)
    {
        var fresh = new Harness(Settings(), false, FourDays);
        fresh.Clock.Advance(TimeSpan.FromMilliseconds(epochMillis - Harness.StartAt.ToUnixTimeMilliseconds()));
        return fresh;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARefusedPointMakesTheFreshFeedsFirstRequestAFullSnapshot(bool passZero)
    {
        var persisted = PersistedPointOfAFullSnapshotOwed();
        var fresh = FreshFeedAt(persisted.At);
        // the persisted point is older than the four-day window
        Assert.Throws<ArgumentException>(() => fresh.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, persisted.Point.ToUnixTimeMilliseconds()));
        // the refused point is remembered
        Assert.True(fresh.Producers.FullSnapshotAtStart(Harness.Pre));
        if (passZero)
        {
            fresh.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, 0);
        }

        fresh.Open(1, MessageInterest.AllMessages);
        fresh.Start();
        fresh.Alive(Harness.Pre);
        var first = fresh.LastSnapshot(Harness.Pre);
        // a full snapshot, from no start
        Assert.Null(first.After);
        // with an initial snapshot interval the published point stays timed while owed
        Assert.NotNull(fresh.TimestampForRecovery(Harness.Pre));
        fresh.Complete(first, 1);
        // the full snapshot delivered
        Assert.False(fresh.Producers.FullSnapshotAtStart(Harness.Pre));
    }

    [Fact]
    public void AnAcceptedLaterPointClearsTheFlagAndTheFirstRequestIsTimed()
    {
        var persisted = PersistedPointOfAFullSnapshotOwed();
        var fresh = FreshFeedAt(persisted.At);
        Assert.Throws<ArgumentException>(() => fresh.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, persisted.Point.ToUnixTimeMilliseconds()));
        long accepted = fresh.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds;
        fresh.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, accepted);
        // an accepted point clears the flag
        Assert.False(fresh.Producers.FullSnapshotAtStart(Harness.Pre));
        fresh.Open(1, MessageInterest.AllMessages);
        fresh.Start();
        fresh.Alive(Harness.Pre);
        var first = fresh.LastSnapshot(Harness.Pre);
        // a timed start from the accepted point
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(accepted), first.After);
    }

    [Fact]
    public void AProducerWithNoWindowSetsNoFlagAndKeepsItsInterval()
    {
        var fresh = new Harness(Settings(), false, 0);
        fresh.Clock.Advance(TimeSpan.FromDays(10));
        long old = fresh.Now() - (long)TimeSpan.FromDays(10).TotalMilliseconds;
        // as before, a zero-window producer refuses every past timestamp
        Assert.Throws<ArgumentException>(() => fresh.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, old));
        // no flag for a producer with no window
        Assert.False(fresh.Producers.FullSnapshotAtStart(Harness.Pre));
        fresh.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, 0);
        fresh.Open(1, MessageInterest.AllMessages);
        fresh.Start();
        fresh.Alive(Harness.Pre);
        var first = fresh.LastSnapshot(Harness.Pre);
        // the initial snapshot interval, not a full snapshot
        Assert.NotNull(first.After);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(fresh.Now() - (long)Interval.TotalMilliseconds),
            first.After);
    }
}
