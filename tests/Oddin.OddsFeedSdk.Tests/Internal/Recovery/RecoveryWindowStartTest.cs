using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The window's start a recovery asks from no earlier than, as the alives of the last minute show the
/// producer's clock: one alive stamped wrong moves it neither past the producer's clock nor ahead of what
/// the producer sent. The alives go through the alive channel's mark and clock offsets and then the machine,
/// as on the alive channel; the stateful recovery window is an hour.
/// </summary>
public class RecoveryWindowStartTest
{
    /// <summary>How far past the window's start a recovery clamped to it asks from.</summary>
    private const long Edge = 60_000;

    private const int AliveCapacity = 1000;
    private const long AliveMaxBytes = 1L << 20;
    private const int MaxMessageSize = 1 << 20;

    private readonly Harness delayed = new(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(90)), false, 60);
    private readonly SessionQueue _delayedQueue = new(AliveCapacity, AliveMaxBytes, breaks: false);
    private readonly AliveDispatcher _delayedAlives;

    private readonly Harness feed = new(Harness.Settings(), false, 60);
    private readonly SessionQueue _feedQueue = new(AliveCapacity, AliveMaxBytes, breaks: false);
    private readonly AliveDispatcher _feedAlives;

    public RecoveryWindowStartTest()
    {
        _delayedAlives = Dispatcher(
            _delayedQueue,
            delayed.FeedClock,
            delayed.Producers,
            (producer, generatedAt, markAt, received, subscribed, changes) =>
                delayed.Machine.Alive(producer, generatedAt, markAt, received, subscribed));
        _feedAlives = Dispatcher(
            _feedQueue,
            feed.FeedClock,
            feed.Producers,
            (producer, generatedAt, markAt, received, subscribed, changes) =>
                feed.Machine.Alive(producer, generatedAt, markAt, received, subscribed));
    }

    private static AliveDispatcher Dispatcher(
        SessionQueue queue,
        FeedClock clock,
        ProducersType producers,
        Action<long, long, long, Stamp, bool, long> receive)
        => new(
            queue,
            MaxMessageSize,
            new ClockOffsets(producers.IsKnown),
            new DelegateAliveFacts(receive),
            clock);

    private static void Deliver(
        FeedClock clock,
        Func<long> stateChanges,
        SessionQueue queue,
        AliveDispatcher dispatcher,
        long stamp)
    {
        Enqueue(clock, stateChanges, queue, stamp);
        Assert.True(queue.TryTake(out RawDelivery taken));
        dispatcher.Handle(taken);
    }

    private static void Enqueue(FeedClock clock, Func<long> stateChanges, SessionQueue queue, long stamp)
    {
        Stamp received = clock.Stamp();
        byte[] body = Encoding.UTF8.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"<alive product=\"1\" timestamp=\"{stamp}\" subscribed=\"1\"/>"));
        var delivery = new RawDelivery(
            body,
            body.Length,
            "-.-.-.alive.-.-.-.-",
            null,
            0,
            0,
            received,
            null,
            stateChanges());
        Assert.Equal(Offer.Queued, queue.Offer(delivery));
    }

    private static void Deliver(Harness feed, SessionQueue queue, AliveDispatcher dispatcher, long stamp)
        => Deliver(feed.FeedClock, feed.Producers.StateChanges, queue, dispatcher, stamp);

    private static (SessionQueue Queue, AliveDispatcher Dispatcher) NewAlive(Harness feed)
    {
        var queue = new SessionQueue(AliveCapacity, AliveMaxBytes, breaks: false);
        AliveDispatcher dispatcher = Dispatcher(
            queue,
            feed.FeedClock,
            feed.Producers,
            (producer, generatedAt, markAt, received, subscribed, changes) =>
                feed.Machine.Alive(producer, generatedAt, markAt, received, subscribed));
        return (queue, dispatcher);
    }

    /// <summary>
    /// The first recovery's gap is ninety minutes old, from the initial snapshot interval, and the window an hour. One
    /// alive was thirty seconds in transit, and the next is on time: the earliest clock of the minute reads thirty
    /// seconds early, and the recovery still asks from inside the API's window by the producer's true clock - the
    /// window's start and the edge's minute by the earliest clock, half a minute past the true window's start.
    /// </summary>
    [Fact]
    public void AnAliveDelayedInTransitMovesAnOldGapsRecoveryBeforeTheApisWindowNot()
    {
        long late = 30_000;
        delayed.Open(1, MessageInterest.AllMessages);
        delayed.Machine.Start();
        Deliver(delayed, _delayedQueue, _delayedAlives, delayed.Now() - late);
        delayed.Advance(TimeSpan.FromSeconds(10));
        Deliver(delayed, _delayedQueue, _delayedAlives, delayed.Now());
        delayed.Machine.ConnectionUp();

        var after = delayed.LastSnapshot(Harness.Pre).After!.Value;
        long windowStart = delayed.Now() - 3_600_000;
        Assert.True(after > DateTimeOffset.FromUnixTimeMilliseconds(windowStart), "inside the API's window by the true clock");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(windowStart - late + Edge), after);
    }

    /// <summary>
    /// A window of a minute and producers on time: the edge's margin is a quarter of the window, fifteen seconds, not
    /// the whole minute. The session's queue is lost with its checkpoint ten seconds old, and the recovery asks from
    /// there, not from the producer's now, where a margin of a minute would put the window's start.
    /// </summary>
    [Fact]
    public void AGapTenSecondsOldInAWindowOfAMinuteIsAskedForWhole()
    {
        var shortWindow = new Harness(Harness.Settings(), false, 1);
        shortWindow.Open(1, MessageInterest.AllMessages);
        shortWindow.Start();
        shortWindow.BothUp(1);
        long checkpoint = shortWindow.Machine.Checkpoint(1, Harness.Pre);
        shortWindow.Advance(TimeSpan.FromSeconds(10));
        shortWindow.Alive(Harness.Pre);
        shortWindow.Alive(Harness.Live);
        Assert.Equal(10_000, shortWindow.Now() - checkpoint);

        int before = shortWindow.Snapshots(Harness.Pre).Count;
        // session 1 has handled an alive it took just now, which moves no checkpoint: nothing it took before its
        // snapshot complete is still on its way to the machine, so the loss starts where the completion moved it
        shortWindow.Machine.SessionAlive(1, Harness.Pre, shortWindow.Now(), Stamp.Of(shortWindow.Now()), false);
        shortWindow.Machine.ChannelLost(1);
        shortWindow.Machine.ChannelReopened(1);

        Assert.Equal(before + 1, shortWindow.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), shortWindow.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// A window of a minute and producers on time: the session's queue is lost with its checkpoint fifty seconds old,
    /// inside the window but within the edge's margin of its start. The recovery asks from there, all of which the API
    /// still holds, not from the window's start and the margin, which would skip five seconds of it.
    /// </summary>
    [Fact]
    public void AGapInsideTheWindowButWithinTheEdgesMarginOfItsStartIsAskedForWhole()
    {
        var shortWindow = new Harness(Harness.Settings(), false, 1);
        shortWindow.Open(1, MessageInterest.AllMessages);
        shortWindow.Start();
        shortWindow.BothUp(1);
        long checkpoint = shortWindow.Machine.Checkpoint(1, Harness.Pre);
        for (int i = 0; i < 5; i++)
        {
            shortWindow.Advance(TimeSpan.FromSeconds(10));
            shortWindow.Alive(Harness.Pre);
            shortWindow.Alive(Harness.Live);
        }

        Assert.Equal(50_000, shortWindow.Now() - checkpoint);

        int before = shortWindow.Snapshots(Harness.Pre).Count;
        // session 1 has handled an alive it took just now, which moves no checkpoint: nothing it took before its
        // snapshot complete is still on its way to the machine, so the loss starts where the completion moved it
        shortWindow.Machine.SessionAlive(1, Harness.Pre, shortWindow.Now(), Stamp.Of(shortWindow.Now()), false);
        shortWindow.Machine.ChannelLost(1);
        shortWindow.Machine.ChannelReopened(1);

        Assert.Equal(before + 1, shortWindow.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), shortWindow.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// A window of four minutes: a quarter of it is the edge's whole minute. The first recovery's gap is ten minutes
    /// old, from the initial snapshot interval, and it asks from a minute past the window's start.
    /// </summary>
    [Fact]
    public void AWindowOfFourMinutesHasAnEdgeOfAMinute()
    {
        var fourMinutes = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(10)), false, 4);
        fourMinutes.Open(1, MessageInterest.AllMessages);
        fourMinutes.Start();
        fourMinutes.Alive(Harness.Pre);

        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(fourMinutes.Now() - 240_000 + 60_000),
            fourMinutes.LastSnapshot(Harness.Pre).After);
        Assert.Equal(15_000, RecoveryMachine.Edge(60_000));
        Assert.Equal(60_000, RecoveryMachine.Edge(300_000));
    }

    /// <summary>
    /// The producer is on time, and its alive stamped two hours ahead comes while the session's queue is lost. The
    /// recovery asks from where the session's gap began, not from an hour past the producer's clock, where the window
    /// would start if that alive alone told the clock.
    /// </summary>
    [Fact]
    public void AnAliveStampedAheadOfAProducerOnTimeMovesTheRecoveryPastNothing()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Deliver(feed, _feedQueue, _feedAlives, feed.Now());
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        for (int i = 0; i < 3; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            Deliver(feed, _feedQueue, _feedAlives, feed.Now());
            feed.Machine.Processed(1, Harness.Pre, feed.Now(), feed.FeedClock.Stamp(), 0);
        }

        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.Equal(feed.Now(), checkpoint);

        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ChannelLost(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, _feedQueue, _feedAlives, feed.Now() + 2 * 3_600_000);
        Assert.Equal(before, feed.Snapshots(Harness.Pre).Count);
        feed.Machine.ChannelReopened(1);

        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.TimestampForRecovery(Harness.Pre));
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(2, Harness.Pre));
    }

    /// <summary>
    /// The producer's clock is steadily two hours behind the SDK's, and after its alives stamped so comes one stamped
    /// at the SDK's clock while the session's queue is lost. The recovery asks from where the session's gap began, by
    /// the producer's clock, not from an hour past it.
    /// </summary>
    [Fact]
    public void AnAliveStampedAtTheSdksClockOfAProducerBehindMovesTheRecoveryPastNothing()
    {
        long behind = 2 * 3_600_000;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Deliver(feed, _feedQueue, _feedAlives, feed.Now() - behind);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, _feedQueue, _feedAlives, feed.Now() - behind);
        feed.Machine.Processed(1, Harness.Pre, feed.Now() - behind, feed.FeedClock.Stamp(), 0);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        Assert.Equal(feed.Now() - behind, checkpoint);

        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ChannelLost(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, _feedQueue, _feedAlives, feed.Now());
        Assert.Equal(before, feed.Snapshots(Harness.Pre).Count);
        feed.Machine.ChannelReopened(1);

        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.LastSnapshot(Harness.Pre).After);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.TimestampForRecovery(Harness.Pre));
        feed.Open(2, MessageInterest.AllMessages);
        Assert.Equal(checkpoint, feed.Machine.Checkpoint(2, Harness.Pre));
    }

    /// <summary>
    /// The first recovery's gap is sixty minutes and twenty-five seconds old - the initial snapshot interval counted
    /// back from the producer's clock as the first alive shows it - the window an hour, and that alive was forty
    /// seconds in transit: the gap is inside the window by the earliest clock, which reads forty seconds early, fifteen
    /// seconds past its start, and outside the API's window by the producer's true clock. The first request asks from
    /// it as it is, and the API refuses it. Its reissue five seconds on counts the window back from the latest clock
    /// of the minute, the producer's true one, while the late alive is still among those of the minute: it asks from
    /// the window's start and the edge's minute, inside the API's window, and completes. The completion goes back to
    /// the earliest clock: the next recovery, after an alive stamped two hours ahead, asks from where its gap began.
    /// </summary>
    [Fact]
    public void AGapInsideTheWindowByTheEarliestClockIsAskedAgainAfterARefusalFromTheEdgeByTheLatestClock()
    {
        var feed = new Harness(
            Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(59).Add(TimeSpan.FromSeconds(35))), false, 60);
        var (queue, alives) = NewAlive(feed);
        long late = 40_000;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        Deliver(feed, queue, alives, feed.Now() - late);
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, queue, alives, feed.Now());
        feed.Machine.ConnectionUp();

        var first = feed.LastSnapshot(Harness.Pre);
        var gapStart = first.After!.Value;
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - (3_600_000 + 25_000)),
            gapStart);

        feed.Refuse(first);
        feed.Advance(TimeSpan.FromSeconds(5));
        Deliver(feed, queue, alives, feed.Now());
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        long windowStart = feed.Now() - 3_600_000;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(windowStart + Edge), again.After);
        Assert.True(again.After!.Value > DateTimeOffset.FromUnixTimeMilliseconds(windowStart));
        feed.Complete(again, 1);
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));

        // the late alive is still among those of the minute. Session 1 has handled an alive it took a moment after
        // the completion, which moves no checkpoint: the loss starts where the completion moved it
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        feed.Machine.SessionAlive(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), false);
        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ChannelLost(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, queue, alives, feed.Now() + 2 * 3_600_000);
        feed.Machine.ChannelReopened(1);
        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// The producer is on time, but its second alive is stamped forty seconds ahead, and the first recovery's gap is
    /// fifty-nine minutes and forty-five seconds old, inside the API's window by fifteen seconds. The first request
    /// counts the window back from the earliest clock of the minute, the producer's true one, and asks from where the
    /// gap began, not from the edge past a window's start forty seconds late. Refused, its reissue counts back from the
    /// latest clock, which the alive stamped ahead reads late: that is the cost of a reissue after a refusal.
    /// </summary>
    [Fact]
    public void AnAliveStampedAheadMovesNoFirstRequestPastWhereItsGapBegan()
    {
        var feed = new Harness(
            Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(59).Add(TimeSpan.FromSeconds(35))), false, 60);
        var (queue, alives) = NewAlive(feed);
        long ahead = 40_000;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        Deliver(feed, queue, alives, feed.Now());
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, queue, alives, feed.Now() + ahead);
        feed.Machine.ConnectionUp();

        var first = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - (59 * 60_000 + 45_000)),
            first.After);

        feed.Refuse(first);
        feed.Advance(TimeSpan.FromSeconds(5));
        Deliver(feed, queue, alives, feed.Now());
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() + ahead - 3_600_000 + Edge),
            again.After);
    }

    /// <summary>
    /// The first recovery's gap is ninety minutes old, the window an hour, the producer on time, and one alive of the
    /// minute is stamped two hours ahead. The first request asks from the window's start by the earliest clock and the
    /// edge's minute. Refused, its reissue counts the window back from the latest clock, which that alive reads two hours
    /// ahead: bounded to the edge's minute past the earliest, it asks from two edge minutes past the window's start
    /// by the producer's clock, inside the API's window and before the producer's now, not from an hour in its future.
    /// </summary>
    [Fact]
    public void AReissueAfterARefusalWithAnAliveStampedTwoHoursAheadAsksFromNoLaterThanTheEarliestClocksEdge()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(90)), false, 60);
        var (queue, alives) = NewAlive(feed);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        Deliver(feed, queue, alives, feed.Now());
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, queue, alives, feed.Now() + 2 * 3_600_000);
        feed.Machine.ConnectionUp();

        var first = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge), first.After);

        feed.Refuse(first);
        feed.Advance(TimeSpan.FromSeconds(5));
        Deliver(feed, queue, alives, feed.Now());
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + 2 * Edge), again.After);
        Assert.True(again.After!.Value < DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()));
    }

    /// <summary>
    /// As above, with the alive of the minute stamped near the end of time, which the latest clock reads as the largest
    /// long: the reissue asks from the same start, not from the end of time.
    /// </summary>
    [Fact]
    public void AReissueAfterARefusalWithAnAliveStampedNearTheEndOfTimeAsksFromNoLaterThanTheEarliestClocksEdge()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(90)), false, 60);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        feed.Alive(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Machine.Alive(Harness.Pre, long.MaxValue - 1_000, feed.Now(), feed.FeedClock.Stamp(), true);
        feed.Machine.ConnectionUp();

        var first = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge), first.After);

        feed.Refuse(first);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);
        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + 2 * Edge), again.After);
    }

    /// <summary>
    /// The first recovery's gap is ninety minutes old and the window an hour. After the first request is refused, an
    /// alive on time comes before the wait for the next one is over, and after it one thirty seconds in transit, the
    /// last before the reissue. The reissue counts the window back from the latest clock of the minute, which the alive
    /// before the last one shows, not from the last alive's.
    /// </summary>
    [Fact]
    public void AReissueAfterARefusalCountsBackFromTheLatestClockThoughTheLastAliveWasDelayed()
    {
        delayed.Open(1, MessageInterest.AllMessages);
        delayed.Machine.Start();
        Deliver(delayed, _delayedQueue, _delayedAlives, delayed.Now());
        delayed.Machine.ConnectionUp();
        var first = delayed.LastSnapshot(Harness.Pre);

        delayed.Refuse(first);
        delayed.Advance(TimeSpan.FromSeconds(3));
        Deliver(delayed, _delayedQueue, _delayedAlives, delayed.Now());
        delayed.Advance(TimeSpan.FromSeconds(1));
        Deliver(delayed, _delayedQueue, _delayedAlives, delayed.Now() - 30_000);
        Assert.Single(delayed.Snapshots(Harness.Pre));

        delayed.Advance(TimeSpan.FromSeconds(1));
        var again = delayed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(delayed.Now() - 3_600_000 + Edge), again.After);
    }

    /// <summary>
    /// The API took the request and nothing came until its deadline, with alives stamped two hours ahead among those on
    /// time: a timeout is no refusal, so the reissue still counts the window back from the earliest clock of the minute,
    /// and skips nothing for the alives stamped ahead.
    /// </summary>
    [Fact]
    public void AReissueAfterATimeoutStillCountsBackFromTheEarliestClock()
    {
        delayed.Open(1, MessageInterest.AllMessages);
        delayed.Machine.Start();
        Deliver(delayed, _delayedQueue, _delayedAlives, delayed.Now());
        delayed.Machine.ConnectionUp();
        var first = delayed.LastSnapshot(Harness.Pre);
        delayed.Accept(first);

        for (int i = 0; i < 40 && delayed.Snapshots(Harness.Pre).Count == 1; i++)
        {
            Deliver(delayed, _delayedQueue, _delayedAlives, delayed.Now() + 2 * 3_600_000);
            Deliver(delayed, _delayedQueue, _delayedAlives, delayed.Now());
            delayed.Advance(TimeSpan.FromSeconds(10));
        }

        var again = delayed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.False(delayed.Machine.Refused(Harness.Pre));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(delayed.Now() - 3_600_000 + Edge), again.After);
    }

    /// <summary>
    /// A window of a minute, whose edge is fifteen seconds: the gap is ninety minutes old, the producer on time, and one
    /// alive of the minute is stamped two hours ahead. The reissue after a refusal counts the window back from no later
    /// than those fifteen seconds past the earliest clock, and asks from thirty seconds before the producer's now, not
    /// from its future, where a bound of a whole minute would put it.
    /// </summary>
    [Fact]
    public void AReissueAfterARefusalInAWindowOfAMinuteCountsBackFromNoLaterThanItsOwnEdge()
    {
        var shortWindow = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(90)), false, 1);
        var (queue, alives) = NewAlive(shortWindow);
        shortWindow.Open(1, MessageInterest.AllMessages);
        shortWindow.Machine.Start();
        Deliver(shortWindow, queue, alives, shortWindow.Now());
        shortWindow.Advance(TimeSpan.FromSeconds(10));
        Deliver(shortWindow, queue, alives, shortWindow.Now() + 2 * 3_600_000);
        shortWindow.Machine.ConnectionUp();
        var first = shortWindow.LastSnapshot(Harness.Pre);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(shortWindow.Now() - 45_000), first.After);

        shortWindow.Refuse(first);
        shortWindow.Advance(TimeSpan.FromSeconds(5));
        var again = shortWindow.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, again.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(shortWindow.Now() - 30_000), again.After);
    }

    /// <summary>
    /// The producer's only alive is stamped at the end of time, and the connection comes up fifty seconds after it: its
    /// clock, read forward by those, is later than a long can say, for the earliest clock of the minute as for the
    /// latest. The request goes out from the last moment there is, not from a wrapped one no date can hold, which would
    /// leave a recovery in flight that was never asked for.
    /// </summary>
    [Fact]
    public void AnOnlyAliveStampedAtTheEndOfTimeStillGetsItsRequestOutLater()
    {
        var late = new Harness(
            Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(90)) with { MaxInactivity = TimeSpan.FromSeconds(60) },
            false,
            1);
        late.Open(1, MessageInterest.AllMessages);
        late.Machine.Start();
        late.Machine.Alive(Harness.Pre, long.MaxValue - 1, late.Now(), late.FeedClock.Stamp(), true);
        late.Advance(TimeSpan.FromSeconds(50));
        late.Machine.ConnectionUp();

        var asked = late.LastSnapshot(Harness.Pre);
        Assert.Equal(asked.RequestId, late.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(), asked.After!.Value.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// Two sessions and a window of an hour: session 2's channel is lost and stays so for an hour, its gap is older than
    /// the window when it is back; session 1's channel is lost forty seconds after it, a gap that began inside the
    /// window by twenty seconds, inside the edge's minute past its start. The recovery covers both gaps and asks from
    /// where session 1's began: the edge's minute past the window's start, where a gap older than the window alone is
    /// asked from, lies forty seconds past it, which the API still holds and session 1 never had.
    /// </summary>
    [Fact]
    public void AGapInsideTheWindowKeepsItsStartBesideAGapOlderThanTheWindow()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        var bound = new HashSet<int> { 1, 2 };
        // a second at a time, the producers' alives on the alive channel and in the queues that are bound
        void Second()
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            if (feed.Now() % 10_000 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
                foreach (int session in bound)
                {
                    feed.SessionAlive(session, Harness.Pre);
                    feed.SessionAlive(session, Harness.Live);
                }
            }
        }

        for (int i = 0; i < 10; i++)
        {
            Second();
        }

        long older = feed.Machine.Checkpoint(2, Harness.Pre);
        feed.Machine.ChannelLost(2);
        bound.Remove(2);
        for (int i = 0; i < 40; i++)
        {
            Second();
        }

        long inside = feed.Machine.Checkpoint(1, Harness.Pre);
        feed.Machine.ChannelLost(1);
        bound.Remove(1);
        Assert.True(inside - older >= 30_000);
        long reopened = inside + 3_600_000 - 20_000;
        while (feed.Now() < reopened)
        {
            Second();
        }

        int before = feed.Snapshots(Harness.Pre).Count;
        feed.Machine.ChannelReopened(1);
        feed.Machine.ChannelReopened(2);

        long windowStart = feed.Now() - 3_600_000;
        Assert.Equal(before + 1, feed.Snapshots(Harness.Pre).Count);
        Assert.True(older < windowStart);
        Assert.InRange(inside, windowStart, windowStart + Edge - 1);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(inside), feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// The producer is steadily sixty minutes and ten seconds ahead of the SDK, the window an hour, and one alive was
    /// thirty seconds in transit: the window's start by the earliest clock lies before the SDK's clock, the edge's
    /// minute past it after. The recovery asks from the window's start and the edge's minute, after the SDK's clock,
    /// not from the SDK's clock, which is ten seconds before the API's window.
    /// </summary>
    [Fact]
    public void AProducerAheadByLittleMoreThanItsWindowIsAskedFromTheEdgesMarginPastTheSdksClock()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(10)), false, 60);
        var (queue, alives) = NewAlive(feed);
        long ahead = 3_600_000 + 10_000;
        long late = 30_000;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Machine.Start();
        Deliver(feed, queue, alives, feed.Now() + ahead - late);
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, queue, alives, feed.Now() + ahead);
        feed.Machine.ConnectionUp();

        var after = feed.LastSnapshot(Harness.Pre).After!.Value;
        long apiWindowStart = feed.Now() + ahead - 3_600_000;
        Assert.True(after > DateTimeOffset.FromUnixTimeMilliseconds(apiWindowStart));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(apiWindowStart - late + Edge), after);
    }

    /// <summary>
    /// The high priority session's queue is lost with its checkpoint an hour and a half old, and the recovery is
    /// clamped to the window: it asks from the window's start and the edge's minute, but the low priority session,
    /// which sees no snapshot complete and took a message just before, may still hold what it sent from the window's
    /// start itself. The machine counts the recovery's messages from there, as it did before the margin - the start
    /// the safety net reads too - and so does the resume point.
    /// </summary>
    [Fact]
    public void WhatTheMachineCountsAClampedRecoverysMessagesFromIsTheWindowsStartWithoutTheEdgesMargin()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        for (int i = 0; i < 540; i++)
        {
            split.Advance(TimeSpan.FromSeconds(10));
            split.Alive(Harness.Pre);
            split.Alive(Harness.Live);
        }

        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        // session 1 has handled an alive it took just now, which moves no checkpoint: nothing it took before its
        // snapshot complete is still on its way to the machine, so the loss starts where the completion moved it
        split.Machine.SessionAlive(1, Harness.Pre, split.Now(), Stamp.Of(split.Now()), false);

        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        long windowStart = split.Now() - 3_600_000;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(windowStart + Edge), split.LastSnapshot(Harness.Pre).After);
        split.Complete(split.LastSnapshot(Harness.Pre), 1);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(windowStart), split.TimestampForRecovery(Harness.Pre));
    }

    /// <summary>
    /// As above, with one alive of the minute forty seconds in transit and the first request refused. Its reissue asks
    /// from the edge by the latest clock, but its messages are counted from the window's start by the earliest: what the
    /// low priority session may hold, and the resume point, move past nothing for the refusal.
    /// </summary>
    [Fact]
    public void WhatTheMachineCountsAReissuesMessagesFromIsTheWindowsStartByTheEarliestClock()
    {
        long late = 40_000;
        var split = new Harness(Harness.Settings(), false, 60);
        ClampedRecoveryLowPriorityMayHold(split);
        split.Machine.Alive(Harness.Pre, split.Now() - late, split.Now() - late, split.FeedClock.Stamp(), true);

        split.Refuse(split.LastSnapshot(Harness.Pre));
        split.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        var again = split.LastSnapshot(Harness.Pre);
        long windowStart = split.Now() - 3_600_000;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(windowStart + Edge), again.After);
        split.Complete(again, 1);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(windowStart - late), split.TimestampForRecovery(Harness.Pre));
    }

    /// <summary>
    /// A high priority session 1 and a low priority session 2, which sees no snapshot complete, and a window of an
    /// hour. Session 1's queue is lost with its checkpoint an hour and a half old, after it handled an alive it took
    /// just then, and the recovery of prematch, clamped to the window, asks from the window's start and the edge's
    /// minute; session 2 took a message just before, so the recovery's messages may reach it. Returns that recovery,
    /// asked for and not completed.
    /// </summary>
    private static IOutbox.Call.Snapshot ClampedRecoveryLowPriorityMayHold(Harness split)
    {
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        for (int i = 0; i < 540; i++)
        {
            split.Advance(TimeSpan.FromSeconds(10));
            split.Alive(Harness.Pre);
            split.Alive(Harness.Live);
        }

        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        // session 1 has handled an alive it took just now, which moves no checkpoint: nothing it took before its
        // snapshot complete is still on its way to the machine, so the loss starts where the completion moved it
        split.Machine.SessionAlive(1, Harness.Pre, split.Now(), Stamp.Of(split.Now()), false);
        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        var clamped = split.LastSnapshot(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Now() - 3_600_000 + Edge),
            clamped.After);
        return clamped;
    }

    /// <summary>
    /// As above, with session 1 late after its queue was lost, then on time again, while the recovery is in flight:
    /// the lane keeps its late start beside the gap, which the recovery covers.
    /// </summary>
    [Fact]
    public void ALaneOnTimeAgainWhileAClampedRecoveryItsGapIsCoveredByIsInFlightAsksAgainFromWhereItAsked()
    {
        var clamped = ClampedRecoveryTwoSessionsAwait();
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(30));
        // session 1 late
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(2));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromMilliseconds(10));
        // the lateness waits for the end of the recovery
        Assert.NotNull(feed.Machine.LateFrom(1, Harness.Pre));
        // still in flight
        Assert.Equal(clamped.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Advance(TimeSpan.FromSeconds(25));
        // given up at the silence
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the given-up recovery asked, not from the edge thirty-two seconds on
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As above, with session 2 taking nothing for half a minute after the clamped recovery completed, while it may
    /// still hold what the recovery sent, and then a message on time, as session 1 does: a queue length limit may have
    /// dropped what the lane held meanwhile, the clamped recovery's messages with it. The delay recovery asks from
    /// where the clamped one asked, still inside the window, not from the window's start and the edge's minute as they
    /// are then, which would skip the first half minute of what the clamped one sent.
    /// </summary>
    [Fact]
    public void ALaneLateWhileItMayHoldARecoveryClampedToTheWindowAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        for (int i = 0; i < 3; i++)
        {
            TenSeconds(split);
        }

        var late = split.Machine.LateFrom(2, Harness.Pre);
        // session 2 late from where the clamped recovery's messages began
        Assert.NotNull(late);
        Assert.True(late.Value < clamped.After!.Value.ToUnixTimeMilliseconds());

        split.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        split.Advance(TimeSpan.FromMilliseconds(10));

        var again = split.LastSnapshot(Harness.Pre);
        // the delay recovery
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the recovery session 2 may have held asked
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As above, but session 2 is not quiet when its first late delivery comes, forty-five seconds after the
    /// completion, stamped past what the completion owes it: that delivery is the first evidence of its lateness, and
    /// it also settles what the recovery sent. The delay recovery still asks from where the
    /// clamped one asked, not from the window's start and the edge's minute as they are then, which would skip the first
    /// forty-five seconds of what the clamped one sent.
    /// </summary>
    [Fact]
    public void AFirstLateDeliveryPastWhatARecoveryClampedToTheWindowOwedStillAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        SessionTwoTakesOnTimeEveryFifteenSeconds(split);

        // stamped 23 s ago, past the 20 s the completion owes
        split.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(23));
        var late = split.Machine.LateFrom(2, Harness.Pre);
        // session 2 late from where the clamped recovery's messages began
        Assert.NotNull(late);
        Assert.True(late.Value < clamped.After!.Value.ToUnixTimeMilliseconds());
        OnTimeAgainAndAskedAgain(split, clamped);
    }

    /// <summary>As above, with the first late sample of session 2 an alive its queue delivered, which the producer sent.</summary>
    [Fact]
    public void AFirstLateAliveOfTheSessionPastWhatARecoveryClampedToTheWindowOwedStillAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        SessionTwoTakesOnTimeEveryFifteenSeconds(split);

        long stamped = split.Now() - (long)TimeSpan.FromSeconds(23).TotalMilliseconds;
        split.Machine.SessionAlive(2, Harness.Pre, stamped, Stamp.Of(split.Now()), true);
        var late = split.Machine.LateFrom(2, Harness.Pre);
        // session 2 late from where the clamped recovery's messages began
        Assert.NotNull(late);
        Assert.True(late.Value < clamped.After!.Value.ToUnixTimeMilliseconds());
        OnTimeAgainAndAskedAgain(split, clamped);
    }

    /// <summary>
    /// As above, with session 2's queue lost while it is late, after a delivery past what the completion owes it: that
    /// delivery settles what the recovery sent, so the lane may hold none of it any more, but the late start it
    /// began keeps where the recovery asked from. The recovery after the loss asks from there, not from the window's
    /// start and the edge's minute as they are then.
    /// </summary>
    [Fact]
    public void AQueueLostWhileALaneIsLateAfterARecoveryClampedToTheWindowAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        SessionTwoTakesOnTimeEveryFifteenSeconds(split);
        // stamped 23 s ago, past the 20 s the completion owes
        split.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(23));
        var late = split.Machine.LateFrom(2, Harness.Pre);
        // session 2 late from where the clamped recovery's messages began
        Assert.NotNull(late);
        Assert.True(late.Value < clamped.After!.Value.ToUnixTimeMilliseconds());

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        var again = split.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the recovery session 2 may have held asked
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// Session 2 takes a message of the clamped recovery a long time after the recovery completed, which the machine
    /// handles late, behind messages session 2 took after it: the lane has taken what the completion owed it, and the
    /// message owes it the recovery again. A queue lost then asks for the recovery again from where it asked, not
    /// from where its messages began before the clamp, which has left the window.
    /// </summary>
    [Fact]
    public void AMessageOfARecoveryClampedToTheWindowHandledLateOwesItFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        Stamp taken = split.FeedClock.Stamp();
        SessionTwoTakesOnTimeEveryFifteenSeconds(split);
        // past what the completion owes: the lane holds none of it any more
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);

        split.Machine.Processed(2, Harness.Pre, split.Now(), taken, clamped.RequestId);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        var again = split.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the recovery it may hold again asked
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// Session 2 takes a message every fifteen seconds after the completion, on time and stamped before the twenty
    /// seconds the completion owes it, so its lane is never quiet; the last comes thirty seconds after the completion,
    /// and the clock stands fifteen seconds past it.
    /// </summary>
    private static void SessionTwoTakesOnTimeEveryFifteenSeconds(Harness split)
    {
        TenSeconds(split);
        split.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(5));
        TenSeconds(split);
        split.Advance(TimeSpan.FromSeconds(5));
        split.LiveMessage(2, Harness.Pre, TimeSpan.FromSeconds(15));
        TenSeconds(split);
        split.Advance(TimeSpan.FromSeconds(5));
    }

    private static void OnTimeAgainAndAskedAgain(Harness split, IOutbox.Call.Snapshot clamped)
    {
        split.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        split.Advance(TimeSpan.FromMilliseconds(10));

        var again = split.LastSnapshot(Harness.Pre);
        // the delay recovery
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the recovery session 2 may have held asked
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>Ten seconds of alives on time.</summary>
    private static void TenSeconds(Harness feed)
    {
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
    }

    /// <summary>
    /// The recovery clamped to the window completes on session 1's marker, and session 2 discards its messages ten
    /// seconds later. The recovery that asks for them again asks from where the discarded one asked, still inside the
    /// window, not from the window's start and the edge's minute as they are ten seconds later, which would skip the
    /// first ten seconds of what the discarded one sent.
    /// </summary>
    [Fact]
    public void ADiscardedRecoveryClampedToTheWindowIsAskedAgainFromWhereItAskedNotFromTheLaterEdge()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        TenSeconds(split);

        split.Machine.RecoveryDiscarded(2, Harness.Pre, clamped.RequestId);

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
        Assert.True(again.After!.Value > DateTimeOffset.FromUnixTimeMilliseconds(split.Now() - 3_600_000));
    }

    /// <summary>
    /// As above, with session 2's discard told while the clamped recovery is in flight, and its completion on session
    /// 1's marker ten seconds later, when the recovery that asks again is sent.
    /// </summary>
    [Fact]
    public void ARecoveryDiscardedInFlightIsAskedAgainOnceItCompletesFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        TenSeconds(split);
        split.Machine.RecoveryDiscarded(2, Harness.Pre, clamped.RequestId);
        TenSeconds(split);

        split.Complete(clamped, 1);

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As above, with session 2's queue lost ten seconds after the clamped recovery completed, while it may still hold
    /// what the recovery sent.
    /// </summary>
    [Fact]
    public void AQueueLostWhileItMayHoldARecoveryClampedToTheWindowAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        TenSeconds(split);

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As above, with session 2's queue lost ten seconds after the clamped recovery was asked for, while it is still
    /// in flight and may have sent session 2 part of what it holds, and its completion on session 1's marker ten
    /// seconds after that, when the recovery that asks again is sent.
    /// </summary>
    [Fact]
    public void AQueueLostWhileARecoveryClampedToTheWindowIsInFlightAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        TenSeconds(split);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        TenSeconds(split);

        split.Complete(clamped, 1);

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// The clamped recovery is given up ten seconds after it was asked for, as the queue of session 1, whose snapshot
    /// complete it awaits, is lost. The recovery that asks again asks from where the given-up one asked, still inside
    /// the window, not from the edge ten seconds on, which would skip the first ten seconds of what it covered.
    /// </summary>
    [Fact]
    public void ARecoveryClampedToTheWindowGivenUpWithTheQueueItAwaitsIsAskedAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        TenSeconds(split);

        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>As above, given up as the connection is lost, which gives the recovery up before the queues are.</summary>
    [Fact]
    public void ARecoveryClampedToTheWindowGivenUpWithTheConnectionIsAskedAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        TenSeconds(split);

        split.Machine.ConnectionDown();
        split.Machine.ConnectionUp();

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// One session, both producers up, then seventy minutes of silence and an alive of prematch, which asks for the
    /// producer's own gap clamped to the window, from its start and the edge's minute; the API takes the request.
    /// Returns it.
    /// </summary>
    private IOutbox.Call.Snapshot ClampedRecoveryOfTheProducersOwnGap()
    {
        var clamped = AskedClampedRecoveryOfTheProducersOwnGap();
        feed.Accept(clamped);
        return clamped;
    }

    /// <summary>As above, before the API takes the request.</summary>
    private IOutbox.Call.Snapshot AskedClampedRecoveryOfTheProducersOwnGap()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromMinutes(70));
        feed.Alive(Harness.Pre);
        var clamped = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge),
            clamped.After);
        return clamped;
    }

    /// <summary>
    /// Prematch is silent for seventy minutes, so the producer's own gap is older than the window, and the next alive
    /// asks for it clamped to the window, from its start and the edge's minute. The API takes the request. Ten seconds
    /// on, prematch says unsubscribed: it lost the request, and the machine gives it up. The recovery asked for again
    /// asks from where the given-up one asked, still inside the window, not from the edge ten seconds on, which would
    /// skip the first ten seconds of what it covered.
    /// </summary>
    [Fact]
    public void ARecoveryOfTheProducersOwnGapClampedToTheWindowGivenUpAsUnsubscribedIsAskedAgainFromWhereItAsked()
    {
        var clamped = ClampedRecoveryOfTheProducersOwnGap();
        feed.Advance(TimeSpan.FromSeconds(10));

        feed.Unsubscribed(Harness.Pre);
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>As above, with prematch silent for the twenty-five seconds after the API took the request, not unsubscribed.</summary>
    [Fact]
    public void ARecoveryOfTheProducersOwnGapClampedToTheWindowGivenUpAtSilenceIsAskedAgainFromWhereItAsked()
    {
        var clamped = ClampedRecoveryOfTheProducersOwnGap();

        feed.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As above, with prematch saying unsubscribed one second after the request was asked, before the API took it: the
    /// alive opens the producer's gap anew while the recovery is out, which still covers it. Silent for the
    /// twenty-five seconds after the API took the request, it is given up, and the one asked for again starts where
    /// the given-up one started, not at the edge as it is then.
    /// </summary>
    [Fact]
    public void AnUnsubscribedAliveBeforeTheApiTookAClampedRecoveryDoesNotMoveWhereItIsAskedAgainFrom()
    {
        var clamped = AskedClampedRecoveryOfTheProducersOwnGap();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        feed.Accept(clamped);

        feed.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>As above, the API answering with a 503: it may have taken the request, and its start is kept.</summary>
    [Fact]
    public void AStartTheApiAnsweredWithA503ToIsAskedAgainFromTheProducersGapThatWasNumberedAnew()
    {
        var clamped = AskedClampedRecoveryOfTheProducersOwnGap();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);

        feed.Refuse(clamped, 503);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As above, the API not having taken the request, and the producer's gap numbered anew by the unsubscribed alive
    /// while it is out: the gap takes the request's start. The API then rejects the request (a 404, as it answers a start outside its range), and the
    /// reissue asks from the edge as it is five seconds on, not from the start it rejected.
    /// </summary>
    [Fact]
    public void AStartTheApiRejectedIsNotAskedAgainFromTheProducersGapThatWasNumberedAnew()
    {
        var clamped = AskedClampedRecoveryOfTheProducersOwnGap();
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);

        feed.Refuse(clamped, 404);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // the window's start and the edge's minute, as they are six seconds on
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge),
            again.After);
    }

    /// <summary>
    /// The client's own start (a rewind) is 55 minutes old when it is set, and ten minutes pass before the feed opens:
    /// two sessions' lane gaps start from it, older than the window, and the recovery asked for at the first alive,
    /// which the producer sends in time, is clamped to the window. The API takes it, session 1 closes, and the
    /// recovery is given up at the silence. The recovery asked for again asks from where the given-up one asked, which
    /// session 2's gap, the one left, carries: the rewind is the start of every lane's gap, no mark of one session,
    /// and it is not lost with the session that closed. The producer has no gap of its own, which would carry it.
    /// </summary>
    [Fact]
    public void ARewindOlderThanTheWindowIsAskedAgainFromWhereItAskedWhenTheSessionThatCarriedItClosedBeforeTheGiveUp()
    {
        var rewound = new Harness(Harness.Settings(), false, 60);
        rewound.Producers.SetProducerRecoveryFromTimestamp(Harness.Pre, rewound.Now() - 55 * 60_000);
        rewound.Clock.Advance(TimeSpan.FromMinutes(10));
        rewound.Open(1, MessageInterest.AllMessages);
        rewound.Open(2, MessageInterest.AllMessages);
        rewound.Start();
        rewound.Alive(Harness.Pre);
        var clamped = rewound.LastSnapshot(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(rewound.Now() - 3_600_000 + Edge),
            clamped.After);
        rewound.Accept(clamped);
        rewound.Close(1);

        rewound.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(0, rewound.Machine.InFlightRecovery(Harness.Pre));
        rewound.Alive(Harness.Pre);

        var again = rewound.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// Two sessions, both of which the recovery awaits, and an hour and a half of alives. Session 1's queue is lost with
    /// its checkpoint that old, and the recovery for the session's gap is clamped to the window, from its start and the
    /// edge's minute. The API takes the request. Returns it.
    /// </summary>
    private IOutbox.Call.Snapshot ClampedRecoveryTwoSessionsAwait()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1, 2);
        for (int i = 0; i < 540; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            feed.Alive(Harness.Pre);
            feed.Alive(Harness.Live);
        }

        feed.Machine.SessionAlive(1, Harness.Pre, feed.Now(), Stamp.Of(feed.Now()), false);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        var clamped = feed.LastSnapshot(Harness.Pre);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge),
            clamped.After);
        feed.Accept(clamped);
        return clamped;
    }

    /// <summary>
    /// Session 1 has seen the clamped recovery's snapshot complete, which session 2 has not, and loses its queue again:
    /// its gap, which the recovery covers, is numbered anew, and the recovery is not given up for it, the session
    /// having seen what it awaits. Prematch says nothing for the twenty-five seconds after, the recovery is given up,
    /// and the one asked for again asks from where the given-up one asked, not from the edge as it is then.
    /// </summary>
    [Fact]
    public void AQueueLostAfterTheSessionSawTheSnapshotCompleteOfAClampedRecoveryInFlightAsksAgainFromWhereItAsked()
    {
        var clamped = ClampedRecoveryTwoSessionsAwait();
        feed.Machine.SnapshotComplete(1, Harness.Pre, clamped.RequestId);
        feed.Advance(TimeSpan.FromSeconds(5));
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);
        Assert.Equal(clamped.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// A window of a minute. Session 2, which takes no snapshot complete, may hold what each of two recoveries that
    /// completed sent. Forty seconds after the second, it discards what the first sent: what the first asked from has
    /// left the window, so the retry is clamped to it, asked from the edge, which lies before where the second asked
    /// from. The API takes the retry. Session 2 then discards what the second sent, which numbers its gap anew while the
    /// retry, which covers it, is in flight. The connection is lost five seconds later and the retry is given up, and
    /// the recovery asked for again asks from where the retry asked, not from where the second asked, which would skip
    /// what lies between.
    /// </summary>
    [Fact]
    public void ADiscardOfARecoveryWhileTheClampedRetryOfAnotherIsInFlightAsksAgainFromWhereTheRetryAskedOnceItIsGivenUp()
    {
        var split = new Harness(Harness.Settings(), false, 1);
        var recoveries = TwoRecoveriesLowPriorityMayHold(split);
        for (int i = 0; i < 4; i++)
        {
            TenSeconds(split);
        }

        split.Machine.RecoveryDiscarded(2, Harness.Pre, recoveries[0].RequestId);
        var retry = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recoveries[1].RequestId, retry.RequestId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(split.Now() - 60_000 + 15_000), retry.After);
        Assert.True(retry.After!.Value < recoveries[1].After!.Value);
        split.Accept(retry);
        split.Machine.RecoveryDiscarded(2, Harness.Pre, recoveries[1].RequestId);
        split.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(retry.RequestId, split.Machine.InFlightRecovery(Harness.Pre));

        split.Machine.ConnectionDown();
        split.Machine.ConnectionUp();

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(retry.RequestId, again.RequestId);
        Assert.Equal(retry.After, again.After);
    }

    /// <summary>
    /// A high priority session 1 and a low priority session 2, and a window of an hour. Session 1 loses its queue
    /// twice, thirty seconds apart, and each recovery completes on its marker: the first asks from its checkpoint, the
    /// second from thirty seconds later. Session 2 took a message just before and nothing after, so its queue may
    /// still hold what both sent. Returns the two recoveries of prematch, in order.
    /// </summary>
    private static IOutbox.Call.Snapshot[] TwoRecoveriesLowPriorityMayHold(Harness split)
    {
        split.Open(1, MessageInterest.HighPriorityMessages);
        split.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
        split.Start();
        split.BothUp(1);
        // past what the first recoveries owe session 2
        for (int i = 0; i < 3; i++)
        {
            TenSeconds(split);
        }

        split.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        for (int i = 0; i < 3; i++)
        {
            TenSeconds(split);
        }

        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        var older = split.LastSnapshot(Harness.Pre);
        split.Complete(older, 1);
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        // session 1 has handled an alive it took a moment after the completions, which moves no checkpoint: the second
        // loss starts where they moved it, not where its queue held from at its last take
        split.Advance(TimeSpan.FromMilliseconds(10));
        split.Machine.SessionAlive(1, Harness.Pre, split.Now(), Stamp.Of(split.Now()), false);
        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        var newer = split.LastSnapshot(Harness.Pre);
        split.Complete(newer, 1);
        split.Complete(split.LastSnapshot(Harness.Live), 1);
        Assert.Equal(older.After!.Value.AddSeconds(30), newer.After);
        return new[] { older, newer };
    }

    /// <summary>The clock moved on, with alives on time every ten seconds, to <paramref name="at"/>.</summary>
    private static void Until(Harness feed, DateTimeOffset at)
    {
        long target = at.ToUnixTimeMilliseconds();
        while (feed.Now() + 10_000 <= target)
        {
            TenSeconds(feed);
        }

        feed.Advance(TimeSpan.FromMilliseconds(target - feed.Now()));
        feed.Alive(Harness.Pre);
        feed.Alive(Harness.Live);
    }

    /// <summary>
    /// As above, with session 2's queue lost once the older recovery's start is ten seconds before the window's start
    /// and the newer one's twenty seconds after it: the recovery that asks again asks from the newer one's start, not
    /// from the window's start and the edge's minute, which would skip forty seconds of what the newer one sent.
    /// </summary>
    [Fact]
    public void AQueueLostWhileItMayHoldTwoRecoveriesAsksAgainFromTheEarliestStartStillInsideTheWindow()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var recoveries = TwoRecoveriesLowPriorityMayHold(split);
        Until(split, recoveries[0].After!.Value.AddHours(1).AddSeconds(10));

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(recoveries[1].RequestId, again.RequestId);
        Assert.Equal(recoveries[1].After, again.After);
    }

    /// <summary>As above, once both starts lie before the window's start: the recovery asks from the edge.</summary>
    [Fact]
    public void AQueueLostWhileItMayHoldTwoRecoveriesBothOutOfTheWindowAsksAgainFromTheEdge()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var recoveries = TwoRecoveriesLowPriorityMayHold(split);
        Until(split, recoveries[1].After!.Value.AddHours(1).AddSeconds(10));

        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);

        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(split.Now() - 3_600_000 + Edge),
            split.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// As above, with eight more recoveries completed after the clamped one, so the machine no longer remembers it,
    /// and session 2's discard of it told ten seconds later: the lane may still hold what it sent, and the recovery
    /// that asks for it again asks from where it asked.
    /// </summary>
    [Fact]
    public void ADiscardOfAForgottenRecoveryClampedToTheWindowAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        for (int more = 0; more < 8; more++)
        {
            split.Machine.ChannelLost(1);
            split.Machine.ChannelReopened(1);
            split.Complete(split.LastSnapshot(Harness.Pre), 1);
            split.Complete(split.LastSnapshot(Harness.Live), 1);
        }

        int asked = split.Snapshots(Harness.Pre).Count;
        TenSeconds(split);

        split.Machine.RecoveryDiscarded(2, Harness.Pre, clamped.RequestId);

        Assert.Equal(asked + 1, split.Snapshots(Harness.Pre).Count);
        Assert.Equal(clamped.After, split.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// The session's queue is lost with its checkpoint, and found again exactly an hour on: the checkpoint is the
    /// window's start itself, inside the window, so the recovery asks from it as it is, not from the edge's minute past
    /// it.
    /// </summary>
    [Fact]
    public void AGapBeginningAtTheWindowsStartIsAskedForWhole()
    {
        var lost = new Harness(Harness.Settings(), false, 60);
        lost.Open(1, MessageInterest.AllMessages);
        lost.Start();
        lost.BothUp(1);
        // the message is taken after the first recovery's completion, not in its millisecond: a take the clock cannot
        // tell from a completion counts as before it, and the gap would start at the checkpoint from before
        TenSeconds(lost);
        lost.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long checkpoint = lost.Machine.Checkpoint(1, Harness.Pre);
        lost.Machine.ChannelLost(1);
        for (int i = 0; i < 360; i++)
        {
            TenSeconds(lost);
        }

        Assert.Equal(lost.Now() - 3_600_000, checkpoint);

        lost.Machine.ChannelReopened(1);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(checkpoint), lost.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// Two sessions and a window of an hour: session 2 discards two recoveries, the first clamped to the window and
    /// asked for earlier, the second asked ten seconds later, before the first's retry has completed: the gap keeps
    /// both starts, and the recovery that asks again once the retry completes asks from the first, still inside the
    /// window, not from the second.
    /// </summary>
    [Fact]
    public void TwoRecoveriesDiscardedByOneLaneAreAskedAgainFromTheEarlierStartInsideTheWindow()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var first = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(first, 1);
        TenSeconds(split);
        // session 1 has handled an alive it took just now, which moves no checkpoint: the loss starts where the
        // completion moved it
        split.Machine.SessionAlive(1, Harness.Pre, split.Now(), Stamp.Of(split.Now()), false);
        split.Machine.ChannelLost(1);
        split.Machine.ChannelReopened(1);
        var second = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.True(second.After!.Value > first.After!.Value);
        split.Complete(second, 1);

        split.Machine.RecoveryDiscarded(2, Harness.Pre, first.RequestId);
        var retry = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(second.RequestId, retry.RequestId);
        Assert.Equal(first.After, retry.After);
        split.Machine.RecoveryDiscarded(2, Harness.Pre, second.RequestId);
        Assert.Equal(retry.RequestId, split.LastSnapshot(Harness.Pre).RequestId);

        split.Complete(retry, 1);

        var again = split.LastSnapshot(Harness.Pre);
        Assert.NotEqual(retry.RequestId, again.RequestId);
        Assert.Equal(first.After, again.After);
    }

    /// <summary>
    /// The API refuses a recovery and its reissue completes: the refusal is over, whatever the recovery that follows
    /// is asked for.
    /// </summary>
    [Fact]
    public void ARefusalIsOverOnceTheReissueCompletes()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Unsubscribed(Harness.Pre);
        var first = feed.LastSnapshot(Harness.Pre);
        feed.Refuse(first);
        // refused
        Assert.True(feed.Machine.Refused(Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(5));
        var reissue = feed.LastSnapshot(Harness.Pre);
        // reissued
        Assert.NotEqual(first.RequestId, reissue.RequestId);

        feed.Complete(reissue, 1);

        // over once it completed
        Assert.False(feed.Machine.Refused(Harness.Pre));
    }

    /// <summary>
    /// The safety net's recovery is refused: the net's reset is not made, its gaps close, and nothing is missing, so
    /// nothing is asked for again, and the refusal is over with the streak.
    /// </summary>
    [Fact]
    public void ARefusalOfARecoveryWhoseGapsClosedWithItsResetIsOver()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        // messages three minutes old, second by second, with the alives, until the net asks for both producers
        int before = feed.Calls.Count;
        for (int second = 1; second <= 300 && feed.Calls.Count == before; second++)
        {
            feed.Clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 10 == 0)
            {
                feed.Alive(Harness.Pre);
                feed.Alive(Harness.Live);
            }

            feed.LiveMessage(1, Harness.Pre, TimeSpan.FromMinutes(3));
            feed.Machine.Tick();
        }

        Assert.True(feed.Calls.Count == before + 2, "the net asked for both producers");

        feed.Refuse(feed.Snapshots(Harness.Pre)[^1]);

        Assert.True(feed.Machine.GapFrom(1, Harness.Pre) == -1, "nothing is missing");
        Assert.False(feed.Machine.Refused(Harness.Pre), "over with the streak");
    }

    /// <summary>
    /// The API refuses a recovery, the producer then goes silent for longer than the maximum inactivity, and its next
    /// alive re-arms the recovery: the refusal is over with the failures before it.
    /// </summary>
    [Fact]
    public void ARefusalIsOverOnceTheAliveAfterASilenceReArmsTheRecovery()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        feed.Unsubscribed(Harness.Pre);
        feed.Refuse(feed.LastSnapshot(Harness.Pre));
        // refused
        Assert.True(feed.Machine.Refused(Harness.Pre));
        feed.Advance(TimeSpan.FromSeconds(30));
        // still, with no alive to re-arm it
        Assert.True(feed.Machine.Refused(Harness.Pre));

        feed.Alive(Harness.Pre);

        // over once the alive re-armed it
        Assert.False(feed.Machine.Refused(Harness.Pre));
    }

    /// <summary>
    /// One session, prematch disabled for seventy minutes and enabled again: the lane's gap is older than the window,
    /// and the recovery for it is clamped to the window's start and the edge's minute. Returns it, not yet answered.
    /// </summary>
    private static IOutbox.Call.Snapshot ClampedRecoveryOfADisabledTime(Harness slow)
    {
        slow.Open(1, MessageInterest.AllMessages);
        slow.Start();
        slow.BothUp(1);
        slow.Advance(TimeSpan.FromSeconds(10));
        slow.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        slow.Producers.SetProducerState(Harness.Pre, false);
        slow.Advance(TimeSpan.FromMinutes(70));
        slow.Producers.SetProducerState(Harness.Pre, true);
        slow.Alive(Harness.Pre);
        var clamped = slow.LastSnapshot(Harness.Pre);
        // the window's start and the edge's minute
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(slow.Now() - 3_600_000 + Edge),
            clamped.After);
        return clamped;
    }

    /// <summary>
    /// As <see cref="ClampedRecoveryOfADisabledTime(Harness)"/>, and ten seconds on, before the API has answered, the
    /// client disables prematch and enables it again: the lane's gap, which the recovery covers, is numbered anew.
    /// </summary>
    private static IOutbox.Call.Snapshot ClampedRecoveryOfADisabledTimeThenADisableAndAnEnable(Harness slow)
    {
        var clamped = ClampedRecoveryOfADisabledTime(slow);
        TenSeconds(slow);
        slow.Producers.SetProducerState(Harness.Pre, false);
        slow.Producers.SetProducerState(Harness.Pre, true);
        return clamped;
    }

    /// <summary>
    /// The API takes the clamped recovery of a disabled time, and the snapshot complete does not come within the
    /// snapshot complete timeout (thirty-five seconds here) while the alives flow: the recovery fails. The one asked for
    /// again asks from where the failed one asked, a minute past the window's start and still inside it, not from the
    /// edge as it is then, which would skip what lies between.
    /// </summary>
    [Fact]
    public void AClampedRecoveryThatTimesOutWithoutASnapshotCompleteIsAskedAgainFromWhereItAsked()
    {
        var slow = new Harness(Harness.Settings(TimeSpan.FromHours(6), TimeSpan.FromSeconds(35)), false, 60);
        var clamped = ClampedRecoveryOfADisabledTime(slow);
        slow.Accept(clamped);
        for (int i = 0; i < 5 && slow.Machine.InFlightRecovery(Harness.Pre) == clamped.RequestId; i++)
        {
            TenSeconds(slow);
        }

        // timed out
        Assert.NotEqual(clamped.RequestId, slow.Machine.InFlightRecovery(Harness.Pre));
        TenSeconds(slow);

        var again = slow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // no later than where the timed out one asked, not before the window's start
        Assert.True(again.After <= clamped.After);
        Assert.True(again.After >= DateTimeOffset.FromUnixTimeMilliseconds(slow.Now() - 3_600_000));
    }

    /// <summary>As above, failing at the maximum recovery time (forty seconds here), the snapshot complete never coming.</summary>
    [Fact]
    public void AClampedRecoveryThatPassesTheMaximumRecoveryTimeIsAskedAgainFromWhereItAsked()
    {
        var slow = new Harness(Harness.Settings(TimeSpan.FromSeconds(40), TimeSpan.FromMinutes(5)), false, 60);
        var clamped = ClampedRecoveryOfADisabledTime(slow);
        slow.Accept(clamped);
        for (int i = 0; i < 5 && slow.Machine.InFlightRecovery(Harness.Pre) == clamped.RequestId; i++)
        {
            TenSeconds(slow);
            slow.SessionAlive(1, Harness.Pre);
        }

        // past the maximum
        Assert.NotEqual(clamped.RequestId, slow.Machine.InFlightRecovery(Harness.Pre));
        TenSeconds(slow);

        var again = slow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // no later than where the failed one asked, not before the window's start
        Assert.True(again.After <= clamped.After);
        Assert.True(again.After >= DateTimeOffset.FromUnixTimeMilliseconds(slow.Now() - 3_600_000));
    }

    /// <summary>
    /// The API refuses the clamped recovery of a disabled time (a 503, not a refusal for the window), and the reissue
    /// five seconds on is asked for from the window's start and the edge's minute as they are then: the rule of a
    /// reissue after a refusal, bounded by the edge's margin, is not the rule of a recovery given up or timed out,
    /// which asks again from where it asked.
    /// </summary>
    [Fact]
    public void AClampedRecoveryTheApiRefusesIsAskedAgainFromTheEdgeWithinItsMargin()
    {
        var refused = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryOfADisabledTime(refused);

        refused.Refuse(clamped);
        refused.Advance(TimeSpan.FromSeconds(5));

        var again = refused.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // the window's start and the edge's minute, as they are five seconds on
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(refused.Now() - 3_600_000 + Edge),
            again.After);
        // no further past where the refused one asked than the margin
        Assert.True(again.After!.Value - clamped.After!.Value <= TimeSpan.FromMilliseconds(Edge));
    }

    /// <summary>
    /// The clamped recovery of a disabled time is out, and a disable and an enable number the lane's gap anew before the
    /// API answers: the gap takes the recovery's start, so that a recovery given up is asked again from it. The API
    /// then rejects the request (a 404, as it answers a start outside its range): the start is one it said no to, and the reissue asks from the edge
    /// as it is five seconds on, inside the API's window, not again from the start it rejected.
    /// </summary>
    [Theory]
    [InlineData(404)]
    public void AStartTheApiRejectedIsNotAskedAgainAfterADisableAndAnEnableNumberedTheGapAnew(int status)
    {
        var refused = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryOfADisabledTimeThenADisableAndAnEnable(refused);

        refused.Refuse(clamped, status);
        refused.Advance(TimeSpan.FromSeconds(5));

        var again = refused.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // the window's start and the edge's minute, as they are five seconds on
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(refused.Now() - 3_600_000 + Edge),
            again.After);
    }

    /// <summary>
    /// As above, where the API did not say no to the start: no status at all (the call never got an answer), and a 403,
    /// 408, 429, 500 or 503, none of which says the start is wrong, or that the API did not take the request. The
    /// reissue asks from where the request asked, which is still inside the window.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public void AStartTheApiDidNotRejectIsAskedAgainAfterADisableAndAnEnableNumberedTheGapAnew(int status)
    {
        var refused = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryOfADisabledTimeThenADisableAndAnEnable(refused);

        if (status == 0)
        {
            refused.Machine.Answered(
                clamped.ProducerId,
                clamped.RequestId,
                new RequestOutcome.Failed(null, "the call failed"),
                refused.FeedClock.MonoMillis());
        }
        else
        {
            refused.Refuse(clamped, status);
            if (status is 401 or 403)
            {
                // after a refused credential no request goes out until a call succeeded
                refused.LastSuccessAt = refused.FeedClock.MonoMillis() + 1;
            }
        }

        refused.Advance(TimeSpan.FromSeconds(5));

        var again = refused.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the request asked
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As above, with the API taking the request and no snapshot complete coming within the timeout (thirty-five seconds
    /// here): a recovery that timed out is asked again from where it asked, however its gap was numbered meanwhile.
    /// </summary>
    [Fact]
    public void AClampedRecoveryThatTimesOutAfterADisableAndAnEnableNumberedTheGapAnewIsAskedAgainFromWhereItAsked()
    {
        var slow = new Harness(Harness.Settings(TimeSpan.FromHours(6), TimeSpan.FromSeconds(35)), false, 60);
        var clamped = ClampedRecoveryOfADisabledTimeThenADisableAndAnEnable(slow);
        slow.Accept(clamped);
        for (int i = 0; i < 5 && slow.Machine.InFlightRecovery(Harness.Pre) == clamped.RequestId; i++)
        {
            TenSeconds(slow);
        }

        // timed out
        Assert.NotEqual(clamped.RequestId, slow.Machine.InFlightRecovery(Harness.Pre));
        TenSeconds(slow);

        var again = slow.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where it asked
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As above, an event recovery of the producer refused with a 404 while the clamped recovery is out: a 404 is
    /// a rejection of a start for a request that asks from one, and an event recovery asks from none. When the clamped
    /// recovery then fails with a 503, the one asked for again asks from where it asked.
    /// </summary>
    [Fact]
    public void AMissingEventDoesNotRejectTheStartOfARecoveryOfTheProducer()
    {
        var refused = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryOfADisabledTimeThenADisableAndAnEnable(refused);
        Assert.False(refused.RecoverEvent(Harness.Pre).Task.IsCompleted);
        var eventCall = refused.Calls[^1];
        Assert.NotSame(clamped, eventCall);

        refused.Refuse(eventCall, 404);
        refused.Refuse(clamped, 503);
        refused.Advance(TimeSpan.FromSeconds(5));

        var again = refused.LastSnapshot(Harness.Pre);
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// One session, both producers up, prematch disabled for seventy minutes and enabled again: the session's gap from
    /// its disabled start is older than the window, and the recovery for it is clamped to the window, from its start and
    /// the edge's minute. The API takes the request. Returns it.
    /// </summary>
    private IOutbox.Call.Snapshot ClampedRecoveryOfADisabledTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromMinutes(70));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Alive(Harness.Pre);
        var clamped = feed.LastSnapshot(Harness.Pre);
        // the window's start and the edge's minute
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge),
            clamped.After);
        feed.Accept(clamped);
        return clamped;
    }

    /// <summary>
    /// As above, with the client disabling prematch ten seconds after the clamped recovery completed, while session 2
    /// may still hold what the recovery sent, which its dispatcher drops from then on, and enabling it again ten
    /// seconds later. The recovery of the disabled time asks for what session 2 dropped from where the clamped one
    /// asked, still inside the window, not from the window's start and the edge's minute as they are twenty seconds
    /// later, which would skip the first twenty seconds of what the clamped one sent.
    /// </summary>
    [Fact]
    public void ADisableWhileASessionMayHoldARecoveryClampedToTheWindowAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        TenSeconds(split);
        split.Producers.SetProducerState(Harness.Pre, false);
        TenSeconds(split);

        split.Producers.SetProducerState(Harness.Pre, true);
        TenSeconds(split);

        var again = split.LastSnapshot(Harness.Pre);
        // the recovery of the disabled time
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the recovery session 2 may have held asked
        Assert.Equal(clamped.After, again.After);
        // inside the window
        Assert.True(again.After!.Value > DateTimeOffset.FromUnixTimeMilliseconds(split.Now() - 3_600_000));
    }

    /// <summary>
    /// As above, with the client disabling and enabling prematch while the clamped recovery is still in flight, and
    /// its completion on session 1's marker ten seconds after the enable. Session 2, which the recovery does not await,
    /// may hold what it has sent so far, and drops it from the disable on: the recovery of the disabled time, asked
    /// once the clamped one completes, asks from where the clamped one asked, still inside the window, not from the
    /// window's start and the edge's minute as they are then.
    /// </summary>
    [Fact]
    public void ADisableWhileARecoveryClampedToTheWindowIsInFlightAsksAgainFromWhereItAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        TenSeconds(split);
        split.Producers.SetProducerState(Harness.Pre, false);
        TenSeconds(split);
        split.Producers.SetProducerState(Harness.Pre, true);
        TenSeconds(split);
        // nothing asked while the clamped one is in flight
        Assert.Equal(clamped.RequestId, split.LastSnapshot(Harness.Pre).RequestId);

        split.Complete(clamped, 1);

        var again = split.LastSnapshot(Harness.Pre);
        // the recovery of the disabled time
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the recovery session 2 may have held asked
        Assert.Equal(clamped.After, again.After);
        // inside the window
        Assert.True(again.After!.Value > DateTimeOffset.FromUnixTimeMilliseconds(split.Now() - 3_600_000));
    }

    /// <summary>
    /// The producer's only session, which the recovery awaits, drops prematch for seventy minutes while it is disabled:
    /// its gap from there is older than the window, and the recovery the enable asks for is clamped to it. The API
    /// takes the request; ten seconds on the client disables prematch and enables it again, which renumbers the lane's
    /// gap past what the recovery covers. Prematch then says nothing for the twenty-five seconds after, the recovery is
    /// given up, and the one asked for again asks from where the given-up one asked, still inside the window, not from
    /// the edge as it is then, which would skip what the given-up one covered.
    /// </summary>
    [Fact]
    public void ADisableAndAnEnableWhileAClampedRecoveryTheSessionAwaitsIsInFlightAskForItFromWhereItAskedOnceItIsGivenUp()
    {
        var clamped = ClampedRecoveryOfADisabledTime();
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);

        feed.Advance(TimeSpan.FromSeconds(25));
        // given up at the silence
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the given-up recovery asked, not from the edge thirty-six seconds on
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>As above, with prematch saying unsubscribed after the enable, which gives the recovery up.</summary>
    [Fact]
    public void ADisableAndAnEnableWhileAClampedRecoveryTheSessionAwaitsIsInFlightAskForItFromWhereItAskedOnceAnUnsubscribedAliveGivesItUp()
    {
        var clamped = ClampedRecoveryOfADisabledTime();
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);

        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Unsubscribed(Harness.Pre);
        // given up
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the given-up recovery asked, not from the edge twelve seconds on
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// The producer's own gap is older than the window, and the recovery for it is clamped: the API takes the request.
    /// Prematch is disabled and enabled again, and an unsubscribed alive it sent before the disable is handled after
    /// the enable, which opens the producer's gap anew while the recovery, which covers it, is in flight. Silent for
    /// the twenty-five seconds after, the recovery is given up, and the one asked for again asks from where the given-up
    /// one asked, not from the edge as it is then.
    /// </summary>
    [Fact]
    public void AnUnsubscribedAliveSentBeforeADisableHandledWhileAClampedRecoveryIsInFlightAsksAgainFromWhereItAsked()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromMinutes(70));
        feed.Alive(Harness.Pre);
        var clamped = feed.LastSnapshot(Harness.Pre);
        // the window's start and the edge's minute
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge),
            clamped.After);
        feed.Accept(clamped);
        long epoch = feed.Producers.EnableEpoch(Harness.Pre);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Advance(TimeSpan.FromSeconds(1));
        feed.Producers.SetProducerState(Harness.Pre, true);
        feed.Machine.Alive(Harness.Pre, feed.Now(), feed.Now(), Stamp.Of(feed.Now()), false, epoch);
        // still in flight
        Assert.Equal(clamped.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Advance(TimeSpan.FromSeconds(25));
        // given up at the silence
        Assert.Equal(0, feed.Machine.InFlightRecovery(Harness.Pre));
        feed.Alive(Harness.Pre);

        var again = feed.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the given-up recovery asked, not from the edge twenty-seven seconds on
        Assert.Equal(clamped.After, again.After);
    }

    /// <summary>
    /// As the next test, with a session that has taken no message of the producer yet, so it is not late: it started
    /// from a timestamp, and its gap from the disabled start is older than the window too. The clamped recovery does not
    /// cover that gap, which must not take where it asked when the second enable numbers it anew: the next recovery asks
    /// from the edge as it is then.
    /// </summary>
    [Fact]
    public void AGapTheClampedRecoveryInFlightDoesNotCoverTakesNothingOfWhereItAskedWhenAnEnableNumbersItAnew()
    {
        feed.Producers.SetProducerRecoveryFromTimestamp(
            Harness.Pre, Harness.StartAt.ToUnixTimeMilliseconds() - 30_000);
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromMinutes(70));
        feed.Alive(Harness.Pre);
        var clamped = feed.LastSnapshot(Harness.Pre);
        // the window's start and the edge's minute
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge),
            clamped.After);
        feed.Accept(clamped);
        for (int i = 0; i < 2; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Producers.SetProducerState(Harness.Pre, false);
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Producers.SetProducerState(Harness.Pre, true);
        }

        // still in flight
        Assert.Equal(clamped.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));
        // on time
        Assert.Null(feed.Machine.LateFrom(1, Harness.Pre));

        feed.Machine.SnapshotComplete(1, Harness.Pre, clamped.RequestId);

        var again = feed.LastSnapshot(Harness.Pre);
        // asked for the session's gap
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // the edge as it is now
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - 3_600_000 + Edge),
            again.After);
    }

    /// <summary>
    /// As above, with the client disabling prematch once the older recovery's start is the window's start, and
    /// enabling it again ten seconds later, while session 2 may still hold what both recoveries sent and drops it: the
    /// recovery of the disabled time asks from the newer one's start, the earliest still inside the window, not from
    /// the edge's minute, which would skip forty seconds of what the newer one sent.
    /// </summary>
    [Fact]
    public void ADisableWhileItMayHoldTwoRecoveriesAsksAgainFromTheEarliestStartStillInsideTheWindow()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var recoveries = TwoRecoveriesLowPriorityMayHold(split);
        Until(split, recoveries[0].After!.Value.AddHours(1));
        split.Producers.SetProducerState(Harness.Pre, false);
        TenSeconds(split);

        split.Producers.SetProducerState(Harness.Pre, true);
        TenSeconds(split);

        var again = split.LastSnapshot(Harness.Pre);
        // the recovery of the disabled time
        Assert.NotEqual(recoveries[1].RequestId, again.RequestId);
        // from where the newer recovery asked, still inside the window
        Assert.Equal(recoveries[1].After, again.After);
    }

    /// <summary>
    /// A window of a minute, producers on time, and the SDK's wall clock steps back by fifty seconds after the session
    /// took a message: the cap at the SDK's clock lies fifty seconds before the producer's clock, five seconds before
    /// the edge (the window's start and fifteen seconds), and the checkpoint lies after the edge, inside the window by
    /// the producer's clock. The cap moves the start back, and it is raised again as far as the edge, no further.
    /// </summary>
    [Fact]
    public void AStartTheCapMovesBackIsRaisedAsFarAsTheEdge()
    {
        var stepped = new Harness(Harness.Settings(), true, 1);
        long producerClock = LostQueueAfterAStepBack(stepped, TimeSpan.Zero, TimeSpan.FromSeconds(-50));
        long windowStart = producerClock - (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        long checkpoint = stepped.Machine.Checkpoint(1, Harness.Pre);
        long edge = windowStart + 15_000;
        Assert.True(checkpoint > edge, "the checkpoint, after the edge");
        Assert.True(stepped.Now() < edge, "the cap, before the edge");

        Assert.True(
            stepped.LastSnapshot(Harness.Pre).After == DateTimeOffset.FromUnixTimeMilliseconds(edge),
            "the cap's start raised as far as the edge");
    }

    /// <summary>
    /// As above, with a message forty-seven seconds before the step: the checkpoint lies between the cap, three seconds
    /// before it, and the edge, two seconds after it. The cap moves the start back, and the raise brings it to where it
    /// was, not to the edge.
    /// </summary>
    [Fact]
    public void AStartTheCapMovesBackIsRaisedNoFurtherThanWhereItWas()
    {
        var stepped = new Harness(Harness.Settings(), true, 1);
        long producerClock = LostQueueAfterAStepBack(stepped, TimeSpan.FromSeconds(47), TimeSpan.FromSeconds(-50));
        long windowStart = producerClock - (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        long checkpoint = stepped.Machine.Checkpoint(1, Harness.Pre);
        Assert.True(checkpoint > stepped.Now(), "the checkpoint, after the cap");
        Assert.True(checkpoint < windowStart + 15_000, "the checkpoint, before the edge");
        Assert.True(checkpoint >= windowStart, "the checkpoint, inside the window");

        Assert.True(
            stepped.LastSnapshot(Harness.Pre).After == DateTimeOffset.FromUnixTimeMilliseconds(checkpoint),
            "where the start was");
    }

    /// <summary>
    /// A queue of session 1 lost after a message and then <paramref name="quiet"/> more of alives alone, with the SDK's
    /// wall clock stepped by <paramref name="step"/> while it is: the recovery asked for once it is back. Returns the
    /// producer's clock then.
    /// </summary>
    private static long LostQueueAfterAStepBack(Harness stepped, TimeSpan quiet, TimeSpan step)
    {
        stepped.Open(1, MessageInterest.AllMessages);
        stepped.Start();
        stepped.BothUp(1);
        for (int i = 0; i < 3; i++)
        {
            TenSeconds(stepped);
        }

        stepped.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        long remaining = (long)quiet.TotalMilliseconds;
        while (remaining > 0)
        {
            long by = Math.Min(remaining, 10_000);
            stepped.Advance(TimeSpan.FromMilliseconds(by));
            stepped.Alive(Harness.Pre);
            stepped.Alive(Harness.Live);
            remaining -= by;
        }

        long producerClock = stepped.Now();
        stepped.StepWall(step);
        stepped.Machine.ChannelLost(1);
        stepped.Machine.ChannelReopened(1);
        return producerClock;
    }

    /// <summary>
    /// The producer's clock goes two hours ahead of the SDK's and stays there, its alives every ten seconds: once the
    /// alives on time are more than a minute old, the window counts back from the new clock alone, and the recovery
    /// after a lost queue asks from the window's start and its edge's minute, an hour less that minute past the SDK's
    /// clock, as for any gap older than the window.
    /// </summary>
    [Fact]
    public void AnOffsetOlderThanTheMinuteNoLongerHoldsTheWindowsStart()
    {
        long ahead = (long)TimeSpan.FromHours(2).TotalMilliseconds;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Deliver(feed, _feedQueue, _feedAlives, feed.Now());
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        feed.Advance(TimeSpan.FromSeconds(10));
        Deliver(feed, _feedQueue, _feedAlives, feed.Now());
        for (int i = 0; i < 9; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(10));
            Deliver(feed, _feedQueue, _feedAlives, feed.Now() + ahead);
        }

        int before = feed.Snapshots(Harness.Pre).Count;
        // session 1 has handled an alive it took just now, which moves no checkpoint: nothing it took before its
        // snapshot complete is still on its way to the machine, so the loss starts where the completion moved it
        feed.Machine.SessionAlive(1, Harness.Pre, feed.Now() + ahead, Stamp.Of(feed.Now()), false);
        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        Assert.True(feed.Snapshots(Harness.Pre).Count == before + 1, "a recovery after the loss");
        Assert.True(
            feed.LastSnapshot(Harness.Pre).After
            == DateTimeOffset.FromUnixTimeMilliseconds(
                feed.Now() + ahead - (long)TimeSpan.FromHours(1).TotalMilliseconds + Edge),
            "the window's start by the producer's clock now, and the edge's minute");
    }

    /// <summary>
    /// Seventy alives within the minute, two hours ahead but for one on time among the last sixty-four: the producer
    /// keeps sixty-four offsets, and the window counts back from the one on time, so the recovery after a lost queue
    /// asks from where the session's gap began, not from an hour past the SDK's clock.
    /// </summary>
    [Fact]
    public void TheOffsetsOfTheMinuteAreSixtyFourAtMostAndTheEarliestClockAmongThemHoldsTheWindowsStart()
    {
        long ahead = (long)TimeSpan.FromHours(2).TotalMilliseconds;
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Deliver(feed, _feedQueue, _feedAlives, feed.Now());
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1);
        long checkpoint = feed.Machine.Checkpoint(1, Harness.Pre);
        for (int i = 1; i <= 70; i++)
        {
            feed.Advance(TimeSpan.FromMilliseconds(500));
            Deliver(feed, _feedQueue, _feedAlives, i == 20 ? feed.Now() : feed.Now() + ahead);
        }

        Assert.True(feed.Machine.OffsetsKept(Harness.Pre) == 64, "the offsets kept");
        // session 1 has handled an alive it took just now, which moves no checkpoint: nothing it took before its
        // snapshot complete is still on its way to the machine, so the loss starts where the completion moved it
        feed.Machine.SessionAlive(1, Harness.Pre, feed.Now() + ahead, Stamp.Of(feed.Now()), false);

        feed.Machine.ChannelLost(1);
        feed.Machine.ChannelReopened(1);

        Assert.True(
            feed.LastSnapshot(Harness.Pre).After == DateTimeOffset.FromUnixTimeMilliseconds(checkpoint),
            "the recovery's start, where the gap began");
    }

    /// <summary>
    /// The client's start half an hour back, and the producer's first two alives joined in one slot while the actor
    /// is busy with the slot's fact: the first on time, the second stamped two hours ahead. The actor hands the
    /// machine the latest only, but the machine counts the window back from the first's clock as well: the first
    /// recovery starts at the client's start, not an hour past the producer's clock. Through the actor and the real
    /// alive dispatcher.
    /// </summary>
    [Fact]
    public async Task AnAliveStampedAheadJoinedWithOneOnTimeMovesTheFirstRecoveryPastNothing()
    {
        var clock = new HarnessClock(false);
        var producers = new ProducersType(Harness.List(60), clock);
        long start = clock.GetUtcNow().ToUnixTimeMilliseconds() - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        producers.SetProducerRecoveryFromTimestamp(Harness.Pre, start);
        await using var harness = new ActorHarness(Harness.Settings(), clock: clock, producers: producers);
        var queue = new SessionQueue(AliveCapacity, AliveMaxBytes, breaks: false);
        int joinedCount = 0;
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new AliveDispatcher(
            queue,
            MaxMessageSize,
            new ClockOffsets(producers.IsKnown),
            new DelegateAliveFacts((producer, generatedAt, markAt, received, subscribed, changes) =>
            {
                harness.Actor.Alive(producer, generatedAt, markAt, received, subscribed, changes);
                if (Interlocked.Increment(ref joinedCount) == 2)
                {
                    joined.TrySetResult();
                }
            }),
            harness.FeedClock);
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        int holds = 1;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Alives && Interlocked.CompareExchange(ref holds, 0, 1) == 1)
            {
                taken.TrySetResult();
                release.Wait(cancellation);
            }
        };
        harness.Open(1, MessageInterest.AllMessages, true);
        harness.StartUp();
        dispatcher.Start();
        long onTime = harness.Now();
        try
        {
            Enqueue(harness.FeedClock, producers.StateChanges, queue, onTime);
            // the actor has taken the slot's fact and holds it, the slot still open to join
            await taken.Task.OrHang("the slot's fact taken");
            clock.Advance(TimeSpan.FromSeconds(10));
            Enqueue(
                harness.FeedClock,
                producers.StateChanges,
                queue,
                clock.GetUtcNow().ToUnixTimeMilliseconds() + (long)TimeSpan.FromHours(2).TotalMilliseconds);
            await joined.Task.OrHang("both alives in the slot");
        }
        finally
        {
            release.Set();
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the alive dispatcher ended");
        }

        RecordedRequest after = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the first recovery");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(start), after.After);
        Assert.True(start <= onTime);
    }

    /// <summary>
    /// The client's start half an hour back, and prematch disabled: its first alive comes on time while it is
    /// disabled, and tells the producer's clock alone. The client enables it, and the next alive, ten seconds later,
    /// is stamped two hours ahead. The offset of the alive of the disabled producer is kept, as it is of the
    /// producer's clock, which runs while the client has it disabled: the first recovery starts at the client's start,
    /// not an hour past the producer's clock, where the latest alive's offset alone would put the window's start.
    /// Through the actor and the real alive dispatcher.
    /// </summary>
    [Fact]
    public async Task TheOffsetOfAnAliveOfADisabledProducerHoldsTheWindowsStartOnceItIsEnabled()
    {
        var clock = new HarnessClock(false);
        var producers = new ProducersType(Harness.List(60), clock);
        long start = clock.GetUtcNow().ToUnixTimeMilliseconds() - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        producers.SetProducerRecoveryFromTimestamp(Harness.Pre, start);
        producers.SetProducerState(Harness.Pre, false);
        await using var harness = new ActorHarness(Harness.Settings(), clock: clock, producers: producers);
        var handed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new SessionQueue(AliveCapacity, AliveMaxBytes, breaks: false);
        var dispatcher = new AliveDispatcher(
            queue,
            MaxMessageSize,
            new ClockOffsets(producers.IsKnown),
            new DelegateAliveFacts((producer, generatedAt, markAt, received, subscribed, changes) =>
            {
                harness.Actor.Alive(producer, generatedAt, markAt, received, subscribed, changes);
                handed.TrySetResult();
            }),
            harness.FeedClock);
        harness.Open(1, MessageInterest.AllMessages, true);
        harness.StartUp();
        dispatcher.Start();
        long onTime = harness.Now();
        try
        {
            Enqueue(harness.FeedClock, producers.StateChanges, queue, onTime);
            // in the actor's queue before the enable's fact
            await handed.Task.OrHang("the alive of the disabled producer handed to the actor");
            producers.SetProducerState(Harness.Pre, true);
            clock.Advance(TimeSpan.FromSeconds(10));
            Enqueue(
                harness.FeedClock,
                producers.StateChanges,
                queue,
                clock.GetUtcNow().ToUnixTimeMilliseconds() + (long)TimeSpan.FromHours(2).TotalMilliseconds);

            RecordedRequest after = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the first recovery");
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(start), after.After);
            Assert.True(start <= onTime);
        }
        finally
        {
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the alive dispatcher ended");
        }
    }

    /// <summary>
    /// Prematch starts disabled, its window an hour and the initial snapshot interval half an hour. Its alives while it
    /// is disabled are on time; the first after the client enables it is stamped forty-five minutes ahead. The offsets
    /// of the alives of the disabled producer are kept, as they are of its clock: the first recovery asks from the
    /// initial snapshot interval's start, inside the window by the earliest clock of the minute, not from fourteen
    /// minutes back, where the alive stamped ahead alone would put the window's start and the edge's minute.
    /// </summary>
    [Fact]
    public void TheAlivesOfADisabledProducerHoldTheWindowsStartOnceItIsEnabled()
    {
        var feed = new Harness(Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(30)), false, 60);
        var (queue, alives) = NewAlive(feed);
        feed.Producers.SetProducerState(Harness.Pre, false);
        feed.Open(1, MessageInterest.AllMessages);
        long gapStart = feed.Now() - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        feed.Start();
        for (int i = 0; i < 3; i++)
        {
            Deliver(feed, queue, alives, feed.Now());
            feed.Advance(TimeSpan.FromSeconds(10));
        }

        // nothing asked while disabled
        Assert.Empty(feed.Snapshots(Harness.Pre));

        feed.Producers.SetProducerState(Harness.Pre, true);
        Deliver(feed, queue, alives, feed.Now() + (long)TimeSpan.FromMinutes(45).TotalMilliseconds);

        // the first recovery
        Assert.Single(feed.Snapshots(Harness.Pre));
        // from the initial snapshot interval's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(gapStart), feed.LastSnapshot(Harness.Pre).After);
    }

    /// <summary>
    /// The producer's own gap is older than the window and the recovery for it is clamped; the API takes the request.
    /// The client then disables and enables prematch, which opens the session's gap from its disabled start, as old, and
    /// after the request: the recovery does not cover it. Disabled and enabled once more, the gap is numbered anew. The
    /// session, silent for so long, was late meanwhile, and what the clamped recovery sent may have been dropped from its
    /// queue: the recovery completes, and the next one starts where it did, once.
    /// </summary>
    [Fact]
    public void AGapAnEnableNumbersAnewDuringAClampedRecoveryRepeatsWhereThatOneAskedOnceForALateSession()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        feed.Advance(TimeSpan.FromSeconds(10));
        feed.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        feed.Advance(TimeSpan.FromMinutes(70));
        feed.Alive(Harness.Pre);
        var clamped = feed.LastSnapshot(Harness.Pre);
        // the window's start and the edge's minute
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(feed.Now() - (long)TimeSpan.FromHours(1).TotalMilliseconds + Edge),
            clamped.After);
        feed.Accept(clamped);
        for (int i = 0; i < 2; i++)
        {
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Producers.SetProducerState(Harness.Pre, false);
            feed.Advance(TimeSpan.FromSeconds(1));
            feed.Producers.SetProducerState(Harness.Pre, true);
        }

        // still in flight
        Assert.Equal(clamped.RequestId, feed.Machine.InFlightRecovery(Harness.Pre));

        feed.Machine.SnapshotComplete(1, Harness.Pre, clamped.RequestId);

        var again = feed.LastSnapshot(Harness.Pre);
        // asked for the session's gap
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // where the clamped one asked
        Assert.Equal(clamped.After, again.After);
        feed.Complete(again, 1);
        // settled
        var point = feed.TimestampForRecovery(Harness.Pre);
        Assert.NotNull(point);
        Assert.True(point.Value > clamped.After);
    }

    /// <summary>
    /// Session 2 may still hold what the clamped recovery sent when the feed closes, and a late sample of its queue is
    /// read then, with the producer's clock offset lapsed: it has no age, and keeps a late start all the same. The late
    /// start keeps where the clamped recovery asked from as well: a queue lost after it asks again from there, not from
    /// the window's start and the edge's minute as they are then, which would skip what lies between.
    /// </summary>
    [Fact]
    public void ASampleReadAtTheCloseWithTheOffsetLapsedKeepsWhereARecoveryClampedToTheWindowAsked()
    {
        var split = new Harness(Harness.Settings(), false, 60);
        var clamped = ClampedRecoveryLowPriorityMayHold(split);
        split.Complete(clamped, 1);
        // no alive: the offset has lapsed
        split.Advance(TimeSpan.FromSeconds(21));

        split.Machine.SampleAtClose(
            2, Harness.Pre, split.Now() - 30_000, split.FeedClock.Stamp(), RecoveryMachine.NewestQueue, 0);
        var lateFrom = split.Machine.LateFrom(2, Harness.Pre);
        // session 2 late from where the clamped recovery's messages began
        Assert.NotNull(lateFrom);
        Assert.NotNull(clamped.After);
        Assert.True(lateFrom < clamped.After.Value.ToUnixTimeMilliseconds());
        // a message handled after it, past what the completion owes the lane: it may hold none of the recovery any
        // more, so only the late start keeps where it asked from
        split.LiveMessage(2, Harness.Pre, TimeSpan.Zero);
        split.Machine.ChannelLost(2);
        split.Machine.ChannelReopened(2);
        // the producer was silent: the recovery waits for its next alive
        split.Alive(Harness.Pre);

        var again = split.LastSnapshot(Harness.Pre);
        // asked for again
        Assert.NotEqual(clamped.RequestId, again.RequestId);
        // from where the recovery session 2 may have held asked
        Assert.Equal(clamped.After, again.After);
    }
}
