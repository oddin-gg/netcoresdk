namespace Oddin.OddsFeedSdk.Internal.Loader;

/// <summary>
/// What a fetch is given: its one deadline, a cancellation token that fires at that deadline, and
/// whether the flight has been abandoned.
/// </summary>
internal sealed class LoadScope
{
    private readonly Func<long> _nanos;
    private readonly long _expiresAt;
    private volatile bool _abandoned;

    /// <param name="deadline">the fetch's one deadline: every REST call it makes is given it, and so is every load it waits for</param>
    /// <param name="margin">how much longer than the deadline the callers wait</param>
    /// <param name="token">fires at the deadline; every REST call the fetch makes is given it</param>
    internal LoadScope(Deadline deadline, TimeSpan margin, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(deadline);
        Deadline = deadline;
        Token = token;
        _nanos = deadline.Nanos;
        _expiresAt = deadline.EndNanos + (margin.Ticks * 100L);
    }

    /// <summary>The fetch's one deadline: every REST call it makes is given it, and so is every load it waits for.</summary>
    internal Deadline Deadline { get; }

    /// <summary>Fires at the deadline; every REST call the fetch makes is given it.</summary>
    internal CancellationToken Token { get; }

    /// <summary>Whether the deadline has passed, by the token or by the clock.</summary>
    internal bool PastDeadline => Token.IsCancellationRequested || Deadline.Passed;

    /// <summary>
    /// True once the fetch is past its callers' time (the deadline plus the margin), which is when it
    /// may be replaced, or was forgotten: from then on its result must not be written, since a newer fetch of the key may
    /// have written already. Reads a volatile flag and the clock, takes no lock: a cache asks it
    /// under its own lock.
    /// </summary>
    internal bool Abandoned() => _abandoned || Expired();

    /// <summary>The flight was forgotten: its key changed.</summary>
    internal void Abandon() => _abandoned = true;

    /// <summary>Whether the callers' time is over, by the clock alone.</summary>
    internal bool Expired() => _nanos() - _expiresAt > 0;
}
