using Oddin.OddsFeedSdk.Internal.Clock;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Clock;

public class FeedClockTest
{
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);
    private const long Milli = 1_000_000L;

    private readonly FakeTimeProvider _clock = new(Start);

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(-1L)]
    [InlineData(123_456_789L)]
    [InlineData(-123_456_789L)]
    [InlineData(long.MinValue)]
    [InlineData(long.MaxValue)]
    public void TheMonotonicSideStartsAtOneWhateverTheRawClockStartsAt(long origin)
    {
        _clock.Nanos = origin;
        var clock = FeedClock.Of(_clock);
        Assert.Equal(1, clock.MonoMillis());
        Assert.Equal(1, clock.Stamp().Mono);
        _clock.AddNanos(5 * Milli);
        Assert.Equal(6, clock.MonoMillis());
    }

    [Fact]
    public void TheMonotonicSideIsNeverZeroAsTheRawClockPassesZeroOrWraps()
    {
        _clock.Nanos = -2 * Milli;
        var clock = FeedClock.Of(_clock);
        var seen = new long[4];
        for (var i = 0; i < seen.Length; i++)
        {
            seen[i] = clock.MonoMillis();
            _clock.AddNanos(Milli);
        }

        Assert.Equal(new List<long> { 1L, 2L, 3L, 4L }, seen);

        _clock.Nanos = long.MaxValue - Milli;
        var wrapping = FeedClock.Of(_clock);
        _clock.AddNanos(3 * Milli);
        Assert.True(_clock.Nanos < 0);
        Assert.Equal(4, wrapping.MonoMillis());
    }

    [Fact]
    public void TheMonotonicSideFloorsAPartialMilliBelowZero()
    {
        var clock = FeedClock.Of(_clock);
        _clock.Nanos = -1_500_000L;
        Assert.Equal(-1L, clock.MonoMillis());
    }

    [Fact]
    public void TheMonotonicSideCountsWholeMillisOfTheRawClock()
    {
        var clock = FeedClock.Of(_clock);
        _clock.Nanos = Milli - 1;
        Assert.Equal(1, clock.MonoMillis());
        _clock.Nanos = Milli;
        Assert.Equal(2, clock.MonoMillis());
        _clock.Nanos = 90 * 1_000 * Milli;
        Assert.Equal(90_001, clock.MonoMillis());
    }

    [Fact]
    public void AStampReadsBothSides()
    {
        _clock.Nanos = 77 * Milli;
        var clock = FeedClock.Of(_clock);
        _clock.AddNanos(1_500 * Milli);
        Assert.Equal(new Stamp(Start.ToUnixTimeMilliseconds(), 1_501), clock.Stamp());
        Assert.Equal(Start.ToUnixTimeMilliseconds(), clock.WallMillis());
        Assert.Equal(Start, clock.Wall().GetUtcNow());
    }

    [Fact]
    public void AStepOfTheWallClockLeavesTheMonotonicSideWhereItIs()
    {
        var clock = FeedClock.Of(_clock);
        _clock.AddNanos(10_000 * Milli);
        var before = clock.Stamp();

        _clock.Wall = Start.AddSeconds(30);
        var forward = clock.Stamp();
        Assert.Equal(30_000, forward.Wall - before.Wall);
        Assert.Equal(before.Mono, forward.Mono);

        _clock.Wall = Start.AddSeconds(-30);
        var back = clock.Stamp();
        Assert.Equal(-30_000, back.Wall - before.Wall);
        Assert.Equal(before.Mono, back.Mono);
    }

    [Fact]
    public void TheRawClockMovingLeavesTheWallSideWhereItIs()
    {
        var clock = FeedClock.Of(_clock);
        var before = clock.Stamp();
        _clock.AddNanos(60_000 * Milli);
        var later = clock.Stamp();
        Assert.Equal(before.Wall, later.Wall);
        Assert.Equal(60_000, later.Mono - before.Mono);
    }

    [Fact]
    public void AFollowingClockMovesBothSidesTogetherAndReadsTheSameNumber()
    {
        var moving = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(1_000));
        var clock = FeedClock.Following(moving);
        Assert.Equal(Stamp.Of(1_000), clock.Stamp());
        moving.Wall = DateTimeOffset.FromUnixTimeMilliseconds(61_000);
        Assert.Equal(new Stamp(61_000, 61_000), clock.Stamp());
        Assert.Equal(clock.WallMillis(), clock.MonoMillis());
    }

    [Fact]
    public void TheMonotonicReadingInNanosIsTheMillisAndIgnoresTheWallClock()
    {
        var clock = FeedClock.Of(_clock);
        _clock.AddNanos(5 * Milli);
        _clock.Wall = Start.AddHours(3);
        Assert.Equal(6 * Milli, clock.MonoNanos());
        Assert.Equal(
            2_000 * Milli,
            FeedClock.Following(new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(2_000))).MonoNanos());
    }

    [Theory]
    [InlineData(10_000_000L)]
    [InlineData(24_000_000L)]
    [InlineData(3L)]
    public void TheMonotonicSideCountsInTheFrequencyOfTheRawClock(long frequency)
    {
        var raw = new FakeTimeProvider(Start) { Frequency = frequency };
        var clock = FeedClock.Of(raw);

        raw.AddNanos(2 * frequency); // the fake counts in ticks of its frequency

        Assert.Equal(2_001, clock.MonoMillis());
        Assert.Equal(2_001 * Milli, clock.MonoNanos());
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _nanos;
        private DateTimeOffset _wall;

        internal FakeTimeProvider(DateTimeOffset wall) => _wall = wall;

        internal long Frequency { get; init; } = 1_000_000_000L;

        public override long TimestampFrequency => Frequency;

        public override long GetTimestamp() => _nanos;

        public override DateTimeOffset GetUtcNow() => _wall;

        internal long Nanos
        {
            get => _nanos;
            set => _nanos = value;
        }

        internal DateTimeOffset Wall
        {
            get => _wall;
            set => _wall = value;
        }

        internal void AddNanos(long by) => _nanos = unchecked(_nanos + by);
    }
}
