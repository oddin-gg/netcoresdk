using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The stale-message safety net: when it acts, what it asks for first, when it is off or paused,
/// and its own cap. The limit is two minutes and the window one, as <see cref="Harness.Settings()"/> has
/// them; the messages here are three minutes old.
/// </summary>
public partial class SafetyNetTest
{
    private static readonly TimeSpan Old = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A maximum inactivity longer than the samples of these tests are old, or than they go without one: no lane is
    /// late, so none keeps a late start that a delay recovery asks for once it is on time again (see
    /// <see cref="DelayGapTest"/>). For the tests of the net's window and backoff, whose requests that would mix with the net's.
    /// Not for a session that takes no snapshot completes: the maximum inactivity is also how long it may still hold
    /// a completed recovery's replay.
    /// </summary>
    private static readonly TimeSpan NoDelayGap = TimeSpan.FromMinutes(5);

    /// <summary>How far behind the SDK's clock each producer's clock is, in millis.</summary>
    private long _preSkew;

    private long _liveSkew;

    private bool _alives = true;

    /// <summary>Whether the live producer sends its alives when the prematch one does.</summary>
    private bool _liveAlives = true;

    /// <summary>The request id of the messages <c>Stale</c> feeds: 0 for live ones.</summary>
    private long _requestId;

    /// <summary>Session 1 behind, the API's acceptance of both recoveries, and the reset with the transport.</summary>
    private Harness ResetUnderWay()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.Equal(new List<int> { 1 }, feed.Resets);
        return feed;
    }

    /// <summary>Sessions 1 and 2, both producers up, and a recovery of producer 1 in flight, accepted.</summary>
    private static IOutbox.Call.Snapshot RecoveringWithTwoSessions(Harness feed)
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        feed.Unsubscribed(Harness.Pre);
        var recovery = feed.LastSnapshot(Harness.Pre);
        feed.Accept(recovery);
        return recovery;
    }

    /// <summary>The design's numbers, with live messages stale once they are older than <paramref name="limit"/> for that long.</summary>
    private static RecoverySettings StaleAfter(TimeSpan limit)
        => Harness.Settings() with { StaleLimit = limit, StaleWindow = limit };

    /// <summary>
    /// Session 1 reset twice, the second a little over two minutes after the first, and then a third
    /// time asked for, accepted, just before the first ages out of the ten minutes' cool-down.
    /// </summary>
    /// <returns>the time the first reset was made</returns>
    private long TwoResetsThenAThirdThatOutlastsTheFirst(Harness feed, bool accept)
    {
        long first = 0;
        for (int round = 0; round < 2; round++)
        {
            int before = feed.Calls.Count;
            Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
            feed.Accept(feed.LastSnapshot(Harness.Pre));
            feed.Accept(feed.LastSnapshot(Harness.Live));
            feed.ResetDone();
            if (round == 0)
            {
                first = feed.Now();
            }

            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
            feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        }

        // quiet, with messages on time, until the third is asked for a little before the first ages out
        while (feed.Now() - first < (long)TimeSpan.FromSeconds(520).TotalMilliseconds)
        {
            Stale(feed, 1, Fresh, TimeSpan.FromSeconds(10), () => false);
        }

        int beforeThird = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > beforeThird);
        Assert.True(feed.Now() - first < 600_000, "the third asked for before the first ages out");
        var pre = feed.LastSnapshot(Harness.Pre);
        var live = feed.LastSnapshot(Harness.Live);
        if (accept)
        {
            feed.Accept(pre);
            feed.Accept(live);
            Assert.Equal(3, feed.Resets.Count);
        }

        // the transport is slow: the first ages out of the cool-down before the third is done
        feed.RunWithAlives(TimeSpan.FromSeconds(601 - (feed.Now() - first) / 1_000 + 1));
        Assert.True(feed.Now() - first > 600_000);
        return first;
    }

    /// <summary>Session 1, with a stateful window of a minute, stale on both producers and lagging for the window's sake.</summary>
    private Harness LaggingWithBothLanesStale()
    {
        var feed = new Harness(Harness.Settings(), false, 1);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        for (int second = 1; second <= 70; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                AliveBoth(feed);
            }

            long now = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Processed(1, Harness.Live, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }

        Assert.True(feed.Machine.Lagging(1));
        return feed;
    }

    /// <summary>
    /// Live's recovery of a reset it was disabled through, asked for when it was enabled, and then completed
    /// while the client had disabled it again: down for the reset, with no gap and no recovery left, and disabled.
    /// </summary>
    private Harness LiveDownForAResetWithNothingLeftToWaitFor()
    {
        Harness feed = LivesRecoveryOfTheResetIsInFlight();
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        return feed;
    }

    /// <summary>A reset made while live was disabled and done, and live enabled again: down for the reset, its recovery asked.</summary>
    private Harness LivesRecoveryOfTheResetIsInFlight()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        int before = feed.Calls.Count;
        Stale(feed, 1, Old, TimeSpan.FromSeconds(55), () => false);
        feed.Producers.SetProducerState(Harness.Live, false);
        Stale(feed, 1, Old, TimeSpan.FromMinutes(5), () => feed.Calls.Count > before);
        feed.Accept(feed.LastSnapshot(Harness.Pre));
        feed.ResetDone();
        feed.Producers.SetProducerState(Harness.Live, true);
        feed.Advance(TimeSpan.FromSeconds(1));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        return feed;
    }

    /// <summary>
    /// Live down for a lost channel, its recovery in flight and accepted, and disabled; the tick has seen it
    /// disabled, and the recovery completes meanwhile.
    /// </summary>
    private static Harness LiveDisabledWhileItsRecoveryOfALostChannelCompletes()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var live = feed.LastSnapshot(Harness.Live);
        feed.Accept(live);
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.SnapshotComplete(1, Harness.Live, live.RequestId);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "disabled: nothing is told");
        return feed;
    }

    /// <summary>Live down for being unsubscribed, its recovery in flight and accepted.</summary>
    private static Harness LiveUnsubscribedWithItsRecoveryInFlight()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Live);
        Assert.True(feed.Producers.IsProducerDown(Harness.Live));
        Assert.Equal(StatusCause.Unsubscribed, feed.LastStatus(Harness.Live)!.Cause);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        return feed;
    }

    /// <summary>Live down for no alive for too long, its recovery in flight and accepted.</summary>
    private static Harness LiveSilentWithItsRecoveryInFlight()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Advance(TimeSpan.FromSeconds(21));
        Assert.Equal(StatusCause.AliveIntervalViolation, feed.LastStatus(Harness.Live)!.Cause);
        feed.Alive(Harness.Live);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        return feed;
    }

    /// <summary>Live down for a spent cap, its recovery asked for again after the cool-down and accepted.</summary>
    private static Harness LiveCapSpentWithItsRecoveryInFlight()
    {
        Harness feed = Harness.UpWith(MessageInterest.AllMessages);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        foreach (long pause in new long[] { 5, 10, 20 })
        {
            feed.Refuse(feed.LastSnapshot(Harness.Live));
            feed.RunWithAlives(TimeSpan.FromSeconds(pause));
        }

        feed.Refuse(feed.LastSnapshot(Harness.Live));
        Assert.Equal(StatusCause.RecoveryFailed, feed.LastStatus(Harness.Live)!.Cause);
        int asked = feed.Snapshots(Harness.Live).Count;
        for (int second = 0; second < 700 && feed.Snapshots(Harness.Live).Count == asked; second++)
        {
            feed.RunWithAlives(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(asked + 1, feed.Snapshots(Harness.Live).Count);
        feed.Accept(feed.LastSnapshot(Harness.Live));
        return feed;
    }

    /// <summary>The client disables live and its recovery completes meanwhile; live stays disabled.</summary>
    private static void LiveRecoveryCompletesWhileDisabled(Harness feed)
    {
        feed.Producers.SetProducerState(Harness.Live, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.SnapshotComplete(1, Harness.Live, feed.LastSnapshot(Harness.Live).RequestId);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Live));
        Assert.True(feed.Producers.IsProducerDown(Harness.Live), "disabled: nothing is told");
        feed.Advance(TimeSpan.FromSeconds(1));
    }

    private static void AssertLiveComesUp(Harness feed, StatusCause because)
    {
        Assert.Equal(StatusCause.EnabledAgain, feed.LastStatus(Harness.Live)!.Cause);
        // what it dropped while disabled is asked for once an alive says it is there, and completes
        feed.RunWithAlives(TimeSpan.FromSeconds(10));
        Assert.NotEqual(0, feed.Machine.InFlightRecovery(Harness.Live));
        feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        feed.RunWithAlives(TimeSpan.FromMinutes(15));
        Assert.False(feed.Producers.IsProducerDown(Harness.Live), "nothing is missing and nothing keeps it down");
        Assert.Equal(because, feed.LastStatus(Harness.Live)!.Cause);
        Assert.Equal(2, feed.StatusesOf(Harness.Live).Count(change => !change.Down));
    }

    /// <summary>The net's resets, each one taken and finished, until session 1 lags: the seconds of each from <paramref name="start"/>.</summary>
    private List<long> ResetUntilTheSessionLags(Harness feed, long start)
    {
        var resetAt = new List<long>();
        while (feed.Now() - start < (long)TimeSpan.FromMinutes(10).TotalMilliseconds)
        {
            int before = feed.Calls.Count;
            bool lagging = Stale(
                                feed,
                                1,
                                Old,
                                TimeSpan.FromMinutes(10),
                                () => feed.Calls.Count > before || feed.Machine.Lagging(1))
                            > 0
                        && feed.Machine.Lagging(1);
            if (lagging)
            {
                break;
            }

            var pre = feed.LastSnapshot(Harness.Pre);
            var live = feed.LastSnapshot(Harness.Live);
            feed.Accept(pre);
            feed.Accept(live);
            resetAt.Add((feed.Now() - start) / 1_000);
            feed.ResetDone();
            feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
            feed.Complete(feed.LastSnapshot(Harness.Live), 1);
        }

        return resetAt;
    }

    /// <summary>
    /// Second by second, session <paramref name="session"/> takes a live message of producer 1 that is <paramref name="age"/>
    /// old by that producer's clock, with both producers' alives every ten seconds of the clock, until <paramref name="until"/> holds.
    /// </summary>
    /// <returns>the seconds that took, or -1 when it did not hold within <paramref name="limit"/></returns>
    private long Stale(Harness feed, int session, TimeSpan age, TimeSpan limit, Func<bool> until)
        => Stale(feed, session, age, limit, until, false);

    /// <summary>
    /// As <see cref="Stale(Harness, int, TimeSpan, TimeSpan, Func{bool})"/>, but <paramref name="until"/> is
    /// looked at right after the message, before the second's tick: what the message itself did is
    /// all there is.
    /// </summary>
    private long StaleBeforeTheTick(Harness feed, int session, TimeSpan age, TimeSpan limit, Func<bool> until)
        => Stale(feed, session, age, limit, until, true);

    private long Stale(Harness feed, int session, TimeSpan age, TimeSpan limit, Func<bool> until, bool beforeTheTick)
        => Stale(feed, session, Harness.Pre, age, limit, until, beforeTheTick);

    /// <summary>As <see cref="Stale(Harness, int, TimeSpan, TimeSpan, Func{bool})"/>, with messages of <paramref name="producer"/>.</summary>
    private long StaleOf(Harness feed, int session, long producer, TimeSpan age, TimeSpan limit, Func<bool> until)
        => Stale(feed, session, producer, age, limit, until, false);

    private long Stale(
        Harness feed,
        int session,
        long producer,
        TimeSpan age,
        TimeSpan limit,
        Func<bool> until,
        bool beforeTheTick)
    {
        for (long second = 1; second <= limit.TotalSeconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (_alives && (feed.Clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond % 10 == 0)
            {
                AliveBoth(feed);
            }

            long now = feed.Now();
            long skew = producer == Harness.Pre ? _preSkew : _liveSkew;
            feed.Machine.Processed(
                session, producer, now - skew - (long)age.TotalMilliseconds, Stamp.Of(now), _requestId);
            if (beforeTheTick && until())
            {
                return second;
            }

            feed.Machine.Tick();
            if (until())
            {
                return second;
            }
        }

        return -1;
    }

    /// <summary>
    /// Second by second, session 1 takes a live message of producer 1 that is old by that producer's
    /// clock, as <see cref="Stale(Harness, int, TimeSpan, TimeSpan, Func{bool})"/> does, but one that moves its checkpoint to now, with the alives every ten seconds.
    /// </summary>
    private void TakeStaleWithCheckpoints(Harness feed, int seconds)
    {
        for (int second = 1; second <= seconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                AliveBoth(feed);
            }

            long now = feed.Now();
            feed.Machine.Processed(1, Harness.Pre, now - (long)Old.TotalMilliseconds, now, Stamp.Of(now), 0);
            feed.Machine.Tick();
        }
    }

    /// <summary>The clock moves, with the alives of both producers every ten seconds and nothing taken by the session.</summary>
    private void Quiet(Harness feed, int seconds)
    {
        for (int second = 1; second <= seconds; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((feed.Clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond % 10 == 0)
            {
                AliveBoth(feed);
            }

            feed.Machine.Tick();
        }
    }

    /// <summary>
    /// As <see cref="Stale(Harness, int, TimeSpan, TimeSpan, Func{bool})"/> with producer 1's messages <see cref="Old"/>,
    /// for five minutes at most, while the session takes producer 2's alives on time, unsubscribed, and every other
    /// session both producers' alives so: no lane but the stale one is quiet, so none keeps a late start, and no
    /// other checkpoint moves.
    /// </summary>
    private long StaleWhileLiveFlows(Harness feed, int session, Func<bool> until)
    {
        for (long second = 1; second <= 300; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((feed.Clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond % 10 == 0)
            {
                AliveBoth(feed);
            }

            long now = feed.Now();
            feed.Machine.Processed(session, Harness.Pre, now - (long)Old.TotalMilliseconds, Stamp.Of(now), 0);
            feed.Machine.SessionAlive(session, Harness.Live, now, Stamp.Of(now), false);
            foreach (int other in feed.Sessions)
            {
                if (other != session)
                {
                    feed.Machine.SessionAlive(other, Harness.Pre, now, Stamp.Of(now), false);
                    feed.Machine.SessionAlive(other, Harness.Live, now, Stamp.Of(now), false);
                }
            }

            feed.Machine.Tick();
            if (until())
            {
                return second;
            }
        }

        return 0;
    }

    /// <summary>
    /// As <see cref="Stale(Harness, int, TimeSpan, TimeSpan, Func{bool})"/>, but the session spends every second on a message of the replay of <paramref name="replayOf"/>, and the
    /// live messages it takes from the 131st second on were generated when the replay began, and queued behind it: stale
    /// for the net, and not genuinely late, as the replay excuses their wait.
    /// </summary>
    private long StaleByReplay(Harness feed, int session, long replayOf, Func<bool> until)
    {
        for (long second = 1; second <= 300; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if ((feed.Clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond % 10 == 0)
            {
                AliveBoth(feed);
            }

            long now = feed.Now();
            Stamp taken = Stamp.Of(now);
            long generated = now - (long)TimeSpan.FromHours(1).TotalMilliseconds;
            feed.Machine.Processed(
                session,
                Harness.Pre,
                generated,
                generated,
                taken,
                RecoveryMachine.NewestQueue,
                replayOf,
                taken.Mono + 1_000);
            if (second > 130)
            {
                // generated while the replay began, and queued behind it
                feed.Machine.Processed(session, Harness.Pre, now - 130_000, Stamp.Of(now), 0);
            }

            feed.Machine.Tick();
            if (until())
            {
                return second;
            }
        }

        return -1;
    }

    /// <summary>One session of every producer, both up, with no delay gap: see <see cref="NoDelayGap"/>.</summary>
    private static Harness UpWithNoDelayGap()
    {
        var feed = new Harness(Harness.Settings(NoDelayGap));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        return feed;
    }

    /// <summary>The design's numbers, but ten minutes before the net tries again after a reset it did not make.</summary>
    private static Harness WithSlowBackoff()
        => new(Harness.Settings() with { FirstResetBackoff = TimeSpan.FromMinutes(10) });

    private void AliveBoth(Harness feed)
    {
        long now = feed.Now();
        feed.Machine.Alive(Harness.Pre, now - _preSkew, Stamp.Of(now), true);
        if (_liveAlives)
        {
            feed.Machine.Alive(Harness.Live, now - _liveSkew, Stamp.Of(now), true);
        }
    }
}
