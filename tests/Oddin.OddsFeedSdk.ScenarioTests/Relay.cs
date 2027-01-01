using System.Net;
using System.Net.Sockets;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>Copies bytes between the client and the broker, so that a test can cut, pause or watch its connections.</summary>
internal sealed class Relay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private readonly HashSet<Socket> _sockets = [];
    private readonly List<Connection> _open = [];
    // Only the accept loop adds to it; the dispose reads it after the loop has ended.
    private readonly List<Task> _connections = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> _acceptWaiters = [];
    private readonly Task _accept;
    private TaskCompletionSource _forwarding = Completed();
    private TaskCompletionSource _held = Completed();
    private TaskCompletionSource _idle = Completed();
    private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _acceptedCount;
    private int _openClients;
    private int _disposed;

    public Relay(string targetHost, int targetPort)
    {
        _targetHost = targetHost;
        _targetPort = targetPort;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptAsync();
    }

    public int Port { get; }

    /// <summary>Resets every open connection; a new one works at once.</summary>
    public void Cut()
    {
        Socket[] sockets;
        Connection[] open;
        lock (_lock)
        {
            sockets = [.. _sockets];
            open = [.. _open];
        }

        ResetAll(sockets);
        ClientsEnded(open);
    }

    private static void ResetAll(Socket[] sockets)
    {
        // All of them before the first is closed: closing one side makes its copy loop close the other,
        // which would then say goodbye in order.
        foreach (var socket in sockets)
        {
            try
            {
                socket.LingerState = new LingerOption(true, 0);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // It has just ended by itself.
            }
        }
        foreach (var socket in sockets)
            socket.Dispose();
    }

    /// <summary>Stops forwarding in both directions without closing the connections; a new connection is held too.</summary>
    public void PauseForwarding()
    {
        lock (_lock)
        {
            if (!_forwarding.Task.IsCompleted)
                return;
            _forwarding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>
    /// Resets the client's side of the connections open now and keeps the broker's side open and silent: the
    /// client knows at once, the broker counts the connection until its heartbeat ends it. A new connection
    /// works at once.
    /// </summary>
    public void CutClientsOnly()
    {
        Connection[] open;
        lock (_lock)
        {
            open = [.. _open];
            foreach (Connection connection in open)
            {
                connection.KeepBroker = true;
                connection.Freeze();
            }
        }

        ResetAll([.. open.Select(connection => connection.Client)]);
        ClientsEnded(open);
    }

    /// <summary>A copy loop that holds bytes back does not read, so it would not see the end the relay made itself.</summary>
    private void ClientsEnded(Connection[] cut)
    {
        foreach (Connection connection in cut)
            ClientEnded(connection);
    }

    /// <summary>
    /// Stops forwarding once the next chunk from the broker has reached the client, so that the
    /// client's next request is held back from the broker.
    /// </summary>
    public void PauseAfterNextBrokerChunk()
    {
        lock (_lock)
        {
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach (Connection connection in _open)
                connection.PauseAfterBrokerChunk = true;
        }
    }

    /// <summary>Forwards again what was held while paused.</summary>
    public void ResumeForwarding()
    {
        lock (_lock)
        {
            _forwarding.TrySetResult();
            foreach (Connection connection in _open)
                connection.Thaw();
        }
    }

    /// <summary>Completes once the client has sent something that the last pause holds back from the broker.</summary>
    public Task WhenClientBytesAreHeldAsync()
    {
        lock (_lock)
            return _held.Task;
    }

    /// <summary>Completes once a client has been accepted.</summary>
    public Task WaitForConnectionAsync()
    {
        lock (_lock)
            return _accepted.Task;
    }

    /// <summary>Completes once this many clients have been accepted.</summary>
    public Task WaitForConnectionsAsync(int count)
    {
        lock (_lock)
        {
            if (_acceptedCount >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _acceptWaiters.Add((count, signal));
            return signal.Task;
        }
    }

    /// <summary>
    /// Completes once every client has ended its connection; a new one makes it wait again. The broker's side
    /// does not count: a broker that misses the end of a connection it is closing keeps it for 30 s. A client
    /// that ends by itself while its bytes are held back is seen once they are forwarded.
    /// </summary>
    public Task WhenNoClientsAsync()
    {
        lock (_lock)
            return _idle.Task;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _stop.CancelAsync();
        await _accept;
        _listener.Dispose();
        await Task.WhenAll(_connections);
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            try
            {
                _connections.Add(RelayAsync(await _listener.AcceptSocketAsync(_stop.Token)));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                // The client gave up before it was accepted.
            }
        }
    }

    private async Task RelayAsync(Socket client)
    {
        var broker = new Socket(SocketType.Stream, ProtocolType.Tcp);
        var connection = new Connection(client);
        lock (_lock)
        {
            if (_openClients++ == 0)
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sockets.Add(client);
            _sockets.Add(broker);
            _open.Add(connection);
            _acceptedCount++;
            _accepted.TrySetResult();
            for (int i = _acceptWaiters.Count - 1; i >= 0; i--)
            {
                if (_acceptWaiters[i].Count <= _acceptedCount)
                {
                    _acceptWaiters[i].Signal.TrySetResult();
                    _acceptWaiters.RemoveAt(i);
                }
            }
        }
        try
        {
            await broker.ConnectAsync(_targetHost, _targetPort, _stop.Token);
            await Task.WhenAll(
                CopyAsync(client, broker, fromClient: true, connection),
                CopyAsync(broker, client, fromClient: false, connection));
        }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Cut by the test, lost by one of the sides, or the relay ends.
        }
        finally
        {
            ClientEnded(connection);
            lock (_lock)
            {
                _sockets.Remove(client);
                _sockets.Remove(broker);
                _open.Remove(connection);
            }
            client.Dispose();
            broker.Dispose();
        }
    }

    private async Task CopyAsync(Socket from, Socket to, bool fromClient, Connection connection)
    {
        try
        {
            await using var source = new NetworkStream(from);
            await using var target = new NetworkStream(to);
            byte[] buffer = new byte[64 * 1024];
            while (true)
            {
                int read = await source.ReadAsync(buffer, _stop.Token);
                if (read == 0)
                {
                    if (fromClient)
                        ClientEnded(connection);
                    // The end is held like the bytes before it: a paused connection looks alive to the other side.
                    await WaitForwardingAsync(connection);
                    break;
                }

                if (fromClient)
                {
                    await NoteHeldAndWaitAsync(connection);
                    await target.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                }
                else
                {
                    await WaitForwardingAsync(connection);
                    // frozen before the client sees the chunk, so its answer cannot slip out first
                    PauseAfterBrokerChunkForwarded(connection);
                    await target.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                }
            }
            // The other direction may still carry the last words of the other side.
            to.Shutdown(SocketShutdown.Send);
        }
        catch
        {
            if (fromClient)
                ClientEnded(connection);
            try
            {
                if (KeepsBroker(connection))
                    await WaitForwardingAsync(connection);
            }
            finally
            {
                from.Dispose();
                to.Dispose();
            }

            throw;
        }
    }

    /// <summary>Notes the bytes the pause holds back and waits for it, looking at the pause and choosing the task in one lock.</summary>
    private async Task NoteHeldAndWaitAsync(Connection connection)
    {
        Task forwarding;
        Task frozen;
        lock (_lock)
        {
            if (!_forwarding.Task.IsCompleted || !connection.Frozen.IsCompleted)
                _held.TrySetResult();
            forwarding = _forwarding.Task;
            frozen = connection.Frozen;
        }
        await WaitBothAsync(forwarding, frozen);
    }

    private Task WaitForwardingAsync(Connection connection)
    {
        Task forwarding;
        Task frozen;
        lock (_lock)
        {
            forwarding = _forwarding.Task;
            frozen = connection.Frozen;
        }
        return WaitBothAsync(forwarding, frozen);
    }

    private async Task WaitBothAsync(Task forwarding, Task frozen)
    {
        if (!forwarding.IsCompleted)
            await forwarding.WaitAsync(_stop.Token);
        if (!frozen.IsCompleted)
            await frozen.WaitAsync(_stop.Token);
    }

    private void ClientEnded(Connection connection)
    {
        lock (_lock)
        {
            if (connection.ClientEnded)
                return;
            connection.ClientEnded = true;
            if (--_openClients == 0)
                _idle.TrySetResult();
        }
    }

    private bool KeepsBroker(Connection connection)
    {
        lock (_lock)
            return connection.KeepBroker;
    }

    private void PauseAfterBrokerChunkForwarded(Connection connection)
    {
        lock (_lock)
        {
            if (!connection.PauseAfterBrokerChunk)
                return;
            connection.PauseAfterBrokerChunk = false;
            connection.Freeze();
        }
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    /// <summary>One accepted connection's own pause; guarded by the relay's lock.</summary>
    private sealed class Connection(Socket client)
    {
        private TaskCompletionSource _frozen = Completed();

        internal Socket Client => client;

        internal bool PauseAfterBrokerChunk { get; set; }

        /// <summary>The client's side was cut alone: its end is not passed on to the broker.</summary>
        internal bool KeepBroker { get; set; }

        internal bool ClientEnded { get; set; }

        internal Task Frozen => _frozen.Task;

        internal void Freeze()
        {
            if (_frozen.Task.IsCompleted)
                _frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal void Thaw() => _frozen.TrySetResult();
    }
}
