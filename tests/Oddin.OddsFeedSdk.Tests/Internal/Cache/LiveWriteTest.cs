using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using FeedClock = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>What one write does to the values that are there, and to those a reader already holds.</summary>
public class LiveWriteTest
{
    private const long Live = 2;
    private const long Fresh = 1_000;
    private const long Base = 1_000_000;
    private static readonly Field<string> Status = Field<string>.Shared("status");
    private static readonly Field<string> Clock = Field<string>.Shared("clock");
    private static readonly Field<int?> HomeScore = Field<int?>.Shared("homeScore");

    private readonly FeedClock _clock = FeedClock.Of(new SplitClock());
    private readonly LiveState<string> _live;

    public LiveWriteTest()
    {
        _live = new LiveState<string>(10, _clock);
    }

    [Fact]
    public void AMissingValueKeepsTheOneThatIsThere()
    {
        Assert.True(Feed(Base, LiveWrite.Of().Put(HomeScore, 1).Put(Status, "live")));
        Assert.True(Feed(Base + 1, LiveWrite.Of().Put(HomeScore, null).Put(Status, null)));
        Assert.Equal(1, _live.Get("m1")!.Get(HomeScore));
        Assert.Equal("live", _live.Get("m1")!.Get(Status));
        Assert.False(_live.RestFill("m1", LiveWrite.Of().Put(Clock, null), () => false)); // nothing to fill with
    }

    [Fact]
    public void AFillKeepsTheFeedsValueWhileItAddsAnother()
    {
        Assert.True(Feed(Base, LiveWrite.Of().Put(Status, "live")));
        Assert.True(_live.RestFill("m1", LiveWrite.Of().Put(Status, "ended").Put(Clock, "12:00"), () => false));
        Assert.Equal("live", _live.Get("m1")!.Get(Status));
        Assert.Equal("12:00", _live.Get("m1")!.Get(Clock));
        Assert.False(_live.RestFill("m1", LiveWrite.Of().Put(Clock, "13:00"), () => false));
        Assert.Equal("12:00", _live.Get("m1")!.Get(Clock));
    }

    [Fact]
    public void AFillDoesNotChangeTheValuesAReaderHolds()
    {
        Assert.True(Feed(Base, LiveWrite.Of().Put(Status, "live")));
        var before = _live.Get("m1")!;
        Assert.True(_live.RestFill("m1", LiveWrite.Of().Put(Clock, "12:00"), () => false));
        Assert.Null(before.Get(Clock));
        Assert.Equal("12:00", _live.Get("m1")!.Get(Clock));
    }

    [Fact]
    public void AFeedWriteThatThrowsLeavesTheValuesAndTheWatermark()
    {
        Assert.True(Feed(Base, LiveWrite.Of().Put(Status, "live")));
        Assert.Throws<InvalidOperationException>(() => Feed(
            Base + 2_000,
            LiveWrite.Of().Put(HomeScore, 1).Amend(Status, _ => throw new InvalidOperationException("the change"))));
        Assert.Equal("live", _live.Get("m1")!.Get(Status));
        Assert.Null(_live.Get("m1")!.Get(HomeScore));
        // the watermark did not move, and the lock is free: an older message than the one that threw still writes
        Assert.True(Feed(Base + 1_000, LiveWrite.Of().Put(Status, "ended"), mayTakeOver: false));
        Assert.Equal("ended", _live.Get("m1")!.Get(Status));
    }

    [Fact]
    public void AValuePerLocaleCannotBeAmended()
    {
        var localized = Field<string>.Localized("name");
        Assert.Throws<ArgumentException>(() => LiveWrite.Of().Amend(localized, name => name));
    }

    [Fact]
    public async Task OfTwoMessagesAtOnceTheValueAndTheWatermarkAreOfTheSameOne()
    {
        var cancellation = TestContext.Current.CancellationToken;
        long ahead = Base + 600_000;
        long correct = Base + 1_000;
        for (int round = 0; round < 50; round++)
        {
            string key = round.ToString(CultureInfo.InvariantCulture);
            using var go = new ManualResetEventSlim(false);
            Task<bool> Write(long timestamp, long age) => Task.Run(
                () =>
                {
                    go.Wait(cancellation);
                    return _live.FeedWriteIfNewer(key, Live, timestamp, age, _clock.MonoMillis(),
                        LiveWrite.Of().Put(Status, timestamp.ToString(CultureInfo.InvariantCulture)));
                },
                cancellation);
            var writes = Task.WhenAll(Write(ahead, -600_000), Write(correct, Fresh));
            go.Set();
            await writes;
            bool correctIsLeft = _live.Get(key)!.Get(Status) == correct.ToString(CultureInfo.InvariantCulture);
            Assert.Equal(
                correctIsLeft,
                _live.FeedWriteIfNewer(key, Live, correct + 1_000, Fresh, _clock.MonoMillis(), false, LiveWrite.Of()));
        }
    }

    private bool Feed(long timestamp, LiveWrite write, bool mayTakeOver = true) =>
        _live.FeedWriteIfNewer("m1", Live, timestamp, Fresh, _clock.MonoMillis(), mayTakeOver, write);
}
