namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// One connection the transport made: the connection, whether it was lost and why, and the token that
/// ends waiting channel closes. Made anew for each connect, with its listener, so a late loss report of
/// an old connection or an old link never touches the new one.
/// </summary>
internal sealed class ConnectionState
{
    private readonly object _gate = new();
    private readonly Action _wake;
    private IBrokerConnection? _connection;
    private BrokerFailure? _loss;
    private volatile bool _lost;
    private volatile bool _connected;

    internal ConnectionState(Action wake)
    {
        _wake = wake;
        InterruptCts = new CancellationTokenSource();
        Listener = new ConnectionListener(this);
    }

    /// <summary>Ends the waits of channel closes that belong to this connection.</summary>
    internal CancellationTokenSource InterruptCts { get; }

    /// <summary>The listener handed to the connector: its loss is this connection's.</summary>
    internal IConnectionListener Listener { get; }

    internal IBrokerConnection? Connection
    {
        get
        {
            lock (_gate)
                return _connection;
        }
    }

    internal bool Lost => _lost;

    internal BrokerFailure? Loss
    {
        get
        {
            lock (_gate)
                return _loss;
        }
    }

    internal bool IsConnected => _connected && !_lost;

    internal void SetConnection(IBrokerConnection connection)
    {
        lock (_gate)
        {
            _connection = connection;
            if (!_lost)
                _connected = true;
        }
    }

    internal void ClearConnection(IBrokerConnection connection)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_connection, connection))
                _connection = null;
        }
    }

    internal void MarkDisconnected() => _connected = false;

    /// <summary>Notes the loss, the first reason kept; wakes the loop and ends waiting channel closes.</summary>
    internal void ReportLost(BrokerFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        bool first;
        lock (_gate)
        {
            first = !_lost;
            if (first)
            {
                _loss = failure;
                _lost = true;
            }

            _connected = false;
        }

        if (!first)
            return;
        Cancel(InterruptCts);
        _wake();
    }

    internal static void Cancel(CancellationTokenSource? cts)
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

    private sealed class ConnectionListener : IConnectionListener
    {
        private readonly ConnectionState _state;

        internal ConnectionListener(ConnectionState state) => _state = state;

        public void Lost(BrokerFailure failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            _state.ReportLost(failure);
        }
    }
}
