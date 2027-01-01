using System.Collections.Immutable;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Sessions;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>A session, as the recovery actor knows it.</summary>
internal sealed class SessionInfo
{
    /// <summary>
    /// An event as a routing key names it: prefix and type as written, number parsed. A session's
    /// queue is bound literally to its events; the recovery API publishes a replay under the
    /// canonical key (prefix <c>od</c>, a <c>competitor</c> type read as <c>tournament</c>).
    /// </summary>
    internal sealed record EventKey(string Prefix, string Type, long Id)
    {
        private const string CanonicalPrefix = "od";
        private const string Competitor = "competitor";

        /// <summary>The key of an event as the recovery API resolves it and publishes its replay under.</summary>
        internal static EventKey Canonical(URN eventId)
        {
            var type = Competitor == eventId.Type ? URN.TypeTournament : eventId.Type;
            return new EventKey(CanonicalPrefix, type, eventId.Id);
        }

        /// <summary>The key of an event as a session's queue is bound to it.</summary>
        internal static EventKey Literal(URN eventId)
            => new(eventId.Prefix, eventId.Type, eventId.Id);
    }

    private readonly int _id;
    private readonly MessageInterest _interest;
    private readonly bool _takesSnapshotComplete;
    private readonly ImmutableHashSet<URN> _events;
    private readonly ImmutableHashSet<EventKey> _keys;

    internal SessionInfo(int id, MessageInterest interest, bool takesSnapshotComplete, IEnumerable<URN> events)
    {
        _id = id;
        _interest = interest;
        _takesSnapshotComplete = takesSnapshotComplete;
        var list = events.ToList();
        foreach (URN eventId in list)
        {
            ArgumentNullException.ThrowIfNull(eventId);
        }

        _events = ImmutableHashSet.CreateRange(list);
        _keys = ImmutableHashSet.CreateRange(_events.Select(EventKey.Literal));
    }

    /// <summary>A session with no events, which is all a session of any other interest needs.</summary>
    internal SessionInfo(int id, MessageInterest interest, bool takesSnapshotComplete)
        : this(id, interest, takesSnapshotComplete, ImmutableHashSet<URN>.Empty)
    {
    }

    /// <summary>The feed's own number for the session.</summary>
    internal int Id() => _id;

    internal MessageInterest Interest() => _interest;

    internal bool TakesSnapshotComplete() => _takesSnapshotComplete;

    internal ImmutableHashSet<URN> Events() => _events;

    /// <summary>
    /// Whether the messages of one event can reach the session, given that it receives the producer.
    /// A specified-matches session binds only the events it was given, compared literally with the
    /// canonical replay key of the requested event.
    /// </summary>
    internal bool Receives(URN eventId)
        => _interest.MessageInterestType != MessageInterestType.SpecificEvents ||
           _keys.Contains(EventKey.Canonical(eventId));

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is SessionInfo that &&
               _id == that._id &&
               _interest.Equals(that._interest) &&
               _takesSnapshotComplete == that._takesSnapshotComplete &&
               _events.SetEquals(that._events);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var eventsHash = 0;
        foreach (var item in _events)
        {
            eventsHash += item.GetHashCode();
        }

        var hash = new HashCode();
        hash.Add(_id);
        hash.Add(_interest);
        hash.Add(_takesSnapshotComplete);
        hash.Add(eventsHash);
        return hash.ToHashCode();
    }

    /// <inheritdoc />
    public override string ToString()
        => $"SessionInfo[id={_id}, interest={_interest.Name}, takesSnapshotComplete={_takesSnapshotComplete}, events=[{string.Join(", ", _events)}]]";
}
