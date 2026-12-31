using System.Collections;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

/// <summary>
/// The logger the SDK's code calls: its level, its scope, the state and the context it hands to the
/// client's logger, and the order of the lines.
/// </summary>
public class FeedLoggerTest : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly ClientRecorder _client = new();
    private readonly TestClientFactory _clientFactory;
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly TokenMask _mask = new("dummy-secret-7Qx9");

    public FeedLoggerTest() => _clientFactory = new TestClientFactory(_client);

    [Fact]
    public void IsEnabledIsTrueForEveryLevelButNone()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        Assert.True(logger.IsEnabled(LogLevel.Trace));
        Assert.True(logger.IsEnabled(LogLevel.Debug));
        Assert.True(logger.IsEnabled(LogLevel.Information));
        Assert.True(logger.IsEnabled(LogLevel.Warning));
        Assert.True(logger.IsEnabled(LogLevel.Error));
        Assert.True(logger.IsEnabled(LogLevel.Critical));
        Assert.False(logger.IsEnabled(LogLevel.None));
        factory.Dispose();
    }

    [Fact]
    public async Task BeginScopeReturnsANoOpScope()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        using (IDisposable? scope = logger.BeginScope("sdk-scope"))
        {
            Assert.NotNull(scope);
            logger.Information("line");
        }

        ClientLine line = await _client.NextAsync("the line");
        Assert.Equal("line", line.Text);
        Assert.Null(line.Scope);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheStateIsCopiedWithTheValuesAndTheOriginalFormatLast()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        var state = new TestState(
            new KeyValuePair<string, object?>("What", "thing"),
            new KeyValuePair<string, object?>("Count", 42),
            new KeyValuePair<string, object?>("{OriginalFormat}", "The {What} failed {Count}"));
        var exception = new InvalidOperationException("boom");

        logger.Log(LogLevel.Warning, new EventId(3, "Evt"), state, exception, (_, _) => "formatted text");
        ClientLine line = await _client.NextAsync("the line");
        Assert.NotSame(state, line.State);
        var received = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(line.State);
        Assert.Equal(3, received.Count);
        Assert.Equal("What", received[0].Key);
        Assert.Equal("thing", received[0].Value);
        Assert.Equal("Count", received[1].Key);
        Assert.Equal(42, received[1].Value);
        Assert.Equal("{OriginalFormat}", received[2].Key);
        Assert.Equal("The {What} failed {Count}", received[2].Value);
        Assert.Equal("formatted text", line.Text);
        Assert.Equal("formatted text", line.StateText);
        Assert.Equal("formatted text", line.State.ToString());
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AStateThatIsNotAListIsOnlyTheText()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        logger.Log(LogLevel.Information, new EventId(4), "plain state", null, (_, _) => "the text");
        ClientLine line = await _client.NextAsync("the line");
        var received = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(line.State);
        Assert.Single(received);
        Assert.Equal("{OriginalFormat}", received[0].Key);
        Assert.Equal("the text", received[0].Value);
        Assert.Equal("the text", line.StateText);
        Assert.Equal("the text", line.Text);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task EventIdExceptionAndLevelArePassedOnUnchanged()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        var exception = new InvalidOperationException("boom");
        logger.Log(LogLevel.Error, new EventId(42, "NamedEvent"), "state", exception, (state, _) => state);
        ClientLine line = await _client.NextAsync("the line");
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Equal(42, line.EventId.Id);
        Assert.Equal("NamedEvent", line.EventId.Name);
        Assert.Same(exception, line.Exception);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheFormatterGivenToTheClientReturnsTheText()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        var state = new TestState(
            new KeyValuePair<string, object?>("{OriginalFormat}", "the template"));
        logger.Log(LogLevel.Information, new EventId(5), state, null, (_, _) => "the formatted text");
        ClientLine line = await _client.NextAsync("the line");
        Assert.Equal("the formatted text", line.Text);
        Assert.Equal("the formatted text", line.StateText);
        Assert.Equal("the formatted text", line.State.ToString());
        Assert.Equal("the template", ((IReadOnlyList<KeyValuePair<string, object?>>)line.State)[0].Value);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheClientLoggerSeesTheCallersScopeAndActivity()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        TestClientLogger clientLogger = _clientFactory.LoggerFor("test");

        using (clientLogger.BeginScope("client-scope"))
        using (var activity = new Activity("caller-activity").Start())
        {
            logger.Information("in scope");
        }

        ClientLine line = await _client.NextAsync("the line in scope");
        Assert.Equal("client-scope", line.Scope);
        Assert.Equal("caller-activity", line.ActivityName);

        logger.Information("out of scope");
        ClientLine after = await _client.NextAsync("the line out of scope");
        Assert.Null(after.Scope);
        Assert.NotEqual("caller-activity", after.ActivityName);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task ACallerWithSuppressedExecutionContextFlowIsServed()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        TestClientLogger clientLogger = _clientFactory.LoggerFor("test");

        using (clientLogger.BeginScope("caller-scope"))
        {
            using (ExecutionContext.SuppressFlow())
            {
                logger.Information("suppressed");
            }
        }

        ClientLine line = await _client.NextAsync("the suppressed line");
        Assert.Equal("suppressed", line.Text);
        Assert.Null(line.Scope);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task WhatTheClientLeavesSetDoesNotReachALineOfACallerWithSuppressedFlow()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        TestClientLogger clientLogger = _clientFactory.LoggerFor("test");
        _client.OnCreate = _ => clientLogger.BeginScope("left open by CreateLogger");
        _client.OnLog = (call, _, _) =>
        {
            if (call == 1)
            {
                clientLogger.BeginScope("left open by Log");
            }
        };

        using (ExecutionContext.SuppressFlow())
        {
            logger.Information("one");
            logger.Information("two");
        }

        await _client.NextAsync("the first line");
        ClientLine second = await _client.NextAsync("the second line");
        Assert.Null(second.Scope);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheLogThreadHoldsNoContextOfTheFirstCaller()
    {
        FeedLoggerFactory factory = Create(capacity: 1);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, _, _) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        // the loss report is the thread's own line, so it shows the context the thread itself has
        using (var activity = new Activity("first-caller").Start())
        {
            logger.Warning("first line");
        }

        await gate.Entered.OrHang("the log thread in the client's logger");
        logger.Warning("queued");
        logger.Warning("dropped");
        gate.Release();

        ClientLine first = await _client.NextAsync("the first line");
        Assert.Equal("first-caller", first.ActivityName);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        ClientLine report = Assert.Single(_client.History, line => line.Category == "Oddin.OddsFeedSdk");
        Assert.Null(report.ActivityName);
    }

    [Fact]
    public async Task LinesOfTwoCategoriesAndTwoCallingThreadsKeepEachThreadsOrder()
    {
        FeedLoggerFactory factory = Create(1000);
        ILogger a = factory.CreateLogger("a");
        ILogger b = factory.CreateLogger("b");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = TestContext.Current.CancellationToken;

        Task t0 = Task.Run(
            async () =>
            {
                await start.Task;
                for (int i = 0; i < 50; i++)
                {
                    (i % 2 == 0 ? a : b).Information("t0-" + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation);
        Task t1 = Task.Run(
            async () =>
            {
                await start.Task;
                for (int i = 0; i < 50; i++)
                {
                    (i % 2 == 0 ? b : a).Information("t1-" + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation);
        start.SetResult();
        await Task.WhenAll(t0, t1).OrHang("the two calling threads");
        await _client.WaitForLinesAsync(100, "all lines");

        IReadOnlyList<ClientLine> history = _client.History;
        foreach (string thread in new[] { "t0", "t1" })
        {
            List<int> indexes = history
                .Where(line => line.Text.StartsWith(thread + "-", StringComparison.Ordinal))
                .Select(line => int.Parse(line.Text[(thread.Length + 1)..], CultureInfo.InvariantCulture))
                .ToList();
            Assert.Equal(Enumerable.Range(0, 50).ToList(), indexes);
        }

        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public void CreateLoggerReturnsOneLoggerPerCategoryName()
    {
        FeedLoggerFactory factory = Create();
        ILogger a1 = factory.CreateLogger("a");
        ILogger a2 = factory.CreateLogger("a");
        ILogger b = factory.CreateLogger("b");
        Assert.Same(a1, a2);
        Assert.NotSame(a1, b);
        Assert.Equal(0, _client.CreateCalls);
        factory.Dispose();
    }

    [Fact]
    public async Task TheClientLoggerIsCreatedOncePerCategory()
    {
        FeedLoggerFactory factory = Create();
        ILogger a = factory.CreateLogger("a");
        ILogger b = factory.CreateLogger("b");
        a.Information("one");
        a.Information("two");
        await _client.WaitForLinesAsync(2, "two lines of a");
        Assert.Equal(1, _client.CreateCalls);

        b.Information("three");
        await _client.WaitForLinesAsync(3, "a line of b");
        Assert.Equal(2, _client.CreateCalls);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task ALineTheClientDoesNotWantIsFilteredByItsIsEnabled()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        _client.IsEnabled = level => level >= LogLevel.Warning;

        logger.Information("filtered");
        logger.Warning("kept");
        ClientLine line = await _client.NextAsync("the kept line");
        Assert.Equal("kept", line.Text);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal(1, _client.LogCalls);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheClientsIsEnabledSeesTheCallersActivity()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        _client.IsEnabled = level => level != LogLevel.Information || Activity.Current?.OperationName == "wanted";

        using (new Activity("wanted").Start())
        {
            logger.Information("inside");
        }

        logger.Information("outside");
        logger.Warning("kept");

        ClientLine line = await _client.NextAsync("the line inside");
        Assert.Equal("inside", line.Text);
        ClientLine kept = await _client.NextAsync("the warning");
        Assert.Equal("kept", kept.Text);
        Assert.Equal(2, _client.LogCalls);
        Assert.DoesNotContain(_client.History, received => received.Text == "outside");
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    private FeedLoggerFactory Create(int capacity = FeedLoggerFactory.Capacity)
        => new(_clientFactory, _mask, _clock, capacity);

    public void Dispose()
    {
        _clientFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class TestState : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _pairs;

        internal TestState(params KeyValuePair<string, object?>[] pairs) => _pairs = pairs;

        public int Count => _pairs.Length;

        public KeyValuePair<string, object?> this[int index] => _pairs[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
            => ((IEnumerable<KeyValuePair<string, object?>>)_pairs).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => _pairs.GetEnumerator();
    }
}
