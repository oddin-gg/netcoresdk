namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// The time a session spent on replayed messages: the snapshots of the recoveries of any producer it receives, of
/// the event recoveries, and of any other client's recoveries the feed sends to its queue, all of which go through
/// the one queue its live messages of every producer do. A live delivery that waited longer than the maximum
/// inactivity is excused only for the part of its wait the session spent on replayed messages: the rest of the wait
/// says the queue was behind on its own.
///
/// <para>A replayed message counts from when the session took it to when its handling ended, the client's callback
/// included, as the dispatcher reports it, <see cref="MaxSpan"/> at most. The dispatcher hands one message at a time to
/// the client, so the next take comes after that end, and what the record counts is no more than there was. A
/// message whose report is lost counts nothing, so the record errs toward a delivery that is late: one recovery
/// more at most.</para>
///
/// <para>The time is kept as a few episodes, each the stretch from its first span's start to its last span's end with
/// the replay time inside; spans less than <see cref="MergeGap"/> apart are one episode, so a replay with live messages
/// between its own stays one. Within a wait, an episode counts all its replay time when the wait holds it whole, and
/// otherwise no more than the part of it that cannot lie outside the wait. The oldest episode is forgotten beyond
/// <see cref="MaxEpisodes"/>.</para>
///
/// <para>All times are millis on the monotonic clock. Not safe for concurrent use: the recovery actor's thread only.</para>
/// </summary>
internal sealed class ReplayTime
{
    /// <summary>The most episodes a session keeps.</summary>
    internal const int MaxEpisodes = 8;

    /// <summary>Replayed messages closer than this are one episode.</summary>
    internal const long MergeGap = 1_000;

    /// <summary>
    /// The most one replayed message counts. A session that takes one replayed message and then stalls in the
    /// client's callback for minutes is stalled, not replaying, and one message must not excuse a lateness of any
    /// size. A client slower than this on each replayed message has the rest of its time counted as its queue's
    /// own: one recovery more at most.
    /// </summary>
    internal const long MaxSpan = 1_000;

    private readonly LinkedList<Episode> _episodes = new();

    /// <summary>
    /// The session took a message at <paramref name="taken"/>, and its handling ended at <paramref name="done"/>; reported in the order
    /// the session took them. Only a replayed one counts.
    /// </summary>
    internal void Message(long taken, bool replayed, long done)
    {
        if (!replayed)
        {
            return;
        }

        long end = Math.Min(done, taken + MaxSpan);
        if (end <= taken)
        {
            return;
        }

        Episode? last = _episodes.Last?.Value;
        if (last != null && taken - last.To < MergeGap)
        {
            last.To = Math.Max(last.To, end);
            last.Replay += end - taken;
            return;
        }

        if (_episodes.Count == MaxEpisodes)
        {
            _episodes.RemoveFirst();
        }

        _episodes.AddLast(new Episode(taken, end));
    }

    /// <summary>The replay time the session spent in <c>[from, to)</c>, as far as it can tell: no more than there was.</summary>
    internal long Within(long from, long to)
    {
        long sum = 0;
        foreach (Episode episode in _episodes)
        {
            long inside = Math.Min(episode.To, to) - Math.Max(episode.From, from);
            if (inside <= 0)
            {
                continue;
            }

            long outside = (episode.To - episode.From) - inside;
            sum += Math.Max(0, episode.Replay - outside);
        }

        return sum;
    }

    /// <summary>How many episodes are kept; for a test.</summary>
    internal int Episodes() => _episodes.Count;

    /// <summary>A stretch in which the session took replayed messages, and how long it spent on them.</summary>
    private sealed class Episode
    {
        internal readonly long From;
        internal long To;
        internal long Replay;

        internal Episode(long from, long to)
        {
            From = from;
            To = to;
            Replay = to - from;
        }
    }
}
