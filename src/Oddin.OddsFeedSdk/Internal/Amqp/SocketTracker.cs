using System.Net.Sockets;
using RabbitMQ.Client;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// Makes every socket the library opens for one connection attempt and remembers it, so that a cut resets
/// them all at once, from any thread and as often as wanted, without waiting.
/// </summary>
internal sealed class SocketTracker
{
    private readonly object _gate = new();
    private readonly List<Socket> _sockets = [];
    private bool _cut;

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
            Reset(socket);
        return new TcpClientAdapter(socket);
    }

    internal void Cut()
    {
        Socket[] sockets;
        lock (_gate)
        {
            _cut = true;
            sockets = [.. _sockets];
            _sockets.Clear();
        }

        foreach (Socket socket in sockets)
            Reset(socket);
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
