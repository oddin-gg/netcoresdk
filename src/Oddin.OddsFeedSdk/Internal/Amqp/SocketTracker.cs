using System.Net.Sockets;
using RabbitMQ.Client;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// Makes every socket the library opens for one connection attempt and remembers it, so that a cut resets
/// them all at once, from any thread and as often as wanted. A cut does not wait for the network, and when
/// it returns the sockets it took are reset, also when another call was resetting them.
/// </summary>
internal sealed class SocketTracker
{
    private readonly object _gate = new();
    private readonly object _cutting = new();
    private readonly Action<Socket> _reset;
    private readonly List<Socket> _sockets = [];
    private bool _cut;

    internal SocketTracker(Action<Socket>? reset = null) => _reset = reset ?? Reset;

    internal ITcpClient CreateSocket(AddressFamily family)
    {
        var socket = new Socket(family, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        bool cut;
        lock (_gate)
        {
            _sockets.Add(socket);
            cut = _cut;
        }

        if (cut)
            _reset(socket);
        return new TcpClientAdapter(socket);
    }

    internal void Cut()
    {
        lock (_cutting)
        {
            Socket[] sockets;
            lock (_gate)
            {
                _cut = true;
                sockets = [.. _sockets];
                _sockets.Clear();
            }

            foreach (Socket socket in sockets)
                _reset(socket);
        }
    }

    private static void Reset(Socket socket)
    {
        try
        {
            socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // It has just ended by itself.
        }

        try
        {
            socket.Dispose();
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // It has just ended by itself.
        }
    }
}
