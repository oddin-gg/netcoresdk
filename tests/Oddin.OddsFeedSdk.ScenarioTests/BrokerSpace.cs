using System.Globalization;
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
    private readonly List<string> _tokens = [];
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

    /// <summary>
    /// Publishes a message with the stamp of the clock; throws when no queue takes it.
    /// A test that closes a channel or a connection itself has to wait for its queue to be gone before it
    /// publishes, because the broker refuses a publish in between.
    /// </summary>
    public Task PublishAsync(
        string message,
        string? node = null,
        bool lowPriority = false,
        string? contentEncoding = null) =>
        PublishCoreAsync(message, node, lowPriority, expectRouted: true, contentEncoding, stamp: true);

    /// <summary>Publishes a message as it is, without a stamp of the clock, for a test of its size.</summary>
    public Task PublishAsIsAsync(
        string message,
        string? node = null,
        bool lowPriority = false,
        string? contentEncoding = null) =>
        PublishCoreAsync(message, node, lowPriority, expectRouted: true, contentEncoding, stamp: false);

    /// <summary>Publishes a message that nobody is to get; throws when a queue takes it.</summary>
    public Task PublishUnroutedAsync(string message, string? node = null, bool lowPriority = false) =>
        PublishCoreAsync(message, node, lowPriority, expectRouted: false, contentEncoding: null, stamp: true);

    /// <summary>
    /// Publishes a message as it is, under the routing key the test gives, as the feed routes a message
    /// of a producer whose id the fake does not map to a scope.
    /// </summary>
    internal Task PublishWithKeyAsync(string routingKey, string message) =>
        PublishCoreAsync(message, null, false, expectRouted: true, contentEncoding: null, stamp: false, routingKey);

    /// <summary>Stops the relay forwarding in both directions without closing its connections.</summary>
    internal void PauseForwarding() => _relay.PauseForwarding();

    /// <summary>Resets the client's side only; the broker counts the connection until its heartbeat ends it.</summary>
    internal void CutClientsOnly() => _relay.CutClientsOnly();

    /// <summary>Stops forwarding once the next chunk from the broker has reached the client.</summary>
    internal void PauseAfterNextBrokerChunk() => _relay.PauseAfterNextBrokerChunk();

    internal Task WhenClientBytesAreHeldAsync() => _relay.WhenClientBytesAreHeldAsync();

    /// <summary>Lets the relay forward again.</summary>
    internal void ResumeForwarding() => _relay.ResumeForwarding();

    /// <summary>Completes once every client of the relay has ended its connection.</summary>
    internal Task WhenRelayIdleAsync() => _relay.WhenNoClientsAsync();

    /// <summary>Completes once the relay has accepted a client.</summary>
    internal Task WaitForRelayConnectionAsync() => _relay.WaitForConnectionAsync();

    /// <summary>Completes once the relay has accepted this many clients.</summary>
    internal Task WaitForRelayConnectionsAsync(int count) => _relay.WaitForConnectionsAsync(count);

    /// <summary>Lets this space's broker login accept another token for its virtual host.</summary>
    internal void RegisterToken(string token)
    {
        lock (_tokens)
            _tokens.Add(token);
        _broker.RegisterToken(token, VirtualHost);
    }

    /// <summary>Refuses the login of this token, as a token the broker does not accept.</summary>
    internal void RefuseLogin(string token) => _broker.RefuseLogin(token);

    /// <summary>Refuses the virtual host to this token; the broker's reason then quotes the user.</summary>
    internal void RefuseVirtualHost(string token) => _broker.RefuseVirtualHost(token);

    /// <summary>Refuses this token's declares and binds; the broker closes the channel with a reason quoting the user.</summary>
    internal void RefuseResources(string token) => _broker.RefuseResources(token);

    internal void AllowLogins(string token) => _broker.AllowLogins(token);

    internal void AllowResources(string token) => _broker.AllowResources(token);

    /// <summary>The logins of this token the broker refused so far.</summary>
    internal int RefusedLogins(string token) => _broker.RefusedLogins(token);

    /// <summary>Removes the feed's exchange, as a broker misconfigured for a while would be.</summary>
    internal Task RemoveExchangeAsync() =>
        _broker.SendCheckedAsync(
            HttpMethod.Delete,
            $"api/exchanges/{Uri.EscapeDataString(VirtualHost)}/{Exchange}");

    /// <summary>Declares the feed's exchange again, a durable topic exchange.</summary>
    internal Task RestoreExchangeAsync() =>
        _broker.SendCheckedAsync(
            HttpMethod.Put,
            $"api/exchanges/{Uri.EscapeDataString(VirtualHost)}/{Exchange}",
            new { type = "topic", durable = true });

    /// <summary>The queues the broker named for its clients: their exclusive queues.</summary>
    internal async Task<IReadOnlyList<string>> ClientQueuesAsync()
    {
        var result = await _broker.ExecAsync(
            ["rabbitmqctl", "list_queues", "--quiet", "--no-table-headers", "-p", VirtualHost, "name"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl list_queues failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
        return [.. result.Stdout.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("amq.gen-", StringComparison.Ordinal))];
    }

    /// <summary>Deletes every queue the broker named for its clients, leaving the connections open.</summary>
    internal async Task DeleteClientQueuesAsync()
    {
        foreach (string queue in await ClientQueuesAsync())
            await DeleteQueueAsync(queue);
    }

    /// <summary>
    /// The queue the SDK's own alive consumer reads: the client queue bound to the alive key only.
    /// </summary>
    internal async Task<string> AliveQueueAsync()
    {
        IReadOnlyList<string> alive = await AliveQueuesAsync();
        return alive.Count == 1
            ? alive[0]
            : throw new InvalidOperationException(
                $"expected one queue bound to the alive key only, found {alive.Count}");
    }

    /// <summary>Completes once the alive consumer reads another queue than <paramref name="old"/>.</summary>
    internal async Task WaitForAliveQueueAfterAsync(string old)
    {
        // Each look is a command in the container, so the loop needs no pause; the caller bounds it.
        while (true)
        {
            IReadOnlyList<string> alive = await AliveQueuesAsync();
            if (alive.Count == 1 && alive[0] != old)
                return;
        }
    }

    /// <summary>The client queues with the routing keys bound to each, as the broker lists them.</summary>
    internal async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ClientBindingsAsync()
    {
        var result = await _broker.ExecAsync(
            [
                "rabbitmqctl", "list_bindings", "--quiet", "--no-table-headers", "-p", VirtualHost,
                "source_name", "destination_name", "routing_key",
            ]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl list_bindings failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
        var bindings = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string line in result.Stdout.Split('\n'))
        {
            string[] fields = line.Trim().Split('\t');
            if (fields.Length != 3 || fields[0] != Exchange
                || !fields[1].StartsWith("amq.gen-", StringComparison.Ordinal))
            {
                continue;
            }

            if (!bindings.TryGetValue(fields[1], out List<string>? keys))
            {
                keys = [];
                bindings[fields[1]] = keys;
            }

            keys.Add(fields[2]);
        }

        return bindings.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value,
            StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<string>> AliveQueuesAsync()
    {
        IReadOnlyDictionary<string, IReadOnlyList<string>> bindings = await ClientBindingsAsync();
        return [.. bindings
            .Where(pair => pair.Value.Count == 1 && pair.Value[0] == "-.-.-.alive.#")
            .Select(pair => pair.Key)];
    }

    /// <summary>Deletes a queue from the broker itself, as another connection could not for an exclusive one.</summary>
    public async Task DeleteQueueAsync(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        var script =
            "Q = rabbit_misc:r(<<\"" + VirtualHost + "\">>, queue, <<\"" + queue + "\">>),"
            + " rabbit_amqqueue:with(Q, fun(Queue) -> rabbit_amqqueue:delete(Queue, false, false, <<\"deleted by a test\">>) end).";
        var result = await _broker.ExecAsync(["rabbitmqctl", "eval", script]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl eval failed with {result.ExitCode} deleting {queue}: {result.Stdout} {result.Stderr}");
    }

    /// <summary>Sets a virtual host limit, such as max-connections or max-queues.</summary>
    public async Task SetLimitAsync(string limit, int value)
    {
        ArgumentNullException.ThrowIfNull(limit);
        var limits = "{\"" + limit + "\":" + value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}";
        var result = await _broker.ExecAsync(["rabbitmqctl", "set_vhost_limits", "-p", VirtualHost, limits]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl set_vhost_limits failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
    }

    /// <summary>
    /// Resets the connections of this test, without a goodbye from the broker.
    /// Returns once their queues are gone.
    /// </summary>
    public async Task CutConnectionsAsync()
    {
        var queues = await ListQueuesAsync();
        _relay.Cut();
        foreach (var queue in queues)
            await WaitUntilGoneAsync(queue);
    }

    /// <summary>
    /// The broker closes the connections of this test in order (320).
    /// Returns once their queues are gone.
    /// </summary>
    public async Task CloseConnectionsAsync()
    {
        var queues = await ListQueuesAsync();
        var result = await _broker.ExecAsync(
            ["rabbitmqctl", "close_all_connections", "--vhost", VirtualHost, "closed by the fake broker"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl close_all_connections failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
        foreach (var queue in queues)
            await WaitUntilGoneAsync(queue);
    }

    /// <summary>
    /// The broker closes the channel that consumes from the queue (406); its connection stays.
    /// Returns once the queue is gone.
    /// </summary>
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
        await WaitUntilGoneAsync(queue);
    }

    /// <summary>
    /// What a fault that waits for its queue was told: the queue, and whether the broker still has it.
    /// </summary>
    internal event Action<string, bool>? QueueLookedUp;

    /// <summary>
    /// Makes the queue's record name another process as its exclusive owner, so that the broker keeps the
    /// record when the queue ends; the queue's process is left alone.
    /// </summary>
    internal async Task HoldQueueRecordAsync(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        // The broker removes the record of an ended queue only while its exclusive owner (element 5) is the one the
        // queue's process knew. With the record naming another process, the record stays and the broker refuses
        // a publish until the test removes the record.
        var script =
            "{ok, Q} = rabbit_amqqueue:lookup(rabbit_misc:r(<<\"" + VirtualHost + "\">>, queue, <<\"" + queue + "\">>)),"
            + " Self = self(),"
            + " Held = rabbit_amqqueue:update(amqqueue:get_name(Q), fun(R) -> setelement(5, R, Self) end),"
            + " Self = amqqueue:get_exclusive_owner(Held), held.";
        await EvalAsync(queue, script, "held");
    }

    /// <summary>
    /// Completes once the process of a held queue has ended; only for a held queue, whose record is still there.
    /// </summary>
    internal async Task WhenQueueEndedAsync(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        var script =
            "{ok, Q} = rabbit_amqqueue:lookup(rabbit_misc:r(<<\"" + VirtualHost + "\">>, queue, <<\"" + queue + "\">>)),"
            + " M = monitor(process, amqqueue:get_pid(Q)),"
            + " receive {'DOWN', M, _, _, _} -> ended end.";
        await EvalAsync(queue, script, "ended");
    }

    /// <summary>Removes the record of a held queue.</summary>
    internal async Task ReleaseQueueRecordAsync(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        var script =
            "{ok, Q} = rabbit_amqqueue:lookup(rabbit_misc:r(<<\"" + VirtualHost + "\">>, queue, <<\"" + queue + "\">>)),"
            + " ok = rabbit_amqqueue:internal_delete(Q, <<\"a test\">>), released.";
        await EvalAsync(queue, script, "released");
    }

    /// <summary>The one queue of this test that holds a message, ready or unacknowledged.</summary>
    internal async Task<string> QueueWithMessageAsync()
    {
        var result = await _broker.ExecAsync(
            ["rabbitmqctl", "list_queues", "--quiet", "--no-table-headers", "-p", VirtualHost, "name", "messages"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl list_queues failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
        var names = new List<string>();
        foreach (string line in result.Stdout.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            int tab = trimmed.LastIndexOf('\t');
            if (tab < 0)
                continue;
            long messages = long.Parse(trimmed[(tab + 1)..].Trim(), CultureInfo.InvariantCulture);
            if (messages > 0)
                names.Add(trimmed[..tab].Trim());
        }

        if (names.Count != 1)
            throw new InvalidOperationException(
                $"expected one queue with a message, found {names.Count}: {string.Join(", ", names)}");
        return names[0];
    }

    /// <summary>The deliveries the client queues handed out and did not have acknowledged, all together.</summary>
    public async Task<long> UnacknowledgedAsync()
    {
        var result = await _broker.ExecAsync(
            ["rabbitmqctl", "list_queues", "--quiet", "--no-table-headers", "-p", VirtualHost, "name", "messages_unacknowledged"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl list_queues failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
        long total = 0;
        int queues = 0;
        foreach (string line in result.Stdout.Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("amq.gen-", StringComparison.Ordinal))
                continue;
            queues++;
            int tab = trimmed.LastIndexOf('\t');
            if (tab < 0)
                continue;
            total += long.Parse(trimmed[(tab + 1)..].Trim(), CultureInfo.InvariantCulture);
        }

        if (queues == 0)
            throw new InvalidOperationException("the broker lists no client queue (amq.gen-), so the unacknowledged deliveries cannot be counted");
        return total;
    }

    /// <summary>The client properties of the connections the broker has open, as rabbitmqctl prints them.</summary>
    public async Task<IReadOnlyList<string>> ConnectionPropertiesAsync()
    {
        var result = await _broker.ExecAsync(
            ["rabbitmqctl", "list_connections", "--quiet", "--no-table-headers", "name", "client_properties"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl list_connections failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
        return [.. result.Stdout.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];
    }

    /// <summary>The connections of this test the broker has open.</summary>
    public async Task<int> OpenConnectionsAsync()
    {
        var result = await _broker.ExecAsync(
            ["rabbitmqctl", "list_connections", "--quiet", "--no-table-headers", "name", "vhost"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"rabbitmqctl list_connections failed with {result.ExitCode}: {result.Stdout} {result.Stderr}");
        return result.Stdout.Split('\n').Count(line =>
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
                return false;
            int tab = trimmed.LastIndexOf('\t');
            return tab >= 0 && trimmed[(tab + 1)..].Trim() == VirtualHost;
        });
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
        lock (_tokens)
        {
            foreach (string token in _tokens)
                _broker.ForgetToken(token);
        }
        if (errors.Count > 0)
            throw new AggregateException("disposing the broker space failed", errors);
    }

    private async Task EvalAsync(string queue, string script, string expected)
    {
        var result = await _broker.ExecAsync(["rabbitmqctl", "eval", script]);
        if (result.ExitCode != 0 || !result.Stdout.Contains(expected, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"rabbitmqctl eval failed with {result.ExitCode} expecting {expected} for {queue}: {result.Stdout} {result.Stderr}");
    }

    private async Task<List<string>> ListQueuesAsync()
    {
        var path = $"api/queues/{Uri.EscapeDataString(VirtualHost)}?disable_stats=true&columns=name";
        var (status, body) = await _broker.SendAsync(HttpMethod.Get, path);
        if (status != 200)
            throw new InvalidOperationException($"GET {path} answered {status} {body}");
        using var document = JsonDocument.Parse(body);
        return [.. document.RootElement.EnumerateArray().Select(queue => queue.GetProperty("name").GetString()!)];
    }

    // The broker ends a queue's process before it removes the queue's record, and refuses a publish in between.
    // Asked in that moment for the queue, it may answer 500.
    private async Task WaitUntilGoneAsync(string queue)
    {
        var path = $"api/queues/{Uri.EscapeDataString(VirtualHost)}/{Uri.EscapeDataString(queue)}?disable_stats=true";
        while (true)
        {
            var (status, body) = await _broker.SendAsync(HttpMethod.Get, path);
            if (status == 404)
            {
                QueueLookedUp?.Invoke(queue, false);
                return;
            }
            if (status is not (200 or 500))
                throw new InvalidOperationException($"GET {path} answered {status} {body}");
            QueueLookedUp?.Invoke(queue, true);
#pragma warning disable RS0030 // The broker lives in real time, not by the clock a test may move.
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System);
#pragma warning restore RS0030
        }
    }

    private async Task PublishCoreAsync(
        string message,
        string? node,
        bool lowPriority,
        bool expectRouted,
        string? contentEncoding,
        bool stamp,
        string? routingKey = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var now = _clock.GetUtcNow();
        var stamped = stamp ? FeedMessages.Stamped(message, now.ToUnixTimeMilliseconds(), TimeSpan.Zero) : message;
        routingKey ??= FeedMessages.RoutingKey(stamped, node ?? "-", lowPriority);
        var path = $"api/exchanges/{Uri.EscapeDataString(VirtualHost)}/{Exchange}/publish";
        var properties = new Dictionary<string, object>
        {
            ["timestamp"] = now.ToUnixTimeSeconds(),
            ["content_type"] = "application/xml"
        };
        if (contentEncoding is not null)
            properties["content_encoding"] = contentEncoding;
        var (status, body) = await _broker.SendAsync(
            HttpMethod.Post,
            path,
            new
            {
                routing_key = routingKey,
                payload = stamped,
                payload_encoding = "string",
                properties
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
