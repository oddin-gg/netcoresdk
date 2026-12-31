using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// One hour of the producer's time with two sessions, one on time and one slow, an alive every ten seconds, and each
/// recovery accepted and completed by both sessions five seconds later: what lateness asks for, how often, and that
/// the producer comes up once the slow session stays on time. The clock is the harness's; nothing sleeps.
/// </summary>
public class SlowSessionTests
{
    private const long LimitMillis = 20_000;
    private const long IntervalMillis = 3 * LimitMillis;
    private const long CompletionDelayMillis = 5_000;
    private const int HourSeconds = 3_600;
    private const int TailSeconds = 120;

    private enum Kind
    {
        AlwaysLate,
        Alternating,
        RecoveryMakesLate,
        NoCheckpoint
    }

    private sealed record Course(
        int Requests,
        int HourRequests,
        int FullSnapshots,
        List<long> RequestTimes,
        bool Up);

    /// <summary>
    /// Runs the hour for <paramref name="kind"/>: session 1 takes an on-time message every second, session 2 a slow one
    /// as the kind says, and every request is accepted at once and completed by both sessions five seconds later.
    /// </summary>
    private static Course Run(Kind kind)
    {
        var feed = new Harness();
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        long origin = feed.Now();
        long hourEnd = origin + HourSeconds * 1000L;

        int seen = 0;
        var pending = new List<(IOutbox.Call.Snapshot Call, long Due)>();
        var requestTimes = new List<long>();
        int hourRequests = 0;
        long lateFrom = long.MaxValue;
        long lateUntil = long.MinValue;

        void Drain(long now)
        {
            bool progressed = true;
            while (progressed)
            {
                progressed = false;
                for (int i = 0; i < pending.Count;)
                {
                    if (pending[i].Due <= now)
                    {
                        var call = pending[i].Call;
                        pending.RemoveAt(i);
                        if (kind == Kind.RecoveryMakesLate && now > origin + 2 * CompletionDelayMillis && now <= hourEnd)
                        {
                            Assert.True(feed.Machine.LateFrom(2, Harness.Pre) != null, "late when the recovery completes");
                        }

                        feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);
                        feed.Machine.SnapshotComplete(2, Harness.Pre, call.RequestId);
                        if (kind == Kind.RecoveryMakesLate)
                        {
                            lateUntil = now + 30_000;
                        }

                        progressed = true;
                    }
                    else
                    {
                        i++;
                    }
                }

                var snapshots = feed.Snapshots(Harness.Pre);
                while (seen < snapshots.Count)
                {
                    var call = snapshots[seen++];
                    if (kind == Kind.RecoveryMakesLate)
                    {
                        lateFrom = now;
                        lateUntil = long.MaxValue;
                    }

                    if (now > origin)
                    {
                        requestTimes.Add(now);
                        if (now <= hourEnd)
                        {
                            hourRequests++;
                        }
                    }

                    feed.Accept(call);
                    pending.Add((call, now + CompletionDelayMillis));
                    progressed = true;
                }
            }
        }

        // the first recovery, from no start, asked at the start
        feed.Alive(Harness.Pre);
        Drain(origin);

        for (int second = 1; second <= HourSeconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            long now = feed.Now();
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                Drain(now);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            bool? slowLate = SlowLate(kind, second, now, lateFrom, lateUntil);
            if (slowLate != null)
            {
                feed.LiveMessage(
                    2, Harness.Pre, slowLate.Value ? TimeSpan.FromSeconds(25) : TimeSpan.Zero);
            }

            feed.Machine.Tick();
            Drain(now);
        }

        // the slow session stays on time for two intervals
        for (int second = HourSeconds + 1; second <= HourSeconds + TailSeconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            long now = feed.Now();
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                Drain(now);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
            feed.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
            feed.Machine.Tick();
            Drain(now);
        }

        // the last recovery completed
        int rounds = 0;
        while (pending.Count > 0)
        {
            Assert.True(++rounds <= 2, "a completed recovery asks for another one at once");
            feed.Clock.Advance(TimeSpan.FromMilliseconds(CompletionDelayMillis));
            long now = feed.Now();
            foreach (var entry in pending)
            {
                feed.Machine.SnapshotComplete(1, Harness.Pre, entry.Call.RequestId);
                feed.Machine.SnapshotComplete(2, Harness.Pre, entry.Call.RequestId);
            }

            pending.Clear();
            feed.Machine.Tick();
            Drain(now);
        }

        var all = feed.Snapshots(Harness.Pre);
        return new Course(
            all.Count,
            hourRequests,
            all.Count(call => call.After == null),
            requestTimes,
            !feed.Producers.IsProducerDown(Harness.Pre));
    }

    /// <summary>
    /// Whether the slow session's delivery of this second is late, or null when it takes none.
    /// </summary>
    private static bool? SlowLate(Kind kind, int second, long now, long lateFrom, long lateUntil)
    {
        switch (kind)
        {
            case Kind.AlwaysLate:
                return second < 6 ? null : true;
            case Kind.Alternating:
                return second < 6 ? null : (second - 6) % 60 < 30;
            case Kind.RecoveryMakesLate:
                return second < 6 ? null : now >= lateFrom && now < lateUntil;
            case Kind.NoCheckpoint:
                if (second == 1)
                {
                    // the first delivery, late, before the first recovery completed: no checkpoint yet
                    return true;
                }

                return second < 6 ? null : (second - 6) % 60 < 30;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static void AssertBounds(Course course, int maxFullSnapshots)
    {
        Assert.True(course.FullSnapshots <= maxFullSnapshots, $"full snapshots: {course.FullSnapshots}");
        Assert.True(course.HourRequests <= HourSeconds * 1000L / IntervalMillis, $"requests in the hour: {course.HourRequests}");
        for (int i = 1; i < course.RequestTimes.Count; i++)
        {
            long apart = course.RequestTimes[i] - course.RequestTimes[i - 1];
            Assert.True(
                apart >= IntervalMillis,
                $"requests {i - 1} and {i} are {apart} ms apart, less than {IntervalMillis}");
        }

        Assert.True(course.Up, "the producer is up at the end");
    }

    [Fact]
    public void ASlowSessionLateAllTheTimeAsksNothingForLateness()
    {
        var course = Run(Kind.AlwaysLate);
        AssertBounds(course, 1);
        Assert.Equal(2, course.Requests);
        Assert.Equal(0, course.HourRequests);
        Assert.Equal(1, course.FullSnapshots);
    }

    [Fact]
    public void ASlowSessionLateAndOnTimeInTurnAsksOncePerInterval()
    {
        var course = Run(Kind.Alternating);
        AssertBounds(course, 1);
        Assert.Equal(61, course.Requests);
        Assert.Equal(60, course.HourRequests);
        Assert.Equal(1, course.FullSnapshots);
    }

    [Fact]
    public void ASlowSessionEachRecoveryMakesLateAsksOncePerInterval()
    {
        var course = Run(Kind.RecoveryMakesLate);
        AssertBounds(course, 1);
        Assert.Equal(62, course.Requests);
        Assert.Equal(60, course.HourRequests);
        Assert.Equal(1, course.FullSnapshots);
    }

    [Fact]
    public void ASlowSessionWithoutACheckpointAsksForAFullSnapshotOnceMore()
    {
        var course = Run(Kind.NoCheckpoint);
        AssertBounds(course, 2);
        Assert.Equal(61, course.Requests);
        Assert.Equal(60, course.HourRequests);
        Assert.Equal(2, course.FullSnapshots);
    }
}
