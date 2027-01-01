using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.Sessions;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// A session's dispatcher: one thread that takes the session's deliveries in the order they came and
/// takes each through every step to its acknowledgement.
///
/// <para>One failure policy for every step: what a step throws is caught, counted, logged and reported
/// to the callback-failure event - flagged as the client's code for a callback, as the SDK's for the
/// others - and the message is acknowledged; nothing is requeued, which would loop a poison message.
/// A decode failure also reaches the unparsable event; a failed cache write reaches no message
/// callback, since there is no message to deliver. The thread goes on in every case, and an interrupt
/// a callback leaves behind is consumed right after it.</para>
///
/// <para>A replay session posts no facts, as a replay feed runs no recovery. A client's system-alive
/// session carries no producer liveness and posts no facts either.</para>
///
/// <para>Safe for concurrent use; <see cref="Start"/> and <see cref="Stop"/> are the only calls from
/// outside.</para>
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The interrupt probe is never disposed: a late callback still running may use it, and a dispatcher lives as long as its feed.")]
internal sealed class SessionDispatcher
{
    private readonly int _id;
    private readonly OddsFeedSession _session;
    private readonly MessageInterest _interest;
    private readonly ISessionDeliveries _deliveries;
    private readonly ISessionFacts? _facts;
    private readonly bool _replay;
    private readonly Func<bool> _feedClosed;
    private readonly Pipeline _pipeline;
    private readonly SessionDispatcherLog _log;
    private readonly DispatcherThread _thread;
    private readonly ManualResetEvent _interruptProbe = new(true);

    private long _handled;
    private long _unparsable;
    private long _oversized;
    private long _sdkFailures;
    private long _callbackFailures;
    private long _unknownProducers;
    private long _repeatedFixtureChanges;
    private long _staleDrops;

    private volatile bool _stopped;

    /// <summary>Whether a callback of the client's was admitted for the delivery handled now; the thread's own.</summary>
    private bool _admitted;

    /// <summary>
    /// The request ids of the latest recoveries a discarded message of was told to the actor, so one is
    /// told once; the thread's own. An id that fell out is told again, which the actor takes as the same fact.
    /// </summary>
    private readonly long[] _discardsTold = new long[8];

    private int _discardsNext;

    /// <summary>When the delivery handled now was taken, on the monotonic clock; 0 when idle; for the watchdog.</summary>
    private long _busySince;

    /// <param name="session">What the session's callbacks are given; its id names the thread and its interest filters the messages.</param>
    /// <param name="deliveries">The session's queue, channel epoch and acknowledgement.</param>
    /// <param name="facts">
    /// Where the session's facts go, null for none: a replay session's, or one the recovery actor does not
    /// follow. The dispatcher posts neither <see cref="ISessionFacts.ChannelLost(long)"/> nor
    /// <see cref="ISessionFacts.ChannelReopened(long)"/>: the channel's loss and its replacement are the
    /// transport's to tell.
    /// </param>
    /// <param name="replay">Whether it is a replay session, whose messages are old by design.</param>
    /// <param name="feedClosed">
    /// Whether the feed's close has begun; read at every point a delivery would reach the client or the
    /// recovery actor, so the close is one signal for every session, whichever the feed has stopped yet.
    /// </param>
    /// <param name="pipeline">What the feed's session dispatchers share.</param>
    /// <param name="logger">
    /// Where failed callbacks, failed steps and unknown producers are logged; must be a logger of the
    /// feed's guarded logger factory (<see cref="FeedLoggerFactory"/>), which catches what the client's
    /// logger throws.
    /// </param>
    internal SessionDispatcher(
        OddsFeedSession session,
        ISessionDeliveries deliveries,
        ISessionFacts? facts,
        bool replay,
        Func<bool> feedClosed,
        Pipeline pipeline,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(deliveries);
        ArgumentNullException.ThrowIfNull(feedClosed);
        ArgumentNullException.ThrowIfNull(pipeline);
        _id = session.Id;
        _session = session;
        _interest = session.Interest;
        _deliveries = deliveries;
        _facts = session.Interest.MessageInterestType == MessageInterestType.SystemAlive || replay ? null : facts;
        _replay = replay;
        _feedClosed = feedClosed;
        _pipeline = pipeline;
        _log = new SessionDispatcherLog(logger ?? NullLogger.Instance);
        _thread = new DispatcherThread("oddsfeed-session-" + _id, Run, pipeline.Clock, logger);
        session.SetHandlerFailureSink(HandlerFailed);
    }

    /// <summary>The feed's number for the session.</summary>
    internal int Id => _id;

    /// <summary>What the session's callbacks are given.</summary>
    internal OddsFeedSession Session => _session;

    /// <summary>Deliveries handled to their acknowledgement.</summary>
    internal long Handled => Interlocked.Read(ref _handled);

    /// <summary>Messages that did not decode, or were over the maximum message size.</summary>
    internal long Unparsable => Interlocked.Read(ref _unparsable);

    /// <summary>Messages over the maximum message size, which were not decoded.</summary>
    internal long Oversized => Interlocked.Read(ref _oversized);

    /// <summary>Steps of the SDK's own that failed: cache writes and builds, and decoding.</summary>
    internal long SdkFailures => Interlocked.Read(ref _sdkFailures);

    /// <summary>Callbacks of the client's that threw.</summary>
    internal long CallbackFailures => Interlocked.Read(ref _callbackFailures);

    /// <summary>Messages dropped for a producer the producer list does not have.</summary>
    internal long UnknownProducers => Interlocked.Read(ref _unknownProducers);

    /// <summary>Fixture changes dropped as delivered already.</summary>
    internal long RepeatedFixtureChanges => Interlocked.Read(ref _repeatedFixtureChanges);

    /// <summary>Deliveries dropped because their channel was replaced.</summary>
    internal long StaleDrops => Interlocked.Read(ref _staleDrops);

    /// <summary>
    /// When the delivery handled now was taken, on the monotonic clock; null when none is. For the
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

    /// <summary>Completes when the dispatcher's thread has ended; never before it was started.</summary>
#pragma warning disable VSTHRD003 // The task completes on the dispatcher's thread; whoever awaits it only waits for the end.
    internal Task Ended => _thread.Ended;
#pragma warning restore VSTHRD003

    /// <summary>The dispatcher's thread, for a test that interrupts it.</summary>
    internal Thread Thread => _thread.Thread;

    /// <summary>Whether the dispatcher's thread was started.</summary>
    internal bool Started => _thread.Started;

    /// <summary>Starts the dispatcher's thread once.</summary>
    internal void Start() => _thread.Start();

    /// <summary>
    /// Tells the thread to stop once the delivery it handles is done, and returns at once: the queue is
    /// closed, which wakes the thread and drops what it still holds. A delivery the thread takes from now
    /// on reaches no callback and is not acknowledged.
    /// </summary>
    internal void Stop()
    {
        _stopped = true;
        _deliveries.StopTaking();
    }

    /// <summary>Waits for the thread to end until <paramref name="deadline"/> on the feed's monotonic clock.</summary>
    /// <param name="deadline">The deadline, millis on the feed's monotonic clock.</param>
    /// <param name="caller">The thread that entered the feed's close.</param>
    internal Task<bool> AwaitStop(long deadline, Thread caller) => _thread.AwaitStop(deadline, caller);

    // ------------------------------------------------------------------ the thread

    private void Run()
    {
        while (!CloseBegun())
        {
            RawDelivery? delivery;
            try
            {
                delivery = _deliveries.Take();
            }
            catch (ThreadInterruptedException)
            {
                // an interrupt left by client code does not end the session
                continue;
            }

            if (delivery is null)
            {
                break;
            }

            Handle(delivery);
        }
    }

    /// <summary>Whether the close has begun: the feed's, or this session's own.</summary>
    private bool CloseBegun() => _stopped || _feedClosed();

    /// <summary>One delivery, every step, then its acknowledgement; for a test to drive.</summary>
    internal void Handle(RawDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        // closed while it waited: dropped unacknowledged, with no facts, as one still queued is -
        // no callback is admitted once the close has begun, and the resume point already covers
        // what the close leaves
        if (CloseBegun())
        {
            return;
        }

        // both readings here, once: the actor judges the delivery's age later
        Stamp now = _pipeline.Clock.Stamp();
        var taken = new Stamp(Math.Max(1, now.Wall), now.Mono);
        long busy = _pipeline.Clock.MonoNanos();
        Volatile.Write(ref _busySince, busy == 0 ? 1 : busy);
        bool acknowledged = true;
        _admitted = false;
        try
        {
            Outcome outcome = Process(delivery, taken);
            // every way a delivery ends passes here: one the close overtook, whatever it came to - a
            // build the close interrupted, a producer filtered out, a message that did not decode - is
            // dropped unacknowledged, unless a callback of the client's was admitted for it
            if (outcome == Outcome.Dropped || DropsOnClose())
            {
                acknowledged = false;
            }
        }
        catch (Exception failure)
        {
            // each step guards itself; this is the net under the net
            SdkFailed("dispatch", failure);
            acknowledged = !DropsOnClose();
        }
        finally
        {
            if (acknowledged)
            {
                Ack(delivery);
                Interlocked.Increment(ref _handled);
            }

            Volatile.Write(ref _busySince, 0);
            // an interrupt the client's code left would end the next wait at once
            Interrupts.Consume(_interruptProbe);
        }
    }

    /// <summary>Whether the close has begun and no callback of the client's was admitted for the delivery.</summary>
    private bool DropsOnClose() => !_admitted && CloseBegun();

    private bool IsStale(RawDelivery delivery) => delivery.Epoch < _deliveries.Epoch();

    private void StaleDrop() => Interlocked.Increment(ref _staleDrops);

    private void Ack(RawDelivery delivery)
    {
        // an interrupt the client's code or a fact left must not reach the acknowledgement
        Interrupts.Consume(_interruptProbe);
        Task ack;
        try
        {
            ack = _deliveries.AckAsync(delivery);
        }
        catch (Exception failure)
        {
            SdkFailed("ack", failure);
            return;
        }

        while (true)
        {
            try
            {
#pragma warning disable VSTHRD002 // The acknowledgement is awaited on the session's own thread, which is the one that must not go on before it ends.
                ack.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
                return;
            }
            catch (ThreadInterruptedException)
            {
                if (ack.IsFaulted || ack.IsCanceled)
                {
                    SdkFailed("ack", ack.Exception?.InnerException ?? new OperationCanceledException());
                    return;
                }
            }
            catch (Exception failure)
            {
                SdkFailed("ack", failure);
                return;
            }
        }
    }

    // ------------------------------------------------------------------ one delivery

    private enum Outcome
    {
        Finished,
        Dropped,
    }

    private Outcome Process(RawDelivery delivery, Stamp taken)
    {
        RoutingKeyInfo route = Routes.Parse(delivery.RoutingKey);
        byte[]? raw = delivery.Body;
        MessageBody read = raw is null
            ? new MessageBody(null, delivery.Size, null)
            : MessageBody.Read(raw, delivery.ContentEncoding, _pipeline.MaxMessageSize);
        if (read.Body is null)
        {
            bool oversized = delivery.Oversized || read.Refusal is null;
            if (oversized)
            {
                Interlocked.Increment(ref _oversized);
            }

            SdkFailed("decode", new ArgumentException(NoBody(delivery, read, route, oversized)));
            return UnparsableMessage(route, null, delivery);
        }

        // [epoch] for the whole delivery, whoever is subscribed
        if (IsStale(delivery))
        {
            StaleDrop();
            return Outcome.Dropped;
        }

        if (_session.HasRawFeedMessageReceivedSubscribers)
        {
            if (CloseBegun())
            {
                return Outcome.Dropped;
            }

            _session.RaiseRawFeedMessageReceived(BuildRawArgs(route, read.Body), CloseBegun);
        }

        object decoded;
        try
        {
            decoded = FeedDecoder.Decode(read.Body);
        }
        catch (DecodeException failure)
        {
            SdkFailed("decode", failure);
            return UnparsableMessage(route, read.Body, delivery);
        }

        return ProcessMessage(decoded, route, read.Body, delivery, taken);
    }

    private Outcome ProcessMessage(object decoded, RoutingKeyInfo route, byte[] body, RawDelivery delivery, Stamp taken)
    {
        long producerId;
        long timestamp;
        string? eventId;
        long? requestId;
        bool isAlive = false;
        bool isSnapshotComplete = false;
        bool subscribed = false;
        long snapshotRequestId = 0;
        switch (decoded)
        {
            case alive alive:
                producerId = alive.product;
                timestamp = alive.timestamp;
                eventId = null;
                requestId = null;
                isAlive = true;
                subscribed = alive.subscribed == 1;
                break;
            case snapshot_complete complete:
                producerId = complete.product;
                timestamp = complete.timestamp;
                eventId = null;
                requestId = null;
                isSnapshotComplete = true;
                snapshotRequestId = complete.request_id;
                break;
            case odds_change odds:
                producerId = odds.product;
                timestamp = odds.timestamp;
                eventId = odds.event_id;
                requestId = RequestId(odds.request_idSpecified, odds.request_id);
                break;
            case bet_stop stop:
                producerId = stop.product;
                timestamp = stop.timestamp;
                eventId = stop.event_id;
                requestId = RequestId(stop.request_idSpecified, stop.request_id);
                break;
            case bet_settlement settlement:
                producerId = settlement.product;
                timestamp = settlement.timestamp;
                eventId = settlement.event_id;
                requestId = RequestId(settlement.request_idSpecified, settlement.request_id);
                break;
            case rollback_bet_settlement rollbackSettlement:
                producerId = rollbackSettlement.product;
                timestamp = rollbackSettlement.timestamp;
                eventId = rollbackSettlement.event_id;
                requestId = RequestId(rollbackSettlement.request_idSpecified, rollbackSettlement.request_id);
                break;
            case bet_cancel cancel:
                producerId = cancel.product;
                timestamp = cancel.timestamp;
                eventId = cancel.event_id;
                requestId = RequestId(cancel.request_idSpecified, cancel.request_id);
                break;
            case rollback_bet_cancel rollbackCancel:
                producerId = rollbackCancel.product;
                timestamp = rollbackCancel.timestamp;
                eventId = rollbackCancel.event_id;
                requestId = RequestId(rollbackCancel.request_idSpecified, rollbackCancel.request_id);
                break;
            case fixture_change change:
                producerId = change.product;
                timestamp = change.timestamp;
                eventId = change.event_id;
                requestId = RequestId(change.request_idSpecified, change.request_id);
                break;
            default:
                SdkFailed("decode", new ArgumentException("not a feed message: " + decoded.GetType().Name));
                return UnparsableMessage(route, body, delivery);
        }

        ProducerView? producer = _pipeline.Producers.GetProducer(producerId);
        if (producer is null)
        {
            long unknown = Interlocked.Increment(ref _unknownProducers);
            if (Throttle.Due(unknown))
            {
                _log.UnknownProducer(producerId, unknown);
            }

            return Outcome.Finished;
        }

        if (!_interest.IsProducerInScope(producer.GetProducerScopes()))
        {
            return Outcome.Finished;
        }

        ISessionFacts? told = _facts;
        if (!_pipeline.Producers.IsProducerEnabled(producerId))
        {
            return Discarded(isSnapshotComplete, producerId, told, delivery.Epoch, snapshotRequestId, requestId);
        }

        if (NamesAnotherEvent(decoded, route, eventId))
        {
            return UnparsableMessage(route, body, delivery);
        }

        Stamp receipt = delivery.ReceivedAt;
        long mark = _replay
            ? timestamp
            : isAlive
                ? _pipeline.Offsets.MarkAliveCopy(producerId, timestamp, receipt)
                : _pipeline.Offsets.Mark(producerId, timestamp, receipt);

        if (isAlive)
        {
            if (CloseBegun())
            {
                return Outcome.Dropped;
            }

            _admitted = true;
            told?.Alive(producerId, timestamp, mark, taken, delivery.Epoch, subscribed);
            return Outcome.Finished;
        }

        if (isSnapshotComplete)
        {
            if (CloseBegun())
            {
                return Outcome.Dropped;
            }

            _admitted = true;
            told?.SnapshotComplete(producerId, snapshotRequestId, delivery.Epoch);
            return Outcome.Finished;
        }

        Outcome delivered = Deliver(decoded, route, body, producerId, timestamp, requestId, taken, delivery);
        if (delivered == Outcome.Dropped || DropsOnClose())
        {
            return Outcome.Dropped;
        }

        // a delivery that ended before the admission - a failed cache write, a fixture change that
        // was repeated or named no URN - is still dropped when its channel was replaced while it
        // ran; what was admitted keeps its fact
        if (!_admitted && IsStale(delivery))
        {
            StaleDrop();
            return Outcome.Dropped;
        }

        if (told is not null)
        {
            // a live message carries no request id; its handling, the client's callback with it, ends now
            told.Processed(
                producerId,
                timestamp,
                mark,
                taken,
                delivery.Epoch,
                requestId ?? 0,
                _pipeline.Clock.MonoMillis());
        }

        return Outcome.Finished;
    }

    /// <summary>
    /// Whether the message of an event family does not name, with its routing key and its payload both, one
    /// event. The callback is built for the event of the route and the caches are written for the one of the
    /// payload, so a message whose two disagree would reach the client under one event and write another's
    /// caches. The schema requires the payload's event id, and the route is the only other source of the
    /// event, so a route that names no usable event, a payload with no id or one that is no URN, and two ids
    /// that differ are all unparsable: reported as any other, handled no further, so that no cache is
    /// written, no typed callback is called and the recovery actor hears nothing of it either. The ids are
    /// compared as URNs, as the caches key them: <c>007</c> is <c>7</c>, and the prefix and the type are
    /// compared as they are written. An alive and a snapshot complete name no event and are not compared.
    /// </summary>
    private bool NamesAnotherEvent(object message, RoutingKeyInfo route, string? carried)
    {
        if (message is alive or snapshot_complete)
        {
            return false;
        }

        URN? routed = route.EventId;
        if (routed is null)
        {
            return NoSingleEvent("the routing key names no usable event: " + Quoted.Short(route.FullRoutingKey));
        }

        if (carried is null)
        {
            return NoSingleEvent(
                "the message names no event id, and the routing key names " + Quoted.Short(routed.ToString()));
        }

        URN named;
        try
        {
            named = new URN(carried);
        }
        catch (ArgumentException)
        {
            // the parse failure quotes the whole id, so it is not kept as the cause
            return NoSingleEvent(
                "the message's event id is no URN: " + Quoted.Short(carried)
                + ", and the routing key names " + Quoted.Short(routed.ToString()));
        }

        if (routed == named)
        {
            return false;
        }

        return NoSingleEvent(
            "the routing key names " + Quoted.Short(routed.ToString())
            + " and the message names " + Quoted.Short(named.ToString()));
    }

    /// <summary>Reports a message that does not name one event as a failed decode; always true.</summary>
    private bool NoSingleEvent(string why)
    {
        SdkFailed("decode", new ArgumentException(why));
        return true;
    }

    /// <summary>
    /// A message of a producer the client has disabled is dropped, and the client, the checkpoints and the clock
    /// offsets hear nothing of it. A recovery's message that is dropped did not reach the client, so the recovery
    /// actor is told, and does not count that recovery as delivered to this session: once per request for its
    /// messages, and with every snapshot complete, which it then also hears as such. A live message carries no
    /// request id and tells nothing.
    /// </summary>
    private Outcome Discarded(
        bool isSnapshotComplete,
        long producerId,
        ISessionFacts? told,
        long epoch,
        long snapshotRequestId,
        long? requestId)
    {
        if (told is null)
        {
            return Outcome.Finished;
        }

        if (isSnapshotComplete)
        {
            if (CloseBegun())
            {
                return Outcome.Dropped;
            }

            _admitted = true;
            told.RecoveryDiscarded(producerId, snapshotRequestId);
            told.SnapshotComplete(producerId, snapshotRequestId, epoch);
            return Outcome.Finished;
        }

        if (requestId is { } id && !AlreadyTold(id))
        {
            if (CloseBegun())
            {
                return Outcome.Dropped;
            }

            _admitted = true;
            told.RecoveryDiscarded(producerId, id);
            _discardsTold[_discardsNext] = id;
            _discardsNext = (_discardsNext + 1) % _discardsTold.Length;
        }

        return Outcome.Finished;
    }

    /// <summary>Whether the recovery actor was told of a discarded message of the request, among the latest few.</summary>
    private bool AlreadyTold(long requestId)
    {
        foreach (long told in _discardsTold)
        {
            if (told == requestId)
            {
                return true;
            }
        }

        return false;
    }

    private Outcome Deliver(
        object message,
        RoutingKeyInfo route,
        byte[] body,
        long producerId,
        long timestamp,
        long? requestId,
        Stamp taken,
        RawDelivery delivery)
    {
        URN? fixtureId = null;
        if (message is fixture_change change)
        {
            try
            {
                fixtureId = new URN(change.event_id!);
            }
            catch (Exception failure)
            {
                // checked before it is remembered: an id that is no URN keeps nothing for an hour
                SdkFailed("cache write", failure);
                return Outcome.Finished;
            }

            if (_pipeline.FixtureChanges.Delivered(producerId, fixtureId, change.timestamp))
            {
                Interlocked.Increment(ref _repeatedFixtureChanges);
                return Outcome.Finished;
            }
        }

        // [epoch] before the cache write
        if (IsStale(delivery))
        {
            StaleDrop();
            return Outcome.Dropped;
        }

        try
        {
            Write(message, producerId, taken, delivery.ReceivedAt.Mono);
        }
        catch (Exception failure)
        {
            SdkFailed("cache write", failure);
            return Outcome.Finished;
        }

        MessageTimes times = Timestamp(timestamp, delivery);
        Action raise;
        try
        {
            raise = BuildRaise(message, route, body, times);
        }
        catch (Exception failure)
        {
            SdkFailed("build", failure);
            return UnparsableMessage(route, body, delivery);
        }

        // [epoch] and the close admit the callback
        if (IsStale(delivery))
        {
            StaleDrop();
            return Outcome.Dropped;
        }

        if (CloseBegun())
        {
            return Outcome.Dropped;
        }

        _admitted = true;

        // a session nobody listens to for fixture changes gives the change to no one, so it must not
        // make it a repeat for the session that would
        if (fixtureId is not null && _session.HasFixtureChangeSubscribers)
        {
            URN id = fixtureId;
            long stamp = ((fixture_change)message).timestamp;
            if (!_pipeline.FixtureChanges.First(producerId, id, stamp))
            {
                Interlocked.Increment(ref _repeatedFixtureChanges);
                return Outcome.Finished;
            }
        }

        raise();
        return Outcome.Finished;
    }

    /// <summary>What the message says of the caches, before the callback reads them.</summary>
    private void Write(object message, long producerId, Stamp taken, long receivedAt)
    {
        switch (message)
        {
            case odds_change odds:
                {
                    sportEventStatus? status = odds.sport_event_status;
                    var id = new URN(odds.event_id!);
                    if (status is not null && id.Type == URN.TypeMatch)
                    {
                        if (_replay)
                        {
                            // old by design, and a run played again repeats the last one's timestamps
                            _pipeline.Caches.Replayed(id, producerId, odds.timestamp, receivedAt, status);
                        }
                        else
                        {
                            long age = _pipeline.Offsets.Age(producerId, odds.timestamp, taken);
                            _pipeline.Caches.OddsChange(
                                id,
                                producerId,
                                odds.timestamp,
                                age,
                                receivedAt,
                                MayTakeOver(odds),
                                status);
                        }
                    }

                    break;
                }
            case fixture_change change:
                {
                    var id = new URN(change.event_id!);
                    if (id.Type == URN.TypeMatch)
                    {
                        _pipeline.Caches.MatchFixtureChange(id);
                    }
                    else if (id.Type == URN.TypeTournament)
                    {
                        _pipeline.Caches.TournamentFixtureChange(id);
                    }

                    break;
                }
        }
    }

    /// <summary>
    /// Whether an odds change may replace the live status of a later timestamp than its own, when it
    /// is received after it and timely. One that answers a recovery request - a snapshot message, old
    /// by design - never does: a recovery must not move the live state back, and the next live message
    /// repairs a bad timestamp. It is written by the plain order of the watermark.
    /// </summary>
    private static bool MayTakeOver(odds_change odds) => !odds.request_idSpecified;

    private Action BuildRaise(object message, RoutingKeyInfo route, byte[] body, MessageTimes times)
    {
        switch (message)
        {
            case odds_change odds:
                {
                    var args = new OddsChangeEventArgs<ISportEvent>(
                        _pipeline.Messages, odds, route, body, times, Array.Empty<CultureInfo>());
                    return () => _session.RaiseOddsChange(args, CloseBegun);
                }
            case bet_stop stop:
                {
                    var args = new BetStopEventArgs<ISportEvent>(
                        _pipeline.Messages, stop, route, body, times, Array.Empty<CultureInfo>());
                    return () => _session.RaiseBetStop(args, CloseBegun);
                }
            case bet_settlement settlement:
                {
                    var args = new BetSettlementEventArgs<ISportEvent>(
                        _pipeline.Messages, settlement, route, body, times, Array.Empty<CultureInfo>());
                    return () => _session.RaiseBetSettlement(args, CloseBegun);
                }
            case rollback_bet_settlement rollback:
                {
                    var args = new RollbackBetSettlementEventArgs<ISportEvent>(
                        _pipeline.Messages, rollback, route, body, times, Array.Empty<CultureInfo>());
                    return () => _session.RaiseRollbackBetSettlement(args, CloseBegun);
                }
            case bet_cancel cancel:
                {
                    var args = new BetCancelEventArgs<ISportEvent>(
                        _pipeline.Messages, cancel, route, body, times, Array.Empty<CultureInfo>());
                    return () => _session.RaiseBetCancel(args, CloseBegun);
                }
            case rollback_bet_cancel rollback:
                {
                    var args = new RollbackBetCancelEventArgs<ISportEvent>(
                        _pipeline.Messages, rollback, route, body, times, Array.Empty<CultureInfo>());
                    return () => _session.RaiseRollbackBetCancel(args, CloseBegun);
                }
            case fixture_change change:
                {
                    var args = new FixtureChangeEventArgs<ISportEvent>(
                        _pipeline.Messages, change, route, body, times, Array.Empty<CultureInfo>());
                    return () => _session.RaiseFixtureChange(args, CloseBegun);
                }
            default:
                throw new InvalidOperationException("no callback for " + message.GetType().Name);
        }
    }

    private Outcome UnparsableMessage(RoutingKeyInfo route, byte[]? body, RawDelivery delivery)
    {
        Interlocked.Increment(ref _unparsable);
        // [epoch] before a client callback
        if (IsStale(delivery))
        {
            StaleDrop();
            return Outcome.Dropped;
        }

        if (CloseBegun())
        {
            return Outcome.Dropped;
        }

        _admitted = true;
        if (!_session.HasUnparsableMessageReceivedSubscribers)
        {
            return Outcome.Finished;
        }

        _session.RaiseUnparsableMessageReceived(BuildUnparsableArgs(route, body), CloseBegun);
        return Outcome.Finished;
    }

    /// <summary>When the message was made, sent, received and handed to the client, as 0.0.x gave them.</summary>
    private static MessageTimes Timestamp(long created, RawDelivery delivery)
        => new(created, delivery.SentAt, delivery.ReceivedAt.Wall);

    private RawMessageEventArgs BuildRawArgs(RoutingKeyInfo route, byte[] body)
    {
        (MessageType type, string producer, string eventId) = ParseTopic(route.FullRoutingKey);
        return new RawMessageEventArgs(type, _interest, route.FullRoutingKey, producer, eventId, body);
    }

    private static UnparsableMessageEventArgs BuildUnparsableArgs(RoutingKeyInfo route, byte[]? body)
    {
        (MessageType type, string producer, string eventId) = ParseTopic(route.FullRoutingKey);
        return new UnparsableMessageEventArgs(type, producer, eventId, body);
    }

    /// <summary>
    /// What the topic names, as 1.1.39 read it: an unknown type and empty strings for a key of another
    /// shape, whose <see cref="ArgumentException"/> is caught.
    /// </summary>
    private static (MessageType Type, string Producer, string EventId) ParseTopic(string routingKey)
    {
        MessageType type = MessageType.UNKNOWN;
        string producer = string.Empty;
        string eventId = string.Empty;
        try
        {
            type = TopicParsingHelper.GetMessageType(routingKey);
            producer = TopicParsingHelper.GetProducer(routingKey);
            eventId = TopicParsingHelper.GetEventId(routingKey);
        }
        catch (ArgumentException)
        {
        }

        return (type, producer, eventId);
    }

    /// <summary>
    /// Why a delivery has no body, and on which routing key, in one line: the key is the broker's, so it
    /// is quoted short.
    /// </summary>
    private static string NoBody(RawDelivery delivery, MessageBody read, RoutingKeyInfo route, bool oversized)
    {
        string why = oversized
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"a message of {delivery.Size} bytes, over the maximum message size")
            : read.Refusal!;
        return why + ", on " + Quoted.Short(route.FullRoutingKey);
    }

    private static long? RequestId(bool specified, long value) => specified ? value : null;

    // ------------------------------------------------------------------ the failure policy

    private void HandlerFailed(string callback, Exception failure)
    {
        // first thing: an interrupt the client's callback left must not reach the log or the events queue
        Interrupts.Consume(_interruptProbe);
        long failures = Interlocked.Increment(ref _callbackFailures);
        if (Throttle.Due(failures))
        {
            _log.CallbackFailed(callback, failures, failure);
        }
        else
        {
            _log.CallbackFailedDebug(callback, failure);
        }

        _pipeline.Events.CallbackFailed(callback, true, failure, _session);
    }

    private void SdkFailed(string step, Exception failure)
    {
        long failures = Interlocked.Increment(ref _sdkFailures);
        if (Throttle.Due(failures))
        {
            _log.SdkFailed(step, failures, failure);
        }
        else
        {
            _log.SdkFailedDebug(step, failure);
        }

        _pipeline.Events.CallbackFailed(step, false, failure, _session);
    }
}

/// <summary>The session dispatcher's log lines.</summary>
internal sealed partial class SessionDispatcherLog
{
    private readonly ILogger _logger;

    internal SessionDispatcherLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "A message of producer {ProducerId}, which the producer list does not have, is dropped, {Count} so far")]
    internal partial void UnknownProducer(long producerId, long count);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "The client's {Callback} threw; {Count} callbacks of the session have failed so far, it goes on")]
    internal partial void CallbackFailed(string callback, long count, Exception? exception);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "The client's {Callback} threw")]
    internal partial void CallbackFailedDebug(string callback, Exception? exception);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "The {Step} of a message failed; {Count} steps of the session have failed so far, it goes on")]
    internal partial void SdkFailed(string step, long count, Exception? exception);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "The {Step} of a message failed")]
    internal partial void SdkFailedDebug(string step, Exception? exception);
}
