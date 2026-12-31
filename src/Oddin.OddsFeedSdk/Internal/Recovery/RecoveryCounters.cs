namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>What the recovery actor counts, for health.</summary>
internal sealed class RecoveryCounters
{
    private long _requested;
    private long _reissued;
    private long _failed;
    private long _timedOut;
    private long _abandoned;
    private long _completed;
    private long _unknownCompletions;
    private long _unknownProducers;
    private long _eventRequested;
    private long _eventRefused;
    private long _eventExpired;
    private long _eventAbandoned;
    private long _eventCallerGone;
    private long _eventStatusesDropped;
    private long _resets;
    private long _resetDropped;
    private long _resetRequestsFailed;
    private long _factsDropped;
    private long _factsFailed;

    /// <summary>Producer recoveries asked for, re-issues included.</summary>
    internal long Requested() => Volatile.Read(ref _requested);

    internal long IncrementRequested() => Interlocked.Increment(ref _requested);

    internal void SetRequested(long value) => Interlocked.Exchange(ref _requested, value);

    /// <summary>Producer recoveries asked for again after one failed or timed out.</summary>
    internal long Reissued() => Volatile.Read(ref _reissued);

    internal long IncrementReissued() => Interlocked.Increment(ref _reissued);

    internal void SetReissued(long value) => Interlocked.Exchange(ref _reissued, value);

    /// <summary>Producer recoveries the API did not accept, or that timed out.</summary>
    internal long Failed() => Volatile.Read(ref _failed);

    internal long IncrementFailed() => Interlocked.Increment(ref _failed);

    internal void SetFailed(long value) => Interlocked.Exchange(ref _failed, value);

    /// <summary>Producer recoveries with no snapshot complete within the maximum recovery time.</summary>
    internal long TimedOut() => Volatile.Read(ref _timedOut);

    internal long IncrementTimedOut() => Interlocked.Increment(ref _timedOut);

    internal void SetTimedOut(long value) => Interlocked.Exchange(ref _timedOut, value);

    /// <summary>Producer recoveries given up with a lost queue or ended by a discard while disabled.</summary>
    internal long Abandoned() => Volatile.Read(ref _abandoned);

    internal long IncrementAbandoned() => Interlocked.Increment(ref _abandoned);

    internal void SetAbandoned(long value) => Interlocked.Exchange(ref _abandoned, value);

    internal long Completed() => Volatile.Read(ref _completed);

    internal long IncrementCompleted() => Interlocked.Increment(ref _completed);

    internal void SetCompleted(long value) => Interlocked.Exchange(ref _completed, value);

    /// <summary>Snapshot completes for no recovery in flight.</summary>
    internal long UnknownCompletions() => Volatile.Read(ref _unknownCompletions);

    internal long IncrementUnknownCompletions() => Interlocked.Increment(ref _unknownCompletions);

    internal void SetUnknownCompletions(long value) => Interlocked.Exchange(ref _unknownCompletions, value);

    /// <summary>Facts about a producer the producer list does not have.</summary>
    internal long UnknownProducers() => Volatile.Read(ref _unknownProducers);

    internal long IncrementUnknownProducers() => Interlocked.Increment(ref _unknownProducers);

    internal void SetUnknownProducers(long value) => Interlocked.Exchange(ref _unknownProducers, value);

    internal long EventRequested() => Volatile.Read(ref _eventRequested);

    internal long IncrementEventRequested() => Interlocked.Increment(ref _eventRequested);

    internal void SetEventRequested(long value) => Interlocked.Exchange(ref _eventRequested, value);

    /// <summary>Event recoveries the API did not accept, or that too many in flight turned away.</summary>
    internal long EventRefused() => Volatile.Read(ref _eventRefused);

    internal long IncrementEventRefused() => Interlocked.Increment(ref _eventRefused);

    internal void SetEventRefused(long value) => Interlocked.Exchange(ref _eventRefused, value);

    /// <summary>Event recoveries with no snapshot complete within the maximum recovery time.</summary>
    internal long EventExpired() => Volatile.Read(ref _eventExpired);

    internal long IncrementEventExpired() => Interlocked.Increment(ref _eventExpired);

    internal void SetEventExpired(long value) => Interlocked.Exchange(ref _eventExpired, value);

    /// <summary>Event recoveries given up with a lost queue, discarded, or not awaited.</summary>
    internal long EventAbandoned() => Volatile.Read(ref _eventAbandoned);

    internal long IncrementEventAbandoned() => Interlocked.Increment(ref _eventAbandoned);

    internal void SetEventAbandoned(long value) => Interlocked.Exchange(ref _eventAbandoned, value);

    /// <summary>Event recoveries not asked for because their caller stopped waiting.</summary>
    internal long EventCallerGone() => Volatile.Read(ref _eventCallerGone);

    internal long IncrementEventCallerGone() => Interlocked.Increment(ref _eventCallerGone);

    internal void SetEventCallerGone(long value) => Interlocked.Exchange(ref _eventCallerGone, value);

    /// <summary>Ended event recoveries whose status was forgotten early.</summary>
    internal long EventStatusesDropped() => Volatile.Read(ref _eventStatusesDropped);

    internal long IncrementEventStatusesDropped() => Interlocked.Increment(ref _eventStatusesDropped);

    internal void SetEventStatusesDropped(long value) => Interlocked.Exchange(ref _eventStatusesDropped, value);

    /// <summary>Channels the safety net replaced.</summary>
    internal long Resets() => Volatile.Read(ref _resets);

    internal long IncrementResets() => Interlocked.Increment(ref _resets);

    internal void SetResets(long value) => Interlocked.Exchange(ref _resets, value);

    /// <summary>Messages in a session's queue when the safety net replaced its channel.</summary>
    internal long ResetDropped() => Volatile.Read(ref _resetDropped);

    internal long IncrementResetDropped() => Interlocked.Increment(ref _resetDropped);

    internal long AddResetDropped(long value) => Interlocked.Add(ref _resetDropped, value);

    internal void SetResetDropped(long value) => Interlocked.Exchange(ref _resetDropped, value);

    /// <summary>Resets the net did not make after it asked for recoveries.</summary>
    internal long ResetRequestsFailed() => Volatile.Read(ref _resetRequestsFailed);

    internal long IncrementResetRequestsFailed() => Interlocked.Increment(ref _resetRequestsFailed);

    internal void SetResetRequestsFailed(long value) => Interlocked.Exchange(ref _resetRequestsFailed, value);

    /// <summary>Facts the actor's queues had no room for.</summary>
    internal long FactsDropped() => Volatile.Read(ref _factsDropped);

    internal long IncrementFactsDropped() => Interlocked.Increment(ref _factsDropped);

    internal void SetFactsDropped(long value) => Interlocked.Exchange(ref _factsDropped, value);

    /// <summary>Facts the actor failed on.</summary>
    internal long FactsFailed() => Volatile.Read(ref _factsFailed);

    internal long IncrementFactsFailed() => Interlocked.Increment(ref _factsFailed);

    internal void SetFactsFailed(long value) => Interlocked.Exchange(ref _factsFailed, value);
}
