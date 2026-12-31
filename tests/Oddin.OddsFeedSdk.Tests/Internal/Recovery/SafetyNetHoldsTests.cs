using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The .NET-only holds of the safety net: refused credentials and the server's earliest time, which
/// the Java SDK does not have. The net waits silently while a producer is held, also past its own
/// backoff, and resets nothing when a hold appears between the acceptance of another producer's
/// recovery and its own; with the resets spent the session lags whatever holds the producers.
/// </summary>
public class SafetyNetHoldsTests
{
    private static readonly TimeSpan Old = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Second by second, session 1 takes a live message of producer 1 three minutes old, with both
    /// producers' alives every ten seconds, until <paramref name="until"/> holds.
    /// </summary>
    private static long Stale(Harness feed, TimeSpan limit, Func<bool> until)
    {
        for (long second = 1; second <= limit.TotalSeconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((feed.Clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            long now = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Tick();
            if (until())
            {
                return second;
            }
        }

        return -1;
    }

    [Fact]
    public void AProducerWhoseCredentialsWereRefusedHoldsTheNetBack()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Refuse(feed.LastSnapshot(Harness.Pre), 401);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Empty(feed.Resets);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        int calls = feed.Calls.Count;

        // past the net's one minute backoff: refused, it waits with no request, no lagging and no new backoff
        Stale(feed, TimeSpan.FromSeconds(90), () => false);
        Assert.Equal(calls, feed.Calls.Count);
        Assert.Empty(feed.Resets);
        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal(0, feed.Machine.ResetBackoffLeft(1));

        // a call succeeds: the next stale sample asks
        feed.LastSuccessAt = feed.FeedClock.MonoMillis() + 1;
        Stale(feed, TimeSpan.FromSeconds(1), () => feed.Calls.Count > calls);
        Assert.Equal(calls + 2, feed.Calls.Count);
    }

    [Fact]
    public void AProducersServerEarliestTimeHoldsTheNetBack()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.RateLimit(feed.LastSnapshot(Harness.Pre), 120_000);
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Empty(feed.Resets);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
        int calls = feed.Calls.Count;

        // past the net's one minute backoff, before the server's time: no request, no lagging, no new backoff
        Stale(feed, TimeSpan.FromSeconds(90), () => false);
        Assert.Equal(calls, feed.Calls.Count);
        Assert.Empty(feed.Resets);
        Assert.False(feed.Machine.Lagging(1));
        Assert.Equal(0, feed.Machine.ResetBackoffLeft(1));

        // the server's time over: the next stale sample asks
        Stale(feed, TimeSpan.FromSeconds(60), () => feed.Calls.Count > calls);
        Assert.Equal(calls + 2, feed.Calls.Count);
    }

    [Fact]
    public void ARefusalBetweenTheAcceptancesCancelsTheResetAndTellsTheReason()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        // an earlier recovery of live, completed, whose late answer refuses the credentials
        feed.Unsubscribed(Harness.Live);
        var earlier = feed.LastSnapshot(Harness.Live);
        feed.Complete(earlier, 1);
        int before = feed.Calls.Count;
        Stale(feed, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(earlier.RequestId, live.RequestId);

        feed.Accept(pre);
        feed.Refuse(earlier, 401);
        feed.Accept(live);

        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "producer cannot be asked" }, feed.FailureReasons);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void AServerEarliestTimeBetweenTheAcceptancesCancelsTheResetAndTellsTheReason()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        // an earlier recovery of live, completed, whose late answer sets the server's earliest time
        feed.Unsubscribed(Harness.Live);
        var earlier = feed.LastSnapshot(Harness.Live);
        feed.Complete(earlier, 1);
        int before = feed.Calls.Count;
        Stale(feed, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        Assert.NotEqual(earlier.RequestId, live.RequestId);

        feed.Accept(pre);
        feed.RateLimit(earlier, 60_000);
        feed.Accept(live);

        Assert.Empty(feed.Resets);
        Assert.Equal(new List<string> { "session 1 not reset for producer 2" }, feed.Events);
        Assert.Equal(new List<string> { "producer cannot be asked" }, feed.FailureReasons);
        Assert.Equal(1, feed.Counters.ResetRequestsFailed());
    }

    [Fact]
    public void WithTheResetsSpentTheSessionLagsWhileTheCredentialsAreRefused()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        for (int round = 0; round < 3; round++)
        {
            int before = feed.Calls.Count;
            Stale(feed, TimeSpan.FromMinutes(10), () => feed.Calls.Count > before);
            feed.Accept(feed.LastSnapshot(Harness.Pre));
            feed.Accept(feed.LastSnapshot(Harness.Live));
            feed.ResetDone();
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
            feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        }

        // the credentials of prematch are refused by a late answer of its last completed recovery
        var earlier = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(earlier, 401);
        int calls = feed.Calls.Count;
        Stale(feed, TimeSpan.FromSeconds(90), () => feed.Machine.Lagging(1));

        Assert.True(feed.Machine.Lagging(1));
        Assert.Contains("session 1 lagging", feed.Events);
        Assert.Equal(calls, feed.Calls.Count);
    }
}
