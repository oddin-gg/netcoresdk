using System.Globalization;
using System.Runtime.ExceptionServices;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Loader;

/// <summary>
/// Single-flight fetching by key: concurrent misses for one key share one fetch, run off the
/// callers' threads. A fetch has one deadline, the HTTP client timeout from when it starts, and every
/// REST call it makes draws from it; every caller waits at most until that deadline plus a margin,
/// however late it joined, and a caller that runs out of time fails - it never starts a fetch of its
/// own. A fetch that fails fails every caller waiting for it, and the next miss starts afresh: a
/// fetch leaves before it tells anyone how it went. One still running past its callers' time is
/// abandoned, writes nothing from then on, and is replaced by the next miss.
///
/// <para>A caller that looked at the cache before it asked can be late: the fetch it would have joined
/// may have written and left in between. It hands the loader a way to look again, and the loader
/// does, in the step that finds no fetch to join - a fetch writes before it leaves, so a caller that
/// finds none, and finds what it needs, has missed one and starts none.</para>
///
/// <para>The fetch writes what it gets into the caches itself, and returns what the callers need. Since
/// nothing waits without a deadline, loads that wait for each other - a match for its competitors, a
/// competitor for its match - end in a timeout at worst, never in a deadlock; a load inside a fetch
/// waits no longer than that fetch's own deadline.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
/// <typeparam name="TKey">the type of the key</typeparam>
/// <typeparam name="TValue">the type of the value a fetch returns</typeparam>
internal sealed class Loader<TKey, TValue>
    where TKey : notnull
{
    private readonly string _name;
    private readonly Func<TKey, LoadScope, Task<TValue>> _fetch;
    private readonly TimeSpan _deadline;
    private readonly TimeSpan _margin;
    private readonly long _marginNanos;
    private readonly string _startingLimit;
    private readonly FeedClock _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, Flight> _flights = new();
    private volatile Action<TKey>? _joined;
    private volatile Action<TKey>? _left;

    /// <param name="name">for messages, such as <c>match</c></param>
    /// <param name="fetch">fetches one key, within the deadline it is given, and writes what it gets into the caches</param>
    /// <param name="deadline">the fetch's deadline, the HTTP client timeout</param>
    /// <param name="margin">how much longer than the deadline a caller waits</param>
    /// <param name="clock">
    /// the feed's clock: every deadline and every wait here is counted on its monotonic side, so a
    /// step of the wall clock cannot cut a fetch short or let it run on
    /// </param>
    internal Loader(
        string name,
        Func<TKey, LoadScope, Task<TValue>> fetch,
        TimeSpan deadline,
        TimeSpan margin,
        FeedClock clock)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(clock);
        _name = name;
        _fetch = fetch;
        _deadline = deadline;
        _margin = margin;
        _clock = clock;
        // a wait too long to count in nanoseconds is refused here, not in a load
        _ = checked((deadline + margin).Ticks * 100L);
        _marginNanos = margin.Ticks * 100L;
        _startingLimit = string.Create(
            CultureInfo.InvariantCulture,
            $"{(long)(_deadline + _margin).TotalMilliseconds} ms of its fetch starting");
    }

    /// <summary>
    /// The key's value from its fetch, joining one already running.
    /// </summary>
    /// <param name="key">the key to load</param>
    /// <param name="within">
    /// from inside another fetch: waiting no longer than <paramref name="within"/>, that fetch's own
    /// deadline, so the loads it waits for cannot keep it past it
    /// </param>
    /// <param name="held">
    /// for a caller that found it needed a fetch from what the cache held when it looked: when no
    /// fetch is running, <paramref name="held"/> is asked once more, and what it returns, if anything,
    /// is the answer, with no fetch started. A fetch that wrote and left since the caller looked is
    /// thus not repeated, while one that wrote nothing - invalidated, abandoned, failed - leaves the
    /// cache as the caller needs it still, and the caller's own fetch starts. A running fetch is
    /// joined without asking: it has not written yet. Asked while the key's flight is being decided,
    /// so it must be quick and call neither the loader nor anything that waits
    /// </param>
    /// <param name="cancellation">the caller's own cancellation; it touches neither the fetch nor another caller</param>
    /// <returns>the value the fetch returned</returns>
    /// <exception cref="Oddin.OddsFeedSdk.Exceptions.CommunicationException">when the fetch fails, or does not finish in time</exception>
    /// <exception cref="OperationCanceledException">when <paramref name="cancellation"/> was cancelled</exception>
    internal async Task<TValue> LoadAsync(
        TKey key,
        Deadline? within = null,
        Held<TValue>? held = null,
        CancellationToken cancellation = default)
    {
        Flight flight = null!;
        TValue? found = default;
        var hasFound = false;
        var expired = false;
        var start = false;
        lock (_gate)
        {
            // here and not before the lock: a caller cancelled while it waits for it starts no fetch
            cancellation.ThrowIfCancellationRequested();
            if (_flights.TryGetValue(key, out var running) && !running.Expired(_clock.MonoNanos()))
            {
                flight = running;
            }
            else if (held is not null && held(out var answer))
            {
                // a fetch writes before it leaves the map, so one that ended since the caller looked has written
                found = answer;
                hasFound = true;
            }
            else if (within is not null && within.Passed)
            {
                // the caller's time is over already: it waits for nothing and starts no fetch
                expired = true;
            }
            else
            {
                // a flight past its callers' time writes nothing any more, its scope sees to that; it is
                // replaced in the same step as callers join
                flight = NewFlight();
                _flights[key] = flight;
                start = true;
            }
        }

        if (hasFound)
            return found!;
        if (expired)
            throw new CommunicationException(
                KeyText(key) + " not loaded within its caller's deadline",
                null,
                new TimeoutException());

        // what is left of the caller's deadline, whatever clock that deadline counts on, taken on this one
        long until = flight.ExpiresAt;
        if (within is not null)
        {
            // this clock first: what passes between the two readings shortens the wait, never extends it
            long now = _clock.MonoNanos();
            until = Earlier(until, now + (within.Remaining.Ticks * 100L));
        }

        // the flight's own deadline, not a fresh one per caller; the timer is armed before the fetch
        // starts and before the caller is told it joined, so neither can come before the caller waits
        long nanos = until - _clock.MonoNanos();
        var wait = nanos > 0 ? TimeSpan.FromTicks(nanos / 100) : TimeSpan.Zero;
        using var timeout = new CancellationTokenSource(wait, _clock.Wall());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
        var waited = flight.Result.Task.WaitAsync(linked.Token);
        if (start)
            Start(key, flight);
        else
            _joined?.Invoke(key);

        FetchResult outcome;
        try
        {
            outcome = await waited.ConfigureAwait(false);
        }
        catch (OperationCanceledException e)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            cancellation.ThrowIfCancellationRequested();
            var limit = until == flight.ExpiresAt ? _startingLimit : "its caller's deadline";
            throw new CommunicationException(
                KeyText(key) + " not loaded within " + limit,
                null,
                new TimeoutException("the load did not finish in time", e));
        }

        // A completion, a cancellation or the timer ends the wait on the thread that caused it. Without
        // this hop the code of whoever awaits the load would run inside the fetch, the caller's Cancel
        // or the timer of the deadline. It has to be here and not in a method that is awaited: such a
        // method can be complete before its awaiter looks, and then nothing leaves the thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (outcome.EndedByDeadline)
            throw new CommunicationException(
                KeyText(key) + " not loaded within " + _startingLimit,
                null,
                new TimeoutException("the load did not finish in time", outcome.Failure));
        if (outcome.Failure is { } failure)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
            throw new InvalidOperationException("the failure was not thrown");
        }

        return outcome.Value;
    }

    /// <summary>
    /// Every running flight whose key matches leaves the map and is abandoned. Callers that wait for
    /// it still get its result; it writes nothing; the next caller starts a new fetch. With no
    /// <paramref name="then"/> the owner has invalidated its cache before calling, never after; with
    /// <paramref name="then"/> the owner invalidates its cache there, in one step with the forget. No
    /// lock may be held by the caller, except the gate of another loader whose <paramref name="then"/>
    /// calls this: an owner of two loaders that write one cache takes their gates in one order always.
    /// </summary>
    /// <param name="which">the keys whose flights are forgotten; asked under the loader's lock, so it must be quick and call nothing that waits</param>
    /// <param name="then">runs under the loader's gate after the matching flights were abandoned, also when none matched</param>
    internal void Forget(Func<TKey, bool> which, Action? then = null)
    {
        ArgumentNullException.ThrowIfNull(which);
        lock (_gate)
        {
            List<TKey>? matching = null;
            foreach (var key in _flights.Keys)
            {
                if (which(key))
                    (matching ??= []).Add(key);
            }

            if (matching is not null)
            {
                foreach (var key in matching)
                {
                    if (_flights.Remove(key, out var flight))
                        flight.Abandon();
                }
            }

            then?.Invoke();
        }
    }

    /// <summary>How many keys are being fetched now, those abandoned but not yet replaced included.</summary>
    internal int InFlight
    {
        get
        {
            lock (_gate)
                return _flights.Count;
        }
    }

    /// <summary>
    /// The keys being fetched now, those abandoned but not yet replaced included. A key is here from
    /// the moment its first caller asks, before its fetch runs, until that fetch has returned. A copy.
    /// </summary>
    internal IReadOnlyCollection<TKey> Keys()
    {
        lock (_gate)
            return _flights.Keys.ToArray();
    }

    /// <summary>A test's hook: told the key once a caller has joined or started its flight.</summary>
    internal Action<TKey>? Joined
    {
        get => _joined;
        set => _joined = value;
    }

    /// <summary>A test's hook: told the key once its fetch has ended and is no longer in the map.</summary>
    internal Action<TKey>? Left
    {
        get => _left;
        set => _left = value;
    }

    /// <summary>The one lock that guards the map of flights; for a test.</summary>
    internal Lock Gate => _gate;

    private Flight NewFlight()
    {
        var deadline = Deadline.In(_deadline, _clock.MonoNanos);
        return new Flight(deadline, deadline.EndNanos + _marginNanos, _margin, _clock.Wall());
    }

    private void Start(TKey key, Flight flight)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            StartFetch(key, flight);
            return;
        }

        // The fetch serves every caller, not only the first: the first caller's execution context
        // does not flow into it.
        using (ExecutionContext.SuppressFlow())
            StartFetch(key, flight);
    }

    private void StartFetch(TKey key, Flight flight)
    {
        // in the map before it starts, so it cannot finish and be removed before it is there
        _ = Task.Run(() => RunAsync(key, flight));
    }

    private async Task RunAsync(TKey key, Flight flight)
    {
        FetchResult outcome;
        using (flight.Cancellation)
        {
            try
            {
                Task<TValue> fetching;
                try
                {
                    fetching = _fetch(key, flight.Scope);
                }
                finally
                {
                    // the caller that started the flight is told once its fetch has begun
                    _joined?.Invoke(key);
                }

                outcome = FetchResult.Success(await fetching.ConfigureAwait(false));
            }
            catch (OperationCanceledException e) when (flight.Scope.PastDeadline)
            {
                // the exception may carry another token: one the fetch linked to its own
                outcome = FetchResult.Deadline(e);
            }
            catch (Exception e)
            {
                outcome = FetchResult.Failed(e);
            }
        }

        // a fetch writes before it leaves, and leaves before it tells anyone how it went
        lock (_gate)
        {
            if (_flights.TryGetValue(key, out var running) && ReferenceEquals(running, flight))
                _flights.Remove(key);
        }

        _left?.Invoke(key);
        flight.Result.TrySetResult(outcome);
    }

    private static long Earlier(long a, long b) => a - b <= 0 ? a : b;

    private string KeyText(TKey key) => _name + " " + Quoted.Short(key.ToString() ?? string.Empty);

    /// <summary>
    /// One fetch: its deadline, until when its callers wait for it on the feed's monotonic clock, its
    /// cancellation at the deadline, what its fetch is given, and its result.
    /// </summary>
    private sealed class Flight
    {
        internal Flight(Deadline deadline, long expiresAt, TimeSpan margin, TimeProvider wall)
        {
            ExpiresAt = expiresAt;
            Cancellation = new DeadlineCancellation();
            Cancellation.CancelAfter(deadline.Budget, wall);
            Scope = new LoadScope(deadline, margin, Cancellation.Token);
            Result = new TaskCompletionSource<FetchResult>();
        }

        internal long ExpiresAt { get; }

        internal DeadlineCancellation Cancellation { get; }

        internal LoadScope Scope { get; }

        internal TaskCompletionSource<FetchResult> Result { get; }

        internal bool Expired(long now) => now - ExpiresAt > 0;

        internal void Abandon() => Scope.Abandon();
    }

    /// <summary>
    /// What a fetch ended with: its value, its exception, or a cancellation once its deadline
    /// has passed. A value and not a faulted task, so a failure nobody waits for is no unobserved task
    /// exception.
    /// </summary>
    private sealed class FetchResult
    {
        private FetchResult(TValue value, Exception? failure, bool endedByDeadline)
        {
            Value = value;
            Failure = failure;
            EndedByDeadline = endedByDeadline;
        }

        internal TValue Value { get; }

        internal Exception? Failure { get; }

        internal bool EndedByDeadline { get; }

        internal static FetchResult Success(TValue value) => new(value, null, false);

        internal static FetchResult Failed(Exception failure) => new(default!, failure, false);

        internal static FetchResult Deadline(Exception failure) => new(default!, failure, true);
    }
}
