using Oddin.OddsFeedSdk.Internal.Clock;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Clock;

public class ClockOffsetTest
{
    private const long Wall = 1_800_000_000_000;
    private const long Mono = 5_000;

    [Fact]
    public void MeasuredIsTheWallClockMinusTheProducerAndTheMonotonicReading()
    {
        var measured = ClockOffset.Measured(Wall - 250, new Stamp(Wall, Mono));

        Assert.Equal(new ClockOffset(250, Wall - Mono), measured);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(500, 0)]
    [InlineData(-500, 0)]
    [InlineData(1_000, 0)]
    [InlineData(-1_000, 0)]
    [InlineData(1_001, 1_001)]
    [InlineData(-1_001, -1_001)]
    [InlineData(30_000, 30_000)]
    [InlineData(-30_000, -30_000)]
    public void AtMovesTheOffsetByAStepOfTheWallClockPastTheLimitAndLeavesItAtIt(long step, long movedBy)
    {
        var measured = new ClockOffset(250, Wall - Mono);
        var reading = new Stamp(Wall + step, Mono);

        Assert.Equal(250 + movedBy, measured.At(reading));
        Assert.Equal(250 + movedBy, ClockOffset.Corrected(250, Wall - Mono, reading));
    }

    [Theory]
    [InlineData(1_000, 0)]
    [InlineData(-1_000, 0)]
    [InlineData(1_001, 1_001)]
    [InlineData(-1_001, -1_001)]
    public void AtSeesAStepAgainstAMonotonicClockThatMoved(long monoStep, long movedBy)
    {
        // the wall stays while the monotonic side moves: the same difference as a wall step the other way
        var measured = new ClockOffset(250, Wall - Mono);
        var reading = new Stamp(Wall, Mono + monoStep);

        Assert.Equal(250 - movedBy, measured.At(reading));
        Assert.Equal(250 - movedBy, ClockOffset.Corrected(250, Wall - Mono, reading));
    }
}
