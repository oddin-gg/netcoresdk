using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Xml;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// The alive dispatcher: one thread that decodes the alives of the SDK's own alive channel, measures
/// each producer's clock offset on them, and posts each to the recovery actor - the facts producer
/// liveness is made of. It runs no client code and calls no REST.
///
/// <para>The transport's consumer thread offers each alive to the alive queue and returns; the
/// hand-off never waits. The producers' own pace, an alive each every few seconds, keeps the queue
/// near empty, and the actor keeps one slot per producer of them in turn. The queue is bounded all the
/// same, at 1000 alives and 1 MiB of them, since the channel acknowledges on delivery and what is on
/// it is not the SDK's to pace: a wedged thread, or a flood of what is no alive, would otherwise fill
/// the heap. An alive with no room is dropped and counted. That costs the actor a beat, not a wrong
/// state: a producer that stays unsubscribed says so in every alive until a recovery is asked for, and
/// one whose alives stop for longer than the maximum inactivity is taken down, never kept up. An alive
/// that does not decode, one without a positive timestamp or stamped more than a day behind the SDK's
/// clock and the producer's clock as its alives showed it - but for a few in a row that move on with
/// the time, a clock that far behind - or a message on the channel that is no alive, is counted and
/// logged, and reaches neither the offsets nor the actor.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed class AliveDispatcher
{
    /// <summary>
    /// How far behind the SDK's clock, and behind the producer's clock as its last alive showed it, an alive may be
    /// stamped and still be a time: a day. Beyond both, it is a bad value, not a clock, as one stamped at the epoch is.
    /// </summary>
    private const long FarBehind = 86_400_000;

    /// <summary>How many alives of a producer in a row, each <see cref="FarBehind"/>, make a clock all the same: see <see cref="Run(long, long, Stamp)"/>.</summary>
    private const int RunLength = 3;

    /// <summary>
    /// How far the time between two stamps of a run may differ from the time between their receipts: the jitter of two
    /// deliveries.
    /// </summary>
    private const long RunJitter = 5_000;

    /// <summary>The most producers a run is followed for at once, so a flood of what is no alive does not fill the heap.</summary>
    private const int Runs = 64;

    private readonly SessionQueue _queue;
    private readonly int _maxMessageSize;
    private readonly ClockOffsets _offsets;
    private readonly IAliveFacts _actor;
    private readonly AliveDispatcherLog _log;
    private readonly DispatcherThread _thread;

    private long _handled;
    private long _unreadable;
    private long _loggedDropped;

    /// <summary>
    /// Each producer's last alive <see cref="FarBehind"/>, while those before it in a row were too: see <see cref="Run(long, long, Stamp)"/>. The
    /// thread's alone.
    /// </summary>
    private readonly Dictionary<long, RunState> _runs = new();

    /// <param name="queue">The transport's alive queue, which the dispatcher takes from and closes to stop.</param>
    /// <param name="maxMessageSize">The longest body the decoder takes.</param>
    /// <param name="offsets">Where each producer's clock offset is kept, for the session dispatchers.</param>
    /// <param name="actor">The recovery actor.</param>
    /// <param name="clock">The feed's clock, whose monotonic side the close's deadline is on.</param>
    /// <param name="logger">Where an alive that could not be read, or a full queue, is logged.</param>
    internal AliveDispatcher(
        SessionQueue queue,
        int maxMessageSize,
        ClockOffsets offsets,
        IAliveFacts actor,
        FeedClock clock,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMessageSize);
        ArgumentNullException.ThrowIfNull(offsets);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(clock);
        _queue = queue;
        _maxMessageSize = maxMessageSize;
        _offsets = offsets;
        _actor = actor;
        _log = new AliveDispatcherLog(logger ?? NullLogger.Instance);
        _thread = new DispatcherThread("oddsfeed-alives", Run, clock, logger);
    }

    /// <summary>Alives handled, for the watchdog: a queue that does not move while this does not either is wedged.</summary>
    internal long Handled => Interlocked.Read(ref _handled);

    /// <summary>Deliveries on the alive channel that were no alive the SDK could read.</summary>
    internal long Unreadable => Interlocked.Read(ref _unreadable);

    /// <summary>Alives queued and not handled yet; for the watchdog.</summary>
    internal int Queued => _queue.Size;

    /// <summary>Alives dropped for want of room in the queue.</summary>
    internal long Dropped => _queue.Overflowed;

    /// <summary>Completes when the dispatcher's thread has ended; never before it was started.</summary>
#pragma warning disable VSTHRD003 // The task completes on the dispatcher's thread; whoever awaits it only waits for the end.
    internal Task Ended => _thread.Ended;
#pragma warning restore VSTHRD003

    /// <summary>The dispatcher's thread, for a test that interrupts it.</summary>
    internal Thread Thread => _thread.Thread;

    /// <summary>Starts the dispatcher's thread once.</summary>
    internal void Start() => _thread.Start();

    /// <summary>
    /// Tells the thread to stop, and returns at once: the queue is closed, which wakes the thread and
    /// drops what is queued. Closing it again, as the transport's own close does, is harmless.
    /// </summary>
    internal void Stop() => _queue.Close();

    /// <summary>Waits for the thread to end until <paramref name="deadline"/> on the feed's monotonic clock.</summary>
    /// <param name="deadline">The deadline, millis on the feed's monotonic clock.</param>
    /// <param name="caller">The thread that entered the feed's close.</param>
    internal Task<bool> AwaitStop(long deadline, Thread caller) => _thread.AwaitStop(deadline, caller);

    private void Run()
    {
        while (true)
        {
            RawDelivery? delivery;
            try
            {
                delivery = _queue.Take();
            }
            catch (ThreadInterruptedException)
            {
                // an interrupt left by client code does not end the alive path
                continue;
            }

            if (delivery is null)
            {
                break;
            }

            LogOverflowIfDue();
            try
            {
                Handle(delivery);
            }
            catch (Exception failure)
            {
                // one bad alive must not end the liveness of every producer
                UnreadableDelivery(delivery, failure);
            }

            Interlocked.Increment(ref _handled);
        }
    }

    /// <summary>
    /// Java logs a full queue from the consumer's thread. Here nothing is logged on that thread: the
    /// dispatcher logs it when it takes the next alive and sees that the queue's Overflowed has passed
    /// the first or another thousandth.
    /// </summary>
    private void LogOverflowIfDue()
    {
        long overflowed = _queue.Overflowed;
        if (overflowed <= _loggedDropped)
        {
            return;
        }

        if (_loggedDropped == 0 || overflowed / Throttle.Every > _loggedDropped / Throttle.Every)
        {
            _loggedDropped = overflowed;
            _log.QueueFull(overflowed);
        }
    }

    /// <summary>
    /// One alive, from its body to the actor, with the mark taken before the offset it shows is kept
    /// and the producers' state changes as of its receipt. Any failure of one alive is the caller's to
    /// count as unreadable.
    /// </summary>
    /// <param name="delivery">The delivery as the transport queued it.</param>
    internal void Handle(RawDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        byte[]? body = delivery.Body;
        if (body is null)
        {
            UnreadableDelivery(
                delivery,
                new ArgumentException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{delivery.Size} bytes, over the maximum message size")));
            return;
        }

        MessageBody messageBody = MessageBody.Read(body, delivery.ContentEncoding, _maxMessageSize);
        if (messageBody.Body is null)
        {
            UnreadableDelivery(
                delivery,
                new ArgumentException(
                    messageBody.Refusal ?? string.Create(
                        CultureInfo.InvariantCulture,
                        $"{messageBody.Size} bytes, over the maximum message size")));
            return;
        }

        object message;
        try
        {
            message = FeedDecoder.Decode(messageBody.Body);
        }
        catch (DecodeException failure)
        {
            UnreadableDelivery(delivery, failure);
            return;
        }

        if (message is not alive alive)
        {
            UnreadableDelivery(
                delivery,
                new ArgumentException("not an alive: " + message.GetType().Name));
            return;
        }

        if (alive.timestamp <= 0)
        {
            // as a producer's clock it would make every age and every cap at the producer's now wrong
            UnreadableDelivery(
                delivery,
                new ArgumentException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"stamped {alive.timestamp}, not a time")));
            return;
        }

        Stamp received = delivery.ReceivedAt;
        if (received.Wall - alive.timestamp > FarBehind
            && _offsets.YoungestAge(alive.product, alive.timestamp, received) > FarBehind)
        {
            // a bad value, not a clock: as the most cautious offset of the minute it would put every mark of the
            // minute, and the resume point with them, that far back. Against the producer's clock as well, by each of
            // the offsets of the minute corrected for a step of the SDK's clock since: a step forward by more than a
            // day leaves the alives of producers on time a time, also after one alive stamped at the SDK's clock,
            // which alone would read them two days behind. Before the producer's first alive the age is the SDK's
            // clock's. Unless a run of them moves on with the time
            if (!Run(alive.product, alive.timestamp, received))
            {
                string behind = _offsets.IsKnown(alive.product)
                    ? "the SDK's clock and the producer's"
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"the SDK's clock, of producer {alive.product}, which the producer list does not have");
                UnreadableDelivery(
                    delivery,
                    new ArgumentException(string.Create(
                        CultureInfo.InvariantCulture,
                        $"stamped {alive.timestamp}, more than a day behind {behind}")));
                return;
            }
        }
        else
        {
            _runs.Remove(alive.product);
        }

        // before the offset it shows is kept: an alive does not vouch for its own stamp
        long mark = _offsets.MarkAlive(alive.product, alive.timestamp, received);
        _offsets.Alive(alive.product, alive.timestamp, received);
        _actor.Alive(alive.product, alive.timestamp, mark, received, alive.subscribed == 1, delivery.AtReceipt);
    }

    /// <summary>
    /// Whether an alive <see cref="FarBehind"/> is the producer's clock all the same: the latest of <see cref="RunLength"/> of its
    /// alives in a row, each stamped later than the one before by the time between their receipts, within <see cref="RunJitter"/>. A bad value stays put or jumps; a clock moves on with the time. So a producer whose clock is
    /// more than a day behind the SDK's from the start, which no offset of its alives shows, is not refused for good:
    /// from the third alive of the run on, its alives are a time, and once one is, its offset makes those after it
    /// one too. A stamp far behind on its own, or a few that do not move on with the time, never reach the offsets.
    /// A clock that runs more than a day behind is taken as the producer's, as it was before the cutoff. A run is
    /// followed for the producers of the list alone: the alives of an id it does not have are dropped by the actor
    /// all the same, and must not spend the room of <see cref="Runs"/> that the list's own producers need.
    /// </summary>
    private bool Run(long producerId, long generatedAt, Stamp received)
    {
        if (!_offsets.IsKnown(producerId))
        {
            return false;
        }

        _runs.TryGetValue(producerId, out RunState? before);
        long drift = before is null
            ? long.MaxValue
            : generatedAt - before.GeneratedAt - (received.Mono - before.Mono);
        int length = before is not null
                     && generatedAt > before.GeneratedAt
                     && drift >= -RunJitter
                     && drift <= RunJitter
            ? before.Length + 1
            : 1;
        if (before is not null || _runs.Count < Runs)
        {
            _runs[producerId] = new RunState(generatedAt, received.Mono, length);
        }

        return length >= RunLength;
    }

    private void UnreadableDelivery(RawDelivery delivery, Exception why)
    {
        long count = Interlocked.Increment(ref _unreadable);
        string routingKey = Quoted.Short(delivery.RoutingKey);
        // the first, then one in a thousand: a producer sending something else would flood the log
        if (Throttle.Due(count))
        {
            _log.UnreadableWarning(routingKey, count, Describe(why));
        }
        else
        {
            _log.UnreadableDebug(routingKey, why);
        }
    }

    /// <summary>A failure in one line, as Java's <c>Throwable.toString</c> gives it: its type and message.</summary>
    private static string Describe(Exception failure)
        => (failure.GetType().FullName ?? failure.GetType().Name) + ": " + failure.Message;

    /// <summary>
    /// The last of <paramref name="Length"/> alives in a row <see cref="FarBehind"/> that move on with the time, stamped
    /// <paramref name="GeneratedAt"/> and received at <paramref name="Mono"/>, on the monotonic clock.
    /// </summary>
    private sealed record RunState(long GeneratedAt, long Mono, int Length);
}

/// <summary>The alive dispatcher's log lines.</summary>
internal sealed partial class AliveDispatcherLog
{
    private readonly ILogger _logger;

    internal AliveDispatcherLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The alive queue is full; an alive is dropped, {Dropped} so far")]
    internal partial void QueueFull(long dropped);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "An alive on {RoutingKey} could not be read, {Count} so far: {Why}")]
    internal partial void UnreadableWarning(string routingKey, long count, string why);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "An alive on {RoutingKey} could not be read")]
    internal partial void UnreadableDebug(string routingKey, Exception? why);
}
