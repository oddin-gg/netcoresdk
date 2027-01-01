using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Clock;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// How far each producer's clock is from the SDK's, measured by the alive dispatcher on the alives of
/// the SDK's own alive channel, which no backlog delays: when the SDK received an alive less when the
/// producer stamped it. The session dispatchers read it to tell how old a message is by the
/// producer's own clock - a message older than the match status age writes no live state.
///
/// <para>The recovery actor measures the same on the same alives for its safety net; this copy is the
/// dispatchers', so reading it waits for no actor. Only the producers of the producer list have an
/// offset: an alive of any other is not kept, as the actor does not keep it, so whatever ids the feed
/// sends, the map holds one entry per producer of the list at most.</para>
///
/// <para>It also tells what the recovery may take a message's stamp as - its checkpoints, safe points
/// and gap starts - see <see cref="Mark"/>: both dispatchers ask it, so the recovery actor takes one
/// mark from one message. A stamp more than a second ahead of its producer's now is clamped by the
/// most cautious offset of the last minute, not the latest one, which an alive stamped ahead has
/// already moved when the message that needs the clamp is handled: the session's copy of that very
/// alive, or a message queued behind a callback while the alive dispatcher went on. Each producer
/// keeps the offsets of its alives over the window, in a small array that is replaced whole, so a
/// reader never waits for the alive dispatcher. No mark is later than the SDK's own clock when the
/// delivery arrived. Safe for concurrent use.</para>
/// </summary>
internal class ClockOffsets
{
    /// <summary>
    /// How far ahead of its producer's now a stamp has to be to be clamped, and logged: below it is
    /// the jitter of reading two clocks and of a delivery's latency, and the stamp is taken as it is.
    /// </summary>
    private const long Ahead = 1_000;

    /// <summary>How often a producer's stamps ahead are logged, at most.</summary>
    private const long LogEvery = 60_000;

    /// <summary>How long an offset clamps the marks after it was measured, by the monotonic clock.</summary>
    private const long Window = 60_000;

    /// <summary>
    /// The most offsets a producer keeps: a producer sends an alive every few seconds, so a minute
    /// holds a dozen; a faster one gets a shorter window rather than a larger array.
    /// </summary>
    private const int Kept = 64;

    /// <summary>
    /// How many alives of a producer the mark of the alive channel is kept for, for the sessions'
    /// copies of them: a session is behind the channel by what its queue holds, a few alives at most.
    /// </summary>
    private const int MarkedKept = 16;

    /// <summary>The first epoch millis <see cref="DateTimeOffset"/> can show.</summary>
    private const long MinInstant = -62_135_596_800_000;

    /// <summary>The last epoch millis <see cref="DateTimeOffset"/> can show.</summary>
    private const long MaxInstant = 253_402_300_799_999;

    private readonly Func<long, bool> _known;
    private readonly ClockOffsetsLog _log;

    /// <summary>
    /// Each producer's offsets, oldest first: those of the window, and the newest one older than it,
    /// which a lone alive after a silence is measured against. None before the first alive, when the
    /// offset is none: the SDK's own clock. Replaced whole, never changed.
    /// </summary>
    private readonly ConcurrentDictionary<long, Measured[]> _kept = new();

    /// <summary>
    /// Each producer's last few alives, with the mark the channel took from them, oldest first, so a
    /// session's copy of an alive takes that mark and not one from an offset the alive itself showed.
    /// Replaced whole, never changed.
    /// </summary>
    private readonly ConcurrentDictionary<long, Marked[]> _marked = new();

    /// <summary>When a producer's stamp ahead was last logged, on the monotonic clock; one entry per producer of the list.</summary>
    private readonly ConcurrentDictionary<long, long> _loggedAt = new();

    /// <param name="known">Whether the producer list has the producer.</param>
    /// <param name="logger">Where a stamp ahead is logged.</param>
    internal ClockOffsets(Func<long, bool> known, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(known);
        _known = known;
        _log = new ClockOffsetsLog(logger ?? NullLogger.Instance);
    }

    /// <summary>For the producers of this list.</summary>
    internal ClockOffsets(ProducersType producers, ILogger? logger = null)
        : this(producers.IsKnown, logger)
    {
    }

    /// <summary>Whether the producer list has the producer.</summary>
    internal bool IsKnown(long producerId) => _known(producerId);

    /// <summary>
    /// Measures the offset an alive shows and keeps it with the producer's offsets.
    /// </summary>
    /// <param name="producerId">The alive's producer.</param>
    /// <param name="generatedAt">The alive's timestamp, epoch millis by the producer's clock.</param>
    /// <param name="received">When the SDK received it, by its own clock.</param>
    internal virtual void Alive(long producerId, long generatedAt, Stamp received)
    {
        if (!_known(producerId))
        {
            return;
        }

        var offset = ClockOffset.Measured(generatedAt, received);
        var measured = new Measured(offset, received.Mono);
        _kept.AddOrUpdate(
            producerId,
            _ => [measured],
            (_, before) =>
            {
                Measured[] all = [.. before, measured];
                // the newest older than the window stays, as the one before a lone alive
                int first = 0;
                while (first + 1 < all.Length && all[first + 1].Mono < received.Mono - Window)
                {
                    first++;
                }

                first = Math.Max(first, all.Length - Kept);
                return first == 0 ? all : all[first..];
            });
    }

    /// <summary>
    /// How old a message of the producer is: from its timestamp to when the SDK took it, corrected by
    /// the producer's latest offset as of that reading, so that a step of the SDK's wall clock since
    /// the alive measured the offset does not show in the age (see <see cref="ClockOffset.At"/>). Before the
    /// producer's first alive its offset is taken as none, so the age is read by the two clocks as
    /// they are.
    /// </summary>
    /// <param name="producerId">The message's producer.</param>
    /// <param name="generatedAt">The message's timestamp, epoch millis by the producer's clock.</param>
    /// <param name="taken">When the SDK took the message, both readings of its clock.</param>
    internal long Age(long producerId, long generatedAt, Stamp taken)
    {
        Measured[]? offsets = _kept.TryGetValue(producerId, out Measured[]? kept) ? kept : null;
        return taken.Wall
               - generatedAt
               - (offsets is null ? 0 : offsets[^1].Offset.At(taken));
    }

    /// <summary>
    /// As <see cref="Age"/>, but by the largest of the producer's offsets kept, the newest one older than the window
    /// among them, each as of that reading: the youngest the message reads by any of them. One alive with a wrong
    /// stamp makes the latest offset wrong, but not those of the alives on time before it.
    /// </summary>
    /// <param name="producerId">The message's producer.</param>
    /// <param name="generatedAt">The message's timestamp, epoch millis by the producer's clock.</param>
    /// <param name="taken">When the SDK took the message, both readings of its clock.</param>
    internal long YoungestAge(long producerId, long generatedAt, Stamp taken)
    {
        if (!_kept.TryGetValue(producerId, out Measured[]? offsets))
        {
            return taken.Wall - generatedAt;
        }

        long largest = long.MinValue;
        foreach (Measured measured in offsets)
        {
            largest = Math.Max(largest, measured.Offset.At(taken));
        }

        return taken.Wall - generatedAt - largest;
    }

    /// <summary>
    /// The stamp the recovery takes a mark from, for a message of the producer: its timestamp, as it
    /// is, unless it is more than a second ahead of the producer's now at receipt - the SDK's wall
    /// clock then, less the producer's offset, as of the reading - and then that now. A component
    /// with a fast clock, or a bad value, cannot move a checkpoint past what the producer has sent:
    /// that would leave a gap's start too late to ask for what lies before it. The offset is the most
    /// cautious of the last minute's, the largest, which puts the producer's now earliest. An alive
    /// stamped ahead shows a small offset, so it does not lift it, and a message received before such
    /// an alive and handled after is clamped as it was; the alive does not vouch for its own stamp
    /// because its mark is taken before its offset is kept and its session copies take that mark (see
    /// <see cref="MarkAlive"/>). An alive that is late, or stamped behind, shows the largest offset and
    /// pulls the now towards it: what follows is marked lower by its delay for the minute. A producer whose clock goes back
    /// is taken at once, and its marks go down; one whose clock goes forward, or is really ahead, is
    /// taken a minute later. A delivery that took more than a second longer than the longest alive
    /// of the minute lowers the mark of what it carries to the producer's now: every error lowers a
    /// mark, which only makes a recovery larger. Before the producer's first alive its offset is
    /// taken as none. A clamp is logged, once a minute per producer. What the client sees of the
    /// message, and the live state, keep the stamp.
    ///
    /// <para>The mark is no later than the SDK's own clock when the delivery arrived either: a producer's
    /// clock that runs ahead of the SDK's counts as the SDK's, so if it steps back, no mark taken while
    /// it ran ahead lies after what it sends next - also of a delivery that arrived before the step and
    /// is handled after it, before an alive has shown the step. That is not logged: it is the producer's
    /// own clock, not a stamp ahead of it.</para>
    /// </summary>
    /// <param name="producerId">The message's producer.</param>
    /// <param name="generatedAt">The message's timestamp, epoch millis by the producer's clock.</param>
    /// <param name="received">When the SDK received it, both readings of its clock.</param>
    internal virtual long Mark(long producerId, long generatedAt, Stamp received)
        => Math.Min(Clamp(producerId, generatedAt, ProducerNow(producerId, received), received), received.Wall);

    /// <summary>
    /// The mark of an alive of the SDK's alive channel, asked before the offset it shows is kept
    /// with <see cref="Alive"/>, and kept for the sessions' copies of the same alive: see
    /// <see cref="MarkAliveCopy"/>.
    /// </summary>
    /// <param name="producerId">The alive's producer.</param>
    /// <param name="generatedAt">The alive's timestamp, epoch millis by the producer's clock.</param>
    /// <param name="received">When the SDK received it, both readings of its clock.</param>
    internal virtual long MarkAlive(long producerId, long generatedAt, Stamp received)
    {
        long mark = Mark(producerId, generatedAt, received);
        if (_known(producerId))
        {
            _marked.AddOrUpdate(
                producerId,
                _ => [new Marked(generatedAt, mark)],
                (_, before) =>
                {
                    Marked[] all = [.. before, new Marked(generatedAt, mark)];
                    return all.Length <= MarkedKept ? all : all[^MarkedKept..];
                });
        }

        return mark;
    }

    /// <summary>
    /// The mark of a session's copy of an alive: the channel's, when the channel has taken one from
    /// an alive of this stamp - the lowest, if it has taken more than one: the same alive delivered
    /// twice, a resend, whose later delivery may be marked higher - since by then the offset the
    /// alive showed may be kept and, the first alive of
    /// a producer above all, would vouch for its own stamp. When the copy is handled first, the
    /// channel has not kept the offset yet, so the offset is still the one before the alive - none,
    /// the SDK's own clock, for the first alive - and the mark is taken as for any message. The
    /// channel keeps the mark before it keeps the offset, and the offset is read here before the
    /// mark is looked for, so an offset that includes the alive is never seen without its mark.
    /// </summary>
    /// <param name="producerId">The alive's producer.</param>
    /// <param name="generatedAt">The alive's timestamp, epoch millis by the producer's clock.</param>
    /// <param name="received">When the SDK received the copy, both readings of its clock.</param>
    internal virtual long MarkAliveCopy(long producerId, long generatedAt, Stamp received)
    {
        long now = ProducerNow(producerId, received);
        bool found = false;
        long smallest = long.MaxValue;
        if (_marked.TryGetValue(producerId, out Marked[]? marks))
        {
            // the same stamp delivered twice, a resend, has two marks: the lower is the safe one
            foreach (Marked entry in marks)
            {
                if (entry.GeneratedAt == generatedAt)
                {
                    found = true;
                    smallest = Math.Min(smallest, entry.Mark);
                }
            }
        }

        return Math.Min(found ? smallest : Clamp(producerId, generatedAt, now, received), received.Wall);
    }

    /// <summary>The producer's now when the SDK received a message, by the most cautious offset kept.</summary>
    private long ProducerNow(long producerId, Stamp received)
        => received.Wall - Cautious(producerId, received);

    /// <summary>The stamp, or <paramref name="now"/> when the stamp is more than a second ahead of it; logged, then.</summary>
    private long Clamp(long producerId, long generatedAt, long now, Stamp received)
    {
        long ahead = generatedAt - now;
        if (ahead <= Ahead)
        {
            return generatedAt;
        }

        if (_known(producerId) && Due(producerId, received.Mono))
        {
            _log.StampAhead(producerId, Instant(generatedAt), ahead, Instant(now));
        }

        return now;
    }

    /// <summary>The largest offset the producer keeps, as of a reading; none before its first alive.</summary>
    private long Cautious(long producerId, Stamp reading)
    {
        if (!_kept.TryGetValue(producerId, out Measured[]? offsets))
        {
            return 0;
        }

        long largest = long.MinValue;
        foreach (Measured measured in offsets)
        {
            largest = Math.Max(largest, measured.Offset.At(reading));
        }

        return largest;
    }

    /// <summary>Whether a log line is due for the producer at <paramref name="mono"/>; if it is, it is taken.</summary>
    private bool Due(long producerId, long mono)
    {
        // AddOrUpdate may run its factory more than once, so the decision is taken by one compare-and-swap
        while (true)
        {
            if (_loggedAt.TryGetValue(producerId, out long last))
            {
                if (mono - last < LogEvery)
                {
                    return false;
                }

                if (_loggedAt.TryUpdate(producerId, mono, last))
                {
                    return true;
                }
            }
            else if (_loggedAt.TryAdd(producerId, mono))
            {
                return true;
            }
        }
    }

    /// <summary>The epoch millis as an instant, or as the number when no date can show it.</summary>
    private static string Instant(long millis)
    {
        if (millis < MinInstant || millis > MaxInstant)
        {
            return millis.ToString(CultureInfo.InvariantCulture);
        }

        DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(millis);
        string text = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        return at.Millisecond == 0
            ? text + "Z"
            : text + "." + at.Millisecond.ToString("D3", CultureInfo.InvariantCulture) + "Z";
    }

    /// <summary>An offset, with when the alive that showed it was received, on the monotonic clock.</summary>
    private sealed record Measured(ClockOffset Offset, long Mono);

    /// <summary>The mark the alive channel took from the alive stamped <paramref name="GeneratedAt"/>.</summary>
    private sealed record Marked(long GeneratedAt, long Mark);
}

/// <summary>The clock offsets' log lines.</summary>
internal sealed partial class ClockOffsetsLog
{
    private readonly ILogger _logger;

    internal ClockOffsetsLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Producer {ProducerId} stamped a message {GeneratedAt}, {Ahead} ms ahead of its clock now, {Now}: its marks are taken from the clock's now, not from the stamp")]
    internal partial void StampAhead(long producerId, string generatedAt, long ahead, string now);
}
