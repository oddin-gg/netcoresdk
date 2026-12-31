using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The safety net's tests on the monotonic clock: the window of stale messages, the net's backoff and
/// cap, and a sample a recovery's completion crossed. The helpers are named apart from those of the
/// class's other file, which share their feed.
/// </summary>
public partial class RecoveryClockTest
{
    private static readonly TimeSpan SafetyOld = TimeSpan.FromMinutes(3);

    private readonly Harness _safetyFeed = new(Harness.Settings(), true);

    /// <summary>The monotonic seconds <see cref="SafetyMonoSecond"/> has moved, for the alives' pace.</summary>
    private long _safetySeconds;

    /// <summary>How far the producers' clock is ahead of the SDK's wall clock, in millis: what steps of the wall clock moved.</summary>
    private long _safetyProducerAhead;

    [Theory]
    [InlineData(90L)]
    [InlineData(-90L)]
    public void TheWindowOfStaleMessagesCountsOnTheMonotonicClock(long step)
    {
        _safetyFeed.Open(1, MessageInterest.AllMessages);
        _safetyFeed.Start();
        _safetyFeed.BothUp(1);
        int before = _safetyFeed.Calls.Count;
        Assert.True(SafetyStale(10, () => _safetyFeed.Calls.Count > before) == -1);

        _safetyFeed.StepWall(TimeSpan.FromSeconds(step));
        // the SDK's wall clock stepped, the producer's did not, as its next alive says
        _safetyProducerAhead -= step * 1_000;
        _safetyFeed.Machine.Alive(Harness.Pre, SafetyProducerTime(), _safetyFeed.FeedClock.Stamp(), true);
        Assert.True(_safetyFeed.Calls.Count == before, "after the step");
        Assert.True(
            SafetyStale(100, () => _safetyFeed.Calls.Count > before) == 51,
            "seconds on to the net's request: 61 from the first stale message");
        Assert.Empty(_safetyFeed.Resets);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(-1L)]
    public void TheNetsBackoffAndCapCountOnTheMonotonicClock(long direction)
    {
        _safetyFeed.Open(1, MessageInterest.AllMessages);
        _safetyFeed.Start();
        _safetyFeed.BothUp(1);
        long start = _safetyFeed.FeedClock.MonoMillis();
        for (int round = 1; round <= 2; round++)
        {
            int before = _safetyFeed.Calls.Count;
            Assert.True(
                SafetyStale(300, () => _safetyFeed.Calls.Count > before) == 61,
                "seconds to the net's request in round " + round);
            SafetyResetAndRecover();
        }

        // the third reset waits for the backoff of two minutes, not the window of 61 s
        _safetyFeed.StepWall(TimeSpan.FromSeconds(300 * direction));
        _safetyProducerAhead -= 300 * direction * 1_000;
        _safetyFeed.Machine.Alive(Harness.Pre, SafetyProducerTime(), _safetyFeed.FeedClock.Stamp(), true);
        int beforeThird = _safetyFeed.Calls.Count;
        Assert.True(
            SafetyStale(300, () => _safetyFeed.Calls.Count > beforeThird) == 120,
            "seconds to the net's request in round 3");
        SafetyResetAndRecover();

        // three resets spend the cap: the session lags, whatever the wall clock says of the cool-down
        _safetyFeed.StepWall(TimeSpan.FromMinutes(20 * direction));
        _safetyProducerAhead -= 20 * direction * 60_000;
        _safetyFeed.Machine.Alive(Harness.Pre, SafetyProducerTime(), _safetyFeed.FeedClock.Stamp(), true);
        int spent = _safetyFeed.Calls.Count;
        Assert.True(SafetyStale(300, () => _safetyFeed.Machine.Lagging(1)) == 61);
        Assert.True(_safetyFeed.Calls.Count == spent, "no more requests with the cap spent");
        Assert.True(SafetyStale(1_000, () => _safetyFeed.Calls.Count > spent) > 0);
        Assert.True(
            (_safetyFeed.FeedClock.MonoMillis() - start) / 1_000 == 661,
            "seconds to the next try: the first reset ages out of the cool-down");
    }

    [Fact]
    public void ASampleTakenBeforeTheCompletionOnTheMonotonicClockIsTheRecoverysWhateverItsWallReadingSays()
    {
        _safetyFeed.Open(1, MessageInterest.AllMessages);
        _safetyFeed.Open(2, MessageInterest.AllMessages);
        _safetyFeed.Start();
        _safetyFeed.BothUp(1, 2);
        _safetyFeed.Unsubscribed(Harness.Pre);
        var recovery = _safetyFeed.LastSnapshot(Harness.Pre);
        _safetyFeed.Accept(recovery);
        int before = _safetyFeed.Calls.Count;
        _safetyFeed.Complete(recovery, 1, 2);
        long wall = _safetyFeed.Now();
        long mono = _safetyFeed.FeedClock.MonoMillis();
        // taken a second before the completion, though the wall clock, set back since, has it after
        _safetyFeed.Machine.Processed(
            2,
            Harness.Pre,
            wall - (long)SafetyOld.TotalMilliseconds - 1_000,
            new Stamp(wall + 5_000, mono - 1_000),
            0);
        Assert.True(
            SafetyStale(300, () => _safetyFeed.Calls.Count > before, 2) == 61,
            "seconds from the completion to the net's request: the window starts again");
    }

    /// <summary>
    /// The producers' clock now: the wall clock's reading and what steps of it moved, and the seconds
    /// the monotonic clock has moved since, which the wall clock, standing still here, does not show.
    /// </summary>
    private long SafetyProducerTime()
        => _safetyFeed.Now() + _safetyProducerAhead + _safetySeconds * 1_000;

    /// <summary>One second of the monotonic clock alone, ticked, with both producers' alives every ten.</summary>
    private void SafetyMonoSecond()
    {
        _safetyFeed.AdvanceMono(TimeSpan.FromSeconds(1));
        if (++_safetySeconds % 10 == 0)
        {
            _safetyFeed.Machine.Alive(Harness.Pre, SafetyProducerTime(), _safetyFeed.FeedClock.Stamp(), true);
            _safetyFeed.Machine.Alive(Harness.Live, SafetyProducerTime(), _safetyFeed.FeedClock.Stamp(), true);
        }
    }

    /// <summary>
    /// Second by second, on the monotonic clock alone, the session takes a live message of producer 1
    /// that is old by its own clock, with the alives every ten seconds, until <paramref name="until"/> holds.
    /// </summary>
    /// <returns>the seconds that took, or -1 when it did not hold within <paramref name="limit"/></returns>
    private long SafetyStale(long limit, Func<bool> until, int session = 1)
    {
        for (long second = 1; second <= limit; second++)
        {
            SafetyMonoSecond();
            _safetyFeed.Machine.Processed(
                session,
                Harness.Pre,
                SafetyProducerTime() - (long)SafetyOld.TotalMilliseconds,
                _safetyFeed.FeedClock.Stamp(),
                0);
            _safetyFeed.Machine.Tick();
            if (until())
            {
                return second;
            }
        }

        return -1;
    }

    /// <summary>The net's reset made, and what it asked for recovered by the session.</summary>
    private void SafetyResetAndRecover()
    {
        _safetyFeed.Accept(_safetyFeed.LastSnapshot(Harness.Pre));
        _safetyFeed.Accept(_safetyFeed.LastSnapshot(Harness.Live));
        _safetyFeed.ResetDone();
        _safetyFeed.Complete(_safetyFeed.LastSnapshot(Harness.Pre), 1);
        _safetyFeed.Complete(_safetyFeed.LastSnapshot(Harness.Live), 1);
    }
}
