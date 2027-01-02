using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>
/// The hot stream of the results of the successful API calls. One queue and one background thread
/// for the whole stream, started by the first subscription. Publishing never waits for an observer
/// and never runs one, so no observer holds an API call. An observer that throws does not stop the
/// others; one that is slow delays them, and one that never returns ends the stream for all. A result
/// that no present subscription wants takes no room in the queue and is not counted as dropped.
/// </summary>
internal sealed class ApiResults : IDisposable
{
    /// <summary>The most results that wait for the stream's thread.</summary>
    internal const int MaxResults = 1_000;

    /// <summary>The most bytes of bodies the stream holds, the one being delivered included.</summary>
    internal const long MaxBytes = 32L * 1024 * 1024;

    private const string ThreadName = "oddsfeed-api-results";
    private const int ReportEvery = 1_000;

    private readonly State _state = new();
    private readonly RestLog _log;
    private readonly int _maxResults;
    private readonly long _maxBytes;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _thread;

    internal ApiResults(ILoggerFactory loggerFactory)
        : this(loggerFactory, MaxResults, MaxBytes)
    {
    }

    internal ApiResults(ILoggerFactory loggerFactory, int maxResults, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResults);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _log = new RestLog(loggerFactory.CreateLogger(RestLog.Category));
        _maxResults = maxResults;
        _maxBytes = maxBytes;
    }

    /// <summary>Whether a background thread has been started.</summary>
    internal bool HasThread
    {
        get
        {
            lock (_state.Gate)
                return _thread is not null;
        }
    }

    /// <summary>Whether <paramref name="thread"/> is the stream's own thread.</summary>
    internal bool IsOwnThread(Thread thread)
    {
        lock (_state.Gate)
            return ReferenceEquals(_thread, thread);
    }

    /// <summary>
    /// Whether the stream is open and has a subscriber; whether a result goes to one also depends on
    /// its type.
    /// </summary>
    internal bool HasSubscribers
    {
        get
        {
            lock (_state.Gate)
                return !_state.Closed && _state.Subscriptions.Count > 0;
        }
    }

    /// <summary>The results dropped for want of room.</summary>
    internal long Dropped
    {
        get
        {
            lock (_state.Gate)
                return _state.Dropped;
        }
    }

    /// <summary>Completes when the stream's thread has ended, or at once when there was none.</summary>
#pragma warning disable VSTHRD003 // A test awaits the thread's end; the task is completed by the stream's thread, not by the caller.
    internal Task Ended => _ended.Task;
#pragma warning restore VSTHRD003

    /// <summary>
    /// Stops the stream: what waits is thrown away, each subscriber gets <c>OnCompleted</c> once on the
    /// stream's thread, after an <c>OnNext</c> that is running or just being called, and then the
    /// thread ends. Does not wait, is idempotent and may be called from inside
    /// <c>OnNext</c>.
    /// </summary>
    public void Dispose()
    {
        bool completeNow;
        lock (_state.Gate)
        {
            if (_state.Closed)
                return;
            _state.Closed = true;
            _state.Queue.Clear();
            completeNow = !_state.ThreadStarted;
            if (!completeNow)
                Monitor.PulseAll(_state.Gate);
        }

        if (completeNow)
            _ended.TrySetResult();
    }

    internal IObservable<T> SubscribeForClass<T>() => new ResultObservable<T>(this);

    internal IDisposable Subscribe<T>(IObserver<T> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        Subscription<T>? subscription = null;
        bool start = false;
        lock (_state.Gate)
        {
            if (!_state.Closed)
            {
                subscription = new Subscription<T>(_state, _log, observer, _state.NextSequence + 1);
                _state.Subscriptions.Add(subscription);
                if (!_state.ThreadStarted)
                {
                    _state.ThreadStarted = true;
                    _thread = new Thread(Run)
                    {
                        IsBackground = true,
                        Name = ThreadName,
                    };
                    start = true;
                }
            }
        }

        if (subscription is null)
        {
            CompleteImmediately(observer);
            return NoopDisposable.Instance;
        }

        if (start)
            _thread!.UnsafeStart(); // The thread serves every subscriber: it keeps no context of the first one.
        return subscription;
    }

    /// <summary>
    /// Queues a result and returns its sequence number, or 0 when it was not queued: the stream is
    /// closed, no subscriber takes its type, or its body has no room. A result nobody takes pushes
    /// nothing out and is not counted as dropped. One whose body has no room is dropped itself; when
    /// too many wait, the oldest one is dropped.
    /// </summary>
    internal long Publish<TData>(RequestResult<TData> result)
        where TData : class
    {
        ArgumentNullException.ThrowIfNull(result);
        long sequence = 0;
        long dropped = 0;
        lock (_state.Gate)
        {
            if (_state.Closed || !_state.Wants(_state.NextSequence + 1, result))
                return 0;
            var hasRoom = _state.HeldBytes + result.BodyBytes <= _maxBytes;
            if (!hasRoom)
            {
                dropped = ++_state.Dropped;
            }
            else if (_state.Queue.Count == _maxResults)
            {
                _state.HeldBytes -= _state.Queue.Dequeue().Bytes;
                dropped = ++_state.Dropped;
            }

            if (hasRoom)
            {
                sequence = ++_state.NextSequence;
                _state.Queue.Enqueue(new Entry(sequence, result, result.BodyBytes));
                _state.HeldBytes += result.BodyBytes;
                Monitor.Pulse(_state.Gate);
            }
        }

        if (dropped == 1 || (dropped > 0 && dropped % ReportEvery == 0))
            ReportDropped(dropped);
        return sequence;
    }

    private void Run()
    {
        while (DeliverNext())
        {
        }

        CompleteSubscribers();
        _ended.TrySetResult();
    }

    /// <summary>
    /// Waits for one result and delivers it; false once the stream is closed. A method of its own, so
    /// that the thread does not keep the last result while it waits for the next one.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool DeliverNext()
    {
        Entry entry;
        lock (_state.Gate)
        {
            while (_state.Queue.Count == 0 && !_state.Closed)
                Monitor.Wait(_state.Gate);
            if (_state.Closed)
                return false;
            entry = _state.Queue.Dequeue();
        }

        Deliver(entry);
        lock (_state.Gate)
            _state.HeldBytes -= entry.Bytes;
        return true;
    }

    private void Deliver(Entry entry)
    {
        Subscription[] snapshot;
        lock (_state.Gate)
        {
            if (_state.Closed || _state.Subscriptions.Count == 0)
                return;
            snapshot = _state.Subscriptions.ToArray();
        }

        foreach (var subscription in snapshot)
            subscription.Deliver(entry.Sequence, entry.Result);
    }

    private void CompleteSubscribers()
    {
        Subscription[] snapshot;
        lock (_state.Gate)
        {
            snapshot = _state.Subscriptions.ToArray();
            _state.Subscriptions.Clear();
        }

        foreach (var subscription in snapshot)
            subscription.Complete();
    }

    private void CompleteImmediately<T>(IObserver<T> observer)
    {
        try
        {
            observer.OnCompleted();
        }
        catch (Exception exception)
        {
            LogObserverThrew(_log, exception);
        }
    }

    private static void LogObserverThrew(RestLog log, Exception exception)
    {
        try
        {
            log.ObserverThrew(exception);
        }
        catch (Exception)
        {
            // A logger that throws must not break the stream's thread or a subscription.
        }
    }

    private void ReportDropped(long dropped)
    {
        try
        {
            _log.ResultsDropped(dropped);
        }
        catch (Exception)
        {
            // A logger that throws must not break the call that published.
        }
    }

    private sealed class State
    {
        internal readonly object Gate = new();
        internal readonly Queue<Entry> Queue = new();
        internal readonly List<Subscription> Subscriptions = new();
        internal bool Closed;
        internal bool ThreadStarted;
        internal long NextSequence;

        /// <summary>The bytes of the bodies that wait and of the one being delivered.</summary>
        internal long HeldBytes;

        internal long Dropped;

        internal bool Wants(long sequence, object result)
        {
            foreach (var subscription in Subscriptions)
            {
                if (subscription.Wants(sequence, result))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Takes out of the queue each waiting result that no remaining subscription wants and gives
        /// its bytes back. One turn of the queue keeps the order of the results that stay.
        /// </summary>
        internal void ReleaseUnwanted()
        {
            var count = Queue.Count;
            for (var i = 0; i < count; i++)
            {
                var entry = Queue.Dequeue();
                if (Wants(entry.Sequence, entry.Result))
                    Queue.Enqueue(entry);
                else
                    HeldBytes -= entry.Bytes;
            }
        }
    }

    private sealed record Entry(long Sequence, object Result, int Bytes);

    private sealed class ResultObservable<T> : IObservable<T>
    {
        private readonly ApiResults _owner;

        internal ResultObservable(ApiResults owner) => _owner = owner;

        public IDisposable Subscribe(IObserver<T> observer) => _owner.Subscribe(observer);
    }

    private abstract class Subscription : IDisposable
    {
        public abstract void Dispose();

        internal abstract bool Wants(long sequence, object result);

        internal abstract void Deliver(long sequence, object result);

        internal abstract void Complete();
    }

    private sealed class Subscription<T> : Subscription
    {
        private readonly State _state;
        private readonly RestLog _log;
        private readonly long _startSequence;
        private IObserver<T>? _observer;

        internal Subscription(State state, RestLog log, IObserver<T> observer, long startSequence)
        {
            _state = state;
            _log = log;
            _observer = observer;
            _startSequence = startSequence;
        }

        public override void Dispose()
        {
            lock (_state.Gate)
            {
                if (_observer is null)
                    return;
                _observer = null;
                _state.Subscriptions.Remove(this);
                _state.ReleaseUnwanted();
            }
        }

        internal override bool Wants(long sequence, object result) =>
            result is T && sequence >= _startSequence;

        internal override void Deliver(long sequence, object result)
        {
            if (result is not T typed)
                return;
            IObserver<T>? observer;
            lock (_state.Gate)
            {
                if (_state.Closed || !Wants(sequence, result))
                    return;
                observer = _observer;
            }

            if (observer is null)
                return;
            try
            {
                observer.OnNext(typed);
            }
            catch (Exception exception)
            {
                LogObserverThrew(_log, exception);
            }
        }

        internal override void Complete()
        {
            IObserver<T>? observer;
            lock (_state.Gate)
            {
                observer = _observer;
                if (observer is null)
                    return;
                _observer = null;
            }

            try
            {
                observer.OnCompleted();
            }
            catch (Exception exception)
            {
                LogObserverThrew(_log, exception);
            }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
