using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Tests.Configuration;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using FeedClock = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>Who writes the fields the feed owns: the feed while it is live, REST once it is quiet.</summary>
public class LiveStateTest
{
    private const long Live = 2;
    private const long Prematch = 1;
    private const long Fresh = 1_000;
    /// <summary>The age of a message a few minutes late: no timely one, so no exception to the watermark's order.</summary>
    private const long Stale = 5 * 60 * 1000;

    private static readonly Field<string> Status = Field<string>.Shared("status");
    private static readonly Field<long?> Timestamp = Field<long?>.Shared("timestamp");
    private static readonly Field<int?> HomeScore = Field<int?>.Shared("homeScore");
    private static readonly Field<string> Clock = Field<string>.Shared("clock");

    private readonly SplitClock _time = new();
    private readonly FeedClock _clock;
    private readonly LiveState<string> _live;
    private readonly long _start;

    public LiveStateTest()
    {
        _clock = FeedClock.Of(_time);
        _live = new LiveState<string>(1_000, _clock);
        _start = Now();
    }

    [Fact]
    public void AMatchWhoseSummaryLoadedBeforeKickOffGoesLiveWithTheFeed()
    {
        Assert.Null(_live.Get("m1")); // nothing loaded yet
        Assert.True(_live.RestWriteIfQuiet("m1", StatusWrite("not started"))); // the summary, before the feed has said anything
        Assert.Equal("not started", StatusOf("m1"));

        Assert.True(_live.FeedWriteIfNewer("m1", Live, 1_000, Fresh, Now(), StatusWrite("live"))); // kick-off, on the feed
        Assert.Equal("live", StatusOf("m1"));
        Assert.False(_live.RestWriteIfQuiet("m1", StatusWrite("not started"))); // a summary from before kick-off, answered late
        Assert.Equal("live", StatusOf("m1"));

        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis + 60_000));
        Assert.True(_live.RestWriteIfQuiet("m1", StatusWrite("ended"))); // the feed has gone quiet
        Assert.Equal("ended", StatusOf("m1"));
    }

    [Fact]
    public void LiveValuesAreFreshForTheStatusAgeAfterTheFeedOrRestLastWroteThem()
    {
        _live.RestWriteIfQuiet("m1", StatusWrite("not started"));
        Assert.True(_live.Get("m1")!.IsFresh(Now()));
        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis + 1_000));
        Assert.False(_live.Get("m1")!.IsFresh(Now())); // the summary is loaded again

        _live.FeedWriteIfNewer("m1", Live, 1_000, Fresh, Now(), StatusWrite("live"));
        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis - 1_000));
        Assert.True(_live.Get("m1")!.IsFresh(Now())); // the feed wrote it within the status age
        _time.Advance(TimeSpan.FromSeconds(2));
        var quiet = _live.Get("m1")!;
        Assert.False(quiet.IsFresh(Now())); // the feed went quiet
        Assert.Equal("live", quiet.Get(Status)); // still there to read meanwhile
    }

    [Fact]
    public void AWriteKeepsWhatItDoesNotCarryAndClearsOnlyWhatItSaysIsGone()
    {
        _live.FeedWriteIfNewer("m1", Live, 1_000, Fresh, Now(),
            LiveWrite.Of().Put(Status, "live").Put(HomeScore, 1).Put(Clock, "12:00"));
        _live.FeedWriteIfNewer("m1", Live, 2_000, Fresh, Now(), LiveWrite.Of().Put(HomeScore, 2));
        var values = _live.Get("m1")!;
        Assert.Equal("live", values.Get(Status)); // not carried: kept
        Assert.Equal(2, values.Get(HomeScore));
        Assert.Equal("12:00", values.Get(Clock));

        _live.FeedWriteIfNewer("m1", Live, 3_000, Fresh, Now(),
            LiveWrite.Of().Put(Status, "ended").Clear(Clock));
        values = _live.Get("m1")!;
        Assert.Equal("ended", values.Get(Status));
        Assert.Null(values.Get(Clock)); // cleared
        Assert.Equal(2, values.Get(HomeScore));
        _live.FeedWriteIfNewer("m1", Live, 4_000, Fresh, Now(),
            LiveWrite.Of().Put(HomeScore, 3).Clear(Status));
        Assert.Equal(2, values.Get(HomeScore)); // a snapshot: a later write does not change it
        Assert.Equal("ended", values.Get(Status));
        Assert.Equal(3, _live.Get("m1")!.Get(HomeScore));
    }

    [Fact]
    public void AnAmendedFieldKeepsItsValueChangedAndStaysAbsentWhereItHasNone()
    {
        _live.FeedWriteIfNewer("m1", Live, 1_000, Fresh, Now(), LiveWrite.Of().Put(Clock, "12:00"));
        _live.FeedWriteIfNewer("m1", Live, 2_000, Fresh, Now(),
            LiveWrite.Of().Put(HomeScore, 1).Amend(Clock, clock => clock + "?"));
        var values = _live.Get("m1")!;
        Assert.Equal("12:00?", values.Get(Clock)); // kept, changed
        Assert.Equal(1, values.Get(HomeScore));

        _live.FeedWriteIfNewer("m2", Live, 1_000, Fresh, Now(), LiveWrite.Of().Amend(Clock, clock => clock + "?"));
        Assert.Null(_live.Get("m2")!.Get(Clock)); // none to change

        _live.FeedWriteIfNewer("m1", Live, 3_000, Fresh, Now(),
            LiveWrite.Of().Put(Clock, "13:00").Amend(Clock, clock => "never"));
        Assert.Equal("13:00", _live.Get("m1")!.Get(Clock)); // a value put wins
        _live.FeedWriteIfNewer("m1", Live, 4_000, Fresh, Now(),
            LiveWrite.Of().Clear(Clock).Amend(Clock, clock => "never"));
        Assert.Null(_live.Get("m1")!.Get(Clock)); // a clear wins
    }

    [Fact]
    public void RestFillsWhatTheFeedHasNotSentAndTakesNothingOver()
    {
        Assert.False(_live.RestFill("m1", LiveWrite.Of().Put(Clock, "from REST"), () => false)); // no record: the next read loads the summary
        Assert.Null(_live.Get("m1"));

        _live.FeedWriteIfNewer("m1", Live, 1_000, Fresh, Now(), StatusWrite("live"));
        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis - 60_000));
        Assert.False(_live.RestFill("m1", LiveWrite.Of().Put(Clock, "12:00"), () => true)); // from an abandoned fetch
        Assert.True(_live.RestFill("m1",
            LiveWrite.Of().Put(Status, "ended").Put(Clock, "12:00").Clear(Status), () => false));
        var values = _live.Get("m1")!;
        Assert.Equal("12:00", values.Get(Clock)); // none yet: filled
        Assert.Equal("live", values.Get(Status)); // the feed's: neither replaced nor cleared
        Assert.False(_live.RestFill("m1", LiveWrite.Of().Put(Clock, "13:00"), () => false)); // nothing left to fill

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(_live.Get("m1")!.IsFresh(Now())); // a fill is no REST write: quiet since the feed's last message
        Assert.False(FeedWrite("m1", Live, 999, Stale)); // nor did it move the watermark
        Assert.True(_live.RestWriteIfQuiet("m1", StatusWrite("ended")));
        Assert.Equal("ended", StatusOf("m1"));
    }

    [Fact]
    public void ASummaryFromAnAbandonedFetchDoesNotWrite()
    {
        _live.RestWriteIfQuiet("m1", StatusWrite("ended"), () => false);
        Assert.False(_live.RestWriteIfQuiet("m1", StatusWrite("not started"), () => true)); // its loader replaced it with the fetch that wrote ended
        Assert.Equal("ended", StatusOf("m1"));
    }

    [Fact]
    public void ALiveMessageWaitsForASummaryBeingWrittenAndThenOverwritesIt()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var aboutToCall = new ManualResetEventSlim(false);
        Thread? feed = null;
        Exception? feedFailure = null;
        bool feedWrote = false;
        bool restWrote = _live.RestWriteIfQuiet("m1", StatusWrite("not started"), () =>
        {
            // the abandoned check runs inside the record's compute: holding it there holds the write
            Assert.True(_live.Gate.IsHeldByCurrentThread);
            bool entered = true;
            var other = new Thread(() =>
            {
                entered = _live.Gate.TryEnter();
                if (entered)
                {
                    _live.Gate.Exit();
                }
            })
            { IsBackground = true };
            other.Start();
            other.Join();
            Assert.False(entered);
            feed = new Thread(() =>
            {
                try
                {
                    aboutToCall.Set();
                    feedWrote = _live.FeedWriteIfNewer("m1", Live, 1_000, Fresh, Now(), StatusWrite("live"));
                }
                catch (Exception exception)
                {
                    feedFailure = exception;
                }
            })
            { IsBackground = true };
            feed.Start();
            aboutToCall.Wait(cancellation);
            return false;
        });
        Assert.True(restWrote);
        Assert.NotNull(feed);
        feed!.Join();
        Assert.Null(feedFailure);
        Assert.True(feedWrote);
        Assert.Equal("live", StatusOf("m1")); // the feed's, written after
        Assert.False(_live.RestWriteIfQuiet("m1", StatusWrite("not started"))); // and the feed owns it now
    }

    [Fact]
    public void LiveStateHasNoValuePerLocale()
    {
        Field<string> localized = Field<string>.Localized("name");
        Assert.Throws<ArgumentException>(() => LiveWrite.Of().Put(localized, "x"));
        Assert.Throws<ArgumentException>(() => LiveWrite.Of().Clear(localized));
    }

    [Fact]
    public void AnOlderMessageFromTheSameProducerDoesNotWrite()
    {
        Assert.True(FeedWrite("m1", Live, 2_000, Fresh));
        Assert.False(FeedWrite("m1", Live, 1_000, Fresh)); // older
        Assert.True(FeedWrite("m1", Live, 2_000, Fresh)); // the same again
        Assert.True(FeedWrite("m1", Live, 3_000, Fresh)); // newer
        Assert.False(FeedWrite("m1", Live, 2_500, Fresh)); // older than the newest
        Assert.Equal(3_000L, TimestampOf("m1"));
    }

    [Fact]
    public void AReplayedMessageWritesInTheOrderItComesAndTheWatermarkKeepsTheNewest()
    {
        _live.FeedWriteReplayed("m1", Live, 2_000, Now(), StatusWrite("ended"));
        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis + 60_000));
        _live.FeedWriteReplayed("m1", Live, 1_000, Now(), StatusWrite("live"));
        Assert.Equal("live", StatusOf("m1")); // the same match played again
        Assert.True(_live.Get("m1")!.IsFresh(Now())); // the feed owns it again from the second run
        Assert.False(_live.RestWriteIfQuiet("m1", StatusWrite("not started"))); // so a summary does not take it over
        Assert.False(_live.FeedWriteIfNewer("m1", Live, 1_500, Fresh, Now(), StatusWrite("ended"))); // a message in order, older than the newest that wrote
        Assert.True(_live.FeedWriteIfNewer("m1", Live, 2_000, Fresh, Now(), StatusWrite("ended")));
    }

    [Fact]
    public void EachProducerHasItsOwnWatermark()
    {
        Assert.True(FeedWrite("m1", Live, 5_000, Fresh));
        Assert.True(FeedWrite("m1", Prematch, 1_000, Fresh)); // the clocks of two producers are not compared
        Assert.True(FeedWrite("m2", Live, 1_000, Fresh)); // another match
    }

    [Fact]
    public void AMessageOlderThanTheStatusAgeWritesNothingAndLeavesNoWatermark()
    {
        long backlog = LiveState<string>.StatusAgeMillis + 1_000;
        Assert.False(FeedWrite("m1", Live, 9_000, backlog));
        Assert.Null(_live.Get("m1"));
        Assert.True(RestWrite("m1")); // no watermark was left
        Assert.True(FeedWrite("m1", Live, 1_000, LiveState<string>.StatusAgeMillis)); // exactly the status age still writes
    }

    [Fact]
    public void RestWritesOnlyOnceTheFeedHasBeenQuietForTheStatusAge()
    {
        Assert.True(RestWrite("m1")); // the feed never wrote
        FeedWrite("m1", Live, 1_000, Fresh);
        Assert.False(RestWrite("m1"));

        _time.Advance(TimeSpan.FromMinutes(19));
        FeedWrite("m1", Prematch, 1_000, Fresh);
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(RestWrite("m1")); // the prematch producer wrote 2 minutes ago
        _time.Advance(TimeSpan.FromMinutes(19));
        Assert.True(RestWrite("m1")); // both quiet for over 20 minutes
        Assert.False(FeedWrite("m1", Live, 900, Stale)); // REST taking over does not forget the watermarks
    }

    /// <summary>
    /// Two sessions take the lock in another order than they received: A, received at minute 5,
    /// writes first; then B, stamped after A and received at minute 0, writes by its newer stamp and
    /// the receipt of the last write moves back to minute 0. The feed wrote what it received at
    /// minute 5, and is quiet from then on.
    /// </summary>
    [Fact]
    public void RestDoesNotWriteWhileTheLatestReceiptOfTheFeedIsWithinTheStatusAgeWhateverTheLastWriteReceived()
    {
        Assert.True(Message("m1", Base, 5 * 60 * 1000, Fresh)); // A
        Assert.True(Message("m1", Base + 1, 0, Fresh)); // B: newer by its stamp, received before A

        _time.Advance(TimeSpan.FromMinutes(22));
        Assert.False(RestWrite("m1")); // the feed received a message 17 minutes ago, B 22
        Assert.Equal(Base + 1, TimestampOf("m1")); // the feed's value stays

        _time.Advance(TimeSpan.FromMinutes(4));
        Assert.True(RestWrite("m1")); // both over the status age
    }

    [Fact]
    public void LiveValuesAreFreshForTheStatusAgeAfterTheLatestReceiptOfTheFeedWhateverTheLastWriteReceived()
    {
        Assert.True(Message("m1", Base, 5 * 60 * 1000, Fresh)); // A
        Assert.True(Message("m1", Base + 1, 0, Fresh)); // B: newer by its stamp, received before A

        _time.Advance(TimeSpan.FromMinutes(22));
        Assert.True(_live.Get("m1")!.IsFresh(Now())); // the feed received a message 17 minutes ago, B 22

        _time.Advance(TimeSpan.FromMinutes(4));
        Assert.False(_live.Get("m1")!.IsFresh(Now())); // both over the status age
    }

    [Fact]
    public void ARecordOutlivesTheStatusByADayAndIsBounded()
    {
        FeedWrite("m1", Live, 5_000, Fresh);
        _time.Advance(TimeSpan.FromHours(23));
        Assert.False(FeedWrite("m1", Live, 4_000, Stale)); // still remembered
        _time.Advance(TimeSpan.FromHours(2));
        Assert.Null(_live.Get("m1")); // forgotten after 24 hours
        Assert.True(FeedWrite("m1", Live, 4_000, Fresh));

        var bounded = new LiveState<string>(10, _clock);
        for (int i = 0; i < 100; i++)
        {
            bounded.RestWriteIfQuiet("m" + i, StatusWrite("not started"));
        }
        Assert.Equal(10L, bounded.Size());
        Assert.False(bounded.Holds("m0")); // the least recently written went
        Assert.True(bounded.Holds("m99"));
        Assert.Equal(0L, bounded.Dropped()); // the feed owned none of them

        // by its last write, not its first
        bounded.RestWriteIfQuiet("m90", StatusWrite("not started"));
        bounded.RestWriteIfQuiet("m100", StatusWrite("not started"));
        Assert.True(bounded.Holds("m90")); // written again, the newest
        Assert.False(bounded.Holds("m91")); // the least recently written now
    }

    [Fact]
    public void AnEntityTheFeedOwnsStaysWhileOthersMakeRoom()
    {
        var bounded = new LiveState<string>(10, _clock);
        bounded.FeedWriteIfNewer("live", Live, 5_000, Fresh, Now(), StatusWrite("live"));
        for (int i = 0; i < 1_000; i++)
        {
            bounded.RestWriteIfQuiet("other " + i, StatusWrite("not started"));
        }
        Assert.Equal(10L, bounded.Size());
        Assert.Equal("live", StatusOf(bounded, "live")); // the oldest, but the feed's
        Assert.False(bounded.FeedWriteIfNewer("live", Live, 4_000, Fresh, Now(), StatusWrite("older"))); // an older message from the producer still does not write
        Assert.False(bounded.RestWriteIfQuiet("live", StatusWrite("not started"))); // the feed wrote it a moment ago

        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis + 60_000));
        // it joins the others as the newest when the feed stops owning it, so the nine older go first
        for (int i = 0; i < 9; i++)
        {
            bounded.RestWriteIfQuiet("later " + i, StatusWrite("not started"));
        }
        Assert.True(bounded.Holds("live"));
        for (int i = 9; i < 20; i++)
        {
            bounded.RestWriteIfQuiet("later " + i, StatusWrite("not started"));
        }
        Assert.False(bounded.Holds("live")); // no longer the feed's, it made room
        Assert.Equal(0L, bounded.Dropped());
    }

    [Fact]
    public void EntitiesTheFeedOwnsGoPastTheBoundToTwiceItAndThenTheOldestAreDroppedAndCounted()
    {
        var bounded = new LiveState<string>(16, _clock);
        for (int i = 0; i < 64; i++)
        {
            bounded.FeedWriteIfNewer("live " + i, Live, 1, Fresh, Now(), StatusWrite("live"));
        }
        Assert.Equal(32L, bounded.Size()); // twice the bound
        Assert.Equal(32L, bounded.Dropped()); // what did not fit, counted
        Assert.False(bounded.Holds("live 0")); // the oldest dropped
        Assert.True(bounded.Holds("live 63"));

        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis + 60_000));
        bounded.RestWriteIfQuiet("later", StatusWrite("not started"));
        Assert.Equal(16L, bounded.Size()); // what the feed no longer owns makes room down to the bound
        Assert.True(bounded.Holds("later"));
        Assert.Equal(32L, bounded.Dropped());
    }

    [Fact]
    public void TheRecordJustWrittenIsNeverTheOneThatMakesRoom()
    {
        var bounded = new LiveState<string>(10, _clock);
        for (int i = 0; i < 10; i++)
        {
            bounded.FeedWriteIfNewer("live " + i, Live, 1, Fresh, Now(), StatusWrite("live"));
        }
        Assert.True(bounded.RestWriteIfQuiet("new", StatusWrite("not started")));
        Assert.True(bounded.Holds("new")); // over the bound only by those the feed owns
        Assert.Equal(11L, bounded.Size());
    }

    [Fact]
    public void OthersMakeRoomBeforeAnyTheFeedOwnsHoweverManyItOwns()
    {
        var bounded = new LiveState<string>(40, _clock);
        for (int i = 0; i < 40; i++)
        {
            bounded.FeedWriteIfNewer("live " + i, Live, 1, Fresh, Now(), StatusWrite("live"));
        }
        bounded.RestWriteIfQuiet("quiet", StatusWrite("not started"));
        for (int i = 40; i < 80; i++)
        {
            bounded.FeedWriteIfNewer("live " + i, Live, 1, Fresh, Now(), StatusWrite("live"));
        }
        Assert.False(bounded.Holds("quiet")); // behind forty the feed owns, it went first
        Assert.Equal(0L, bounded.Dropped()); // none the feed owns
        Assert.Equal(80L, bounded.Size());
    }

    [Fact]
    public void AWriteThatThrowsChangesNothing()
    {
        _live.FeedWriteIfNewer("m1", Live, 5_000, Fresh, Now(), StatusWrite("live"));
        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis + 60_000));
        Assert.Throws<InvalidOperationException>(() =>
            _live.RestWriteIfQuiet("m1", StatusWrite("ended"),
                () => throw new InvalidOperationException("the loader failed")));
        Assert.Equal("live", StatusOf("m1"));
        Assert.False(FeedWrite("m1", Live, 4_000, Stale)); // its watermark is still there
        Assert.True(_live.RestWriteIfQuiet("m1", StatusWrite("ended"))); // and the lock was let go of
    }

    [Fact]
    public async Task ConcurrentMessagesForOneEntityLeaveTheNewestValue()
    {
        var cancellation = TestContext.Current.CancellationToken;
        for (int round = 0; round < 20; round++)
        {
            string entity = "m" + round;
            var writes = new List<Task<bool>>();
            for (long timestamp = 1; timestamp <= 50; timestamp++)
            {
                long at = timestamp;
                writes.Add(Task.Run(
                    () => _live.FeedWriteIfNewer(entity, Live, at, Fresh, Now(), LiveWrite.Of().Put(Timestamp, at)),
                    cancellation));
            }
            await Task.WhenAll(writes);
            Assert.Equal(50L, TimestampOf(entity)); // the newest message's value
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(-30)]
    public void AStepOfTheWallClockDoesNotLetRestTakeOverAFeedThatIsStillLive(long minutes)
    {
        var split = new SplitClock();
        var clock = FeedClock.Of(split);
        var state = new LiveState<string>(1_000, clock);
        state.FeedWriteIfNewer("m1", Live, 1_000, Fresh, clock.MonoMillis(), StatusWrite("live"));

        split.StepWall(TimeSpan.FromMinutes(minutes));
        Assert.False(state.RestWriteIfQuiet("m1", StatusWrite("ended"))); // the feed wrote a moment ago by the monotonic clock
        Assert.Equal("live", StatusOf(state, "m1"));
        Assert.True(state.Get("m1")!.IsFresh(clock.MonoMillis())); // the feed's status is as fresh as it was
    }

    [Theory]
    [InlineData(30)]
    [InlineData(0)]
    [InlineData(-30)]
    public void AFeedQuietByTheMonotonicClockIsTakenOverByRestWhateverTheWallClockSays(long minutes)
    {
        var split = new SplitClock();
        var clock = FeedClock.Of(split);
        var state = new LiveState<string>(1_000, clock);
        state.FeedWriteIfNewer("m1", Live, 1_000, Fresh, clock.MonoMillis(), StatusWrite("live"));

        split.AdvanceMono(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis + 60_000));
        split.StepWall(TimeSpan.FromMinutes(minutes));
        Assert.False(state.Get("m1")!.IsFresh(clock.MonoMillis())); // the summary is to be loaded again
        Assert.True(state.RestWriteIfQuiet("m1", StatusWrite("ended"))); // quiet for the status age
        Assert.Equal("ended", StatusOf(state, "m1"));
    }

    [Fact]
    public void ARecordAgesByTheMonotonicClockWhateverTheWallClockSays()
    {
        var split = new SplitClock();
        var clock = FeedClock.Of(split);
        var state = new LiveState<string>(1_000, clock);
        state.RestWriteIfQuiet("m1", StatusWrite("ended"));

        split.StepWall(TimeSpan.FromMilliseconds(LiveState<string>.AgeMillis + 3_600_000));
        Assert.True(state.Holds("m1")); // a wall clock step forward

        split.AdvanceMono(TimeSpan.FromMilliseconds(LiveState<string>.AgeMillis + 3_600_000));
        split.StepWall(TimeSpan.FromMilliseconds(-(LiveState<string>.AgeMillis + 3_600_000)));
        Assert.False(state.Holds("m1")); // the record's own day is over
    }

    // ---- a watermark no delivery delay explains does not hold the correct messages back

    [Fact]
    public void ATimestampAheadOfItsProducerDoesNotHoldBackTheCorrectMessagesThatFollow()
    {
        Assert.True(Message("m1", Base + TenMinutes, 0, Fresh)); // the bad one

        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // a correct one a second later
        Assert.Equal(Base + 1_000, TimestampOf("m1"));
        Assert.True(Message("m1", Base + 2_000, 2_000, Fresh)); // the next, in order
        Assert.False(Message("m1", Base + 1_500, 2_500, Fresh)); // a swapped one: the watermark is the correct one's now
        Assert.Equal(Base + 2_000, TimestampOf("m1"));

        Assert.True(Message("m1", Base + TenMinutes + 5_000, 3_000, Fresh)); // another bad one is newer by its stamp
        Assert.True(Message("m1", Base + 4_000, 4_000, Fresh)); // and the correct one after it takes over again
        Assert.Equal(Base + 4_000, TimestampOf("m1"));
    }

    /// <summary>The swaps the rule must keep refusing: every earlier rule died on one of these.</summary>
    [Theory]
    // swapped by (ms), received after the newer one by (ms), the age by the producer's alives (ms)
    [InlineData(50, 3, 100)]
    [InlineData(1000, 5, 100)]
    [InlineData(5000, 100, 100)]
    [InlineData(25000, 300, 100)]
    // alives 3 s and 25 s late: the corrected age is negative
    [InlineData(2000, 300, -2700)]
    [InlineData(1000, 300, -24700)]
    // R + G is 31 s, but the message is 28 s old: it is a late one
    [InlineData(28000, 3000, 28000)]
    public void AnOrdinarilySwappedMessageIsStillRefused(long swap, long receivedAfter, long ageMillis)
    {
        Assert.True(Message("m1", Base, 0, Fresh));
        Assert.False(Message("m1", Base - swap, receivedAfter, ageMillis));
        Assert.Equal(Base, TimestampOf("m1"));
    }

    [Fact]
    public void AMessageThatSatInABacklogDoesNotTakeTheWatermarkOver()
    {
        Assert.True(Message("m1", Base, 0, Fresh));
        long timely = Takeover.Defaults.TimelyAgeMillis;
        Assert.False(Message("m1", Base - 40_000, 1_000, timely + 1)); // R + G is 41 s, and it is a millisecond too old to be timely
        Assert.True(Message("m1", Base - 40_000, 2_000, timely)); // at the timely age exactly, it is
    }

    /// <summary>The stated limit: a producer's alives 35 s late make a backlog message of 45 s look timely.</summary>
    [Fact]
    public void ABacklogMessageOfAProducerWhoseAlivesAreVeryLateTakesTheWatermarkOver()
    {
        Assert.True(Message("m1", Base, 0, Fresh));
        Assert.True(Message("m1", Base - 45_000, 100, (45 - 35) * 1_000)); // the alives' delay is taken off its age: it reads timely
    }

    [Fact]
    public void AMessageReceivedBeforeTheWatermarksIsNotTheLaterOneWhateverElseIsTrue()
    {
        Assert.True(Message("m1", Base + TenMinutes, 5_000, Fresh));
        Assert.False(Message("m1", Base, 4_000, Fresh)); // received before it, handled after it by another session
        Assert.False(Message("m1", Base, 5_000, Fresh)); // in the same millisecond
        Assert.True(Message("m1", Base, 5_001, Fresh)); // a millisecond later
    }

    /// <summary>
    /// Two sessions take the lock in another order than they received: the correct update U,
    /// received at 1000, writes first; then the bad F, received at 900, writes by its newer stamp and
    /// the watermark's receipt is 900; then the timely C, received at 950, is stamped after U's
    /// (so the stamp floor below does not refuse it) but received before it: it must not take the
    /// watermark over.
    /// </summary>
    [Fact]
    public void AMessageReceivedBeforeAnUpdateThatWroteDoesNotTakeOverWhateverTheWatermarksReceiptIs()
    {
        Assert.True(Message("m1", Base + 800, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + TenMinutes, 900, Ahead)); // F: newer by its stamp, received before U
        Assert.False(Message("m1", Base + 850, 950, Fresh)); // C: timely, received before U
        Assert.Equal(Base + TenMinutes, TimestampOf("m1")); // F's value stays
        Assert.False(Message("m1", Base + 850, 1_000, Fresh)); // received with U: not after it
        Assert.True(Message("m1", Base + 1_100, 1_001, Fresh)); // a correct message received after all of them takes over
        Assert.Equal(Base + 1_100, TimestampOf("m1"));
    }

    /// <summary>
    /// Two sessions take the lock in another order than they received: the correct update U,
    /// received at 1000, writes first; then F, stamped ten minutes ahead and received at 900, writes
    /// by its newer stamp. A timely C stamped before U, received after U (by a millisecond, or by a
    /// moment), passes the receipt and the gap against F, but is older than a write that was
    /// correct: it is refused, by the stamp F's jump left U's behind. A message stamped after U
    /// takes over.
    /// </summary>
    [Fact]
    public void AMessageOlderThanTheUpdateBeforeTheJumpIsRefusedWhateverItsReceipt()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + TenMinutes, 900, Ahead)); // F: newer by its stamp, handled after U, received before it
        Assert.False(Message("m1", Base + 950, 1_001, Fresh)); // C: received a millisecond after U, stamped before it
        Assert.False(Message("m1", Base + 950, 1_100, Fresh)); // or a moment after
        Assert.Equal(Base + TenMinutes, TimestampOf("m1")); // F's value stays
        Assert.True(Message("m1", Base + 1_010, 1_100, Fresh)); // a message stamped after U takes over
        Assert.Equal(Base + 1_010, TimestampOf("m1"));
    }

    /// <summary>
    /// The stamp floor is the update before the jump: a timely message stamped a millisecond below it
    /// is refused, one stamped exactly at it is not, the receipt and the gap being as good for both.
    /// </summary>
    [Fact]
    public void AMessageStampedExactlyAtTheStampBeforeTheJumpTakesOverAndOneBelowDoesNot()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + TenMinutes, 900, Ahead)); // F: newer by its stamp, handled after U, received before it
        Assert.False(Message("m1", Base + 999, 1_001, Fresh)); // C: a millisecond below U's stamp
        Assert.Equal(Base + TenMinutes, TimestampOf("m1")); // F's value stays
        Assert.True(Message("m1", Base + 1_000, 1_002, Fresh)); // C: exactly at U's stamp
        Assert.Equal(Base + 1_000, TimestampOf("m1"));
    }

    [Fact]
    public void TheStampBeforeTheJumpIsKeptThroughFurtherRaisesAndForgottenWhenAMessageTakesOver()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh));
        Assert.True(Message("m1", Base + TenMinutes, 1_100, Ahead)); // the jump
        Assert.True(Message("m1", Base + TenMinutes + 500, 1_200, Ahead)); // a small raise
        Assert.True(Message("m1", Base + 3 * TenMinutes, 1_300, Ahead * 3)); // a second jump, which does not take the bad stamp before it
        Assert.False(Message("m1", Base + 950, 1_400, Fresh)); // still below U's
        Assert.True(Message("m1", Base + 1_020, 1_500, Fresh)); // C1 takes over

        Assert.True(Message("m1", Base + TenMinutes, 1_600, Ahead)); // a new jump, from C1
        Assert.False(Message("m1", Base + 1_010, 1_700, Fresh)); // between U and C1: older than the write the jump left behind
        Assert.True(Message("m1", Base + 1_030, 1_800, Fresh)); // after C1
    }

    /// <summary>
    /// A stamp ahead jumps, the match goes quiet, and a correct message at the producer's now raises
    /// the watermark past it: the stamp the first jump left behind is stale, and the next jump leaves
    /// the correct message's. An older correct message that comes after it is refused by that stamp.
    /// </summary>
    [Fact]
    public void AMessageAtTheProducersNowThatRaisesTheWatermarkReplacesTheStampBeforeAnEarlierJump()
    {
        long quiet = TenMinutes;
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 1_000 + TenMinutes, 1_100, Ahead)); // F1: ten minutes ahead, the jump

        Assert.True(Message("m1", Base + 1_500 + TenMinutes, 1_100 + quiet, Fresh)); // V: ten quiet minutes on, at the producer's now, a little past F1's stamp
        Assert.True(Message("m1", Base + 1_500 + 2 * TenMinutes, 1_200 + quiet, Ahead)); // F2: ten minutes ahead again, the jump

        Assert.False(Message("m1", Base + 1_000 + TenMinutes, 1_300 + quiet, Fresh)); // C: timely, received after all, older than V
        Assert.Equal(Base + 1_500 + 2 * TenMinutes, TimestampOf("m1")); // F2's value stays
        Assert.True(Message("m1", Base + 1_600 + TenMinutes, 1_400 + quiet, Fresh)); // a message stamped after V takes over
    }

    /// <summary>A late message, then a normal one: a jump by the late stamp, which the normal message is past.</summary>
    [Fact]
    public void AJumpFromALateMessageToATimelyOneLeavesNoStampBehind()
    {
        Assert.True(Message("m1", Base, 0, 2 * 60 * 1000)); // A: a late message, two minutes old
        Assert.True(Message("m1", Base + 120_000, 1_000, Fresh)); // B: a timely one, the jump from A's stamp
        Assert.True(Message("m1", Base + 130_000, 11_000, Fresh)); // U
        Assert.True(Message("m1", Base + 130_000 + TenMinutes, 11_100, Ahead)); // F: ten minutes ahead, the jump from U

        Assert.False(Message("m1", Base + 129_500, 11_200, Fresh)); // C: timely, received after all, newer than A, older than U
        Assert.Equal(Base + 130_000 + TenMinutes, TimestampOf("m1")); // F's value stays
    }

    /// <summary>The bad stamp follows the benign jump directly: the floor is the timely message's, not the late one's.</summary>
    [Fact]
    public void AStampAheadRightAfterAJumpFromALateMessageLeavesTheTimelyMessagesStampBehind()
    {
        Assert.True(Message("m1", Base, 0, 2 * 60 * 1000)); // A: a late message, two minutes old
        Assert.True(Message("m1", Base + 120_000, 1_000, Fresh)); // B: a timely one, the jump from A's stamp
        Assert.True(Message("m1", Base + 120_000 + TenMinutes, 1_100, Ahead)); // F: ten minutes ahead, the jump from B

        Assert.False(Message("m1", Base + 60_000, 1_200, Fresh)); // C: timely, received after all, newer than A, older than B
        Assert.Equal(Base + 120_000 + TenMinutes, TimestampOf("m1")); // F's value stays
    }

    /// <summary>
    /// Two sessions take the lock in another order than they received: U, received at 50 s, writes;
    /// then F, stamped 10 ms after it and received at 0, writes in order. A timely C, stamped as U and
    /// received a millisecond after it - at or above the floor F's stamp ahead leaves, below F - is 1
    /// ms behind the latest receipt, not 50 s: it is a swap, not a takeover.
    /// </summary>
    [Fact]
    public void AMessageIsLateByTheLatestReceiptOfAWriteNotByTheWatermarksOwn()
    {
        Assert.True(Message("m1", Base + 50_000, 50_000, Fresh)); // U
        Assert.True(Message("m1", Base + 50_010, 0, -50_010)); // F: 10 ms newer, received before U, handled after it

        Assert.False(Message("m1", Base + 50_000, 50_001, 1)); // C: timely, received a millisecond after U, as old as U, 10 ms before F
        Assert.Equal(Base + 50_010, TimestampOf("m1")); // F's value stays
    }

    /// <summary>
    /// U, received at 1000, writes; then A, stamped after it and received at 500, writes in order; then
    /// F, a recovery's answer stamped 30.5 s after A and received 100 ms after U, is a jump: by the
    /// latest receipt only 100 ms went by, by A's own 600. C, timely, stamped before U, is refused by
    /// the stamp A left behind.
    /// </summary>
    [Fact]
    public void AJumpIsMeasuredFromTheLatestReceiptOfAWriteNotTheWatermarksOwn()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 2_000, 500, -1_500)); // A: newer, received before U, handled after it
        Assert.True(Recovery("m1", Base + 32_500, 1_100)); // F: a recovery's answer, 30.5 s after A, 100 ms after U: the jump

        Assert.False(Message("m1", Base + 950, 1_200, 250)); // C: timely, received after all, older than U and A
        Assert.Equal(Base + 32_500, TimestampOf("m1")); // F's value stays
    }

    /// <summary>A recovery's answer far ahead, a moment after U: the jump leaves U's stamp as the floor.</summary>
    [Fact]
    public void ARecoveryAnswerFarAheadOfTheUpdateBeforeItLeavesThatUpdatesStampBehind()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Recovery("m1", Base + 1_000 + TenMinutes, 1_100)); // R: ten minutes ahead, received 100 ms after U

        Assert.False(Message("m1", Base + 950, 1_200, 250)); // C: timely, received after all, older than U
        Assert.Equal(Base + 1_000 + TenMinutes, TimestampOf("m1")); // R's value stays
    }

    /// <summary>After a quiet match a recovery's answer is as far ahead as the quiet lasted: no jump, no floor.</summary>
    [Fact]
    public void ARecoveryAnswerAfterAQuietMatchIsNoJumpAndLeavesNoStampBehind()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Recovery("m1", Base + 301_000, 301_000)); // Q: five minutes on, by the stamp and by the receipt

        Assert.True(Message("m1", Base + 950, 302_000, Fresh)); // C: older than U, nothing was left behind: takes over
        Assert.Equal(Base + 950, TimestampOf("m1"));
    }

    /// <summary>
    /// A write received before the latest one, by a session that took the lock later, is no time
    /// passed: a recovery's answer 29.8 s ahead, received at 500 after U at 1000, is no jump, though
    /// the receipts read as 500 ms backwards.
    /// </summary>
    [Fact]
    public void ARecoveryAnswerReceivedBeforeTheLatestWriteHasNoTimePassedSinceIt()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Recovery("m1", Base + 1_000 + 29_800, 500)); // R: 29.8 s ahead, received before U, handled after it

        Assert.True(Message("m1", Base + 950, 1_200, Fresh)); // C: timely, received after all, older than U: no jump, no floor
        Assert.Equal(Base + 950, TimestampOf("m1"));
    }

    /// <summary>The raise of two stamps that are any long, overflowed, is as large as a raise can be.</summary>
    [Fact]
    public void ARaiseThatOverflowsIsAJump()
    {
        var takeover = Takeover.Defaults;
        Assert.True(takeover.Jumped(-1, 1_000, long.MaxValue, 1_000)); // overflowed
        Assert.True(takeover.Jumped(long.MinValue, 1_000, long.MaxValue, 1_000)); // the widest
        Assert.True(takeover.Jumped(1, 1_000, long.MaxValue, 1_000)); // not overflowed
        Assert.True(takeover.Jumped(1, 1_000, 30_002, 1_000)); // a millisecond over the margin
        Assert.False(takeover.Jumped(1, 1_000, 30_000, 1_000)); // the margin exactly
    }

    /// <summary>
    /// A stamp ahead by less than the margin plus the delay of the receipts is no jump, yet it is
    /// ahead of the producer's now: a correct message older than the update before it, and timely, is
    /// as much a swap as one after a jump, and is refused by that update's stamp.
    /// </summary>
    [Fact]
    public void AStampAheadByLessThanTheMarginLeavesTheStampBeforeItBehind()
    {
        Assert.True(Message("m1", Base, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 25_000, 1_100, -25_000)); // F: 25 s ahead, less than the margin and the 100 ms between the receipts

        Assert.False(Message("m1", Base - 5_100, 1_200, 5_300)); // C: timely, received after all, 30.1 s before F, older than U
        Assert.Equal(Base + 25_000, TimestampOf("m1")); // F's value stays
    }

    /// <summary>
    /// Two stamps ahead, the second a little further, neither a jump: the stamp before the first is
    /// the floor, not the first one's, so a correct message after U still takes over.
    /// </summary>
    [Fact]
    public void AChainOfStampsAheadByLessThanTheMarginKeepsTheStampBeforeTheFirstOne()
    {
        Assert.True(Message("m1", Base, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 20_000, 1_100, -20_000)); // F1
        Assert.True(Message("m1", Base + 25_000, 1_200, -24_000)); // F2, further ahead

        Assert.False(Message("m1", Base - 5_100, 1_300, 5_000)); // C1: timely, received after all, older than U
        Assert.True(Message("m1", Base + 1_000, 8_200, 7_000)); // C2: after U, received 7 s after F2: takes over
        Assert.Equal(Base + 1_000, TimestampOf("m1")); // C2's value
    }

    /// <summary>
    /// A late message between U and a stamp ahead is the watermark the stamp ahead raised, and its
    /// stamp is the floor: it neither records nor forgets one itself, being behind the producer's now.
    /// </summary>
    [Fact]
    public void ALateMessageBetweenAnUpdateAndAStampAheadIsTheStampBeforeIt()
    {
        Assert.True(Message("m1", Base, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 500, 1_100, 12_000)); // L: late, in order
        Assert.True(Message("m1", Base + 25_000, 1_200, -24_000)); // F: ahead of the producer's now

        Assert.False(Message("m1", Base + 300, 7_300, 5_000)); // C: timely, received after all, after U, before L
        Assert.True(Message("m1", Base + 600, 8_300, 7_000)); // a message after L takes over
    }

    /// <summary>
    /// A fast component's stamps are the first the entity sees, one after another: there is no update
    /// before the first to hold the correct messages above, and the first is not one: a correct message
    /// after them takes over, as it does after one.
    /// </summary>
    [Fact]
    public void ASecondStampAheadAsTheFirstAtTheStartDoesNotMakeTheFirstTheFloor()
    {
        Assert.True(Message("m1", Base + TenMinutes, 1_000, Ahead)); // F1: the first
        Assert.True(Message("m1", Base + TenMinutes + 5_000, 1_100, Ahead)); // F2: a little further ahead

        Assert.True(Message("m1", Base + 1_000, 1_200, Fresh)); // C: correct, timely, received after both
        Assert.Equal(Base + 1_000, TimestampOf("m1"));
    }

    /// <summary>Stamps ahead, none of them timely, never replace the stamp before the first jump.</summary>
    [Fact]
    public void AChainOfStampsAheadKeepsTheStampBeforeTheFirstOne()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 1_000 + TenMinutes, 1_100, Ahead)); // F1
        Assert.True(Message("m1", Base + 1_000 + TenMinutes + 20_000, 1_200, -620_000)); // F2: a little later, still ahead by a minute less than ten
        Assert.True(Message("m1", Base + 1_000 + 2 * TenMinutes, 1_300, -20 * 60 * 1000)); // F3: further ahead

        Assert.False(Message("m1", Base + 950, 1_400, Fresh)); // C: timely, received after all, older than U
    }

    /// <summary>A message at the producer's now, on either side: the timely age exactly, and no more.</summary>
    [Fact]
    public void AMessageIsAtTheProducersNowWithinTheTimelyAgeOnEitherSide()
    {
        var takeover = Takeover.Defaults;
        long timely = takeover.TimelyAgeMillis;
        Assert.True(takeover.AtProducersNow(0));
        Assert.True(takeover.AtProducersNow(timely));
        Assert.True(takeover.AtProducersNow(-timely));
        Assert.False(takeover.AtProducersNow(timely + 1));
        Assert.False(takeover.AtProducersNow(-timely - 1));
        Assert.False(takeover.AtProducersNow(long.MinValue));
        Assert.False(takeover.AtProducersNow(long.MaxValue));

        Assert.False(takeover.Ahead(0));
        Assert.False(takeover.Ahead(timely)); // late, not ahead
        Assert.False(takeover.Ahead(-timely)); // the timely age ahead exactly
        Assert.True(takeover.Ahead(-timely - 1));
        Assert.True(takeover.Ahead(long.MinValue));
        Assert.False(takeover.Ahead(long.MaxValue));
    }

    /// <summary>
    /// A replayed message, and a recovery's answer, carry no corrected age: they say nothing of where
    /// the producer's now is, and leave the stamp before the jump where it was.
    /// </summary>
    [Fact]
    public void AWriteWithNoCorrectedAgeDoesNotReplaceTheStampBeforeTheJump()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 1_000 + TenMinutes, 1_100, Ahead)); // F, the jump

        Assert.True(_live.FeedWriteIfNewer("m1", Live, Base + 1_000 + TenMinutes + 500, Fresh, _start + 1_200, false,
            LiveWrite.Of().Put(Timestamp, 1L))); // a recovery's answer, in order, young
        _live.FeedWriteReplayed("m1", Live, Base + 1_000 + TenMinutes + 1_000, _start + 1_300,
            LiveWrite.Of().Put(Timestamp, 2L));

        Assert.False(Message("m1", Base + 950, 1_400, Fresh)); // C: timely, received after all, older than U
    }

    /// <summary>A quiet match's next message raises the stamp by as much as the quiet lasted: no jump.</summary>
    [Fact]
    public void AMessageAfterAQuietMatchIsNoJumpAndLeavesNoStampBehind()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 301_000, 301_000, Fresh)); // five minutes on, by the stamp and by the receipt
        Assert.True(Message("m1", Base + 900_000, 302_000, -10 * 60 * 1000)); // F, the jump
        Assert.False(Message("m1", Base + 150_000, 303_000, Fresh)); // older than the quiet match's message, newer than U: below the stamp before the jump
        Assert.True(Message("m1", Base + 301_500, 304_000, Fresh));
    }

    /// <summary>
    /// A bad stamp inside the margin still holds the correct messages back, for as long as the margin
    /// says; one that follows it a long way ahead ends that, and the correct message after the update
    /// before them both takes over: the stamp inside the margin is not the floor.
    /// </summary>
    [Fact]
    public void ABadStampInsideTheMarginHoldsBackUntilALaterOneAndIsNotTheFloor()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + 21_000, 1_100, -20_000)); // F0, 20 s ahead
        Assert.False(Message("m1", Base + 2_000, 1_150, Fresh)); // a correct message, below F0's stamp: R + G is 20 s
        Assert.True(Message("m1", Base + TenMinutes, 1_200, Ahead)); // F1, the jump
        Assert.True(Message("m1", Base + 2_000, 1_300, Fresh)); // the correct message again: after U, below F0's stamp, takes over
        Assert.Equal(Base + 2_000, TimestampOf("m1"));
    }

    /// <summary>The stated limit: two bad stamps in a row, the second older, leave nothing of the first jump's stamp.</summary>
    [Fact]
    public void OfTwoBadStampsTheSecondOlderOneTheStampBeforeTheFirstJumpIsForgotten()
    {
        Assert.True(Message("m1", Base + 1_000, 1_000, Fresh)); // U
        Assert.True(Message("m1", Base + TenMinutes, 1_100, Ahead)); // F1
        Assert.True(Message("m1", Base + TenMinutes - 60_000, 1_200, Fresh)); // F2, older than F1, received after it: takes over
        Assert.True(Message("m1", Base + 950, 1_300, Fresh)); // C, older than U: written - a second fault
    }

    [Fact]
    public void TheTimestampsAndTheReceiptsMustAddUpToMoreThanTheMargin()
    {
        long margin = Takeover.Defaults.MarginMillis;
        Assert.True(Message("m1", Base, 0, Fresh));
        Assert.False(Message("m1", Base - 20_000, 10_000, Fresh)); // R + G is the margin exactly
        Assert.True(Message("m1", Base - 20_000, 10_001, Fresh)); // a millisecond more
        Assert.Equal(30_000L, margin);
    }

    [Fact]
    public void ATimestampThatIsNotARealOneNeverOverflowsIntoATakeover()
    {
        Assert.True(Message("m1", long.MaxValue, 0, Fresh)); // a bad one first
        Assert.False(Message("m1", 0, 1_000, Fresh)); // zero
        Assert.False(Message("m1", -1, 2_000, Fresh)); // negative
        Assert.False(Message("m1", long.MinValue, 3_000, Fresh)); // the least a long can be, which its age wraps around for
        Assert.True(Message("m1", Base, 4_000, Fresh)); // a correct one, against the greatest a long can be
        Assert.Equal(Base, TimestampOf("m1"));

        Assert.True(Message("m2", 1, 0, Fresh));
        Assert.False(Message("m2", long.MinValue, 1_000, Fresh));
        Assert.Equal(1L, TimestampOf("m2"));
    }

    [Fact]
    public void OfTwoTimestampsAheadTheOneReceivedLastWritesAndOfTwoOfOneFastComponentTheNewerStays()
    {
        Assert.True(Message("m1", Base + TenMinutes, 0, Fresh));
        Assert.True(Message("m1", Base + TenMinutes - 60_000, 100, Fresh)); // a minute older, received later: the receipt order is what is left to go by
        Assert.Equal(Base + TenMinutes - 60_000, TimestampOf("m1"));

        Assert.True(Message("m2", Base + TenMinutes, 0, Fresh));
        Assert.False(Message("m2", Base + TenMinutes - 1_000, 5, Fresh)); // swapped by a second: the same fast component
    }

    [Fact]
    public void TheExceptionReadsOnlyTheWatermarkOfTheMessagesOwnProducer()
    {
        Assert.True(_live.FeedWriteIfNewer("m1", Live, Base + TenMinutes, Fresh, _start,
            LiveWrite.Of().Put(Timestamp, 1L)));
        Assert.True(_live.FeedWriteIfNewer("m1", Prematch, Base + 1_000, Fresh, _start + 10, StatusWrite("a")));
        Assert.False(_live.FeedWriteIfNewer("m1", Prematch, Base + 500, Fresh, _start + 20_000, StatusWrite("b"))); // 20.5 s against its own producer's watermark, 600 s against the other's
    }

    [Fact]
    public void AWriteByTheExceptionKeepsTheEntityOwnedByTheFeedFromThenOn()
    {
        Assert.True(Message("m1", Base + TenMinutes, 0, Fresh));
        _time.Advance(TimeSpan.FromMinutes(19));
        Assert.True(_live.FeedWriteIfNewer("m1", Live, Base + 1_000, Fresh, Now(), StatusWrite("live"))); // a correct message, 19 minutes on

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(RestWrite("m1")); // 21 minutes after the bad one, 2 after the correct one: still the feed's
        _time.Advance(TimeSpan.FromMinutes(19));
        Assert.True(RestWrite("m1")); // quiet for the status age since the correct one
    }

    [Fact]
    public void ABadTimestampUnderTheMarginStillFreezesTheFeedUntilRestTakesOver()
    {
        Assert.True(Message("m1", Base + 25_000, 0, Fresh));
        Assert.False(Message("m1", Base + 1_000, 1_000, Fresh)); // R + G is 25 s, under the margin
        _time.Advance(TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis + 60_000));
        Assert.True(RestWrite("m1")); // REST takes it over once the feed is quiet, as before
    }

    [Fact]
    public void AMessageThatMayNotTakeOverIsRefusedWhateverElseIsTrueOfIt()
    {
        Assert.True(Message("m1", Base + TenMinutes, 0, Fresh));
        Assert.False(_live.FeedWriteIfNewer("m1", Live, Base, Fresh, _start + 1_000, false, StatusWrite("recovery"))); // received later, generated long before, timely: and it answers a recovery request
        Assert.Equal(Base + TenMinutes, TimestampOf("m1"));
        Assert.True(_live.FeedWriteIfNewer("m1", Live, Base + TenMinutes + 1, Fresh, _start + 2_000, false, StatusWrite("r"))); // one that is newer writes as it ever did
        Assert.True(Message("m1", Base, 3_000, Fresh)); // the next live message repairs it
    }

    [Fact]
    public void TheMarginAndTheTimelyAgeAreTheOnesSet()
    {
        var settings = FeedSettings.From(new TestFeedOptionsConfiguration
        {
            Options = new FeedOptions
            {
                FutureStampMargin = TimeSpan.FromSeconds(60),
                TimelyMessageAge = TimeSpan.FromSeconds(20)
            }
        });
        var state = new LiveState<string>(1_000, _clock, Takeover.From(settings));
        state.FeedWriteIfNewer("m1", Live, Base, Fresh, _start, StatusWrite("newer"));

        Assert.False(state.FeedWriteIfNewer("m1", Live, Base - 40_000, Fresh, _start + 1_000, StatusWrite("older"))); // R + G is 41 s: over the default margin, under the 60 s set
        Assert.True(state.FeedWriteIfNewer("m1", Live, Base - 70_000, 20_000, _start + 2_000, StatusWrite("a"))); // a message of 20 s is timely by the 20 s set, not by the default 10 s
        Assert.False(state.FeedWriteIfNewer("m1", Live, Base - 140_000, 20_001, _start + 3_000, StatusWrite("b")));
    }

    [Fact]
    public void ATakeoverNeedsAPositiveMarginAndATimelyAgeOfAtMostHalfIt()
    {
        var second = TimeSpan.FromSeconds(1);
        var millisecond = TimeSpan.FromMilliseconds(1);
        Assert.Throws<ArgumentException>(() => new Takeover(TimeSpan.Zero, TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new Takeover(second, TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new Takeover(-second, -second));
        Assert.Throws<ArgumentException>(() => new Takeover(second, second));
        var margin = TimeSpan.FromSeconds(2);
        Assert.Throws<ArgumentException>(() => new Takeover(margin, second + millisecond)); // a millisecond over half the margin
        Assert.Equal(1_000, new Takeover(margin, second).TimelyAgeMillis); // half the margin
    }

    /// <summary>
    /// A bad-stamped and a correct message handled by two threads at once, either first: the value is
    /// the last one's whichever it is, and never one older than both, and the watermark after it is
    /// the value's, so what follows is judged by it.
    /// </summary>
    [Fact]
    public async Task ABadAndACorrectMessageHandledAtOnceLeaveTheValueOfOneOfThemAndItsWatermark()
    {
        var cancellation = TestContext.Current.CancellationToken;
        for (int round = 0; round < 50; round++)
        {
            string entity = "m" + round;
            using var go = new ManualResetEventSlim(false);
            long bad = Base + TenMinutes;
            long correct = Base + 1_000;
            Task<bool> badWrite = Task.Run(() =>
            {
                go.Wait(cancellation);
                return Message(entity, bad, 0, Ahead);
            }, cancellation);
            Task<bool> correctWrite = Task.Run(() =>
            {
                go.Wait(cancellation);
                return Message(entity, correct, 1_000, Fresh);
            }, cancellation);
            go.Set();
            Assert.True(await badWrite); // newer, or first: it writes
            Assert.True(await correctWrite); // first, or taking over: it writes

            long value = TimestampOf(entity);
            Assert.Contains(value, new[] { bad, correct }); // one of the two
            Assert.False(Message(entity, correct - 500, 1_100, Fresh)); // a message just behind the correct one is refused, whichever lock order
            Assert.True(Message(entity, correct + 500, 1_200, Fresh)); // one just after it writes, by the watermark that is left
        }
    }

    private const long Base = 1_000_000;
    private const long TenMinutes = 10 * 60 * 1000;
    /// <summary>The age of a message stamped ten minutes ahead of its producer: negative.</summary>
    private const long Ahead = -10 * 60 * 1000;

    /// <summary>A recovery's answer: it may not take over, and says nothing of the producer's now.</summary>
    private bool Recovery(string key, long timestamp, long at)
    {
        return _live.FeedWriteIfNewer(key, Live, timestamp, Fresh, _start + at, false,
            LiveWrite.Of().Put(Timestamp, timestamp));
    }

    /// <summary>A message with its timestamp as its value, received <paramref name="at"/> after the test's start.</summary>
    private bool Message(string key, long timestamp, long at, long ageMillis)
    {
        return _live.FeedWriteIfNewer(key, Live, timestamp, ageMillis, _start + at,
            LiveWrite.Of().Put(Timestamp, timestamp));
    }

    /// <summary>A live message carrying its own timestamp as a value, to tell which one wrote last.</summary>
    private bool FeedWrite(string key, long producer, long timestamp, long ageMillis)
    {
        return _live.FeedWriteIfNewer(key, producer, timestamp, ageMillis, Now(),
            LiveWrite.Of().Put(Timestamp, timestamp));
    }

    private bool RestWrite(string key)
    {
        return _live.RestWriteIfQuiet(key, StatusWrite("from REST"));
    }

    private static LiveWrite StatusWrite(string status)
    {
        return LiveWrite.Of().Put(Status, status);
    }

    private string? StatusOf(string key)
    {
        return _live.Get(key)!.Get(Status);
    }

    private static string? StatusOf(LiveState<string> state, string key)
    {
        return state.Get(key)!.Get(Status);
    }

    private long TimestampOf(string key)
    {
        return _live.Get(key)!.Get(Timestamp)
               ?? throw new InvalidOperationException("no timestamp");
    }

    /// <summary>The feed's monotonic clock, as a message is stamped with it when it is received.</summary>
    private long Now()
    {
        return _clock.MonoMillis();
    }
}
