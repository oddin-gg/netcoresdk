using Oddin.OddsFeedSdk.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>
/// Three refusals within a minute of each other, since the last connection, end the reconnecting;
/// the minute by the monotonic clock, which the test sets.
/// </summary>
public class RefusalsTest
{
    private long _now = 1_000_000_000L;
    private readonly Refusals _refusals;

    public RefusalsTest() => _refusals = new Refusals(3, TimeSpan.FromMinutes(1), () => _now);

    private void Advance(TimeSpan by) => _now = unchecked(_now + (by.Ticks * 100));

    [Fact]
    public void ThreeInAFewSecondsAreNotEnough()
    {
        // the production backoff tries again after 1, 2 and 4 s
        Assert.False(_refusals.RefusedTooOften());
        Advance(TimeSpan.FromSeconds(1));
        Assert.False(_refusals.RefusedTooOften());
        Advance(TimeSpan.FromSeconds(2));
        Assert.False(_refusals.RefusedTooOften());
        Advance(TimeSpan.FromSeconds(4));
        Assert.False(_refusals.RefusedTooOften());
    }

    [Fact]
    public void RefusalsThatGoOnForTheWindowAreEnough()
    {
        _refusals.RefusedTooOften();
        Advance(TimeSpan.FromSeconds(30));
        _refusals.RefusedTooOften();
        Advance(TimeSpan.FromSeconds(30));
        Assert.True(_refusals.RefusedTooOften());
        Assert.Equal(3, _refusals.Count);
        Assert.Equal(TimeSpan.FromMinutes(1), _refusals.Span);
    }

    [Fact]
    public void TheWindowIsMeasuredByDifferenceSoATickerThatWrapsAroundKeepsIt()
    {
        // the monotonic clock's origin is arbitrary: a reading may pass long.MaxValue and wrap to negative
        _now = long.MaxValue - (TimeSpan.FromSeconds(10).Ticks * 100);
        _refusals.RefusedTooOften();
        Advance(TimeSpan.FromSeconds(30));
        Assert.False(_refusals.RefusedTooOften());
        Advance(TimeSpan.FromSeconds(29));
        Assert.False(_refusals.RefusedTooOften());
        Advance(TimeSpan.FromSeconds(1));
        Assert.True(_refusals.RefusedTooOften());
        Assert.Equal(TimeSpan.FromMinutes(1), _refusals.Span);
    }

    [Fact]
    public void FewerThanEnoughAreNotEnoughHoweverLong()
    {
        _refusals.RefusedTooOften();
        Advance(TimeSpan.FromMinutes(2));
        Assert.False(_refusals.RefusedTooOften());
    }

    [Fact]
    public void AConnectionInBetweenStartsTheCountAgain()
    {
        _refusals.RefusedTooOften();
        _refusals.RefusedTooOften();
        Advance(TimeSpan.FromSeconds(61));
        _refusals.Clear();
        Assert.False(_refusals.RefusedTooOften());
        Assert.Equal(1, _refusals.Count);
        Assert.Equal(TimeSpan.Zero, _refusals.Span);
    }
}
