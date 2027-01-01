using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>
/// A TLS endpoint with a made certificate that speaks no AMQP: it completes the handshake, counts what
/// the client sends after it and reads until the client closes, or closes at the first bytes when told to.
/// </summary>
internal sealed class TlsListener : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;
    private readonly bool _closeAtFirstBytes;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private readonly List<Task> _connections = [];
    private readonly Task _accept;
    private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _applicationBytesSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _idle = Completed();
    private int _active;
    private long _applicationBytes;
    private int _disposed;

    internal TlsListener(X509Certificate2 certificate, bool closeAtFirstBytes = false)
    {
        _certificate = certificate;
        _closeAtFirstBytes = closeAtFirstBytes;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptAsync();
    }

    internal int Port { get; }

    /// <summary>Completes once a client's connection has been accepted.</summary>
    internal Task Accepted => _accepted.Task;

    /// <summary>Completes once a client has completed the TLS handshake.</summary>
    internal Task HandshakeCompleted => _handshake.Task;

    /// <summary>Bytes read after the handshake; none means the token never left.</summary>
    internal long ApplicationBytes => Interlocked.Read(ref _applicationBytes);

    /// <summary>Completes once the first bytes after the handshake have been read.</summary>
    internal Task ApplicationBytesSeen => _applicationBytesSeen.Task;

    /// <summary>Completes once no connection is open; a new one makes it wait again.</summary>
    internal Task WhenNoConnectionsAsync()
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
                Socket client = await _listener.AcceptSocketAsync(_stop.Token);
                lock (_lock)
                {
                    _active++;
                    if (_active == 1)
                        _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _accepted.TrySetResult();
                }
                _connections.Add(HandleAsync(client));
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

    private async Task HandleAsync(Socket client)
    {
        try
        {
            await using var stream = new NetworkStream(client, ownsSocket: true);
            await using var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            bool authenticated = false;
            try
            {
                await ssl.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.None,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    },
                    _stop.Token);
                authenticated = true;
                _handshake.TrySetResult();
            }
            catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException
                or ObjectDisposedException or SocketException)
            {
                // The client refused the certificate or closed the connection.
            }

            if (authenticated)
            {
                byte[] buffer = new byte[4096];
                try
                {
                    while (true)
                    {
                        int read = await ssl.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                            break;
                        Interlocked.Add(ref _applicationBytes, read);
                        _applicationBytesSeen.TrySetResult();
                        if (_closeAtFirstBytes)
                            break;
                    }
                }
                catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException
                    or ObjectDisposedException or InvalidOperationException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException
            or ObjectDisposedException)
        {
        }
        finally
        {
            client.Dispose();
            lock (_lock)
            {
                _active--;
                if (_active == 0)
                    _idle.TrySetResult();
            }
        }
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }
}
