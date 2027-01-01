using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Tests.Configuration;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using FeedClock = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>The last millisecond each age of a live state still holds, and what a write keeps of the record before it.</summary>
public class LiveStateLimitsTest
{
    private const long Live = 2;
    private const long Fresh = 1_000;
    private const long Base = 1_000_000;
    private static readonly Field<string> Status = Field<string>.Shared("status");
    private static readonly TimeSpan StatusAge = TimeSpan.FromMilliseconds(LiveState<string>.StatusAgeMillis);
    private static readonly TimeSpan Age = TimeSpan.FromMilliseconds(LiveState<string>.AgeMillis);
    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    private readonly SplitClock _time = new();
    private readonly FeedClock _clock;

    public LiveStateLimitsTest()
    {
        _clock = FeedClock.Of(_time);
    }

    [Fact]
    public void TheFeedIsNotQuietAtTheStatusAgeExactly()
    {
        var live = new LiveState<string>(10, _clock);
        Feed(live, "m1", Base, "live");
        _time.AdvanceMono(StatusAge);
        Assert.False(live.RestWriteIfQuiet("m1", Write("ended")));
        _time.AdvanceMono(Millisecond);
        Assert.True(live.RestWriteIfQuiet("m1", Write("ended")));
    }

    [Fact]
    public void TheFeedOwnsARecordAtTheStatusAgeExactly()
    {
        var live = new LiveState<string>(1, _clock);
        Feed(live, "m1", Base, "live");
        _time.AdvanceMono(StatusAge);
        Assert.True(live.RestWriteIfQuiet("m2", Write("not started")));
        Assert.True(live.RestWriteIfQuiet("m3", Write("not started")));
        Assert.True(live.Holds("m1"));
        _time.AdvanceMono(Millisecond);
        Assert.True(live.RestWriteIfQuiet("m4", Write("not started")));
        Assert.False(live.Holds("m1"));
    }

    [Fact]
    public void ARecordIsHeldForItsAgeExactly()
    {
        var live = new LiveState<string>(10, _clock);
        Feed(live, "m1", Base, "live");
        _time.AdvanceMono(Age);
        Assert.True(live.Holds("m1"));
        _time.AdvanceMono(Millisecond);
        Assert.False(live.Holds("m1"));
    }

    [Fact]
    public void AFeedWriteReceivedLongAgoLeavesTheStatusAsFreshAsRestWroteIt()
    {
        var live = new LiveState<string>(10, _clock);
        Assert.True(live.RestWriteIfQuiet("m1", Write("not started")));
        long now = _clock.MonoMillis();
        live.FeedWriteReplayed("m1", Live, Base, now - LiveState<string>.StatusAgeMillis - 1, Write("live"));

        var values = live.Get("m1");
        Assert.NotNull(values);
        Assert.Equal("live", values.Get(Status));
        Assert.True(values.IsFresh(now));
    }

    [Fact]
    public void WhatNeitherTheFeedNorRestWroteIsNotFreshHoweverYoungTheClockIs()
    {
        Assert.False(new LiveState<string>.LiveValues([], 0, 0).IsFresh(1_000));
    }

    /// <summary>
    /// U, then F ten minutes ahead, then a recovery's answer a further ten minutes ahead: the stamp a later
    /// message must not go below stays U's, not F's.
    /// </summary>
    [Fact]
    public void ARecoveryAnswerAfterAStampAheadKeepsTheStampBeforeTheFirstOne()
    {
        const long tenMinutes = 10 * 60 * 1000;
        var live = new LiveState<string>(10, _clock);
        long start = _clock.MonoMillis();
        Assert.True(live.FeedWriteIfNewer("m1", Live, Base, Fresh, start, Write("U")));
        Assert.True(live.FeedWriteIfNewer("m1", Live, Base + tenMinutes, -tenMinutes, start + 100, Write("F")));
        Assert.True(live.FeedWriteIfNewer(
            "m1", Live, Base + (2 * tenMinutes), Fresh, start + 200, false, Write("R")));

        Assert.True(live.FeedWriteIfNewer("m1", Live, Base + 1_000, Fresh, start + 1_000, Write("C")));
        Assert.Equal("C", live.Get("m1")?.Get(Status));
    }

    [Fact]
    public void OfAValuePutAndAClearOfTheSameFieldTheLastOneCounts()
    {
        var live = new LiveState<string>(10, _clock);
        Feed(live, "m1", Base, "live");
        Assert.True(live.FeedWriteIfNewer(
            "m1", Live, Base + 1, Fresh, _clock.MonoMillis(), Write("ended").Clear(Status)));
        Assert.Null(live.Get("m1")?.Get(Status));
        Assert.True(live.FeedWriteIfNewer(
            "m1", Live, Base + 2, Fresh, _clock.MonoMillis(), LiveWrite.Of().Clear(Status).Put(Status, "again")));
        Assert.Equal("again", live.Get("m1")?.Get(Status));
    }

    /// <summary>So no write starts from a record another write is about to replace.</summary>
    [Fact]
    public void EveryWriteChangesTheRecordUnderTheGate()
    {
        var live = new LiveState<string>(10, _clock);
        Feed(live, "m1", Base, "live");
        var held = new List<bool>();
        LiveWrite Watched() => LiveWrite.Of().Amend(Status, status =>
        {
            held.Add(live.Gate.IsHeldByCurrentThread);
            return status;
        });

        Assert.True(live.FeedWriteIfNewer("m1", Live, Base + 1, Fresh, _clock.MonoMillis(), Watched()));
        live.FeedWriteReplayed("m1", Live, Base, _clock.MonoMillis(), Watched());
        Assert.False(live.RestFill("m1", Write("ended"), () =>
        {
            held.Add(live.Gate.IsHeldByCurrentThread);
            return false;
        }));
        _time.AdvanceMono(StatusAge + Millisecond);
        Assert.True(live.RestWriteIfQuiet("m1", Watched()));

        Assert.Equal([true, true, true, true], held);
        Assert.False(live.Gate.IsHeldByCurrentThread);
    }

    /// <summary>The clock counts milliseconds, so an age below one of them is none.</summary>
    [Fact]
    public void ATimelyAgeTheOptionsAllowIsTakenHoweverShort()
    {
        var takeover = Takeover.From(FeedSettings.From(new TestFeedOptionsConfiguration
        {
            Options = new FeedOptions { TimelyMessageAge = TimeSpan.FromTicks(1) }
        }));

        Assert.Equal(0, takeover.TimelyAgeMillis);
        Assert.True(takeover.AtProducersNow(0));
        Assert.False(takeover.AtProducersNow(1));
        Assert.True(takeover.Ahead(-1));

        var least = new Takeover(TimeSpan.FromTicks(2), TimeSpan.FromTicks(1));
        Assert.Equal(0, least.MarginMillis);
        Assert.Throws<ArgumentException>(() => new Takeover(TimeSpan.FromTicks(3), TimeSpan.FromTicks(2)));
    }

    private void Feed(LiveState<string> live, string key, long timestamp, string status) =>
        Assert.True(live.FeedWriteIfNewer(key, Live, timestamp, Fresh, _clock.MonoMillis(), Write(status)));

    private static LiveWrite Write(string status) => LiveWrite.Of().Put(Status, status);
}
