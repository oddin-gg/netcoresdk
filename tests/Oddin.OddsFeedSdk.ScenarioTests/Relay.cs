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
    // Only the accept loop adds to it; the dispose reads it after the loop has ended.
    private readonly List<Task> _connections = [];
    private readonly Task _accept;
    private TaskCompletionSource _forwarding = Completed();
    private TaskCompletionSource _idle = Completed();
    private TaskCompletionSource _held = Completed();
    private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        lock (_lock)
            sockets = [.. _sockets];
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

    /// <summary>Stops forwarding in both directions without closing the connections.</summary>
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

    /// <summary>Forwards again what was held while paused.</summary>
    public void ResumeForwarding()
    {
        TaskCompletionSource forwarding;
        lock (_lock)
            forwarding = _forwarding;
        forwarding.TrySetResult();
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

    /// <summary>Completes once no connection is open; a new one makes it wait again.</summary>
    public Task WhenNoConnectionsAsync()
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
        lock (_lock)
        {
            if (_sockets.Count == 0)
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sockets.Add(client);
            _sockets.Add(broker);
            _accepted.TrySetResult();
        }
        try
        {
            await broker.ConnectAsync(_targetHost, _targetPort, _stop.Token);
            await Task.WhenAll(CopyAsync(client, broker, fromClient: true), CopyAsync(broker, client, fromClient: false));
        }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Cut by the test, lost by one of the sides, or the relay ends.
        }
        finally
        {
            lock (_lock)
            {
                _sockets.Remove(client);
                _sockets.Remove(broker);
                if (_sockets.Count == 0)
                    _idle.TrySetResult();
            }
            client.Dispose();
            broker.Dispose();
        }
    }

    private async Task CopyAsync(Socket from, Socket to, bool fromClient)
    {
        try
        {
            await using var source = new NetworkStream(from);
            await using var target = new NetworkStream(to);
            byte[] buffer = new byte[64 * 1024];
            while (true)
            {
                await WaitForwardingAsync();
                int read = await source.ReadAsync(buffer, _stop.Token);
                if (read == 0)
                    break;
                if (fromClient)
                    NoteHeld();
                await WaitForwardingAsync();
                await target.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
            // The other direction may still carry the last words of the other side.
            to.Shutdown(SocketShutdown.Send);
        }
        catch
        {
            from.Dispose();
            to.Dispose();
            throw;
        }
    }

    private void NoteHeld()
    {
        lock (_lock)
        {
            if (!_forwarding.Task.IsCompleted)
                _held.TrySetResult();
        }
    }

    private Task WaitForwardingAsync()
    {
        TaskCompletionSource forwarding;
        lock (_lock)
            forwarding = _forwarding;
        return forwarding.Task.WaitAsync(_stop.Token);
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }
}
