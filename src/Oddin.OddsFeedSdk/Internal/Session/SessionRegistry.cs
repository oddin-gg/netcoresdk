using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.Sessions;

namespace Oddin.OddsFeedSdk.Internal.Session;

/// <summary>
///     One feed's sessions: those its builders registered, in the order they were built, until <see cref="Open" />
///     takes them. From then on a builder's build throws, where 1.1 returned a session that never received anything:
///     the feed's queues are bound once, at the open. Thread-safe; a builder itself is not, as in 1.1.
/// </summary>
internal sealed class SessionRegistry
{
    internal const string OpenMessage = "Cannot create a session in an already opened feed!";
    internal const string NoSessionsMessage = "Feed created without sessions";
    internal const string AlreadyOpenMessage = "Open cannot be called when the feed is already opened!";

    private readonly IOddsFeed _feed;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly List<OddsFeedSession> _sessions = new();
    private bool _open;

    internal SessionRegistry(IOddsFeed feed, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(logger);
        _feed = feed;
        _logger = logger;
    }

    /// <summary>A new builder of this feed's sessions.</summary>
    internal SessionBuilder CreateBuilder() => new(this);

    /// <summary>
    ///     Takes the sessions for the feed's open, which can take them once: from now on no session can be built. A
    ///     feed without sessions throws as 1.1's open did, and stays as it was, so a client can still build one and
    ///     open it then; interests that do not combine are refused the same way.
    /// </summary>
    internal IReadOnlyList<OddsFeedSession> Open()
    {
        lock (_lock)
        {
            if (_open)
            {
                throw new InvalidOperationException(AlreadyOpenMessage);
            }

            if (_sessions.Count == 0)
            {
                throw new InvalidOperationException(NoSessionsMessage);
            }

            Sessions.Validate(_sessions.Select(session => session.Interest).ToList());
            _open = true;
            return _sessions.ToArray();
        }
    }

    /// <summary>Whether <see cref="Open" /> took the sessions.</summary>
    internal bool IsOpen
    {
        get
        {
            lock (_lock)
            {
                return _open;
            }
        }
    }

    /// <summary>
    ///     The session with this id, once <see cref="Open" /> has taken it: what the recovery actor's events name
    ///     their session from. Null for any other id, and before.
    /// </summary>
    /// <param name="id">The feed's own number for the session, from 1.</param>
    internal OddsFeedSession? Session(int id)
    {
        lock (_lock)
        {
            return _open && id >= 1 && id <= _sessions.Count ? _sessions[id - 1] : null;
        }
    }

    /// <summary>Registers a session the builder checked, unless the feed is open already; makes it from its id.</summary>
    /// <param name="interest">What the session takes.</param>
    internal OddsFeedSession Register(MessageInterest interest)
    {
        lock (_lock)
        {
            if (_open)
            {
                throw new InvalidOperationException(OpenMessage);
            }

            var id = _sessions.Count + 1;
            var session = new OddsFeedSession(id, interest, _feed, _logger);
            _sessions.Add(session);
            return session;
        }
    }
}
