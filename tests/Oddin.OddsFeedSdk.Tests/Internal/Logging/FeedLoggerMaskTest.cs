using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

public class FeedLoggerMaskTest : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly ClientRecorder _client = new();
    private readonly TestClientFactory _clientFactory;
    private readonly FakeTimeProvider _clock = new(Start);

    public FeedLoggerMaskTest() => _clientFactory = new TestClientFactory(_client);

    [Fact]
    public async Task TheTextValuesAndTheExceptionAreMaskedBeforeTheClientGetsTheLine()
    {
        const string token = "dummy-secret-7Qx9\"'\\%2f+/@";
        var factory = Assert.IsType<FeedLoggerFactory>(FeedLoggerFactory.For(_clientFactory, token, _clock));
        ILogger logger = factory.CreateLogger("test");
        var state = new[]
        {
            new KeyValuePair<string, object?>("What", "value " + token),
            new KeyValuePair<string, object?>("Count", 42),
            new KeyValuePair<string, object?>("{OriginalFormat}", "The {What} failed {Count} " + token)
        };
        var exception = new CleanToStringException("outer clean", new ArgumentException("inner " + token));

        logger.Log(LogLevel.Warning, new EventId(1), state, exception, (_, _) => "text " + token);
        ClientLine line = await _client.NextAsync("the masked line");

        Assert.Equal("text <access token>", line.Text);
        Assert.Equal("text <access token>", line.StateText);
        Assert.Empty(TokenForms.In(line.Text, token));
        Assert.Empty(TokenForms.In(line.StateText, token));
        var received = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(line.State);
        Assert.Equal("value <access token>", received[0].Value);
        Assert.Equal(42, received[1].Value);
        Assert.Equal("The {What} failed {Count} <access token>", received[2].Value);
        foreach (var pair in received)
        {
            if (pair.Value is string value)
                Assert.Empty(TokenForms.In(value, token));
        }

        var maskedException = Assert.IsType<MaskedException>(line.Exception);
        foreach (Exception each in TokenForms.Reachable(maskedException))
        {
            Assert.Empty(TokenForms.In(each.ToString(), token));
            Assert.Empty(TokenForms.In(each.Message, token));
        }

        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheLossReportIsMasked()
    {
        const string token = "lines";
        var factory = new FeedLoggerFactory(_clientFactory, new TokenMask(token), _clock, capacity: 1);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, _, _) =>
        {
            if (call == 1)
                gate.Enter(cancellation);
        };

        logger.Warning("first line");
        await gate.Entered.OrHang("the log thread in the client's logger");
        logger.Warning("queued");
        logger.Warning("dropped");
        gate.Release();

        await _client.WaitForLinesAsync(3, "the lines and the loss report");
        ClientLine report = Assert.Single(_client.History, line => line.Category == "Oddin.OddsFeedSdk");
        Assert.Empty(TokenForms.In(report.Text, token));
        Assert.Contains("<access token>", report.Text);
        Assert.Empty(TokenForms.In(report.StateText, token));
        var received = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(report.State);
        foreach (var pair in received)
        {
            if (pair.Value is string value)
                Assert.Empty(TokenForms.In(value, token));
        }

        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AMaskThatThrowsCountsTheLineAsFailedAndTheNextOneStillArrives()
    {
        const string token = "dummy-secret-7Qx9";
        var factory = new FeedLoggerFactory(_clientFactory, new TokenMask(token), _clock);
        ILogger logger = factory.CreateLogger("test");
        // the log thread waits for a line only once it is done with the failed one
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.BeforeWait = () => failed.TrySetResult();
        logger.Log(LogLevel.Warning, new EventId(1), "state", null, (_, _) => null!);
        await failed.Task.OrHang("the end of the failed line");
        logger.Warning("value " + token);

        ClientLine line = await _client.NextAsync("the line after the failed one");
        Assert.Equal("value <access token>", line.Text);
        Assert.Equal("value <access token>", line.StateText);

        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        Assert.Equal(1, factory.Failed);
        Assert.Equal(0, factory.Dropped);
        Assert.Equal(1, _client.LogCalls);
        Assert.Single(_client.History);
    }

    public void Dispose()
    {
        _clientFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class CleanToStringException : Exception
    {
        internal CleanToStringException(string message, Exception inner)
            : base(message, inner)
        {
        }

        public override string ToString() => Message;
    }
}
