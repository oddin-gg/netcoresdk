using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Internal.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>One channel to the broker: its queue, bindings, consumer and acknowledgements.</summary>
internal sealed class RabbitBrokerChannel : IBrokerChannel
{
    private readonly IChannel _channel;
    private readonly RabbitBrokerConnection _connection;
    private readonly IChannelListener _listener;
    private readonly AmqpSettings _settings;
    private readonly TokenMask _mask;
    private readonly TimeProvider _time;
    private readonly ChannelConsumer _consumer;
    private readonly object _gate = new();
    private bool _lost;
    private BrokerFailure? _lossFailure;
    private bool _closeRequested;
    private bool _abandoned;
    private bool _abandonTimedOut;
    private BrokerFailure? _abandonFailure;
    private Task? _endTask;

    internal RabbitBrokerChannel(
        IChannel channel,
        RabbitBrokerConnection connection,
        IChannelListener listener,
        AmqpSettings settings,
        TokenMask mask,
        TimeProvider time,
        BrokerCallbackHandler callbacks)
    {
        _channel = channel;
        _connection = connection;
        _listener = listener;
        _settings = settings;
        _mask = mask;
        _time = time;
        _consumer = new ChannelConsumer(this);
        _channel.CallbackExceptionAsync += callbacks.OnCallbackExceptionAsync;
        _channel.ChannelShutdownAsync += OnChannelShutdownAsync;
    }

    public Task<string> DeclareQueueAsync(CancellationToken cancellationToken) =>
        StepAsync(
            async token =>
            {
                QueueDeclareOk declared = await _channel.QueueDeclareAsync(
                    queue: string.Empty,
                    durable: false,
                    exclusive: true,
                    autoDelete: true,
                    arguments: null,
                    passive: false,
                    noWait: false,
                    cancellationToken: token).ConfigureAwait(false);
                return declared.QueueName;
            },
            cancellationToken);

    public async Task BindQueueAsync(
        string queue,
        string exchange,
        string routingKey,
        CancellationToken cancellationToken)
    {
        await StepAsync(
            async token =>
            {
                await _channel.QueueBindAsync(
                    queue,
                    exchange,
                    routingKey,
                    arguments: null,
                    noWait: false,
                    cancellationToken: token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task QosAsync(ushort prefetch, CancellationToken cancellationToken)
    {
        await StepAsync(
            async token =>
            {
                await _channel.BasicQosAsync(0, prefetch, false, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task ConsumeAsync(string queue, bool autoAck, CancellationToken cancellationToken)
    {
        await StepAsync(
            async token =>
            {
                await _channel.BasicConsumeAsync(
                    queue,
                    autoAck,
                    consumerTag: string.Empty,
                    noLocal: false,
                    exclusive: false,
                    arguments: null,
                    consumer: _consumer,
                    cancellationToken: token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task AckAsync(ulong deliveryTag, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnusable();
        try
        {
            await _channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw Translate(exception, cancellationToken);
        }
    }

    public async Task DeleteQueueAsync(string queue, CancellationToken cancellationToken)
    {
        await StepAsync(
            async token =>
            {
                await _channel.QueueDeleteAsync(
                    queue,
                    ifUnused: false,
                    ifEmpty: false,
                    noWait: false,
                    cancellationToken: token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task CloseAsync()
    {
        long started = _time.GetTimestamp();
        await RabbitBrokerConnection.WaitWithinAsync(EndAsync(), started, _settings.StepLimit, _time)
            .ConfigureAwait(false);
    }

    internal Task EndAsync()
    {
        lock (_gate)
        {
            _closeRequested = true;
            return _endTask ??= Task.Run(EndCoreAsync);
        }
    }

    private async Task EndCoreAsync()
    {
        try
        {
            if (_channel.IsOpen)
                await _channel.CloseAsync(200, "Normal shutdown", abort: true, CancellationToken.None)
                    .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A failed close still leaves the channel to be disposed.
        }

        try
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A failed dispose still leaves the channel's place in the connection.
        }

        _connection.RemoveChannel(this);
    }

    internal void CloseRequested()
    {
        lock (_gate)
            _closeRequested = true;
    }

    private async Task<T> StepAsync<T>(
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfUnusable();
        Task<T>? task = null;
        try
        {
            task = call(cancellationToken);
            return await task.WaitAsync(_settings.StepLimit, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Abandon(timedOut: true);
            if (task is not null)
                RabbitBrokerConnection.Observe(task);
            throw Abandoned();
        }
        catch (Exception exception)
        {
            if (task is not null)
                RabbitBrokerConnection.Observe(task);
            throw Translate(exception, cancellationToken);
        }
    }

    private void ThrowIfUnusable()
    {
        BrokerFailure? failure = null;
        bool timedOut = false;
        bool closed = false;
        lock (_gate)
        {
            if (_lost)
            {
                failure = _lossFailure;
            }
            else if (_abandoned)
            {
                failure = _abandonFailure;
                timedOut = _abandonTimedOut;
            }
            else if (_closeRequested)
            {
                closed = true;
            }
        }

        if (failure is not null)
            throw new BrokerException(failure, timedOut, _connection.IsGone);
        if (closed)
            throw Closed();
    }

    private BrokerException Translate(Exception exception, CancellationToken callerToken)
    {
        if (exception is OperationCanceledException && callerToken.IsCancellationRequested)
        {
            Abandon(timedOut: false);
            throw new OperationCanceledException(callerToken);
        }

        if (exception is OperationCanceledException)
        {
            Abandon(timedOut: true);
            return Abandoned();
        }

        BrokerFailure failure = Failures.FromException(exception, _mask);
        bool timedOut = Failures.IsTimeout(exception, callerToken);
        if (timedOut)
            Abandon(timedOut: true);
        return new BrokerException(failure, timedOut, _connection.IsGone);
    }

    private void Abandon(bool timedOut)
    {
        lock (_gate)
        {
            if (_abandoned)
                return;
            _abandoned = true;
            _abandonTimedOut = timedOut;
            _abandonFailure = new BrokerFailure(
                Failure.Network,
                0,
                _mask.Text(timedOut
                    ? "the channel step ran out of time"
                    : "the outcome of an earlier step on the channel is unknown"),
                null);
        }
    }

    private BrokerException Abandoned()
    {
        BrokerFailure failure;
        bool timedOut;
        lock (_gate)
        {
            failure = _abandonFailure!;
            timedOut = _abandonTimedOut;
        }

        return new BrokerException(failure, timedOut, _connection.IsGone);
    }

    private BrokerException Closed() =>
        new(
            new BrokerFailure(Failure.Network, 0, _mask.Text("the channel was closed"), null),
            timedOut: false,
            connectionLost: _connection.IsGone);

    private bool TakeLoss(BrokerFailure failure)
    {
        bool connectionClosing = _connection.IsClosing;
        lock (_gate)
        {
            if (_lost || _closeRequested || connectionClosing)
                return false;
            _lost = true;
            _lossFailure = failure;
            return true;
        }
    }

    private Task OnChannelShutdownAsync(object sender, ShutdownEventArgs reason)
    {
        BrokerFailure failure = Failures.FromShutdown(reason, _mask);
        if (!TakeLoss(failure))
            return Task.CompletedTask;

        _listener.Lost(failure, _connection.IsGone);
        return Task.CompletedTask;
    }

    private void OnConsumerCancelled()
    {
        var exception = new IOException("the broker cancelled the consumer");
        var failure = new BrokerFailure(
            Failure.Network,
            0,
            _mask.Text(exception.Message),
            _mask.Exception(exception));
        if (!TakeLoss(failure))
            return;

        _listener.Lost(failure, _connection.IsGone);
    }

    private void OnDelivered(
        ulong deliveryTag,
        string routingKey,
        string? contentEncoding,
        long? sentAt,
        ReadOnlyMemory<byte> body)
    {
        lock (_gate)
        {
            if (_lost || _closeRequested || _abandoned)
                return;
        }

        var delivery = new BrokerDelivery(deliveryTag, routingKey, contentEncoding, sentAt, body);
        try
        {
            _listener.Delivered(in delivery);
        }
        catch (Exception exception)
        {
            BrokerFailure failure = Failures.FromException(exception, _mask);
            if (TakeLoss(failure))
                _listener.Lost(failure, _connection.IsGone);
        }
    }

    /// <summary>
    /// When the message was sent, in epoch milliseconds: the broker's <c>timestamp_in_ms</c> header
    /// when it carries one, else the AMQP timestamp property in seconds times 1000, else null. A
    /// header that is null or no number, and a property whose product does not fit a long, are
    /// treated as absent.
    /// </summary>
    internal static long? SentAt(IReadOnlyBasicProperties properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (properties.Headers is { } headers
            && headers.TryGetValue("timestamp_in_ms", out object? value)
            && value is not null)
        {
            string text = value switch
            {
                string s => s,
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
            };
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long millis))
            {
                return millis;
            }
        }

        if (!properties.IsTimestampPresent())
        {
            return null;
        }

        try
        {
            return checked(properties.Timestamp.UnixTime * 1000);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private sealed class ChannelConsumer : IAsyncBasicConsumer
    {
        private readonly RabbitBrokerChannel _owner;

        internal ChannelConsumer(RabbitBrokerChannel owner) => _owner = owner;

        public IChannel? Channel => _owner._channel;

        public Task HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken = default)
        {
            _owner.OnConsumerCancelled();
            return Task.CompletedTask;
        }

        public Task HandleBasicCancelOkAsync(string consumerTag, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task HandleBasicConsumeOkAsync(string consumerTag, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task HandleBasicDeliverAsync(
            string consumerTag,
            ulong deliveryTag,
            bool redelivered,
            string exchange,
            string routingKey,
            IReadOnlyBasicProperties properties,
            ReadOnlyMemory<byte> body,
            CancellationToken cancellationToken = default)
        {
            long? sentAt = SentAt(properties);
            _owner.OnDelivered(deliveryTag, routingKey, properties.ContentEncoding, sentAt, body);
            return Task.CompletedTask;
        }

        public Task HandleChannelShutdownAsync(object channel, ShutdownEventArgs reason) => Task.CompletedTask;
    }
}
