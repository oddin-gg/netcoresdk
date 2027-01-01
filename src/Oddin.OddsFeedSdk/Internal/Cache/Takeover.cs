using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;

namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// The exception to the order of the watermark: a message older than its producer's watermark is
/// believed over it when the watermark's timestamp is more likely a bad one than the message a
/// late one.
///
/// <para>A message received <c>R</c> after the latest receipt of a write for the producer - the
/// watermark's own, or a later one, when a message with a newer stamp received earlier was
/// handled after the one that now is the latest - yet generated <c>G</c> before the watermark's
/// message, had a delivery <c>R + G</c> slower than the other's, or the watermark's timestamp is
/// ahead of the true time. It replaces the watermark, and takes it down to its own timestamp, when all
/// of these hold; the producer's clock is never compared with the SDK's but in the corrected age
/// the caller computes:</para>
///
/// <list type="number">
///   <item>it was received strictly after every message that wrote for the producer - not only
///       the watermark's, which a message with a newer stamp received earlier may have written
///       last - by the monotonic clock: two sessions that handle messages in another order than
///       they received them leave the order of receipt right. <c>R</c> is counted from that
///       latest receipt, not from the watermark's own, which would make a swap of two messages
///       a millisecond apart look as slow as the time between the watermark's receipt and theirs;</item>
///   <item><c>R + G</c> is more than the <c>margin</c>: two deliveries that differ by more than
///       that are no jitter;</item>
///   <item>its corrected age is at most <c>timelyAge</c>: it is a timely message, not one that
///       sat in a backlog, which would look the same by <c>R + G</c>. The timely age is at most
///       half the margin: a watermark at the producer's now is no more than the timely age ahead
///       of a timely message and no more than that behind it, so <c>R + G</c> of the two cannot
///       pass the margin, and a wrong takeover needs a watermark ahead by more than that;</item>
///   <item>its timestamp is after the epoch: it is the producer's, and nothing else of it is
///       trusted; the age of one far before it wraps around;</item>
///   <item>its timestamp is not below the one the watermark had before the first write ahead of the
///       producer's now (see <see cref="Ahead"/>): such a write, however little it raises the watermark,
///       leaves the stamp it raised it from behind, and a message older than that one is older than
///       a write that was correct, whichever session took the lock first. That stamp is kept
///       through the stamps ahead that follow, and forgotten when a message takes the watermark
///       over, since the next write ahead is then judged from that message, or when a message at
///       the producer's now (see <see cref="AtProducersNow"/>) raises it: the watermark is then no
///       further ahead than a timely message, and the stamp left behind is as stale as the quiet
///       since it was written. A late message, older than the timely age, leaves it as it is. An
///       entity whose first stamp is itself ahead has no update behind it to keep, and the stamps
///       ahead that follow do not make that one the floor. A
///       write with no corrected age, a replayed message or a recovery's answer, says nothing of
///       the producer's now: the stamp is left behind by a jump, a raise of more than the margin
///       more than the time since the latest receipt of a write for the producer.</item>
/// </list>
///
/// <para>A watermark ahead of the true time by less than the margin holds the messages that follow it
/// back until their timestamps catch up, as before. Of two timestamps ahead, the one received last
/// writes when the same rule holds for it; stamps closer than the margin leave the first in charge
/// until they catch up.</para>
/// </summary>
internal sealed record Takeover
{
    /// <summary>30 seconds and 10 seconds.</summary>
    internal static readonly Takeover Defaults = new(
        FeedOptionDefaults.FutureStampMargin,
        FeedOptionDefaults.TimelyMessageAge);

    /// <summary>
    /// The least <c>R + G</c> that makes the watermark a bad one, and the most a message's corrected
    /// age may be to take over, at most half the margin. Both are counted in whole milliseconds, as the
    /// clock and the ages are; either may be less than one.
    /// </summary>
    internal Takeover(TimeSpan margin, TimeSpan timelyAge)
    {
        if (margin <= TimeSpan.Zero || timelyAge <= TimeSpan.Zero || timelyAge.Ticks > margin.Ticks / 2)
        {
            throw new ArgumentException(
                "a takeover needs a positive margin and a positive timely age of at most half the margin, was "
                + margin + " and " + timelyAge);
        }

        MarginMillis = Millis(margin);
        TimelyAgeMillis = Millis(timelyAge);
    }

    /// <summary>The least <c>R + G</c> that makes the watermark a bad one.</summary>
    internal long MarginMillis { get; }

    /// <summary>The most a message's corrected age may be to take over, at most half the margin.</summary>
    internal long TimelyAgeMillis { get; }

    /// <summary>What the configuration sets.</summary>
    internal static Takeover From(FeedSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        TimeSpan timely = settings.Options.TimelyMessageAge
            ?? throw new ArgumentException("the settings have no timely message age computed", nameof(settings));
        return new Takeover(settings.Options.FutureStampMargin, timely);
    }

    /// <summary>
    /// Whether a message that is not older than the watermark raises it by more than the margin
    /// more than the time since the latest receipt of a write for the producer: a stamp ahead of
    /// the stream it follows, where a quiet match's next message raises it by as much as the quiet
    /// lasted. For a write with no corrected age: with one, the stamp is left behind by <see cref="Ahead"/>.
    /// </summary>
    /// <param name="watermark">the watermark's timestamp, at most <paramref name="timestamp"/></param>
    /// <param name="newestReceivedAt">the latest receipt of any message that wrote for the producer, on the monotonic clock</param>
    /// <param name="timestamp">the message's timestamp</param>
    /// <param name="receivedAt">when the message was received</param>
    internal bool Jumped(long watermark, long newestReceivedAt, long timestamp, long receivedAt)
    {
        long raised = timestamp - watermark;
        if (raised < 0)
        {
            // both are the producer's, any long: the difference of two that overflowed
            raised = long.MaxValue;
        }

        // a message received before the latest, by a session that took the lock later, is no time
        // passed
        long elapsed = Math.Max(0, receivedAt - newestReceivedAt);
        return raised > MarginMillis + elapsed;
    }

    /// <summary>
    /// Whether a message's stamp is at the producer's now: its corrected age is within the timely
    /// age on either side. A stamp ahead of the producer's clock has a negative age, so the age at
    /// most <c>timelyAge</c> is not enough.
    /// </summary>
    /// <param name="correctedAgeMillis">the message's age by the producer's clock, less the producer's offset</param>
    internal bool AtProducersNow(long correctedAgeMillis)
    {
        // compared, not negated or taken absolute: the age is any duration
        return correctedAgeMillis <= TimelyAgeMillis && correctedAgeMillis >= -TimelyAgeMillis;
    }

    /// <summary>
    /// Whether a message's stamp is ahead of the producer's now by more than the timely age: its
    /// corrected age is below the timely age negated. Such a write raises the watermark past what
    /// the producer's clock has reached, however little it raises it.
    /// </summary>
    /// <param name="correctedAgeMillis">the message's age by the producer's clock, less the producer's offset</param>
    internal bool Ahead(long correctedAgeMillis) => correctedAgeMillis < -TimelyAgeMillis;

    /// <summary>
    /// Whether a message older than the watermark replaces it.
    /// </summary>
    /// <param name="watermark">the watermark's timestamp, greater than <paramref name="timestamp"/></param>
    /// <param name="newestReceivedAt">the latest receipt of any message that wrote for the producer, on the monotonic clock: what <c>R</c> is counted from</param>
    /// <param name="floor">the stamp the watermark had before the first write ahead of the producer's now, or none</param>
    /// <param name="timestamp">the message's timestamp</param>
    /// <param name="receivedAt">when it was received</param>
    /// <param name="correctedAgeMillis">the message's age by the producer's clock, less the producer's offset</param>
    internal bool Allows(
        long watermark,
        long newestReceivedAt,
        long floor,
        long timestamp,
        long receivedAt,
        long correctedAgeMillis)
    {
        // the timestamp is the producer's, any long: nothing below may overflow on it
        if (timestamp <= 0)
        {
            return false;
        }

        if (receivedAt <= newestReceivedAt)
        {
            return false;
        }

        if (timestamp < floor)
        {
            return false;
        }

        if (correctedAgeMillis > TimelyAgeMillis)
        {
            return false;
        }

        long receivedAfter = receivedAt - newestReceivedAt;
        long generatedBefore = watermark - timestamp;
        // R + G > margin, as R > margin - G: with G positive, neither side can overflow
        return receivedAfter > MarginMillis - generatedBefore;
    }

    private static long Millis(TimeSpan duration) => duration.Ticks / TimeSpan.TicksPerMillisecond;
}
