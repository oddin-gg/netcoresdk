using System.Text.Json;
using Oddin.OddsFeedSdk.TestFakes;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The part of the broker one test has for itself.</summary>
public sealed class BrokerSpace : IAsyncDisposable
{
    internal const string Exchange = "oddinfeed";

    private readonly FakeBroker _broker;
    private readonly TimeProvider _clock;
    private readonly Relay _relay;
    private int _disposed;

    internal BrokerSpace(
        FakeBroker broker,
        int bookmakerId,
        string virtualHost,
        string token,
        TimeProvider clock,
        Relay relay)
    {
        _broker = broker;
        BookmakerId = bookmakerId;
        VirtualHost = virtualHost;
        Token = token;
        _clock = clock;
        _relay = relay;
    }

    public int BookmakerId { get; }

    public string VirtualHost { get; }

    public string Token { get; }

    public string Host { get; } = "127.0.0.1";

    public int Port => _relay.Port;

    /// <summary>Publishes a message with the stamp of the clock; throws when no queue takes it.</summary>
    public Task PublishAsync(string message, string? node = null) =>
        PublishAsync(message, node, expectRouted: true);

    /// <summary>Publishes a message that nobody is to get; throws when a queue takes it.</summary>
    public Task PublishUnroutedAsync(string message, string? node = null) =>
        PublishAsync(message, node, expectRouted: false);

    /// <summary>Resets the connections of this test, without a goodbye from the broker.</summary>
    public void CutConnections() => _relay.Cut();

    /// <summary>The broker closes the connections of this test in order (320).</summary>
    public async Task CloseConnectionsAsync()
    {
        var result = await _broker.ExecAsync(
            ["rabbitmqctl", "close_all_connections", "--vhost", VirtualHost, "closed by the fake broker"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl close_all_connections failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
    }

    /// <summary>The broker closes the channel that consumes from the queue (406); its connection stays.</summary>
    public async Task CloseChannelAsync(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        // No command closes one channel. An acknowledgement of a delivery that never was makes the broker do it.
        var script =
            "[begin {_, Pid} = lists:keyfind(channel_pid,1,C), {_, {resource,_,_,Name}} = lists:keyfind(queue_name,1,C), case Name of <<\""
            + queue
            + "\">> -> rabbit_channel_common:do(Pid, {'basic.ack', 987654321, false}), closed; _ -> skip end end || C <- rabbit_amqqueue:consumers_all(<<\""
            + VirtualHost
            + "\">>)].";
        var result = await _broker.ExecAsync(["rabbitmqctl", "eval", script]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl eval failed with {result.ExitCode} closing {queue}: {result.Stdout} {result.Stderr}");
        if (!result.Stdout.Contains("closed", StringComparison.Ordinal))
            throw new InvalidOperationException($"no channel consumes from {queue}: {result.Stdout} {result.Stderr}");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var errors = new List<Exception>();
        try
        {
            await _relay.DisposeAsync();
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        try
        {
            await _broker.SendCheckedAsync(
                HttpMethod.Delete,
                $"api/vhosts/{Uri.EscapeDataString(VirtualHost)}");
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        _broker.ForgetToken(Token);
        if (errors.Count > 0)
            throw new AggregateException("disposing the broker space failed", errors);
    }

    private async Task PublishAsync(string message, string? node, bool expectRouted)
    {
        ArgumentNullException.ThrowIfNull(message);
        var now = _clock.GetUtcNow();
        var stamped = FeedMessages.Stamped(message, now.ToUnixTimeMilliseconds(), TimeSpan.Zero);
        var routingKey = node is null ? FeedMessages.RoutingKey(stamped) : FeedMessages.RoutingKey(stamped, node);
        var path = $"api/exchanges/{Uri.EscapeDataString(VirtualHost)}/{Exchange}/publish";
        var (status, body) = await _broker.SendAsync(
            HttpMethod.Post,
            path,
            new
            {
                routing_key = routingKey,
                payload = stamped,
                payload_encoding = "string",
                properties = new
                {
                    timestamp = now.ToUnixTimeSeconds(),
                    content_type = "application/xml",
                },
            });
        if (status != 200)
            throw new InvalidOperationException($"publishing {routingKey} answered {status} {body}");
        bool routed;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("routed", out var routedElement)
                || routedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new InvalidOperationException($"publishing {routingKey} answered {status} {body}");
            }
            routed = routedElement.GetBoolean();
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException($"publishing {routingKey} answered {status} {body}", error);
        }
        if (routed != expectRouted)
        {
            throw new InvalidOperationException(expectRouted
                ? $"no queue took the message with routing key {routingKey}"
                : $"a queue took the unrouted message with routing key {routingKey}");
        }
    }
}
