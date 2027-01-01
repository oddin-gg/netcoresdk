using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Events;

/// <summary>
/// The events dispatcher: one thread that runs every callback of the feed as a whole on the
/// client's events, and nobody who tells an event waits for the client. Whoever reports an event -
/// the transport, the recovery actor, a session's dispatcher - puts it in a queue and returns.
///
/// <para>Two queues. The control queue carries what the client's view of the feed is made of: the
/// connection's losses, producer status and its cause, the end of reconnecting, event recovery
/// completions. It keeps the order they were told in. Each producer's status, each producer's
/// cause and the end of reconnecting have one slot, which the newest fills: such an event replaces
/// one still queued rather than queueing behind it, and is delivered where it was reported, after
/// what was reported before it. So none of them is ever dropped, and the last word of a producer is
/// never heard before a connection loss reported ahead of it. A connection loss is told one by one;
/// at most <see cref="LossCapacity"/> wait, and past that the oldest is dropped and counted. An
/// event recovery's completion is queued whatever the control queue holds, in its place in the
/// order; the completions queued are bounded by the recovery machine through
/// <see cref="UndeliveredCompletions"/>. The failure queue carries the failed callbacks; it holds
/// <see cref="FailureCapacity"/> and drops the oldest when full, counting it. It is served only
/// while the control queue is empty, looked at again before each one, so a flood of throwing
/// handlers displaces nothing else.</para>
///
/// <para>A callback that throws is logged, counted and reported through
/// <see cref="GlobalEvents.CallbackFailed"/>; the next event is delivered as usual. An interrupt a
/// callback leaves behind is consumed right after it. Any other failure of one event - the
/// producer lookup, building its arguments - is logged and counted, and the thread goes on. The
/// stop is checked before each subscriber of an event: a stop in one subscriber leaves the rest of
/// that event's subscribers unheard.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The signal and the interrupt probe are never disposed: a late tell or a callback still running may use them, and disposing either would race with that use.")]
internal sealed class EventsDispatcher : IRecoveryEvents, IConnectionEvents
{
    /// <summary>The most connection losses that wait in the control queue.</summary>
    internal const int LossCapacity = 1_000;

    /// <summary>The most failed callbacks that wait in the failure queue.</summary>
    internal const int FailureCapacity = 1_000;

    private const string ConnectionLost = "connection lost";
    private const string CallbackFailedName = "CallbackFailed";
    private static readonly SlotKey FatalSlot = new(SlotKind.Fatal, 0);

    private readonly GlobalEvents _events;
    private readonly Func<long, IProducer> _producers;
    private readonly FeedClock _clock;
    private readonly EventsDispatcherLog _log;
    private readonly DispatcherThread _thread;
    private readonly Lock _gate = new();
    private readonly LinkedList<Entry> _control = new();
    private readonly Dictionary<SlotKey, LinkedListNode<Entry>> _slots = new();
    private readonly Queue<LinkedListNode<Entry>> _lossNodes = new();
    private readonly Queue<FailureEntry> _failures = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly ManualResetEvent _interruptProbe = new(true);

    private volatile bool _stopped;
    private int _completions;
    private long _delivered;
    private long _callbackFailures;
    private long _failuresDropped;
    private long _droppedLosses;
    private long _sdkFailures;
    private long _busySince;

    /// <param name="events">The client's events, and the sender they are raised with.</param>
    /// <param name="producers">
    /// The producer a status or a cause names, by id; asked only when it is delivered. The feed gives
    /// an unknown, disabled producer for an id it does not know.
    /// </param>
    /// <param name="clock">The feed's clock, whose monotonic side the close's deadline and busy-since are on.</param>
    /// <param name="logger">
    /// Where failed callbacks, dropped events and item failures are logged; must be a logger of the
    /// feed's guarded logger factory (<see cref="FeedLoggerFactory"/>), which catches what the
    /// client's logger throws.
    /// </param>
    internal EventsDispatcher(
        GlobalEvents events,
        Func<long, IProducer> producers,
        FeedClock clock,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(producers);
        ArgumentNullException.ThrowIfNull(clock);
        _events = events;
        _producers = producers;
        _clock = clock;
        _log = new EventsDispatcherLog(logger ?? NullLogger.Instance);
        _thread = new DispatcherThread("oddsfeed-events", Run, clock, logger);
    }

    /// <summary>Events waiting to be delivered: the control events and the failed callbacks; for the watchdog.</summary>
    internal int Queued
    {
        get
        {
            lock (_gate)
            {
                return _control.Count + _failures.Count;
            }
        }
    }

    /// <summary>Events delivered; for the watchdog: a queue that does not move while this does not either is wedged.</summary>
    internal long Delivered => Interlocked.Read(ref _delivered);

    /// <summary>Callbacks that threw.</summary>
    internal long CallbackFailures => Interlocked.Read(ref _callbackFailures);

    /// <summary>Failed callbacks dropped for want of room in the failure queue, the oldest first.</summary>
    internal long FailuresDropped => Interlocked.Read(ref _failuresDropped);

    /// <summary>Connection losses dropped for want of room in the control queue, the oldest first.</summary>
    internal long DroppedLosses => Interlocked.Read(ref _droppedLosses);

    /// <summary>Events whose lookup or arguments failed on the events thread.</summary>
    internal long SdkFailures => Interlocked.Read(ref _sdkFailures);

    /// <summary>
    /// When the callback running now started, on the monotonic clock; null when none runs. For the
    /// watchdog: a change of the wall clock does not move it.
    /// </summary>
    internal long? BusySince
    {
        get
        {
            long value = Volatile.Read(ref _busySince);
            return value == 0 ? null : value;
        }
    }

    /// <summary>The dispatcher's thread, for a test that interrupts it.</summary>
    internal Thread Thread => _thread.Thread;

    /// <summary>Starts delivering; events told before wait for it.</summary>
    internal void Start() => _thread.Start();

    /// <summary>
    /// Tells the thread to stop once the callback it runs returns, and returns at once: nothing more
    /// is queued, what is queued is dropped, and nothing is heard except the callback already running.
    /// </summary>
    internal void Stop()
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _control.Clear();
            _slots.Clear();
            _lossNodes.Clear();
            _failures.Clear();
            _completions = 0;
        }

        _signal.Set();
    }

    /// <summary>Waits for the thread to end until <paramref name="deadline"/> on the feed's monotonic clock.</summary>
    /// <param name="deadline">The deadline, millis on the feed's monotonic clock.</param>
    /// <param name="caller">The thread that entered the feed's close.</param>
    internal Task<bool> AwaitStop(long deadline, Thread caller) => _thread.AwaitStop(deadline, caller);

    // ------------------------------------------------------------------ the recovery actor

    /// <inheritdoc />
    public void ProducerStatus(ProducerStatusChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Coalesce(
            new SlotKey(SlotKind.ProducerStatus, change.ProducerId),
            new StatusEntry(new SlotKey(SlotKind.ProducerStatus, change.ProducerId), change));
    }

    /// <inheritdoc />
    public void ProducerCause(ProducerStatusChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Coalesce(
            new SlotKey(SlotKind.ProducerCause, change.ProducerId),
            new CauseEntry(new SlotKey(SlotKind.ProducerCause, change.ProducerId), change));
    }

    /// <inheritdoc />
    public void EventRecoveryCompleted(long producerId, URN eventId, long requestId)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _control.AddLast(new CompletionEntry(eventId, requestId));
            _completions++;
        }

        _signal.Set();
    }

    /// <inheritdoc />
    public int UndeliveredCompletions()
    {
        lock (_gate)
        {
            return _completions;
        }
    }

    // ------------------------------------------------------------------ the transport

    /// <inheritdoc />
    public void Down(string reason)
    {
        string text = string.IsNullOrWhiteSpace(reason) ? ConnectionLost : reason;
        bool dropped = false;
        long droppedCount = 0;
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            LinkedListNode<Entry> node = _control.AddLast(new ClosedEntry(text));
            _lossNodes.Enqueue(node);
            if (_lossNodes.Count > LossCapacity)
            {
                LinkedListNode<Entry> oldest = _lossNodes.Dequeue();
                _control.Remove(oldest);
                dropped = true;
                droppedCount = Interlocked.Increment(ref _droppedLosses);
            }
        }

        _signal.Set();

        if (dropped && Throttle.Due(droppedCount))
        {
            _log.LossDropped(LossCapacity, droppedCount);
        }
    }

    /// <inheritdoc />
    public void Fatal(string reason, Exception? cause)
        => Coalesce(FatalSlot, new FatalEntry(FatalSlot, reason, cause));

    // ------------------------------------------------------------------ the feed's callbacks

    /// <summary>
    /// A callback of the client's threw, or a step of the SDK's own handling of a message failed:
    /// reported through <see cref="GlobalEvents.CallbackFailed"/>.
    /// </summary>
    /// <param name="callback">The callback that threw, such as <c>OnOddsChange</c>, or the step that failed.</param>
    /// <param name="clientCode">Whether the client's own code threw; false when the SDK failed.</param>
    /// <param name="exception">What was thrown.</param>
    /// <param name="session">The session whose message it was; null for a callback of the feed as a whole.</param>
    public void CallbackFailed(
        string callback,
        bool clientCode,
        Exception exception,
        IOddsFeedSession? session)
    {
        DateTimeOffset at = _clock.Wall().GetUtcNow();
        bool dropped = false;
        long droppedCount = 0;
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _failures.Enqueue(new FailureEntry(callback, clientCode, exception, session, at));
            if (_failures.Count > FailureCapacity)
            {
                _failures.Dequeue();
                dropped = true;
                droppedCount = Interlocked.Increment(ref _failuresDropped);
            }
        }

        _signal.Set();

        if (dropped && Throttle.Due(droppedCount))
        {
            _log.FailureDropped(FailureCapacity, droppedCount);
        }
    }

    // ------------------------------------------------------------------ queues

    private void Coalesce(SlotKey key, SlotEntry entry)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            if (_slots.TryGetValue(key, out LinkedListNode<Entry>? old))
            {
                _control.Remove(old);
            }

            _slots[key] = _control.AddLast(entry);
        }

        _signal.Set();
    }

    private Entry? TakeNext()
    {
        if (_control.First is not null)
        {
            LinkedListNode<Entry> node = _control.First;
            _control.RemoveFirst();
            Entry entry = node.Value;
            switch (entry)
            {
                case CompletionEntry:
                    _completions--;
                    break;
                case ClosedEntry:
                    _lossNodes.Dequeue();
                    break;
                case SlotEntry slot:
                    if (_slots.TryGetValue(slot.Key, out LinkedListNode<Entry>? current)
                        && ReferenceEquals(current, node))
                    {
                        _slots.Remove(slot.Key);
                    }

                    break;
            }

            return entry;
        }

        if (_failures.Count > 0)
        {
            return _failures.Dequeue();
        }

        return null;
    }

    // ------------------------------------------------------------------ the thread

    private void Run()
    {
        while (true)
        {
            Entry? entry;
            lock (_gate)
            {
                if (_stopped)
                {
                    break;
                }

                // taken while not stopped; the stop is checked again before each subscriber is called
                entry = TakeNext();
            }

            if (entry is null)
            {
                // no wake-up is lost: the thread waits only after it saw both queues empty under the
                // lock, and whoever queues after that sets the event
                try
                {
                    _signal.WaitOne();
                }
                catch (ThreadInterruptedException)
                {
                    // an interrupt from outside while waiting does not end the events path
                }

                continue;
            }

            Deliver(entry);
        }
    }

    private void Deliver(Entry entry)
    {
        try
        {
            switch (entry)
            {
                case CompletionEntry completion:
                    DeliverEvent(
                        "EventRecoveryCompleted",
                        _events.EventRecoveryCompletedSubscribers,
                        new EventRecoveryCompletedEventArgs(completion.RequestId, completion.EventId));
                    break;
                case ClosedEntry closed:
                    DeliverEvent(
                        "Closed",
                        _events.ClosedSubscribers,
                        new FeedCloseEventArgs(closed.Reason));
                    break;
                case StatusEntry status:
                    DeliverStatus(status.Change);
                    break;
                case CauseEntry cause:
                    DeliverCause(cause.Change);
                    break;
                case FatalEntry fatal:
                    DeliverEvent(
                        "ReconnectingEnded",
                        _events.ReconnectingEndedSubscribers,
                        new ReconnectingEndedEventArgs(fatal.Reason, fatal.Cause));
                    break;
                case FailureEntry failure:
                    DeliverEvent(
                        "CallbackFailed",
                        _events.CallbackFailedSubscribers,
                        new CallbackFailureEventArgs(
                            failure.Callback,
                            failure.ClientCode,
                            failure.Exception,
                            failure.Session,
                            failure.At));
                    break;
            }
        }
        catch (Exception failure)
        {
            ItemFailed(entry.EventName, failure);
        }
        finally
        {
            Interlocked.Increment(ref _delivered);
        }
    }

    private void DeliverStatus(ProducerStatusChange change)
    {
        IProducer producer = _producers(change.ProducerId);
        var timestamp = new MessageTimestamp(
            change.Timestamp,
            change.Timestamp,
            change.Timestamp,
            change.Timestamp);
        var message = new ProducerStatusMessage(
            producer,
            timestamp,
            change.Down,
            change.Delayed,
            change.Reason());
        var args = new ProducerStatusChangeEventArgs(message);
        if (change.Down)
        {
            DeliverEvent("ProducerDown", _events.ProducerDownSubscribers, args);
        }
        else
        {
            DeliverEvent("ProducerUp", _events.ProducerUpSubscribers, args);
        }
    }

    private void DeliverCause(ProducerStatusChange change)
    {
        IProducer producer = _producers(change.ProducerId);
        var args = new ProducerCauseChangeEventArgs(
            (int)change.ProducerId,
            producer,
            change.Down,
            change.Delayed,
            change.Reason(),
            change.Cause.ToPublic(),
            DateTimeOffset.FromUnixTimeMilliseconds(change.Timestamp));
        DeliverEvent("ProducerCauseChanged", _events.ProducerCauseChangedSubscribers, args);
    }

    private void DeliverEvent<TArgs>(string name, EventHandler<TArgs>? handler, TArgs args)
    {
        // the stop is checked before each subscriber: a stop in one leaves the rest unheard
        foreach (EventHandler<TArgs> subscriber in Delegate.EnumerateInvocationList(handler))
        {
            if (_stopped)
            {
                return;
            }

            Call(name, subscriber, args);
        }
    }

    private void Call<TArgs>(string name, EventHandler<TArgs> subscriber, TArgs args)
    {
        long busy = _clock.MonoNanos();
        if (busy == 0)
        {
            busy = 1;
        }

        Volatile.Write(ref _busySince, busy);
        Exception? failure = null;
        try
        {
            try
            {
                subscriber(_events.Sender, args);
            }
            catch (Exception thrown)
            {
                failure = thrown;
            }
            finally
            {
                ConsumeInterrupt();
            }

            if (failure is not null)
            {
                Failed(name, failure);
            }
        }
        finally
        {
            Volatile.Write(ref _busySince, 0);
        }
    }

    private void Failed(string callback, Exception exception)
    {
        long failures = Interlocked.Increment(ref _callbackFailures);
        if (Throttle.Due(failures))
        {
            _log.CallbackFailed(callback, failures, exception);
        }
        else
        {
            _log.CallbackFailedDebug(callback, exception);
        }

        if (!string.Equals(callback, CallbackFailedName, StringComparison.Ordinal))
        {
            CallbackFailed(callback, true, exception, null);
        }
    }

    private void ItemFailed(string eventName, Exception exception)
    {
        long failures = Interlocked.Increment(ref _sdkFailures);
        if (Throttle.Due(failures))
        {
            _log.ItemFailed(eventName, failures, exception);
        }
        else
        {
            _log.ItemFailedDebug(eventName, exception);
        }
    }

    /// <summary>
    /// Consumes an interrupt a callback left behind, before the next wait or lock: a wait of zero
    /// length on a handle that is always signaled throws the pending interrupt and clears it.
    /// </summary>
    private void ConsumeInterrupt()
    {
        try
        {
            _interruptProbe.WaitOne();
        }
        catch (ThreadInterruptedException)
        {
        }
    }

    // ------------------------------------------------------------------ what the queues hold

    private enum SlotKind
    {
        ProducerStatus,
        ProducerCause,
        Fatal
    }

    private readonly record struct SlotKey(SlotKind Kind, long ProducerId);

    private abstract class Entry
    {
        internal abstract string EventName { get; }
    }

    private abstract class SlotEntry : Entry
    {
        protected SlotEntry(SlotKey key) => Key = key;

        internal SlotKey Key { get; }
    }

    private sealed class CompletionEntry : Entry
    {
        internal CompletionEntry(URN eventId, long requestId)
        {
            EventId = eventId;
            RequestId = requestId;
        }

        internal URN EventId { get; }

        internal long RequestId { get; }

        internal override string EventName => "EventRecoveryCompleted";
    }

    private sealed class ClosedEntry : Entry
    {
        internal ClosedEntry(string reason) => Reason = reason;

        internal string Reason { get; }

        internal override string EventName => "Closed";
    }

    private sealed class StatusEntry : SlotEntry
    {
        internal StatusEntry(SlotKey key, ProducerStatusChange change)
            : base(key)
            => Change = change;

        internal ProducerStatusChange Change { get; }

        internal override string EventName => Change.Down ? "ProducerDown" : "ProducerUp";
    }

    private sealed class CauseEntry : SlotEntry
    {
        internal CauseEntry(SlotKey key, ProducerStatusChange change)
            : base(key)
            => Change = change;

        internal ProducerStatusChange Change { get; }

        internal override string EventName => "ProducerCauseChanged";
    }

    private sealed class FatalEntry : SlotEntry
    {
        internal FatalEntry(SlotKey key, string reason, Exception? cause)
            : base(key)
        {
            Reason = reason;
            Cause = cause;
        }

        internal string Reason { get; }

        internal Exception? Cause { get; }

        internal override string EventName => "ReconnectingEnded";
    }

    private sealed class FailureEntry : Entry
    {
        internal FailureEntry(
            string callback,
            bool clientCode,
            Exception exception,
            IOddsFeedSession? session,
            DateTimeOffset at)
        {
            Callback = callback;
            ClientCode = clientCode;
            Exception = exception;
            Session = session;
            At = at;
        }

        internal string Callback { get; }

        internal bool ClientCode { get; }

        internal Exception Exception { get; }

        internal IOddsFeedSession? Session { get; }

        internal DateTimeOffset At { get; }

        internal override string EventName => "CallbackFailed";
    }
}

/// <summary>The events dispatcher's log lines.</summary>
internal sealed partial class EventsDispatcherLog
{
    private readonly ILogger _logger;

    internal EventsDispatcherLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "A subscriber of {Callback} threw; {Count} callbacks have failed so far, the feed goes on")]
    internal partial void CallbackFailed(string callback, long count, Exception? exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "A subscriber of {Callback} threw")]
    internal partial void CallbackFailedDebug(string callback, Exception? exception);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "The events queue holds {Capacity} losses; a loss is dropped, {Dropped} so far")]
    internal partial void LossDropped(int capacity, long dropped);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "The callback failure queue holds {Capacity} failures; a failure is dropped, {Dropped} so far")]
    internal partial void FailureDropped(int capacity, long dropped);

    [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "The events dispatcher failed on {EventName}; {Count} failures so far")]
    internal partial void ItemFailed(string eventName, long count, Exception? exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "The events dispatcher failed on {EventName}")]
    internal partial void ItemFailedDebug(string eventName, Exception? exception);
}
