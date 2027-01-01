using System.Net;
using System.Net.Sockets;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>What the relay itself promises the tests, against a plain listener in place of the broker.</summary>
public sealed class RelayTest : IDisposable
{
    private readonly TcpListener _broker = new(IPAddress.Loopback, 0);

    public RelayTest() => _broker.Start();

    /// <summary>A relay that holds bytes back does not read, so the end of the client has to be noted by the cut.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClientCutWhileItsBytesAreHeldCountsAsEnded(bool clientsOnly)
    {
        await using var relay = new Relay("127.0.0.1", ((IPEndPoint)_broker.LocalEndpoint).Port);
        using Socket client = await ConnectAsync(relay);
        using Socket broker = await _broker.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the broker's side");
        relay.PauseForwarding();
        await client.SendAsync(new byte[] { 1 }, TestContext.Current.CancellationToken).AsTask().OrHang("the client's byte");
        await relay.WhenClientBytesAreHeldAsync().OrHang("the held byte");

        if (clientsOnly)
            relay.CutClientsOnly();
        else
            relay.Cut();

        await relay.WhenNoClientsAsync().OrHang("no client left");
    }

    [Fact]
    public async Task ItIsIdleOnlyOnceTheLastClientEndedWhateverTheBrokerStillHolds()
    {
        await using var relay = new Relay("127.0.0.1", ((IPEndPoint)_broker.LocalEndpoint).Port);
        using Socket first = await ConnectAsync(relay);
        using Socket second = await ConnectAsync(relay);
        await relay.WaitForConnectionsAsync(2).OrHang("both clients");
        using Socket one = await _broker.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask().OrHang("one broker side");
        using Socket other = await _broker.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the other broker side");

        first.Dispose();
        // the relay passed the first client's end on, so it has counted it
        int ended = await (await Task.WhenAny(ReadAsync(one), ReadAsync(other)).OrHang("the first client's end"));
        Assert.Equal(0, ended);
        Assert.False(relay.WhenNoClientsAsync().IsCompleted);

        second.Dispose();
        await relay.WhenNoClientsAsync().OrHang("no client left");
    }

    public void Dispose() => _broker.Dispose();

    private static async Task<Socket> ConnectAsync(Relay relay)
    {
        var client = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, relay.Port, TestContext.Current.CancellationToken).AsTask().OrHang("the connect");
        return client;
    }

    private static async Task<int> ReadAsync(Socket socket)
    {
        try
        {
            return await socket.ReceiveAsync(new byte[1]);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // the test is over
            return -1;
        }
    }
}
