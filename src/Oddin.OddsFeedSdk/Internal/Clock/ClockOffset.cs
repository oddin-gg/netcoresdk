namespace Oddin.OddsFeedSdk.Internal.Clock;

/// <summary>
/// How far a producer's clock is from the SDK's wall clock, measured on one of its alives, with what
/// is needed to keep it right when the wall clock steps afterwards.
/// </summary>
internal readonly record struct ClockOffset(long Offset, long Skew)
{
    /// <summary>
    /// How far the difference between the feed clock's wall and monotonic readings has to move from
    /// where an offset was measured for the wall clock to count as stepped: far above the jitter of
    /// reading two clocks and the slew of a synchronised one, a tenth of the least maximum
    /// inactivity there is, so a step that is not seen shows as an age of a second at most.
    /// </summary>
    internal const long WallStep = 1_000;

    /// <summary>The offset an alive shows.</summary>
    internal static ClockOffset Measured(long generatedAt, Stamp received)
        => new(received.Wall - generatedAt, received.Wall - received.Mono);

    /// <summary>
    /// The offset as of a reading: a step of the wall clock since it was measured moves the difference
    /// between the clock's two readings, wall less monotonic, which no step can move, so a reading
    /// whose difference has moved by more than <see cref="WallStep"/> says the wall clock stepped, and
    /// the offset is moved by the step, the producer's clock not having moved with it.
    /// </summary>
    internal long At(Stamp reading) => Corrected(Offset, Skew, reading);

    /// <summary><see cref="At"/> for an offset and a skew kept apart.</summary>
    internal static long Corrected(long offset, long skew, Stamp reading)
    {
        var step = reading.Wall - reading.Mono - skew;
        return Math.Abs(step) > WallStep ? offset + step : offset;
    }
}
