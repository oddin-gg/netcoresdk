using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Amqp;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

internal enum StepOutcome
{
    Pass,
    Fail,
    ApplyThenFail,
    AnswerWithoutApply,
    Hold,
}

internal enum Loss
{
    None,
    Channel,
    Consumer,
    Connection,
}

/// <summary>What one step of the fake broker does.</summary>
internal sealed class StepScript
{
    internal StepOutcome Outcome { get; init; } = StepOutcome.Pass;

    internal bool HonorCancellation { get; init; } = true;

    internal BrokerException? Error { get; init; }

    internal BrokerException? ErrorAfterHold { get; init; }

    internal bool? CloseEnded { get; init; }

    internal bool? DisposeEnded { get; init; }

    internal Loss LossAfter { get; init; } = Loss.None;

    internal Failure LossKind { get; init; } = Failure.Network;

    internal int LossCode { get; init; }

    internal static StepScript Pass => new();

    internal static StepScript Fail(BrokerException? error = null) =>
        new() { Outcome = StepOutcome.Fail, Error = error };

    internal static StepScript ApplyThenFail(BrokerException? error = null) =>
        new() { Outcome = StepOutcome.ApplyThenFail, Error = error };

    internal static StepScript AnswerWithoutApply => new() { Outcome = StepOutcome.AnswerWithoutApply };

    internal static StepScript Hold(bool honorCancellation = true) =>
        new() { Outcome = StepOutcome.Hold, HonorCancellation = honorCancellation };

    internal static StepScript HoldThenFail(BrokerException? error = null, bool honorCancellation = true) =>
        new()
        {
            Outcome = StepOutcome.Hold,
            HonorCancellation = honorCancellation,
            ErrorAfterHold = error ?? FakeBroker.DefaultError(),
        };

    internal static StepScript HoldThenFailWithoutCancellation(BrokerException? error = null) =>
        HoldThenFail(error, honorCancellation: false);

    internal static StepScript Report(bool closeEnded, bool disposeEnded) =>
        new() { CloseEnded = closeEnded, DisposeEnded = disposeEnded };

    internal static StepScript HoldThenReport(bool closeEnded, bool disposeEnded) =>
        new()
        {
            Outcome = StepOutcome.Hold,
            CloseEnded = closeEnded,
            DisposeEnded = disposeEnded,
        };

    internal static StepScript Never() => Hold(honorCancellation: false);

    internal StepScript Then(Loss loss, Failure kind = Failure.Network, int code = 0) =>
        new()
        {
            Outcome = Outcome,
            HonorCancellation = HonorCancellation,
            Error = Error,
            ErrorAfterHold = ErrorAfterHold,
            CloseEnded = CloseEnded,
            DisposeEnded = DisposeEnded,
            LossAfter = loss,
            LossKind = kind,
            LossCode = code,
        };
}

internal sealed record FakeStep(string Name, int? Connection, int? Channel, string? Detail);

/// <summary>Marks a step completed when its method returns or throws.</summary>
internal readonly struct StepScope : IDisposable
{
    private readonly FakeBroker _broker;
    private readonly string _step;

    internal StepScope(FakeBroker broker, string step)
    {
        _broker = broker;
        _step = step;
    }

    public void Dispose() => _broker.StepCompleted(_step);
}

/// <summary>
/// An implementation of the broker port scripted per step: fail, apply and then fail, answer without
/// applying, hold until released, lose the channel, the consumer or the connection. It records every step
/// with its connection and channel in order, and counts the connections and channels open at once.
/// </summary>
internal sealed class FakeBroker : IBrokerConnector
{
    internal const string ConnectStep = "connect";
    internal const string OpenChannelStep = "open-channel";
    internal const string DeleteQueueStep = "delete-queue";
    internal const string DeclareStep = "declare";
    internal const string BindStep = "bind";
    internal const string QosStep = "qos";
    internal const string ConsumeStep = "consume";
    internal const string AckStep = "ack";
    internal const string CloseChannelStep = "close-channel";
    internal const string CloseConnectionStep = "close-connection";
    internal const string CutStep = "cut";

    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<StepScript>> _scripts = new(StringComparer.Ordinal);
    private readonly List<FakeStep> _steps = [];
    private readonly Dictionary<string, int> _stepCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _completedCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(int Count, TaskCompletionSource Signal)>> _stepWaiters =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(int Count, TaskCompletionSource Signal)>> _completedWaiters =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TaskCompletionSource>> _held = new(StringComparer.Ordinal);
    private readonly List<FakeBrokerConnection> _connections = [];
    private readonly List<FakeBrokerChannel> _channels = [];
    private readonly HashSet<FakeBrokerConnection> _openConnections = [];
    private readonly HashSet<FakeBrokerChannel> _openChannels = [];
    private readonly Dictionary<string, FakeBrokerConnection> _queues = new(StringComparer.Ordinal);
    private int _nextConnectionId;
    private int _nextChannelId;
    private int _nextQueueId;
    private int _maxOpenConnections;
    private int _maxOpenChannels;

    internal static BrokerException BrokerError(
        string reason = "the broker refused the step",
        Failure kind = Failure.Network,
        int code = 0,
        bool timedOut = false,
        bool connectionLost = false,
        Exception? inner = null) =>
        new(new BrokerFailure(kind, code, reason, inner), timedOut, connectionLost);

    internal static BrokerException DefaultError() => BrokerError();

    internal CancellationToken ConnectToken { get; private set; }

    internal IReadOnlyList<FakeStep> Steps
    {
        get
        {
            lock (_gate)
                return [.. _steps];
        }
    }

    internal IReadOnlyList<FakeBrokerConnection> Connections
    {
        get
        {
            lock (_gate)
                return [.. _connections];
        }
    }

    internal IReadOnlyList<FakeBrokerChannel> Channels
    {
        get
        {
            lock (_gate)
                return [.. _channels];
        }
    }

    internal int OpenConnections
    {
        get
        {
            lock (_gate)
                return _openConnections.Count;
        }
    }

    internal int MaxOpenConnections
    {
        get
        {
            lock (_gate)
                return _maxOpenConnections;
        }
    }

    internal int OpenChannels
    {
        get
        {
            lock (_gate)
                return _openChannels.Count;
        }
    }

    internal int MaxOpenChannels
    {
        get
        {
            lock (_gate)
                return _maxOpenChannels;
        }
    }

    internal IReadOnlyList<string> Queues
    {
        get
        {
            lock (_gate)
                return [.. _queues.Keys];
        }
    }

    internal void Script(string step, params StepScript[] scripts)
    {
        lock (_gate)
        {
            if (!_scripts.TryGetValue(step, out Queue<StepScript>? queue))
            {
                queue = new Queue<StepScript>();
                _scripts[step] = queue;
            }

            foreach (StepScript script in scripts)
                queue.Enqueue(script);
        }
    }

    /// <summary>
    /// The connections whose close was not asked for when the next connect began: a feed that
    /// holds one connection leaves none, also of those it had lost.
    /// </summary>
    internal IReadOnlyList<int> HeldAtTheNextConnect()
    {
        lock (_gate)
        {
            var open = new HashSet<int>();
            var held = new List<int>();
            foreach (FakeStep step in _steps)
            {
                if (step.Name == ConnectStep)
                {
                    held.AddRange(open);
                    open.Clear();
                }
                else if (step is { Name: OpenChannelStep, Connection: { } opened })
                {
                    open.Add(opened);
                }
                else if (step is { Name: CloseConnectionStep, Connection: { } closed })
                {
                    open.Remove(closed);
                }
            }

            return held;
        }
    }

    internal int StepCount(string step)
    {
        lock (_gate)
            return _stepCounts.GetValueOrDefault(step);
    }

    internal int CompletedCount(string step)
    {
        lock (_gate)
            return _completedCounts.GetValueOrDefault(step);
    }

    internal Task WhenStepCountAsync(string step, int count)
    {
        lock (_gate)
        {
            if (_stepCounts.GetValueOrDefault(step) >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_stepWaiters.TryGetValue(step, out List<(int Count, TaskCompletionSource Signal)>? waiters))
            {
                waiters = [];
                _stepWaiters[step] = waiters;
            }

            waiters.Add((count, signal));
            return signal.Task;
        }
    }

    internal Task WhenCompletedCountAsync(string step, int count)
    {
        lock (_gate)
        {
            if (_completedCounts.GetValueOrDefault(step) >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_completedWaiters.TryGetValue(step, out List<(int Count, TaskCompletionSource Signal)>? waiters))
            {
                waiters = [];
                _completedWaiters[step] = waiters;
            }

            waiters.Add((count, signal));
            return signal.Task;
        }
    }

    internal void StepCompleted(string step)
    {
        lock (_gate)
        {
            int count = _completedCounts.GetValueOrDefault(step) + 1;
            _completedCounts[step] = count;
            if (_completedWaiters.TryGetValue(step, out List<(int Count, TaskCompletionSource Signal)>? waiters))
            {
                for (int i = waiters.Count - 1; i >= 0; i--)
                {
                    if (waiters[i].Count <= count)
                    {
                        waiters[i].Signal.TrySetResult();
                        waiters.RemoveAt(i);
                    }
                }
            }
        }
    }

    internal void Release(string step)
    {
        List<TaskCompletionSource> held;
        lock (_gate)
        {
            if (!_held.TryGetValue(step, out List<TaskCompletionSource>? list) || list.Count == 0)
                return;
            held = [.. list];
            list.Clear();
        }

        foreach (TaskCompletionSource signal in held)
            signal.TrySetResult();
    }

    /// <summary>
    /// For the end of a test: no step is held after it unless a test scripts one again.
    /// </summary>
    internal void LetEverythingPass()
    {
        List<TaskCompletionSource> held = [];
        lock (_gate)
        {
            _scripts.Clear();
            foreach (List<TaskCompletionSource> list in _held.Values)
            {
                held.AddRange(list);
                list.Clear();
            }
        }

        foreach (TaskCompletionSource signal in held)
            signal.TrySetResult();
    }

    public async Task<IBrokerConnection> ConnectAsync(
        string virtualHost,
        IConnectionListener listener,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(virtualHost);
        ArgumentNullException.ThrowIfNull(listener);
        ConnectToken = cancellationToken;
        cancellationToken.ThrowIfCancellationRequested();
        int connectionId;
        lock (_gate)
            connectionId = ++_nextConnectionId;
        using var scope = new StepScope(this, ConnectStep);
        StepScript script = await EnterAsync(ConnectStep, connectionId, null, virtualHost, cancellationToken)
            .ConfigureAwait(false);
        if (script.Outcome is StepOutcome.Fail or StepOutcome.ApplyThenFail)
        {
            if (script.Outcome == StepOutcome.ApplyThenFail)
            {
                var applied = new FakeBrokerConnection(this, connectionId, listener, usable: true);
                ConnectionCreated(applied, open: true);
                applied.CloseQuietly();
            }

            throw script.Error ?? DefaultError();
        }

        var connection = new FakeBrokerConnection(
            this,
            connectionId,
            listener,
            usable: script.Outcome != StepOutcome.AnswerWithoutApply);
        ConnectionCreated(connection, open: connection.Usable);
        if (connection.Usable && script.LossAfter != Loss.None)
            connection.LoseConnection(kind: script.LossKind, code: script.LossCode);
        return connection;
    }

    /// <summary>
    /// Begins a step: takes its script, notes it and holds it when the script says so. The hold is there before the
    /// step is noted, so a <see cref="Release"/> after <see cref="WhenStepCountAsync"/> always finds it.
    /// </summary>
    internal async Task<StepScript> EnterAsync(
        string step,
        int? connection,
        int? channel,
        string? detail,
        CancellationToken token)
    {
        StepScript script = StepScript.Pass;
        TaskCompletionSource? hold = null;
        lock (_gate)
        {
            if (_scripts.TryGetValue(step, out Queue<StepScript>? queue) && queue.Count > 0)
                script = queue.Dequeue();
            if (script.Outcome == StepOutcome.Hold)
            {
                hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_held.TryGetValue(step, out List<TaskCompletionSource>? list))
                {
                    list = [];
                    _held[step] = list;
                }

                list.Add(hold);
            }

            Record(step, connection, channel, detail);
        }

        if (hold is null)
            return script;
        try
        {
            await hold.Task.WaitAsync(script.HonorCancellation ? token : CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
                _held[step].Remove(hold);
        }

        if (script.ErrorAfterHold is not null)
            throw script.ErrorAfterHold;
        return script;
    }

    internal void Record(string step, int? connection, int? channel, string? detail = null)
    {
        lock (_gate)
        {
            _steps.Add(new FakeStep(step, connection, channel, detail));
            int count = _stepCounts.GetValueOrDefault(step) + 1;
            _stepCounts[step] = count;
            if (_stepWaiters.TryGetValue(step, out List<(int Count, TaskCompletionSource Signal)>? waiters))
            {
                for (int i = waiters.Count - 1; i >= 0; i--)
                {
                    if (waiters[i].Count <= count)
                    {
                        waiters[i].Signal.TrySetResult();
                        waiters.RemoveAt(i);
                    }
                }
            }
        }
    }

    internal int NextChannelId()
    {
        lock (_gate)
            return ++_nextChannelId;
    }

    internal string NextQueueName()
    {
        lock (_gate)
            return "q-" + (++_nextQueueId).ToString(CultureInfo.InvariantCulture);
    }

    internal void ConnectionCreated(FakeBrokerConnection connection, bool open)
    {
        lock (_gate)
        {
            _connections.Add(connection);
            if (open && _openConnections.Add(connection) && _openConnections.Count > _maxOpenConnections)
                _maxOpenConnections = _openConnections.Count;
        }
    }

    internal void ConnectionClosed(FakeBrokerConnection connection)
    {
        lock (_gate)
        {
            _openConnections.Remove(connection);
            var removed = new List<string>();
            foreach ((string name, FakeBrokerConnection owner) in _queues)
            {
                if (ReferenceEquals(owner, connection))
                    removed.Add(name);
            }

            foreach (string name in removed)
                _queues.Remove(name);
        }
    }

    internal void ChannelCreated(FakeBrokerChannel channel, bool open)
    {
        lock (_gate)
        {
            _channels.Add(channel);
            if (open && _openChannels.Add(channel) && _openChannels.Count > _maxOpenChannels)
                _maxOpenChannels = _openChannels.Count;
        }
    }

    internal void ChannelClosed(FakeBrokerChannel channel)
    {
        lock (_gate)
            _openChannels.Remove(channel);
    }

    internal void QueueDeclared(string name, FakeBrokerConnection owner)
    {
        lock (_gate)
            _queues[name] = owner;
    }

    internal void QueueDeleted(string name)
    {
        lock (_gate)
            _queues.Remove(name);
    }

    internal bool QueueExists(string name)
    {
        lock (_gate)
            return _queues.ContainsKey(name);
    }
}

internal sealed class FakeBrokerConnection : IBrokerConnection
{
    private readonly object _gate = new();
    private readonly FakeBroker _broker;
    private readonly IConnectionListener _listener;
    private readonly List<FakeBrokerChannel> _channels = [];
    private bool _closed;
    private bool _lost;
    private Task<CloseReport>? _closeTask;

    internal FakeBrokerConnection(FakeBroker broker, int id, IConnectionListener listener, bool usable)
    {
        _broker = broker;
        Id = id;
        _listener = listener;
        Usable = usable;
    }

    internal int Id { get; }

    internal bool Usable { get; }

    internal bool IsGone
    {
        get
        {
            lock (_gate)
                return _closed || _lost;
        }
    }

    public async Task<IBrokerChannel> OpenChannelAsync(IChannelListener listener, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(listener);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Usable)
            throw FakeBroker.BrokerError("the connection does not exist", connectionLost: true);
        int channelId = _broker.NextChannelId();
        using var scope = new StepScope(_broker, FakeBroker.OpenChannelStep);
        StepScript script = await _broker
            .EnterAsync(FakeBroker.OpenChannelStep, Id, channelId, null, cancellationToken)
            .ConfigureAwait(false);
        if (IsGone)
            throw FakeBroker.BrokerError("the connection was lost", connectionLost: true);
        if (script.Outcome == StepOutcome.Fail)
            throw script.Error ?? FakeBroker.DefaultError();
        if (script.Outcome == StepOutcome.AnswerWithoutApply)
        {
            var unregistered = new FakeBrokerChannel(_broker, this, channelId, listener, usable: false);
            _broker.ChannelCreated(unregistered, open: false);
            return unregistered;
        }

        var channel = new FakeBrokerChannel(_broker, this, channelId, listener, usable: true);
        lock (_gate)
        {
            if (_closed || _lost)
                throw FakeBroker.BrokerError("the connection was lost", connectionLost: true);
            _channels.Add(channel);
            _broker.ChannelCreated(channel, open: true);
        }

        if (script.LossAfter != Loss.None)
            ApplyLoss(channel, script.LossAfter, script.LossKind, script.LossCode);
        if (script.Outcome == StepOutcome.ApplyThenFail)
            throw script.Error ?? FakeBroker.DefaultError();
        return channel;
    }

    public void Cut()
    {
        _broker.Record(FakeBroker.CutStep, Id, null);
        List<FakeBrokerChannel> channels;
        lock (_gate)
        {
            if (_closed || _lost)
                return;
            _closed = true;
            channels = [.. _channels];
            _channels.Clear();
        }

        foreach (FakeBrokerChannel channel in channels)
            channel.CloseFromSdk();
        _broker.ConnectionClosed(this);
    }

    public Task<CloseReport> CloseAsync()
    {
        TaskCompletionSource<CloseReport>? start = null;
        Task<CloseReport> task;
        lock (_gate)
        {
            if (_closeTask is null)
            {
                start = new TaskCompletionSource<CloseReport>(TaskCreationOptions.RunContinuationsAsynchronously);
                _closeTask = start.Task;
            }

            task = _closeTask;
        }

        if (start is not null)
            _ = RunCloseAsync(start);
        return task;
    }

    internal void LoseConnection(string? reason = null, Failure kind = Failure.Network, int code = 0)
    {
        List<FakeBrokerChannel> channels;
        lock (_gate)
        {
            if (_closed || _lost)
                return;
            _lost = true;
            channels = [.. _channels];
            _channels.Clear();
        }

        _broker.ConnectionClosed(this);
        // The library's order: every channel first, then the connection.
        foreach (FakeBrokerChannel channel in channels)
            channel.LoseFromConnection(reason, kind, code);
        _listener.Lost(FakeBroker.BrokerError(
            reason ?? "the connection was lost", kind, code, connectionLost: true).Failure);
    }

    /// <summary>A loss report of this connection that comes late, after it was closed and replaced.</summary>
    internal void ReportLostLate(string reason = "the old connection was lost")
    {
        _listener.Lost(FakeBroker.BrokerError(reason, connectionLost: true).Failure);
    }

    internal void CloseQuietly()
    {
        List<FakeBrokerChannel> channels;
        lock (_gate)
        {
            if (_closed || _lost)
                return;
            _closed = true;
            channels = [.. _channels];
            _channels.Clear();
        }

        foreach (FakeBrokerChannel channel in channels)
            channel.CloseFromSdk();
        _broker.ConnectionClosed(this);
    }

    private async Task RunCloseAsync(TaskCompletionSource<CloseReport> completion)
    {
        using var scope = new StepScope(_broker, FakeBroker.CloseConnectionStep);
        StepScript script = await _broker
            .EnterAsync(FakeBroker.CloseConnectionStep, Id, null, null, CancellationToken.None)
            .ConfigureAwait(false);
        List<FakeBrokerChannel> channels;
        lock (_gate)
        {
            _closed = true;
            channels = [.. _channels];
            _channels.Clear();
        }

        foreach (FakeBrokerChannel channel in channels)
            channel.CloseFromSdk();
        _broker.ConnectionClosed(this);
        bool closeEnded = script.CloseEnded ?? script.Outcome != StepOutcome.Fail;
        bool disposeEnded = script.DisposeEnded ?? script.Outcome != StepOutcome.Fail;
        completion.TrySetResult(new CloseReport(closeEnded, disposeEnded));
    }

    private static void ApplyLoss(FakeBrokerChannel channel, Loss loss, Failure kind, int code)
    {
        switch (loss)
        {
            case Loss.Channel:
                channel.LoseChannel(kind, code);
                break;
            case Loss.Consumer:
                channel.CancelConsumer();
                break;
            case Loss.Connection:
                channel.Connection.LoseConnection(kind: kind, code: code);
                break;
        }
    }
}

internal sealed class FakeBrokerChannel : IBrokerChannel
{
    private readonly object _gate = new();
    private readonly FakeBroker _broker;
    private readonly IChannelListener _listener;
    private readonly bool _usable;
    private readonly List<string> _bindings = [];
    private readonly HashSet<string> _consumedQueues = [];
    private readonly List<ulong> _acks = [];
    private bool _closed;
    private bool _lost;
    private bool _consuming;
    private bool _autoAck;
    private ushort? _prefetch;
    private Task? _closeTask;
    private int _lossReports;

    internal FakeBrokerChannel(FakeBroker broker, FakeBrokerConnection connection, int id, IChannelListener listener, bool usable)
    {
        _broker = broker;
        Connection = connection;
        Id = id;
        _listener = listener;
        _usable = usable;
    }

    internal int Id { get; }

    internal FakeBrokerConnection Connection { get; }

    internal bool IsOpen
    {
        get
        {
            lock (_gate)
                return !_closed && !_lost;
        }
    }

    internal bool Consuming
    {
        get
        {
            lock (_gate)
                return _consuming;
        }
    }

    internal bool AutoAck
    {
        get
        {
            lock (_gate)
                return _autoAck;
        }
    }

    internal ushort? Prefetch
    {
        get
        {
            lock (_gate)
                return _prefetch;
        }
    }

    internal IReadOnlyList<string> Bindings
    {
        get
        {
            lock (_gate)
                return [.. _bindings];
        }
    }

    internal IReadOnlyList<ulong> Acks
    {
        get
        {
            lock (_gate)
                return [.. _acks];
        }
    }

    /// <summary>How many loss reports the channel delivered to its listener.</summary>
    internal int LossReports => Volatile.Read(ref _lossReports);

    public async Task<string> DeclareQueueAsync(CancellationToken cancellationToken)
    {
        using StepScope scope = new(_broker, FakeBroker.DeclareStep);
        StepScript script = await BeginAsync(FakeBroker.DeclareStep, null, cancellationToken).ConfigureAwait(false);
        if (script.Outcome == StepOutcome.Fail)
            throw script.Error ?? FakeBroker.DefaultError();
        EnsureUsable();
        string name = _broker.NextQueueName();
        if (script.Outcome == StepOutcome.AnswerWithoutApply)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            return name;
        }

        _broker.QueueDeclared(name, Connection);
        if (script.Outcome == StepOutcome.ApplyThenFail)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            throw script.Error ?? FakeBroker.DefaultError();
        }

        ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
        return name;
    }

    public async Task BindQueueAsync(
        string queue,
        string exchange,
        string routingKey,
        CancellationToken cancellationToken)
    {
        using StepScope scope = new(_broker, FakeBroker.BindStep);
        StepScript script = await BeginAsync(FakeBroker.BindStep, routingKey, cancellationToken).ConfigureAwait(false);
        if (script.Outcome == StepOutcome.Fail)
            throw script.Error ?? FakeBroker.DefaultError();
        EnsureUsable();
        if (!_broker.QueueExists(queue))
            throw FakeBroker.BrokerError("404 NOT_FOUND - no queue '" + queue + "'", code: 404);
        if (script.Outcome == StepOutcome.AnswerWithoutApply)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            return;
        }

        lock (_gate)
            _bindings.Add(routingKey);
        if (script.Outcome == StepOutcome.ApplyThenFail)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            throw script.Error ?? FakeBroker.DefaultError();
        }

        ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
    }

    public async Task QosAsync(ushort prefetch, CancellationToken cancellationToken)
    {
        using StepScope scope = new(_broker, FakeBroker.QosStep);
        StepScript script = await BeginAsync(
            FakeBroker.QosStep,
            prefetch.ToString(CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        if (script.Outcome == StepOutcome.Fail)
            throw script.Error ?? FakeBroker.DefaultError();
        EnsureUsable();
        if (script.Outcome == StepOutcome.AnswerWithoutApply)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            return;
        }

        lock (_gate)
            _prefetch = prefetch;
        if (script.Outcome == StepOutcome.ApplyThenFail)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            throw script.Error ?? FakeBroker.DefaultError();
        }

        ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
    }

    public async Task ConsumeAsync(string queue, bool autoAck, CancellationToken cancellationToken)
    {
        using StepScope scope = new(_broker, FakeBroker.ConsumeStep);
        StepScript script = await BeginAsync(FakeBroker.ConsumeStep, queue, cancellationToken).ConfigureAwait(false);
        if (script.Outcome == StepOutcome.Fail)
            throw script.Error ?? FakeBroker.DefaultError();
        EnsureUsable();
        if (!_broker.QueueExists(queue))
            throw FakeBroker.BrokerError("404 NOT_FOUND - no queue '" + queue + "'", code: 404);
        if (script.Outcome == StepOutcome.AnswerWithoutApply)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            return;
        }

        lock (_gate)
        {
            _consuming = true;
            _autoAck = autoAck;
            _consumedQueues.Add(queue);
        }

        if (script.Outcome == StepOutcome.ApplyThenFail)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            throw script.Error ?? FakeBroker.DefaultError();
        }

        ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
    }

    public async Task AckAsync(ulong deliveryTag, CancellationToken cancellationToken)
    {
        using StepScope scope = new(_broker, FakeBroker.AckStep);
        StepScript script = await BeginAsync(
            FakeBroker.AckStep,
            deliveryTag.ToString(CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        if (script.Outcome == StepOutcome.Fail)
            throw script.Error ?? FakeBroker.DefaultError();
        EnsureUsable();
        if (script.Outcome == StepOutcome.AnswerWithoutApply)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            return;
        }

        lock (_gate)
            _acks.Add(deliveryTag);
        if (script.Outcome == StepOutcome.ApplyThenFail)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            throw script.Error ?? FakeBroker.DefaultError();
        }

        ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
    }

    public async Task DeleteQueueAsync(string queue, CancellationToken cancellationToken)
    {
        using StepScope scope = new(_broker, FakeBroker.DeleteQueueStep);
        StepScript script = await BeginAsync(FakeBroker.DeleteQueueStep, queue, cancellationToken).ConfigureAwait(false);
        if (script.Outcome == StepOutcome.Fail)
            throw script.Error ?? FakeBroker.DefaultError();
        EnsureUsable();
        if (script.Outcome == StepOutcome.AnswerWithoutApply)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            return;
        }

        _broker.QueueDeleted(queue);
        lock (_gate)
            _consumedQueues.Remove(queue);
        if (script.Outcome == StepOutcome.ApplyThenFail)
        {
            ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
            throw script.Error ?? FakeBroker.DefaultError();
        }

        ApplyLoss(script.LossAfter, script.LossKind, script.LossCode);
    }

    public Task CloseAsync()
    {
        TaskCompletionSource? start = null;
        Task task;
        lock (_gate)
        {
            if (_closeTask is null)
            {
                start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _closeTask = start.Task;
            }

            task = _closeTask;
        }

        if (start is not null)
            _ = RunCloseAsync(start);
        return task;
    }

    internal void Deliver(
        ulong deliveryTag,
        string routingKey,
        byte[] body,
        string? contentEncoding = null,
        long? sentAt = null)
    {
        var delivery = new BrokerDelivery(deliveryTag, routingKey, contentEncoding, sentAt, body);
        _listener.Delivered(in delivery);
    }

    internal void LoseChannel(Failure kind = Failure.Network, int code = 0)
    {
        lock (_gate)
        {
            if (_lost || _closed)
                return;
            _lost = true;
            _consuming = false;
        }

        DeleteConsumedQueues();
        _broker.ChannelClosed(this);
        Interlocked.Increment(ref _lossReports);
        _listener.Lost(
            FakeBroker.BrokerError("the channel was closed by the broker", kind, code).Failure,
            connectionLost: false);
    }

    internal void CancelConsumer()
    {
        lock (_gate)
        {
            if (_lost || _closed)
                return;
            _consuming = false;
        }

        DeleteConsumedQueues();
        Interlocked.Increment(ref _lossReports);
        _listener.Lost(FakeBroker.BrokerError("the broker cancelled the consumer").Failure, connectionLost: false);
    }

    internal void LoseFromConnection(string? reason = null, Failure kind = Failure.Network, int code = 0)
    {
        lock (_gate)
        {
            if (_lost || _closed)
                return;
            _lost = true;
            _consuming = false;
        }

        DeleteConsumedQueues();
        _broker.ChannelClosed(this);
        Interlocked.Increment(ref _lossReports);
        _listener.Lost(
            FakeBroker.BrokerError(reason ?? "the connection was lost", kind, code, connectionLost: true).Failure,
            connectionLost: true);
    }

    /// <summary>A connection loss report of this channel that comes late, after it was lost or closed.</summary>
    internal void ReportLostLate(string reason = "the old connection was lost")
    {
        Interlocked.Increment(ref _lossReports);
        _listener.Lost(
            FakeBroker.BrokerError(reason, connectionLost: true).Failure,
            connectionLost: true);
    }

    internal void CloseFromSdk()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            _consuming = false;
        }

        DeleteConsumedQueues();
        _broker.ChannelClosed(this);
    }

    private async Task<StepScript> BeginAsync(string step, string? detail, CancellationToken token)
    {
        StepScript script = await _broker.EnterAsync(step, Connection.Id, Id, detail, token).ConfigureAwait(false);
        return script;
    }

    private void EnsureUsable()
    {
        if (Connection.IsGone)
            throw FakeBroker.BrokerError("the connection was lost", connectionLost: true);
        lock (_gate)
        {
            if (_lost || _closed)
                throw FakeBroker.BrokerError("the channel was closed", connectionLost: Connection.IsGone);
        }

        if (!_usable)
            throw FakeBroker.BrokerError("the channel does not exist");
    }

    private void ApplyLoss(Loss loss, Failure kind = Failure.Network, int code = 0)
    {
        switch (loss)
        {
            case Loss.Channel:
                LoseChannel(kind, code);
                break;
            case Loss.Consumer:
                CancelConsumer();
                break;
            case Loss.Connection:
                Connection.LoseConnection(kind: kind, code: code);
                break;
        }
    }

    private void DeleteConsumedQueues()
    {
        List<string> queues;
        lock (_gate)
        {
            queues = [.. _consumedQueues];
            _consumedQueues.Clear();
        }

        foreach (string queue in queues)
            _broker.QueueDeleted(queue);
    }

    private async Task RunCloseAsync(TaskCompletionSource completion)
    {
        using var scope = new StepScope(_broker, FakeBroker.CloseChannelStep);
        StepScript script = await _broker
            .EnterAsync(FakeBroker.CloseChannelStep, Connection.Id, Id, null, CancellationToken.None)
            .ConfigureAwait(false);
        if (script.Outcome == StepOutcome.Fail)
        {
            completion.TrySetException(script.Error ?? FakeBroker.DefaultError());
            return;
        }

        CloseFromSdk();
        completion.TrySetResult();
    }
}
