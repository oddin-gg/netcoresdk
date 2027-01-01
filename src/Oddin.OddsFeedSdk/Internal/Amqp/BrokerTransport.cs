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
internal sealed class BrokerTransport
{
    private const int AliveCapacity = 1000;
    private const long AliveMaxBytes = 1L << 20;

    /// <summary>One limit for the whole close: the port's teardown limits and the step limit are not added up.</summary>
    private static readonly TimeSpan CloseDeadline = TimeSpan.FromSeconds(15);

    private readonly AmqpSettings _settings;
    private readonly IBrokerConnector _connector;
    private readonly string _exchange;
    private readonly FeedClock _clock;
    private readonly IConnectionEvents _connectionEvents;
    private readonly BrokerTransportLog _log;
    private readonly TokenMask _mask;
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
    private readonly CancellationTokenSource _interruptCts = new();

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
    private IBrokerConnection? _connection;
    private bool _connected;
    private volatile bool _connectionLost;
    private BrokerFailure? _connectionLoss;
    private TransportCloseReport? _closeReport;
    private long _listenerFailures;

    /// <param name="settings">How to reach the broker, and the port's limits.</param>
    /// <param name="connector">Opens the connections to the broker.</param>
    /// <param name="exchange">The feed's exchange, or the replay one.</param>
    /// <param name="clock">The feed's clock, which stamps each delivery as the broker's consumer gets it.</param>
    /// <param name="connectionEvents">Where the connection's state is told.</param>
    /// <param name="logger">Where a listener that throws is logged.</param>
    /// <param name="aliveAtReceipt">What the alive consumer reads at each receipt, before the body is copied.</param>
    internal BrokerTransport(
        AmqpSettings settings,
        IBrokerConnector connector,
        string exchange,
        FeedClock clock,
        IConnectionEvents connectionEvents,
        ILogger? logger = null,
        Func<long>? aliveAtReceipt = null)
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

    /// <summary>Whether the connection is open.</summary>
    internal bool IsConnected => Volatile.Read(ref _connected);

    /// <summary>Whether the close has begun, or the open failed.</summary>
    internal bool IsClosed => _closed;

    /// <summary>The loop's task, for a test to see that it ended.</summary>
#pragma warning disable VSTHRD003 // A test awaits the loop's end; the loop is started by the open, not by the test.
    internal Task? LoopTask => _loopTask;
#pragma warning restore VSTHRD003

    /// <summary>Times a listener threw.</summary>
    internal long ListenerFailures => Interlocked.Read(ref _listenerFailures);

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
    /// its deadline it cuts the connection and returns the report of what did not end. A second call
    /// returns the same task. Called from inside an event listener, on the loop that is running it, it
    /// does not wait for that loop: it returns at once with the close under way.
    /// </summary>
    internal Task<TransportCloseReport> CloseAsync()
    {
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
            _ = CompleteCloseAsync(start);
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
            BrokerLink? old = entry.Current;
            entry.Current = null;
            entry.OpenWanted = true;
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
        CancelCts(_interruptCts);
        Wake();
    }

    private static void CancelCts(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        Task? cancellation;
        try
        {
            cancellation = cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _ = cancellation.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task CompleteCloseAsync(TaskCompletionSource<TransportCloseReport> completion)
    {
        try
        {
            CloseQueuesAndSessions();
            CancelCts(_interruptCts);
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
                    report = await loop.WaitAsync(CloseDeadline, _clock.Wall()).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    CancelAllAcks();
                    IBrokerConnection? connection;
                    lock (_gate)
                    {
                        connection = _connection;
                        Volatile.Write(ref _connected, false);
                    }

                    connection?.Cut();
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
            TellEvent("connecting", _connectionEvents.Connecting);
            if (IsClosed)
                throw ClosedAsOpened();
            token.ThrowIfCancellationRequested();
            if (ConnectionLost)
                throw ConnectionLossException();

            IBrokerConnection connection = await _connector.ConnectAsync(
                virtualHost,
                new ConnectionListener(this),
                token).ConfigureAwait(false);

            SetConnection(connection);
            if (IsClosed)
                throw ClosedAsOpened();
            token.ThrowIfCancellationRequested();
            if (ConnectionLost)
                throw ConnectionLossException();

            await OpenInitialChannelAsync(_alive, token, callerToken).ConfigureAwait(false);
            foreach (ChannelEntry entry in _sessions)
                await OpenInitialChannelAsync(entry, token, callerToken).ConfigureAwait(false);

            if (IsClosed)
                throw ClosedAsOpened();
            if (!TryCommitOpen(callerToken))
                throw IsClosed ? (Exception)ClosedAsOpened() : new OperationCanceledException(callerToken);
            if (!TellEvent("up", _connectionEvents.Up) || IsClosed)
                throw ClosedAsOpened();
            _openTcs?.TrySetResult(null);
            opened = true;
            if (ConnectionLost)
                return await HandleConnectionLossAsync(token).ConfigureAwait(false);
            return await SteadyLoopAsync(token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!opened)
        {
            Exception failure = ClassifyOpenFailure(exception, virtualHost, token, callerToken);
            await CloseAfterFailureAsync(failure).ConfigureAwait(false);
            return _closeReport ?? TransportCloseReport.Ended;
        }
        catch (Exception exception)
        {
            _log.LoopFailed(_mask.Exception(exception));
            if (!_downTold)
                TellDown(_mask.Text(exception.Message));
            await CloseAfterFailureAsync(null).ConfigureAwait(false);
            return _closeReport ?? TransportCloseReport.Ended;
        }
    }

    private async Task CloseAfterFailureAsync(Exception? openFailure)
    {
        lock (_tellGate)
        {
            lock (_gate)
                _closed = true;
        }

        CancelCts(_interruptCts);
        CloseQueuesAndSessions();
        _closeReport = await TeardownAsync().ConfigureAwait(false);
        if (openFailure is not null)
            _openTcs?.TrySetResult(openFailure);
    }

    private async Task OpenInitialChannelAsync(
        ChannelEntry entry,
        CancellationToken token,
        CancellationToken callerToken)
    {
        while (true)
        {
            await CloseRetiredLinksAsync(entry).ConfigureAwait(false);
            if (IsClosed)
                throw ClosedAsOpened();
            token.ThrowIfCancellationRequested();
            if (ConnectionLost)
                throw ConnectionLossException();
            if (IsClosedForGood(entry))
                return;
            long epoch = BeginOpen(entry);
            OpenOutcome outcome = await OpenChannelAsync(entry, epoch, initialOpen: true, token, callerToken)
                .ConfigureAwait(false);
            switch (outcome.Kind)
            {
                case OpenKind.Opened:
                    return;
                case OpenKind.EpochMoved:
                    if (IsClosedForGood(entry))
                        return;
                    continue;
                case OpenKind.Closed:
                    throw ClosedAsOpened();
                case OpenKind.Cancelled:
                    throw new OperationCanceledException(token);
                case OpenKind.ConnectionLost:
                    throw ConnectionLossException();
                case OpenKind.Failed:
                    throw outcome.Error ?? new BrokerException(
                        new BrokerFailure(Failure.Network, 0, "the channel could not be opened", null),
                        timedOut: false,
                        connectionLost: false);
                default:
                    throw new InvalidOperationException("unknown open outcome");
            }
        }
    }

    private static bool IsClosedForGood(ChannelEntry entry)
    {
        lock (entry.Gate)
            return entry.ClosedForGood;
    }

    private static long BeginOpen(ChannelEntry entry)
    {
        lock (entry.Gate)
        {
            if (entry.Epoch == 0)
            {
                entry.Epoch = 1;
                entry.Queue.RemoveEpochsBefore(1);
            }

            entry.OpenWanted = false;
            return entry.Epoch;
        }
    }

    /// <summary>
    /// Opens the channel of one epoch: every step in <see cref="RunOpenStepsAsync"/>, every way it ends
    /// early in <see cref="FinishOpenAsync"/>.
    /// </summary>
    private async Task<OpenOutcome> OpenChannelAsync(
        ChannelEntry entry,
        long epoch,
        bool initialOpen,
        CancellationToken token,
        CancellationToken callerToken)
    {
        IBrokerConnection? connection = CurrentConnection;
        if (connection is null)
            return new OpenOutcome(OpenKind.ConnectionLost);
        var link = new BrokerLink(epoch, entry, _clock, _settings.MaxMessageSize, this);
        Exception? failure = null;
        try
        {
            if (await RunOpenStepsAsync(connection, entry, link, token, callerToken).ConfigureAwait(false))
            {
                // The consume was answered. In the first open a connection lost since then is up, then down.
                OpenKind? since = StopReason(entry, link, token, callerToken)?.Kind;
                if ((since is null || (initialOpen && since == OpenKind.ConnectionLost))
                    && TryCompleteOpen(entry, link, initialOpen))
                    return new OpenOutcome(OpenKind.Opened);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            if (exception is BrokerException { ConnectionLost: true } broker)
                ReportConnectionLost(broker.Failure);
        }

        OpenOutcome? stopped = StopReason(entry, link, token, callerToken);
        // Without a reason and without a failure the link could not be published: its epoch is over.
        OpenOutcome outcome = stopped
            ?? (failure is null
                ? new OpenOutcome(OpenKind.EpochMoved)
                : new OpenOutcome(OpenKind.Failed, failure));
        return await FinishOpenAsync(entry, link, initialOpen, outcome).ConfigureAwait(false);
    }

    /// <summary>
    /// The broker's steps, in order: true once the consume was answered, false when the link is no longer
    /// wanted after an earlier one.
    /// </summary>
    private async Task<bool> RunOpenStepsAsync(
        IBrokerConnection connection,
        ChannelEntry entry,
        BrokerLink link,
        CancellationToken token,
        CancellationToken callerToken)
    {
        bool Stopped() => StopReason(entry, link, token, callerToken) is not null;

        IBrokerChannel channel = await connection.OpenChannelAsync(link, token).ConfigureAwait(false);
        link.SetChannel(channel);
        if (Stopped())
            return false;

        string? orphan;
        lock (entry.Gate)
            orphan = entry.OrphanQueue;
        if (orphan is not null)
        {
            await channel.DeleteQueueAsync(orphan, token).ConfigureAwait(false);
            lock (entry.Gate)
                entry.OrphanQueue = null;
            if (Stopped())
                return false;
        }

        string queue = await channel.DeclareQueueAsync(token).ConfigureAwait(false);
        lock (entry.Gate)
            entry.OrphanQueue = queue;
        if (Stopped())
            return false;

        foreach (string key in entry.Bindings)
        {
            await channel.BindQueueAsync(queue, _exchange, key, token).ConfigureAwait(false);
            if (Stopped())
                return false;
        }

        if (entry.IsSession)
        {
            await channel.QosAsync((ushort)_settings.Prefetch, token).ConfigureAwait(false);
            if (Stopped())
                return false;
        }

        // The link is current before the consume: a delivery may come before the broker's answer to it.
        lock (entry.Gate)
        {
            if (entry.Epoch != link.Epoch || entry.ClosedForGood || !link.TryPublish())
                return false;
            entry.Current = link;
        }

        await channel.ConsumeAsync(queue, autoAck: !entry.IsSession, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Marks the link open and tells it, in one step with the check that no reset and no close replaced it:
    /// false then, and a loss that was told waits for the link that does open.
    /// </summary>
    private bool TryCompleteOpen(ChannelEntry entry, BrokerLink link, bool initialOpen)
    {
        bool tell;
        lock (entry.Gate)
        {
            if (!ReferenceEquals(entry.Current, link))
                return false;
            link.MarkConsumed();
            entry.OrphanQueue = null;
            tell = entry.IsSession && (initialOpen || entry.LossTold);
            entry.LossTold = false;
        }

        if (tell)
            TellEvent("reopened", () => entry.Events!.Reopened(link.Epoch));
        return true;
    }

    /// <summary>
    /// Deletes the queue a session closed for good declared and never consumed: without a consumer the
    /// broker would fill it for as long as the connection lasts. One try, on a channel of its own, which
    /// the loop closes as it does a replaced one; the connection's end is what is left when it fails.
    /// </summary>
    private async Task DeleteOrphanOfClosedAsync(ChannelEntry entry, string orphan, CancellationToken token)
    {
        IBrokerConnection? connection = CurrentConnection;
        if (connection is null)
            return;
        var link = new BrokerLink(Epoch(entry), entry, _clock, _settings.MaxMessageSize, this);
        link.Retire();
        try
        {
            IBrokerChannel channel = await connection.OpenChannelAsync(link, token).ConfigureAwait(false);
            link.SetChannel(channel);
            await channel.DeleteQueueAsync(orphan, token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (exception is BrokerException { ConnectionLost: true } broker)
                ReportConnectionLost(broker.Failure);
        }

        lock (entry.Gate)
            entry.Retired.Add(link);
    }

    /// <summary>Takes a link that did not open away and, while the connection lives, closes its channel.</summary>
    private async Task<OpenOutcome> FinishOpenAsync(
        ChannelEntry entry,
        BrokerLink link,
        bool initialOpen,
        OpenOutcome outcome)
    {
        bool connectionEnds = outcome.Kind is OpenKind.Closed or OpenKind.Cancelled or OpenKind.ConnectionLost;
        lock (entry.Gate)
        {
            if (ReferenceEquals(entry.Current, link))
                entry.Current = null;
            link.Retire();
            if (!entry.Retired.Contains(link))
                entry.Retired.Add(link);
        }

        if (link.WasPublished && link.IsLost && !initialOpen && entry.IsSession && !connectionEnds)
            TellLostIfNeeded(entry, link);
        if (connectionEnds)
            return outcome;

        await link.CloseAsync(_settings.StepLimit, _clock.Wall(), _interruptCts.Token).ConfigureAwait(false);
        if (!_interruptCts.IsCancellationRequested)
        {
            lock (entry.Gate)
                entry.Retired.Remove(link);
        }

        return outcome;
    }

    /// <summary>Why the link is not to be opened on, the widest reason first; null while it is.</summary>
    private OpenOutcome? StopReason(
        ChannelEntry entry,
        BrokerLink link,
        CancellationToken token,
        CancellationToken callerToken)
    {
        if (IsClosed)
            return new OpenOutcome(OpenKind.Closed);
        if (IsCancelled(token, callerToken))
            return new OpenOutcome(OpenKind.Cancelled);
        if (ConnectionLost)
            return new OpenOutcome(OpenKind.ConnectionLost);
        if (IsEpochMoved(entry, link))
            return new OpenOutcome(OpenKind.EpochMoved);
        if (link.IsLost)
            return new OpenOutcome(OpenKind.Failed, LinkLostException(link));
        return null;
    }

    private bool IsCancelled(CancellationToken token, CancellationToken callerToken)
    {
        if (token.IsCancellationRequested)
            return true;
        lock (_gate)
            return !_openCommitted && (callerToken.IsCancellationRequested || _callerCancelled);
    }

    private bool TryCommitOpen(CancellationToken callerToken)
    {
        lock (_gate)
        {
            if (_closed || _callerCancelled || callerToken.IsCancellationRequested)
                return false;
            _openCommitted = true;
            return true;
        }
    }

    private static bool IsEpochMoved(ChannelEntry entry, BrokerLink link)
    {
        lock (entry.Gate)
            return entry.Epoch != link.Epoch || entry.ClosedForGood || link.IsRetired;
    }

    private static BrokerException LinkLostException(BrokerLink link)
    {
        BrokerFailure failure = link.Loss
            ?? new BrokerFailure(Failure.Network, 0, "the channel was lost", null);
        return new BrokerException(failure, timedOut: false, connectionLost: false);
    }

    private async Task<TransportCloseReport> HandleConnectionLossAsync(CancellationToken token)
    {
        if (!IsClosed)
        {
            BrokerFailure? loss = ConnectionLoss;
            string reason = _mask.Text(loss?.Reason ?? "the connection was lost");
            TellDown(reason);
        }

        _closeReport = await TeardownAsync().ConfigureAwait(false);
        await WaitForCloseAsync(token).ConfigureAwait(false);
        return _closeReport;
    }

    private async Task<TransportCloseReport> SteadyLoopAsync(CancellationToken token)
    {
        while (true)
        {
            ClearWake();
            if (IsClosed)
            {
                _closeReport = await TeardownAsync().ConfigureAwait(false);
                return _closeReport;
            }

            if (ConnectionLost)
                return await HandleConnectionLossAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                _closeReport = await TeardownAsync().ConfigureAwait(false);
                return _closeReport;
            }

            bool worked = await DoOneStepAsync(token).ConfigureAwait(false);
            if (!worked)
                await WaitForWakeAsync(token).ConfigureAwait(false);
        }
    }

    private async Task<bool> DoOneStepAsync(CancellationToken token)
    {
        if (await StepEntryAsync(_alive, isSession: false, token).ConfigureAwait(false))
            return true;
        foreach (ChannelEntry entry in _sessions)
        {
            if (IsClosed || ConnectionLost || token.IsCancellationRequested)
                return true;
            if (await StepEntryAsync(entry, isSession: true, token).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    private async Task<bool> StepEntryAsync(ChannelEntry entry, bool isSession, CancellationToken token)
    {
        BrokerLink? lost = null;
        lock (entry.Gate)
        {
            if (entry.Current is { IsLost: true } current)
                lost = current;
        }

        if (lost is not null)
        {
            bool moved = false;
            lock (entry.Gate)
            {
                if (ReferenceEquals(entry.Current, lost))
                {
                    entry.Current = null;
                    lost.Retire();
                    entry.Retired.Add(lost);
                    moved = true;
                }
            }

            if (moved && isSession && !ConnectionLost && !IsClosed)
                TellLostIfNeeded(entry, lost);
            return true;
        }

        bool retiredNow = false;
        long? epoch = null;
        string? orphan = null;
        lock (entry.Gate)
        {
            if (entry.Retired.Count > 0)
            {
                retiredNow = true;
            }
            else if (entry.OpenWanted && entry.Current is null && !entry.ClosedForGood && entry.Epoch > 0)
            {
                epoch = entry.Epoch;
                entry.OpenWanted = false;
            }
            else if (entry.ClosedForGood && entry.OrphanQueue is not null)
            {
                orphan = entry.OrphanQueue;
                entry.OrphanQueue = null;
            }
        }

        if (retiredNow)
        {
            await CloseOneRetiredAsync(entry, isSession).ConfigureAwait(false);
            return true;
        }

        if (orphan is not null)
        {
            if (!IsClosed && !ConnectionLost && !token.IsCancellationRequested)
                await DeleteOrphanOfClosedAsync(entry, orphan, token).ConfigureAwait(false);
            return true;
        }

        if (epoch is not null)
        {
            if (IsClosed || ConnectionLost || token.IsCancellationRequested)
                return true;
            await OpenChannelAsync(entry, epoch.Value, initialOpen: false, token, CancellationToken.None)
                .ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private async Task CloseOneRetiredAsync(ChannelEntry entry, bool isSession)
    {
        BrokerLink? link;
        lock (entry.Gate)
            link = entry.Retired.Count > 0 ? entry.Retired[0] : null;
        if (link is null)
            return;
        if (isSession && link.IsLost && !link.LossTold && !ConnectionLost && !IsClosed)
            TellLostIfNeeded(entry, link);
        await link.CloseAsync(_settings.StepLimit, _clock.Wall(), _interruptCts.Token).ConfigureAwait(false);
        if (_interruptCts.IsCancellationRequested)
            return;
        lock (entry.Gate)
            entry.Retired.Remove(link);
    }

    private async Task CloseRetiredLinksAsync(ChannelEntry entry)
    {
        while (true)
        {
            BrokerLink? link;
            lock (entry.Gate)
                link = entry.Retired.Count > 0 ? entry.Retired[0] : null;
            if (link is null)
                return;
            if (IsClosed || ConnectionLost)
                return;
            await link.CloseAsync(_settings.StepLimit, _clock.Wall(), _interruptCts.Token).ConfigureAwait(false);
            if (_interruptCts.IsCancellationRequested)
                return;
            lock (entry.Gate)
                entry.Retired.Remove(link);
        }
    }

    private void TellLostIfNeeded(ChannelEntry entry, BrokerLink link)
    {
        if (link.LossTold || IsClosed || ConnectionLost)
            return;
        lock (entry.Gate)
        {
            if (entry.ClosedForGood)
                return;
            entry.LossTold = true;
        }

        link.LossTold = true;
        if (entry.Events is not null)
            TellEvent("lost", () => entry.Events.Lost(link.Epoch));
    }

    private async Task<TransportCloseReport> TeardownAsync()
    {
        var links = new List<BrokerLink>();
        RetireLinks(_alive, links);
        foreach (ChannelEntry entry in _sessions)
            RetireLinks(entry, links);

        TimeProvider time = _clock.Wall();
        long started = time.GetTimestamp();
        foreach (BrokerLink link in links)
        {
            TimeSpan remaining = _settings.CloseGrace - time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                break;
            await link.WaitForAcksAsync(remaining, time).ConfigureAwait(false);
        }

        foreach (BrokerLink link in links)
            link.CancelAcks();

        IBrokerConnection? connection;
        lock (_gate)
        {
            connection = _connection;
            Volatile.Write(ref _connected, false);
        }

        if (connection is null)
        {
            ClearRetired();
            return TransportCloseReport.Ended;
        }

        CloseReport report = await connection.CloseAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (ReferenceEquals(_connection, connection))
                _connection = null;
        }

        ClearRetired();
        return new TransportCloseReport(LoopEnded: true, CloseEnded: report.CloseEnded, DisposeEnded: report.DisposeEnded);
    }

    private static void RetireLinks(ChannelEntry entry, List<BrokerLink> links)
    {
        lock (entry.Gate)
        {
            if (entry.Current is { } current)
            {
                entry.Current = null;
                current.Retire();
                if (!entry.Retired.Contains(current))
                    entry.Retired.Add(current);
            }

            foreach (BrokerLink link in entry.Retired)
            {
                link.Retire();
                if (!links.Contains(link))
                    links.Add(link);
            }

            entry.OpenWanted = false;
        }
    }

    private void ClearRetired()
    {
        lock (_alive.Gate)
            _alive.Retired.Clear();
        foreach (ChannelEntry entry in _sessions)
        {
            lock (entry.Gate)
                entry.Retired.Clear();
        }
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

    private BrokerException ConnectionLossException()
    {
        BrokerFailure failure = ConnectionLoss
            ?? new BrokerFailure(Failure.Network, 0, "the connection was lost", null);
        return new BrokerException(failure, timedOut: false, connectionLost: true);
    }

    /// <summary>
    /// Notes the connection's loss, the first reason kept: from its own listener, or from a channel, a step or
    /// an acknowledgement that found the connection gone before the library reported it.
    /// </summary>
    internal void ReportConnectionLost(BrokerFailure failure)
    {
        lock (_gate)
        {
            if (_connectionLost)
                return;
            _connectionLoss = failure;
            _connectionLost = true;
            Volatile.Write(ref _connected, false);
        }

        CancelCts(_interruptCts);
        Wake();
    }

    private bool ConnectionLost => _connectionLost;

    private BrokerFailure? ConnectionLoss
    {
        get
        {
            lock (_gate)
                return _connectionLoss;
        }
    }

    private IBrokerConnection? CurrentConnection
    {
        get
        {
            lock (_gate)
                return _connection;
        }
    }

    private void SetConnection(IBrokerConnection connection)
    {
        lock (_gate)
        {
            _connection = connection;
            Volatile.Write(ref _connected, !_closed && !_connectionLost);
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

    private sealed class ConnectionListener : IConnectionListener
    {
        private readonly BrokerTransport _owner;

        internal ConnectionListener(BrokerTransport owner) => _owner = owner;

        public void Lost(BrokerFailure failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            _owner.ReportConnectionLost(failure);
        }
    }
}
