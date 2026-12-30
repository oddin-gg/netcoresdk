namespace Oddin.OddsFeedSdk.Internal.Clock;

/// <summary>
/// Both readings of one moment: wall time in epoch millis for what is published, and monotonic
/// millis for durations between local events.
/// </summary>
internal readonly record struct Stamp(long Wall, long Mono)
{
    /// <summary>Both readings the same number, as a clock that moves both sides together reads.</summary>
    internal static Stamp Of(long millis) => new(millis, millis);
}
