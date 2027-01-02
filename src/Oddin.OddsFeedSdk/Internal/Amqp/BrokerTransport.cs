using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// The feed's one connection to its broker: the SDK's own alive channel, a channel per session, and the
/// one loop that opens and closes them and tells events. Others change small state under a short lock
/// and wake the loop by one flag.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The token source is cancelled when the transport ends and left to the garbage collector.")]
internal sealed partial class BrokerTransport
{
    private const int AliveCapacity = 1000;
    private const long AliveMaxBytes = 1L << 20;

    /// <summary>How many refusals at least, over the refusal window, end the reconnecting.</summary>
    private const int RefusalsEnough = 3;

    private static readonly TimeSpan RefusalWindow = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ResourceBackoff = TimeSpan.FromMinutes(1);

    /// <summary>How often a failed reopen is logged at warning: the first, then at most once in this long.</summary>
    private static readonly TimeSpan ReopenFailureInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// One limit for the whole close: the port's teardown limits and the step limit are not added up.
    /// It is the longest the close waits for the loop; a caller's smaller limit ends the wait sooner.
    /// </summary>
    private static readonly TimeSpan CloseDeadline = TimeSpan.FromSeconds(15);

    private readonly AmqpSettings _settings;
    private readonly IBrokerConnector _connector;
    private readonly string _exchange;
    private readonly FeedClock _clock;
    private readonly IConnectionEvents _connectionEvents;
    private readonly BrokerTransportLog _log;
    private readonly TokenMask _mask;
    private readonly Func<double> _random;
    private readonly TimeSpan _firstBackoff;
    private readonly TimeSpan _maxBackoff;
    private readonly TimeSpan _resourceBackoff;
    private readonly Refusals _refusals;
    private readonly Throttle _reopenFailures = new();
    private readonly ChannelEntry _alive;
    private readonly List<ChannelEntry> _sessions = [];
    private readonly object _gate = new();
    private readonly object _tellGate = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });
    private volatile bool _closed;
    private bool _openStarted;
    private bool _openCommitted;
    private bool _callerCancelled;
    private int _listenerThreadId;
    private bool _downTold;
    private TaskCompletionSource<Exception?>? _openTcs;
    private CancellationTokenSource? _loopCts;
    private volatile Task<TransportCloseReport>? _loopTask;
    private TaskCompletionSource<TransportCloseReport>? _closeTcs;
    private Task<TransportCloseReport>? _closeTask;
    private ConnectionState? _state;
    private TransportCloseReport _closeReport = TransportCloseReport.Ended;
    private long _listenerFailures;
    private long _reconnects;
    private volatile bool _hasFailed;

    /// <param name="settings">How to reach the broker, and the port's limits.</param>
    /// <param name="connector">Opens the connections to the broker.</param>
    /// <param name="exchange">The feed's exchange, or the replay one.</param>
    /// <param name="clock">The feed's clock, which stamps each delivery as the broker's consumer gets it.</param>
    /// <param name="connectionEvents">Where the connection's state is told.</param>
    /// <param name="logger">Where a listener that throws is logged.</param>
    /// <param name="aliveAtReceipt">What the alive consumer reads at each receipt, before the body is copied.</param>
    /// <param name="random">A source of [0, 1) for the backoff's factor; a test's.</param>
    /// <param name="firstBackoff">The first pause of a reconnect or a reopen; a test's.</param>
    /// <param name="maxBackoff">The longest pause of a reconnect or a reopen; a test's.</param>
    /// <param name="resourceBackoff">The pause while the broker is out of resources; a test's.</param>
    /// <param name="refusalWindow">How long refusals must go on before they end the reconnecting; a test's.</param>
    internal BrokerTransport(
        AmqpSettings settings,
        IBrokerConnector connector,
        string exchange,
        FeedClock clock,
        IConnectionEvents connectionEvents,
        ILogger? logger = null,
        Func<long>? aliveAtReceipt = null,
        Func<double>? random = null,
        TimeSpan? firstBackoff = null,
        TimeSpan? maxBackoff = null,
        TimeSpan? resourceBackoff = null,
        TimeSpan? refusalWindow = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(connectionEvents);
        _settings = settings;
        _connector = connector;
        _exchange = exchange;
        _clock = clock;
        _connectionEvents = connectionEvents;
        _log = new BrokerTransportLog(logger ?? NullLogger.Instance);
        _mask = new TokenMask(settings.AccessToken);
        _random = random ?? Random.Shared.NextDouble;
        _firstBackoff = firstBackoff ?? FirstBackoff;
        _maxBackoff = maxBackoff ?? MaxBackoff;
        _resourceBackoff = resourceBackoff ?? ResourceBackoff;
        _refusals = new Refusals(RefusalsEnough, refusalWindow ?? RefusalWindow, () => _clock.MonoNanos());
        _alive = new ChannelEntry(
            [RoutingKeys.Alive],
            new SessionQueue(AliveCapacity, AliveMaxBytes, breaks: false),
            isSession: false,
            events: null,
            queued: null,
            atReceipt: aliveAtReceipt);
    }

    /// <summary>The SDK's alive queue: 1000 alives and 1 MiB; no room drops and counts.</summary>
    internal SessionQueue AliveQueue => _alive.Queue;

    /// <summary>Times the alive at-receipt function threw.</summary>
    internal long AliveHandlerFailures => Interlocked.Read(ref _alive.HandlerFailures);

    /// <summary>Whether the alive channel is open and consumed.</summary>
    internal bool AliveOpen => IsOpen(_alive);

    /// <summary>Whether the connection is open and no close has begun.</summary>
    internal bool IsConnected
    {
        get
        {
            ConnectionState? state = Volatile.Read(ref _state);
            return state is not null && state.IsConnected && !_closed;
        }
    }

    /// <summary>Whether the close has begun, or the open failed.</summary>
    internal bool IsClosed => _closed;

    /// <summary>The loop's task, for a test to see that it ended.</summary>
#pragma warning disable VSTHRD003 // A test awaits the loop's end; the loop is started by the open, not by the test.
    internal Task? LoopTask => _loopTask;
#pragma warning restore VSTHRD003

    /// <summary>Times a listener threw.</summary>
    internal long ListenerFailures => Interlocked.Read(ref _listenerFailures);

    /// <summary>Connections made again after a loss, each told up.</summary>
    internal long Reconnects => Interlocked.Read(ref _reconnects);

    /// <summary>Whether reconnecting gave up for good, after refusals that went on for a minute.</summary>
    internal bool HasFailed => _hasFailed;

    /// <summary>
    /// The channels that could not be opened again on the live connection: how many reopens failed in
    /// all, and each channel whose latest reopens failed in a row. A streak ends with the channel's next
    /// open, with the connection's loss - a lost connection is the connection's to tell - and with the
    /// close of its session or of the transport.
    /// </summary>
    internal ChannelRefusalReport ChannelRefusals()
    {
        long total = 0;
        var streaks = new List<ChannelRefusalReport.Streak>();
        ConnectionState? live = IsConnected ? CurrentState : null;
        foreach (ChannelEntry entry in AllEntries())
        {
            lock (entry.Gate)
            {
                total += entry.Refusals;
                if (live is not null && !entry.ClosedForGood && entry.StreakCount > 0
                    && ReferenceEquals(entry.StreakOn, live))
                {
                    long now = _clock.MonoMillis();
                    streaks.Add(new ChannelRefusalReport.Streak(
                        entry.IsSession ? "a session's channel" : "the alive channel",
                        (int)entry.StreakCount,
                        TimeSpan.FromMilliseconds(now - entry.StreakSinceMono),
                        entry.StreakLast ?? string.Empty));
                }
            }
        }

        return new ChannelRefusalReport(total, streaks);
    }

    /// <summary>
    /// Adds a session's channel, before the transport opens only. <paramref name="queued"/> is told each
    /// delivery's routing key once the session's queue has taken it, on the consumer thread: it must not
    /// wait, and what it throws is counted, not thrown on.
    /// </summary>
    internal BrokerSession AddSession(
        IReadOnlyList<string> bindings,
        ISessionChannelEvents events,
        Action<string>? queued = null)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(events);
        lock (_gate)
        {
            if (_openStarted || _closed)
                throw new InvalidOperationException("sessions are added before the transport opens");
            var entry = new ChannelEntry(
                [.. bindings],
                new SessionQueue(_settings.Prefetch),
                isSession: true,
                events: events,
                queued: queued,
                atReceipt: null);
            _sessions.Add(entry);
            return new BrokerSession(this, entry);
        }
    }

    /// <summary>
    /// Connects and opens the alive channel and every session's channel, once. All or nothing: a refused
    /// step, a loss, a close or a cancelled token tears everything down, closes the queues and throws.
    /// </summary>
    internal async Task OpenAsync(string virtualHost, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(virtualHost);
        TaskCompletionSource<Exception?> openTcs;
        lock (_gate)
        {
            if (_openStarted || _closed)
                throw new InvalidOperationException("the transport opens once");
            _openStarted = true;
            openTcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _openTcs = openTcs;
            var loopCts = new CancellationTokenSource();
            _loopCts = loopCts;
            CancellationToken loopToken = loopCts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(virtualHost, cancellationToken, loopToken));
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state =>
            {
                var transport = (BrokerTransport)state!;
                transport.CancelOpen();
            },
            this);
        Exception? failure = await openTcs.Task.ConfigureAwait(false);
        if (failure is not null)
        {
            if (failure is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);
            throw failure;
        }
    }

    /// <summary>
    /// Sets the transport closed, closes the queues, cancels the loop's token and waits for the loop; at
    /// its deadline it cuts the connection and returns the report of what did not end, the library's close
    /// and dispose not known then. The wait is <see cref="CloseDeadline"/>, or <paramref name="limit"/>
    /// when that is smaller. The first call sets the limit; a second call returns the same task. Called
    /// from inside an event listener, on the loop that is running it, it does not wait for that loop: it
    /// returns at once with the close under way.
    /// </summary>
    internal Task<TransportCloseReport> CloseAsync(TimeSpan? limit = null)
    {
        TimeSpan wait = limit is { } given && given < CloseDeadline ? given : CloseDeadline;
        bool inListener = Volatile.Read(ref _listenerThreadId) == Environment.CurrentManagedThreadId;
        TaskCompletionSource<TransportCloseReport>? start = null;
        Task<TransportCloseReport> task;
        lock (_tellGate)
        {
            lock (_gate)
            {
                if (_closeTcs is null)
                {
                    _closed = true;
                    start = new TaskCompletionSource<TransportCloseReport>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _closeTcs = start;
                    _closeTask = start.Task;
                }

                task = _closeTask!;
            }
        }

        if (start is not null)
            _ = CompleteCloseAsync(start, wait);
        return inListener ? Task.FromResult(TransportCloseReport.UnderWay) : task;
    }

    /// <summary>Replaces the session's channel: retires the link, moves the epoch, empties the old deliveries.</summary>
    internal void Reset(ChannelEntry entry)
    {
        lock (entry.Gate)
        {
            if (entry.ClosedForGood || IsClosed)
                return;
            long next = entry.Epoch + 1;
            entry.Queue.RemoveEpochsBefore(next);
            entry.Epoch = next;
            entry.EpochMovedByReset = true;
            entry.EpochUsed = false;
            BrokerLink? old = entry.Current;
            entry.Current = null;
            entry.OpenWanted = true;
            entry.DueAtMono = 0;
            if (old is not null)
            {
                old.Retire();
                if (!entry.Retired.Contains(old))
                    entry.Retired.Add(old);
            }
        }

        Wake();
    }

    internal static bool IsOpen(ChannelEntry entry)
    {
        lock (entry.Gate)
        {
            if (entry.ClosedForGood)
                return false;
            BrokerLink? link = entry.Current;
            return link is not null && link.IsConsumed && !link.IsLost && !link.IsRetired;
        }
    }

    internal static long Epoch(ChannelEntry entry)
    {
        lock (entry.Gate)
            return entry.Epoch;
    }

    internal static async Task AckAsync(ChannelEntry entry, RawDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        BrokerLink? link = delivery.Link;
        if (link is null || !ReferenceEquals(link.Entry, entry) || !link.TryBeginAck(delivery.Epoch))
        {
            Interlocked.Increment(ref entry.SkippedAcks);
            return;
        }

        Exception? failure = null;
        try
        {
            await link.SendAckAsync(delivery.DeliveryTag).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            link.EndAck();
        }

        if (failure is not null)
        {
            Interlocked.Increment(ref entry.SkippedAcks);
            link.AckFailed(failure);
        }
    }

    /// <summary>
    /// Closes one session's channel for good: a reset after this opens nothing. It does not wait for the loop: an
    /// event of this session that the loop is about to tell or is telling still comes.
    /// </summary>
    internal void CloseSession(ChannelEntry entry)
    {
        CloseEntry(entry);
        Wake();
    }

    internal void Wake()
    {
        _ = _wake.Writer.TryWrite(true);
    }

    private void CancelOpen()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_openCommitted || _closed)
                return;
            _callerCancelled = true;
            cts = _loopCts;
        }

        CancelCts(cts);
        ConnectionState.Cancel(CurrentState?.InterruptCts);
        Wake();
    }

    private static void CancelCts(CancellationTokenSource? cts) => ConnectionState.Cancel(cts);

    private async Task CompleteCloseAsync(TaskCompletionSource<TransportCloseReport> completion, TimeSpan wait)
    {
        try
        {
            CloseQueuesAndSessions();
            ConnectionState.Cancel(CurrentState?.InterruptCts);
            CancellationTokenSource? cts;
            lock (_gate)
                cts = _loopCts;
            CancelCts(cts);
            Wake();
            Task<TransportCloseReport>? loop = _loopTask;
            TransportCloseReport report;
            if (loop is null)
            {
                report = TransportCloseReport.Ended;
            }
            else
            {
                try
                {
                    report = await loop.WaitAsync(wait, _clock.Wall()).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    CancelAllAcks();
                    CurrentState?.Connection?.Cut();
                    report = TransportCloseReport.UnderWay;
                }
                catch (Exception)
                {
                    report = new TransportCloseReport(LoopEnded: true, CloseEnded: false, DisposeEnded: false);
                }
            }

            completion.TrySetResult(report);
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private void CloseQueuesAndSessions()
    {
        CloseEntry(_alive);
        foreach (ChannelEntry entry in _sessions)
            CloseEntry(entry);
    }

    private static void CloseEntry(ChannelEntry entry)
    {
        lock (entry.Gate)
        {
            entry.ClosedForGood = true;
            BrokerLink? old = entry.Current;
            entry.Current = null;
            if (old is not null)
            {
                old.Retire();
                if (!entry.Retired.Contains(old))
                    entry.Retired.Add(old);
            }

            entry.Queue.Close();
        }
    }

    private void CancelAllAcks()
    {
        var links = new List<BrokerLink>();
        lock (_alive.Gate)
        {
            if (_alive.Current is { } aliveCurrent)
                links.Add(aliveCurrent);
            links.AddRange(_alive.Retired);
        }

        foreach (ChannelEntry entry in _sessions)
        {
            lock (entry.Gate)
            {
                if (entry.Current is { } current)
                    links.Add(current);
                links.AddRange(entry.Retired);
            }
        }

        foreach (BrokerLink link in links)
            link.CancelAcks();
    }

    private async Task<TransportCloseReport> RunLoopAsync(
        string virtualHost,
        CancellationToken callerToken,
        CancellationToken token)
    {
        bool opened = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (IsClosed)
                throw ClosedAsOpened();
            callerToken.ThrowIfCancellationRequested();
            TellEvent("connecting", _connectionEvents.Connecting);
            if (IsClosed)
                throw ClosedAsOpened();
            token.ThrowIfCancellationRequested();

            ConnectionState state = NewState();
            IBrokerConnection connection = await _connector.ConnectAsync(
                virtualHost,
                state.Listener,
                token).ConfigureAwait(false);

            state.SetConnection(connection);
            if (IsClosed)
                throw ClosedAsOpened();
            token.ThrowIfCancellationRequested();
            if (state.Lost)
                throw ConnectionLossException(state);

            await OpenInitialChannelAsync(_alive, state, token, callerToken).ConfigureAwait(false);
            foreach (ChannelEntry entry in _sessions)
                await OpenInitialChannelAsync(entry, state, token, callerToken).ConfigureAwait(false);

            if (IsClosed)
                throw ClosedAsOpened();
            if (!TryCommitOpen(callerToken))
                throw IsClosed ? (Exception)ClosedAsOpened() : new OperationCanceledException(callerToken);
            if (!TellEvent("up", _connectionEvents.Up) || IsClosed)
                throw ClosedAsOpened();
            _openTcs?.TrySetResult(null);
            opened = true;
            await SteadyLoopAsync(state, virtualHost, token).ConfigureAwait(false);
            await TeardownAsync(CurrentState, reconnecting: false).ConfigureAwait(false);
            return _closeReport;
        }
        catch (Exception exception) when (!opened)
        {
            Exception failure = ClassifyOpenFailure(exception, virtualHost, token, callerToken);
            await CloseAfterFailureAsync(failure).ConfigureAwait(false);
            return _closeReport;
        }
        catch (Exception exception)
        {
            _log.LoopFailed(_mask.Exception(exception));
            if (!_downTold)
                TellDown(_mask.Text(exception.Message));
            await CloseAfterFailureAsync(null).ConfigureAwait(false);
            return _closeReport;
        }
    }

    private async Task CloseAfterFailureAsync(Exception? openFailure)
    {
        lock (_tellGate)
        {
            lock (_gate)
                _closed = true;
        }

        ConnectionState? state = CurrentState;
        ConnectionState.Cancel(state?.InterruptCts);
        CloseQueuesAndSessions();
        await TeardownAsync(state, reconnecting: false).ConfigureAwait(false);
        if (openFailure is not null)
            _openTcs?.TrySetResult(openFailure);
    }

    private bool TellEvent(string name, Action tell)
    {
        Exception? failure = null;
        bool told;
        lock (_tellGate)
        {
            lock (_gate)
            {
                if (_closed)
                    return false;
            }

            int previous = Volatile.Read(ref _listenerThreadId);
            Volatile.Write(ref _listenerThreadId, Environment.CurrentManagedThreadId);
            try
            {
                tell();
                told = true;
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref _listenerFailures);
                failure = exception;
                told = true;
            }
            finally
            {
                Volatile.Write(ref _listenerThreadId, previous);
            }
        }

        if (failure is not null)
            _log.ListenerThrew(name, _mask.Exception(failure));
        return told;
    }

    private void TellDown(string reason)
    {
        if (_downTold)
            return;
        if (TellEvent("down", () => _connectionEvents.Down(reason)))
            _downTold = true;
    }

    private Exception ClassifyOpenFailure(
        Exception exception,
        string virtualHost,
        CancellationToken token,
        CancellationToken callerToken)
    {
        if (IsClosed)
            return ClosedAsOpened();
        if (exception is OperationCanceledException && IsCancelled(token, callerToken))
            return new OperationCanceledException(token.IsCancellationRequested ? token : callerToken);
        BrokerFailure failure = exception is BrokerException broker
            ? broker.Failure
            : Failures.FromException(exception, _mask);
        string reason = ReasonFor(failure, virtualHost);
        string message = _mask.Text(
            "Failed to open the feed: the broker "
            + _settings.Host + ":" + _settings.Port.ToString(CultureInfo.InvariantCulture) + " " + reason);
        return new CommunicationException(message, null, _mask.Exception(exception));
    }

    private static string ReasonFor(BrokerFailure failure, string virtualHost)
    {
        if (IsCertificateFailure(failure))
            return "could not be trusted: " + failure.Reason;
        return failure.Kind switch
        {
            Failure.Refused => "refused the login or the virtual host " + virtualHost + ": " + failure.Reason,
            Failure.Resources => "is out of resources: " + failure.Reason,
            _ => "could not be reached: " + failure.Reason,
        };
    }

    private static bool IsCertificateFailure(BrokerFailure failure)
    {
        if (failure.Reason.Contains("certificate", StringComparison.OrdinalIgnoreCase))
            return true;
        for (Exception? cause = failure.Exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException or CryptographicException)
                return true;
        }

        return false;
    }

    private CommunicationException ClosedAsOpened()
    {
        string message = _mask.Text("Failed to open the feed: the feed was closed as it opened");
        return new CommunicationException(message, null, new IOException(_mask.Text("closed while opening")));
    }

    private static BrokerException ConnectionLossException(ConnectionState state)
    {
        BrokerFailure failure = state.Loss
            ?? new BrokerFailure(Failure.Network, 0, "the connection was lost", null);
        return new BrokerException(failure, timedOut: false, connectionLost: true);
    }

    private ConnectionState? CurrentState => Volatile.Read(ref _state);

    private IEnumerable<ChannelEntry> AllEntries()
    {
        yield return _alive;
        foreach (ChannelEntry entry in _sessions)
            yield return entry;
    }

    private ConnectionState NewState()
    {
        var state = new ConnectionState(Wake);
        Volatile.Write(ref _state, state);
        return state;
    }

    private void ClearWake()
    {
        while (_wake.Reader.TryRead(out _))
        {
        }
    }

    private async Task WaitForWakeAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return;
        try
        {
            await _wake.Reader.WaitToReadAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task WaitForCloseAsync(CancellationToken token)
    {
        while (!_closed && !token.IsCancellationRequested)
        {
            try
            {
                if (!await _wake.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                    return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            ClearWake();
        }
    }

    private enum OpenKind
    {
        Opened,
        EpochMoved,
        Closed,
        Cancelled,
        ConnectionLost,
        Failed,
    }

    private readonly record struct OpenOutcome(OpenKind Kind, Exception? Error = null);

    /// <summary>
    /// What the channels' failed reopens came to.
    /// </summary>
    /// <param name="Total">Reopens that failed since the transport was built.</param>
    /// <param name="Streaks">The channels whose latest reopens failed in a row, and are not open again.</param>
    internal sealed record ChannelRefusalReport(long Total, IReadOnlyList<ChannelRefusalReport.Streak> Streaks)
    {
        /// <summary>One channel's failed reopens in a row.</summary>
        /// <param name="Channel">Which channel: a session's or the alive one.</param>
        /// <param name="Count">How many failed since it was last open.</param>
        /// <param name="Lasted">How long since the first.</param>
        /// <param name="Failure">The last one's class and text, with the access token taken out.</param>
        internal sealed record Streak(string Channel, int Count, TimeSpan Lasted, string Failure);
    }
}
