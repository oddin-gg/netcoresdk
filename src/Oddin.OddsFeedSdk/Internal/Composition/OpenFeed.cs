using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Recovery;
using SessionRules = Oddin.OddsFeedSdk.Internal.Session.Sessions;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// What the feed's open adds to it: the broker connection, a dispatcher per session, and the SDK's own
/// alive dispatcher and the recovery actor - neither without recovery. Built without a thread or a
/// connection, then started once; closed once, by the feed or by a start that fails. The events
/// dispatcher it reports to is the feed's and stays when an open fails, with the managers.
///
/// <para>The actor is told of the connection by the transport itself, before the events dispatcher is
/// told, of the alives from the alive dispatcher, of each session's messages from its dispatcher, and
/// of each session's channel from the transport. It starts before the transport opens and asks for
/// nothing before the transport's first up, which comes once every session's queue is bound.</para>
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The token source is cancelled when the feed closes and left to the garbage collector; the registration on the caller's token is disposed when the start ends, whatever its outcome, so a long-lived caller token keeps nothing of the feed.")]
internal sealed class OpenFeed
{
    private const string TransportCategory = "Oddin.OddsFeedSdk.Amqp";
    private const string AlivesCategory = "Oddin.OddsFeedSdk.Alive";
    private const string RecoveryCategory = "Oddin.OddsFeedSdk.Recovery";
    private const string SessionCategory = "Oddin.OddsFeedSdk.Session";

    /// <summary>
    /// The least time the connection gets to close, even when the feed's deadline is used up: Java
    /// gives the broker 200 ms.
    /// </summary>
    private static readonly TimeSpan BrokerCloseFloor = TimeSpan.FromMilliseconds(200);

    private enum State
    {
        New,
        Opening,
        Open,
        Closed,
    }

    private readonly BrokerTransport _transport;
    private readonly IReadOnlyList<SessionDispatcher> _sessions;
    private readonly AliveDispatcher? _alives;
    private readonly RecoveryActor? _actor;
    private readonly IReadOnlyList<ISessionFacts> _facts;
    private readonly IReadOnlyList<IRecoveryEvents> _recoveryEvents;
    private readonly TimeSpan _shutdownTimeout;
    private readonly ConnectionTee _connection;
    private readonly FeedClock _clock;
    private readonly OpenFeedLog _log;
    private readonly string _virtualHost;
    private readonly Lock _lock = new();

    private State _state = State.New;
    private CancellationTokenSource? _openCts;
    private Task<bool>? _closeTask;
    private TaskCompletionSource<bool>? _closeTcs;

    private OpenFeed(
        BrokerTransport transport,
        IReadOnlyList<SessionDispatcher> sessions,
        AliveDispatcher? alives,
        RecoveryActor? actor,
        IReadOnlyList<ISessionFacts> facts,
        IReadOnlyList<IRecoveryEvents> recoveryEvents,
        TimeSpan shutdownTimeout,
        ConnectionTee connection,
        FeedClock clock,
        OpenFeedLog log,
        string virtualHost)
    {
        _transport = transport;
        _sessions = sessions;
        _alives = alives;
        _actor = actor;
        _facts = facts;
        _recoveryEvents = recoveryEvents;
        _shutdownTimeout = shutdownTimeout;
        _connection = connection;
        _clock = clock;
        _log = log;
        _virtualHost = virtualHost;
    }

    /// <summary>A test's hook, run in a start just before the transport opens.</summary>
    internal Action BeforeTransportOpens { get; set; } = () => { };

    /// <summary>A test's hook, run in a start once the transport has opened.</summary>
    internal Action AfterTransportOpens { get; set; } = () => { };

    /// <summary>A test's hook, run in a close after the state changed and before the actor is told the feed is closing.</summary>
    internal Action BeforeActorToldOfClosing { get; set; } = () => { };

    /// <summary>A test's hook, run in a caller that joins a close already under way, before it awaits it.</summary>
    internal Action AfterJoiningClose { get; set; } = () => { };

    /// <summary>The token the open runs on; for a test.</summary>
    internal CancellationToken OpenToken => _openCts?.Token ?? CancellationToken.None;

    /// <summary>Starts a session's dispatcher; a test replaces it to make a start fail.</summary>
    internal Action<SessionDispatcher> StartDispatcher { get; set; } = static dispatcher => dispatcher.Start();

    /// <summary>The recovery actor, null without recovery; for a test.</summary>
    internal RecoveryActor? Actor => _actor;

    /// <summary>The SDK's alive dispatcher, null without recovery; for a test.</summary>
    internal AliveDispatcher? Alives => _alives;

    /// <summary>A dispatcher per session, in the order the sessions were built; for a test.</summary>
    internal IReadOnlyList<SessionDispatcher> Sessions => _sessions;

    /// <summary>The broker connection; for a test.</summary>
    internal BrokerTransport Transport => _transport;

    /// <summary>Each session's facts, as the actor took them; none without recovery.</summary>
    internal IReadOnlyList<ISessionFacts> Facts => _facts;

    /// <summary>Who the transport tells of the connection, in the order it tells them; for a test.</summary>
    internal IReadOnlyList<IConnectionEvents> ToldOfTheConnection => _connection.Told;

    /// <summary>Who the recovery actor tells of its events, in order; empty without recovery; for a test.</summary>
    internal IReadOnlyList<IRecoveryEvents> ToldOfTheRecovery => _recoveryEvents;

    /// <summary>
    /// Builds what the plan says over what the feed built before: the recovery actor and its alive
    /// dispatcher when <paramref name="recovery"/> is true, the connection tee, the transport with each
    /// session's queue added, and a dispatcher per session. Starts nothing. The producers no session
    /// asks for are disabled first, before the actor exists.
    /// </summary>
    /// <param name="core">What the feed built before its open; nothing in it is owned here.</param>
    /// <param name="plan">The sessions, their keys and the producers to disable.</param>
    /// <param name="settings">How to reach the broker, and the port's limits.</param>
    /// <param name="connector">Opens the connections to the broker.</param>
    /// <param name="exchange">The feed's exchange.</param>
    /// <param name="virtualHost">The broker's virtual host.</param>
    /// <param name="feedClosed">Whether the feed's close has begun; read by each session's dispatcher.</param>
    /// <param name="recovery">Whether the feed runs recovery: the recovery actor and its alive dispatcher are built only when true; the sessions are live ones also without it.</param>
    /// <param name="firstBackoff">The first pause of a reconnect or a reopen; a test's.</param>
    /// <param name="maxBackoff">The longest pause of a reconnect or a reopen; a test's.</param>
    /// <param name="resourceBackoff">The pause while the broker is out of resources; a test's.</param>
    /// <param name="refusalWindow">How long refusals must go on before they end the reconnecting; a test's.</param>
    /// <param name="sampleCapacity">The capacity of the recovery actor's samples queue; a test's.</param>
    internal static OpenFeed Build(
        FeedCore core,
        SessionRules.PlanResult plan,
        AmqpSettings settings,
        IBrokerConnector connector,
        string exchange,
        string virtualHost,
        Func<bool> feedClosed,
        bool recovery,
        TimeSpan? firstBackoff = null,
        TimeSpan? maxBackoff = null,
        TimeSpan? resourceBackoff = null,
        TimeSpan? refusalWindow = null,
        int? sampleCapacity = null)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(virtualHost);
        ArgumentNullException.ThrowIfNull(feedClosed);

        // the producers no session asks for are disabled before the actor exists, so it hears of no change
        foreach (long producerId in plan.DisabledProducers)
        {
            core.Producers.SetProducerState(producerId, false);
        }

        var log = new OpenFeedLog(core.LoggerFactory.CreateLogger(OpenFeedLog.Category));

        var pipeline = new Pipeline(
            core.MessageMapper,
            core.MessageCaches,
            core.Producers,
            core.FixtureChanges,
            core.ClockOffsets,
            core.EventsDispatcher,
            core.Clock,
            core.Settings.Options.MaxMessageSize);

        RecoveryActor? actor = null;
        if (recovery)
        {
            actor = new RecoveryActor(
                core.Producers,
                RecoverySettingsFactory.From(core.Settings),
                core.RecoveryRequests,
                core.EventsDispatcher,
                core.Clock,
                core.LoggerFactory.CreateLogger(RecoveryCategory),
                sampleCapacity: sampleCapacity);
        }

        // the actor is told first; each listener takes its event in its own thread, so a client's handler
        // can still read the producer's former state
        IConnectionEvents[] listeners = actor is null
            ? [core.EventsDispatcher]
            : [new ActorConnectionEvents(actor), core.EventsDispatcher];
        var connection = new ConnectionTee(
            listeners,
            core.LoggerFactory.CreateLogger(ConnectionTeeLog.Category));

        var transport = new BrokerTransport(
            settings,
            connector,
            exchange,
            core.Clock,
            connection,
            core.LoggerFactory.CreateLogger(TransportCategory),
            aliveAtReceipt: core.Producers.StateChanges,
            firstBackoff: firstBackoff,
            maxBackoff: maxBackoff,
            resourceBackoff: resourceBackoff,
            refusalWindow: refusalWindow);

        AliveDispatcher? alives = actor is null
            ? null
            : new AliveDispatcher(
                transport.AliveQueue,
                core.Settings.Options.MaxMessageSize,
                core.ClockOffsets,
                actor,
                core.Clock,
                core.LoggerFactory.CreateLogger(AlivesCategory));

        var sessions = new List<SessionDispatcher>();
        var facts = new List<ISessionFacts>();
        foreach (SessionRules.Planned planned in plan.Sessions)
        {
            var channel = new LateChannelEvents();
            BrokerSession session = transport.AddSession(planned.RoutingKeys, channel);
            ISessionFacts? told = null;
            if (actor is not null)
            {
                // the actor makes the session's side from its transport; bound before the transport opens
                told = actor.OpenSession(planned.Info, session);
                channel.Bind(told);
                facts.Add(told);
            }

            sessions.Add(new SessionDispatcher(
                planned.Session,
                session,
                told,
                replay: false,
                feedClosed,
                pipeline,
                core.LoggerFactory.CreateLogger(SessionCategory)));
        }

        return new OpenFeed(
            transport,
            sessions,
            alives,
            actor,
            facts,
            actor is null ? [] : [core.EventsDispatcher],
            core.Settings.ShutdownTimeout,
            connection,
            core.Clock,
            log,
            virtualHost);
    }

    /// <summary>
    /// Starts the alives and the recovery actor, then opens the transport, then starts each session's
    /// dispatcher one by one: no handler runs before the connection opened, but a session's thread may
    /// already deliver before this returns, and the first session may have delivered when a later
    /// thread fails to start. The actor hears of the start before the transport tells it anything. All
    /// or nothing: when any of it fails, or the feed closes meanwhile, everything started is closed
    /// again before this throws. A close that comes while those threads start waits for them and counts
    /// as coming after the open: the start reports success and the close then runs.
    /// </summary>
    /// <exception cref="InvalidOperationException">The feed was started before.</exception>
    /// <exception cref="CommunicationException">
    /// The broker cannot be reached or refuses, or the feed was closed as it opened.
    /// </exception>
    /// <exception cref="OperationCanceledException">The start was cancelled.</exception>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource open;
        Exception? startFailure = null;
        lock (_lock)
        {
            if (_state is State.Opening or State.Open)
            {
                throw new InvalidOperationException("the feed opens once");
            }

            if (_state == State.Closed)
            {
                throw ClosedAsOpened(null);
            }

            _state = State.Opening;
            open = new CancellationTokenSource();
            _openCts = open;
            try
            {
                _alives?.Start();
                // before the transport tells it anything; a loss told before replaces no recovery point
                _actor?.Start();
            }
            catch (Exception exception)
            {
                startFailure = exception;
            }
        }

        // the caller's token cancels the open while it runs; the registration is disposed when the start
        // ends, whatever its outcome, so a caller's token that lives long keeps nothing of this feed
        CancellationTokenRegistration registration = cancellationToken.Register(() => CancelOpen(open));
        try
        {
            if (startFailure is not null)
            {
                // what started before the failure is closed, as for a failed open; the first exception is thrown
                await CloseAfterFailedStartAsync().ConfigureAwait(false);
                ExceptionDispatchInfo.Capture(startFailure).Throw();
            }

            try
            {
                BeforeTransportOpens();
                await _transport.OpenAsync(_virtualHost, open.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                bool closedMeanwhile = IsClosed();
                await CloseAfterFailedStartAsync().ConfigureAwait(false);
                if (closedMeanwhile)
                {
                    throw ClosedAsOpened(exception);
                }

                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                throw;
            }

            AfterTransportOpens();

            Exception? failure = null;
            lock (_lock)
            {
                if (_state == State.Opening)
                {
                    try
                    {
                        foreach (SessionDispatcher dispatcher in _sessions)
                        {
                            StartDispatcher(dispatcher);
                        }

                        _state = State.Open;
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                    }
                }
                else
                {
                    // a close came as the transport opened, and stopped what started: no open to report
                    failure = ClosedAsOpened(null);
                }
            }

            if (failure is not null)
            {
                await CloseAfterFailedStartAsync().ConfigureAwait(false);
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The first half of closing: the recovery actor is told the feed is closing, then the alives and
    /// the sessions are told to stop, and an open under way is cancelled. Returns at once. Closing
    /// again, or racing a start, does nothing more.
    /// </summary>
    /// <returns>Whether this call closed it, rather than an earlier one.</returns>
    internal bool Stop()
    {
        State was;
        CancellationTokenSource? open = null;
        lock (_lock)
        {
            was = _state;
            if (was == State.Closed)
            {
                return false;
            }

            _state = State.Closed;
            if (was == State.Opening)
            {
                open = _openCts;
            }
        }

        if (_actor is not null)
        {
            BeforeActorToldOfClosing();
            // before any session closes: closing them one by one must not move a resume point forward
            _actor.Closing();
        }

        if (was is State.Opening or State.Open)
        {
            _alives?.Stop();
            foreach (SessionDispatcher dispatcher in _sessions)
            {
                dispatcher.Stop();
            }
        }

        if (open is not null)
        {
            CancelOpen(open);
        }

        return true;
    }

    private void CancelOpen(CancellationTokenSource open)
    {
        try
        {
            open.Cancel();
        }
        catch (Exception failure)
        {
            _log.CancelFailed(failure);
        }
    }

    /// <summary>
    /// The second half: waits for the alives, then each session's dispatcher and right after it that
    /// session's closure to the recovery actor, then closes the actor, all within
    /// <paramref name="deadline"/>. The connection closes last, also when a step before it failed,
    /// within what is left of <paramref name="deadline"/>, but never less than 200 ms. A dispatcher
    /// called from a session's own callback is not waited for. A session is closed to the actor only
    /// after its dispatcher has stopped, so the sample of a delivery whose callback was still running
    /// when the close began reaches the actor ahead of the closure, which reads it before the
    /// session's lanes go. When a dispatcher does not stop in time, or is the caller's own, the
    /// session is closed all the same. A step that fails is logged, and the next still runs.
    /// </summary>
    /// <returns>
    /// Whether every thread but <paramref name="caller"/> ended in time and the transport's loop ended; not
    /// that the broker answered the connection's close.
    /// </returns>
    internal async Task<bool> AwaitStopAsync(Deadline deadline, Thread caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        bool stopped = true;
        Exception? failure = null;

        if (_alives is not null)
        {
            try
            {
                stopped &= await _alives.AwaitStop(deadline.Millis, caller).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
                _log.CloseStepFailed("the alive dispatcher", exception);
            }
        }

        for (int i = 0; i < _sessions.Count; i++)
        {
            try
            {
                stopped &= await _sessions[i].AwaitStop(deadline.Millis, caller).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
                _log.CloseStepFailed("a session dispatcher", exception);
            }

            if (i < _facts.Count)
            {
                try
                {
                    // after the dispatcher's last post: the actor reads that sample before the lanes go
                    _facts[i].Closed();
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                    _log.CloseStepFailed("a session's closure", exception);
                }
            }
        }

        if (_actor is not null)
        {
            try
            {
                stopped &= await _actor.Close(deadline.Nanos).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
                _log.CloseStepFailed("the recovery actor", exception);
            }
        }

        try
        {
            TimeSpan remaining = TimeSpan.FromTicks((deadline.Nanos - _clock.MonoNanos()) / 100);
            if (remaining < BrokerCloseFloor)
            {
                remaining = BrokerCloseFloor;
            }

            TransportCloseReport report = await _transport.CloseAsync(remaining).ConfigureAwait(false);
            if (report.NotEnded is { } notEnded)
            {
                _log.ConnectionDidNotEndWhileClosing(notEnded);
            }

            stopped &= report.LoopEnded;
        }
        catch (Exception exception)
        {
            failure ??= exception;
            _log.CloseStepFailed("the transport", exception);
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return stopped;
    }

    /// <summary>
    /// Closes the feed within the shutdown timeout: both halves of the close. The calling thread is
    /// captured before the first await, so a close from a session's own callback does not wait for that
    /// callback's thread. Calls at the same time get the same task; a later call from one of the feed's
    /// own callback threads while the close is under way returns a completed task with false at once,
    /// since waiting for the close there would wait for that thread, which the close waits for. The
    /// result says that the feed's threads and the transport's loop ended, not that the broker answered
    /// the connection's close. A close started from a callback does not count that callback's own thread,
    /// also for a caller that joins it.
    /// </summary>
    internal Task<bool> CloseAsync()
    {
        Thread caller = Thread.CurrentThread;
        Task<bool> task;
        TaskCompletionSource<bool>? start = null;
        bool joined = false;
        lock (_lock)
        {
            if (_closeTcs is null)
            {
                start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _closeTcs = start;
                _closeTask = start.Task;
            }
            else if (!_closeTask!.IsCompleted && IsOwnThread(caller))
            {
                return Task.FromResult(false);
            }
            else
            {
                joined = true;
            }

            task = _closeTask!;
        }

        if (start is not null)
        {
            _ = RunCloseAsync(caller, start);
        }
        else if (joined)
        {
            AfterJoiningClose();
        }

        return task;
    }

    private bool IsOwnThread(Thread caller)
    {
        if (_alives is not null && ReferenceEquals(_alives.Thread, caller))
        {
            return true;
        }

        foreach (SessionDispatcher dispatcher in _sessions)
        {
            if (ReferenceEquals(dispatcher.Thread, caller))
            {
                return true;
            }
        }

        return false;
    }

    private async Task RunCloseAsync(Thread caller, TaskCompletionSource<bool> completion)
    {
        try
        {
            Stop();
            Deadline deadline = Deadline.After(_clock, _shutdownTimeout);
            bool stopped = await AwaitStopAsync(deadline, caller).ConfigureAwait(false);
            completion.TrySetResult(stopped);
        }
        catch (Exception failure)
        {
            completion.TrySetException(failure);
        }
    }

    /// <summary>
    /// Closes it all, within the shutdown timeout: for a start that fails, which keeps nothing of it. It
    /// awaits the same shared close as everybody, so a close already under way is waited for, not raced.
    /// </summary>
    private async Task CloseAfterFailedStartAsync()
    {
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // a failure of the closing does not replace the first exception
            _log.CloseAfterFailedStartFailed(failure);
        }
    }

    private bool IsClosed()
    {
        lock (_lock)
        {
            return _state == State.Closed;
        }
    }

    private static CommunicationException ClosedAsOpened(Exception? cause)
        => new("Failed to open the feed: the feed was closed as it opened", null, cause);
}

/// <summary>The open feed's log lines.</summary>
internal sealed partial class OpenFeedLog
{
    internal const string Category = "Oddin.OddsFeedSdk.OpenFeed";

    private readonly ILogger _logger;

    internal OpenFeedLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The broker connection did not end within its limit while the feed closed: {NotEnded}")]
    internal partial void ConnectionDidNotEndWhileClosing(string notEnded);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Cancelling the open of the feed failed")]
    internal partial void CancelFailed(Exception? exception);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "A step of the feed's close failed ({Step}); the rest of the close goes on")]
    internal partial void CloseStepFailed(string step, Exception? exception);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "Closing the feed after a failed start failed; the start's failure is kept")]
    internal partial void CloseAfterFailedStartFailed(Exception? exception);
}
