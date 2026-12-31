using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;
using Oddin.OddsFeedSdk.TestFakes;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

internal static class BrokerClient
{
    public static ConnectionFactory Factory(BrokerSpace space)
    {
        return new ConnectionFactory
        {
            HostName = space.Host,
            Port = space.Port,
            UserName = space.Token,
            Password = string.Empty,
            VirtualHost = space.VirtualHost,
            AutomaticRecoveryEnabled = false,
            Ssl = new SslOption
            {
                Enabled = true,
                ServerName = space.Host,
                CertificateValidationCallback = Validate,
            },
        };
    }

    public static async Task<IConnection> ConnectAsync(BrokerSpace space) =>
        await Factory(space).CreateConnectionAsync(TestContext.Current.CancellationToken);

    public static Task<QueueConsumer> ConsumeAsync(IConnection connection) =>
        ConsumeAsync(connection, ["#"]);

    public static async Task<QueueConsumer> ConsumeAsync(IConnection connection, IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(keys);
        var cancellation = TestContext.Current.CancellationToken;
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellation);
        var queue = await channel.QueueDeclareAsync(cancellationToken: cancellation);
        foreach (var key in keys)
        {
            await channel.QueueBindAsync(
                queue.QueueName,
                "oddinfeed",
                key,
                cancellationToken: cancellation);
        }
        var inbox = Channel.CreateUnbounded<ReceivedMessage>(
            new UnboundedChannelOptions { SingleReader = true });
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, e) =>
        {
            inbox.Writer.TryWrite(new ReceivedMessage(
                e.RoutingKey,
                Encoding.UTF8.GetString(e.Body.Span),
                e.BasicProperties.Timestamp.UnixTime,
                e.BasicProperties.ContentType));
            return Task.CompletedTask;
        };
        await channel.BasicConsumeAsync(
            queue.QueueName,
            autoAck: true,
            consumer,
            cancellationToken: cancellation);
        return new QueueConsumer(channel, queue.QueueName, inbox.Reader);
    }

    public static string EventMessage(string eventId) =>
        $"<odds_change product=\"2\" event_id=\"{eventId}\" timestamp=\"0\"/>";

    public static string EventIdOf(string body) =>
        XDocument.Parse(body).Root!.Attribute("event_id")!.Value;

    internal static bool Validate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors)
    {
        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            return false;
        using var presented = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var built = new X509Chain();
        built.ChainPolicy = TestCertificates.CreateChainPolicy();
        return built.Build(presented);
    }
}

internal sealed record ReceivedMessage(string RoutingKey, string Body, long Timestamp, string? ContentType);

internal sealed class QueueConsumer : IAsyncDisposable
{
    private readonly ChannelReader<ReceivedMessage> _messages;

    public QueueConsumer(IChannel channel, string queue, ChannelReader<ReceivedMessage> messages)
    {
        Channel = channel;
        Queue = queue;
        _messages = messages;
    }

    public IChannel Channel { get; }

    public string Queue { get; }

    public async Task<ReceivedMessage> NextAsync(string what) =>
        await _messages.ReadAsync().AsTask().OrHang(what);

    public async ValueTask DisposeAsync() => await Channel.DisposeAsync();
}
