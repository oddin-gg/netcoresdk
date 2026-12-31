using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Logging;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>What the client logs of a callback's failure, without the token it names the channel by.</summary>
public class RedactingExceptionHandlerTest
{
    private const string Token = "secret-token";
    private const string ChannelName = "AMQChannel(amqp://secret-token@mq.example.invalid:5671//oddinfeed/53,1)";

    [Fact]
    public void TheClientsReportOfAFailedConsumerDoesNotTellTheToken()
    {
        var logger = new RecordingLogger();
        var handler = new BrokerCallbackHandler(logger, new TokenMask(Token));
        handler.Log(
            ChannelName + " threw an exception",
            new InvalidOperationException("the consumer of secret-token failed"));
        var line = Assert.Single(logger.Lines);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.DoesNotContain(Token, line.Text);
        Assert.Contains("amqp://<access token>@mq.example.invalid", line.Text);
        Assert.NotNull(line.Exception);
        Assert.DoesNotContain(Token, line.Exception!.Message);
        Assert.Contains("the consumer of <access token> failed", line.Exception.Message);
    }

    [Fact]
    public void AClientCallbackThatKeepsFailingIsAnErrorTheFirstAndEveryThousandthAndDebugOtherwise()
    {
        var logger = new RecordingLogger();
        var handler = new BrokerCallbackHandler(logger, new TokenMask(Token));
        for (int failure = 0; failure < 1_001; failure++)
        {
            handler.Log(
                ChannelName + " threw an exception",
                new InvalidOperationException("the consumer of secret-token failed"));
        }

        Assert.Equal(2, logger.Lines.Count(line => line.Level == LogLevel.Error));
        Assert.Equal(999, logger.Lines.Count(line => line.Level == LogLevel.Debug));
        Assert.All(logger.Lines, line =>
        {
            Assert.DoesNotContain(Token, line.Text);
            Assert.NotNull(line.Exception);
            Assert.DoesNotContain(Token, line.Exception!.Message);
        });
    }

    [Fact]
    public void TheExceptionOfACallbackFailureLoggedAtDebugDoesNotTellTheToken()
    {
        var logger = new RecordingLogger();
        var handler = new BrokerCallbackHandler(logger, new TokenMask(Token));
        for (int failure = 0; failure < 3; failure++)
        {
            handler.Log(
                ChannelName + " threw an exception",
                new InvalidOperationException("the consumer of secret-token failed"));
        }

        Assert.Equal(2, logger.Lines.Count(line => line.Level == LogLevel.Debug));
        Assert.Equal(3, logger.Lines.Count);
        Assert.All(logger.Lines, line =>
        {
            Assert.NotNull(line.Exception);
            Assert.DoesNotContain(Token, line.Exception!.ToString());
            Assert.Contains("the consumer of <access token> failed", line.Exception.Message);
        });
    }

    [Fact]
    public async Task TheCallbackEventNamesItsContextAndConsumer()
    {
        var logger = new RecordingLogger();
        var handler = new BrokerCallbackHandler(logger, new TokenMask(Token));
        var args = CallbackExceptionEventArgs.Build(
            new InvalidOperationException("the consumer of secret-token failed"),
            "Deliver",
            ChannelName,
            TestContext.Current.CancellationToken);
        await handler.OnCallbackExceptionAsync(null, args);
        var line = Assert.Single(logger.Lines);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.DoesNotContain(Token, line.Text);
        Assert.Contains("Deliver", line.Text);
        Assert.Contains("amqp://<access token>@mq.example.invalid", line.Text);
        Assert.DoesNotContain(Token, line.Exception!.ToString());
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Text, Exception? Exception)> _lines = new();

        internal IReadOnlyList<(LogLevel Level, string Text, Exception? Exception)> Lines
        {
            get
            {
                lock (_lines)
                    return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
                _lines.Add((logLevel, formatter(state, exception), exception));
        }
    }
}
