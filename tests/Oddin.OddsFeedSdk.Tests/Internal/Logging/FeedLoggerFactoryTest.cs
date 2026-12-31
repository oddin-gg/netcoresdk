using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

/// <summary>
/// The bounded queue in front of the client's logger: every call of the SDK returns in bounded time
/// and never throws, whatever the client's factory and logger do; a line is either handed to the
/// client in order, filtered by its level, or counted.
/// </summary>
public class FeedLoggerFactoryTest : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    private const string ReportCategory = "Oddin.OddsFeedSdk";
    private static readonly string[] FirstThenFromClient = { "first", "from the client" };
    private static readonly string[] FirstThenFromCreate = { "first", "from create" };
    private static readonly string[] FirstThenFromEnabled = { "first", "from enabled" };
    private static readonly string[] OneTwoThree = { "one", "two", "three" };

    private readonly ClientRecorder _client = new();
    private readonly TestClientFactory _clientFactory;
    private readonly FakeTimeProvider _clock = new(Start);

    public FeedLoggerFactoryTest() => _clientFactory = new TestClientFactory(_client);

    [Fact]
    public void ForWithoutAClientReturnsNullLoggerFactoryAndStartsNoThread()
    {
        ILoggerFactory none = FeedLoggerFactory.For(null, _clock);
        Assert.Same(NullLoggerFactory.Instance, none);
        ILogger logger = none.CreateLogger("test");
        logger.Warning("nothing");
        Assert.Equal(0, _client.CreateCalls);
        Assert.Equal(0, _client.LogCalls);
        Assert.Empty(_client.History);

        ILoggerFactory wrapped = FeedLoggerFactory.For(_clientFactory, _clock);
        var factory = Assert.IsType<FeedLoggerFactory>(wrapped);
        Assert.False(factory.ThreadStarted());
        factory.Dispose();
    }

    [Fact]
    public async Task NoThreadStartsBeforeTheFirstLine()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        Assert.False(factory.ThreadStarted());
        Assert.False(factory.Running());

        logger.Warning("first");
        ClientLine line = await _client.NextAsync("the first line");
        Assert.Equal("first", line.Text);
        Assert.True(factory.ThreadStarted());
        Assert.True(factory.Running());

        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        await factory.Drained.OrHang("the thread's end");
        Assert.False(factory.Running());
    }

    [Fact]
    public async Task TheLogThreadIsOneBackgroundThreadNamedOddsfeedLog()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        for (int i = 0; i < 20; i++)
        {
            logger.Warning("line " + i.ToString(CultureInfo.InvariantCulture));
        }

        await _client.WaitForLinesAsync(20, "all lines");
        IReadOnlyList<ClientLine> history = _client.History;
        Assert.All(history, line =>
        {
            Assert.Equal("oddsfeed-log", line.ThreadName);
            Assert.True(line.IsBackground);
            Assert.False(line.IsThreadPoolThread);
        });
        Assert.Single(history.Select(line => line.ThreadId).Distinct());
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task ALongLineOfNeverReturningLogCallsReturnsAndCloseEndsAtTheTimeout()
    {
        const int capacity = 5;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }

                for (int i = 0; i < 10; i++)
                {
                    logger.Warning("dropped " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(10, factory.Dropped);

        Task close = factory.CloseAsync(TimeSpan.FromSeconds(30));
        Assert.False(close.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(30));
        await close.OrHang("the close at the timeout");
        Assert.Equal(10 + capacity, factory.Dropped);

        gate.Release();
        await factory.Drained.OrHang("the log thread's end");
        Assert.False(factory.Running());
        await _client.WaitForLinesAsync(2, "the blocking line and the loss report");
        IReadOnlyList<ClientLine> history = _client.History;
        Assert.Equal("blocking", history[0].Text);
        ClientLine report = history[1];
        Assert.Equal(ReportCategory, report.Category);
        Assert.Equal(LogLevel.Warning, report.Level);
        Assert.Equal(10L, Assert.IsType<long>(ValueOf(report, "Dropped")));
    }

    [Fact]
    public async Task TheRecoveryActorKeepsHandlingFactsWhileTheClientLoggerNeverReturns()
    {
        FeedLoggerFactory factory = Create(capacity: 4);
        ILogger logger = factory.CreateLogger("Oddin.OddsFeedSdk.Internal.Recovery");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        var clock = new FakeTimeProvider(Start);
        var producers = new ProducersType(Harness.List(4320), clock);
        var requests = new FakeRequests();
        var told = new Told();
        var actor = new RecoveryActor(
            producers,
            Harness.Settings() with { NodeId = null },
            requests,
            told,
            FeedClock.Following(clock),
            logger);
        ISessionFacts session = actor.OpenSession(
            new SessionInfo(1, MessageInterest.AllMessages, true),
            new FakeTransport());
        actor.Start();
        actor.Up();
        session.SnapshotComplete(1, 999);
        await gate.Entered.OrHang("the log thread in the client's logger");

        session.SnapshotComplete(1, 1000);
        actor.Up();
        await actor.Barrier().OrHang("the actor handles the next facts");
        Assert.Equal(0, factory.Failed);

        gate.Release();
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the factory's close");
        await actor.Close().OrHang("the actor's close");
    }

    [Fact]
    public async Task ACreateLoggerThatThrowsCountsTheLineFailedAndTriesAgainAtTheNextLine()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        _client.OnCreate = category =>
        {
            if (_client.CreateCalls == 1)
            {
                throw new InvalidOperationException("create");
            }
        };

        logger.Warning("lost");
        logger.Warning("kept");
        ClientLine line = await _client.NextAsync("the kept line");
        Assert.Equal("kept", line.Text);
        Assert.Equal(1, factory.Failed);
        Assert.Equal(0, factory.Dropped);
        Assert.Equal(2, _client.CreateCalls);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task ACreateLoggerThatNeverReturnsLetsCallersGoOnAndDropsWhenTheQueueIsFull()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnCreate = _ => gate.Enter(cancellation);

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in CreateLogger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }

                for (int i = 0; i < 3; i++)
                {
                    logger.Warning("dropped " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(3, factory.Dropped);
        Assert.Equal(0, factory.Failed);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity + 1, "the lines and the loss report");
        Assert.Equal(capacity + 2, _client.LogCalls);
        Assert.Equal(0, factory.Failed);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task ACreateLoggerThatIsSlowAbsorbsLinesUpToTheCapacity()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnCreate = _ => gate.Enter(cancellation);

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in CreateLogger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(0, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity, "all lines");
        Assert.Equal(0, factory.Failed);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AnIsEnabledThatThrowsCountsTheLineFailed()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        int calls = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnIsEnabled = _ =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                both.TrySetResult();
            }

            throw new InvalidOperationException("enabled");
        };

        logger.Warning("lost");
        logger.Warning("lost too");
        await both.Task.OrHang("both IsEnabled calls");
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        Assert.Equal(2, factory.Failed);
        Assert.Equal(0, _client.LogCalls);
        Assert.Empty(_client.History);
    }

    [Fact]
    public async Task AnIsEnabledThatNeverReturnsLetsCallersGoOnAndDropsWhenTheQueueIsFull()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnIsEnabled = _ => gate.Enter(cancellation);

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in IsEnabled");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }

                for (int i = 0; i < 3; i++)
                {
                    logger.Warning("dropped " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(3, factory.Dropped);
        Assert.Equal(0, factory.Failed);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity + 1, "the lines and the loss report");
        Assert.Equal(capacity + 2, _client.LogCalls);
        Assert.Equal(0, factory.Failed);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AnIsEnabledThatIsSlowAbsorbsLinesUpToTheCapacity()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnIsEnabled = _ => gate.Enter(cancellation);

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in IsEnabled");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(0, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity, "all lines");
        Assert.Equal(0, factory.Failed);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task ALogThatThrowsEachTimeCountsEveryLineFailedWithoutSpinning()
    {
        const int failing = 5;
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        _client.OnLog = (call, category, level)
            => ObjectDisposedException.ThrowIf(call <= failing, _clientFactory);

        for (int i = 0; i < failing; i++)
        {
            logger.Warning("lost " + i.ToString(CultureInfo.InvariantCulture));
        }

        logger.Warning("kept");
        ClientLine line = await _client.NextAsync("the kept line");
        Assert.Equal("kept", line.Text);
        Assert.Equal(failing + 1, _client.LogCalls);
        Assert.Equal(failing, factory.Failed);
        Assert.Equal(0, factory.Dropped);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task ALogThatIsSlowAbsorbsLinesUpToTheCapacity()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(0, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity, "all lines");
        Assert.Equal(0, factory.Failed);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AClientLoggerThatLogsBackFromLogDoesNotDeadlock()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                logger.Warning("from the client");
            }
        };

        logger.Warning("first");
        await _client.WaitForLinesAsync(2, "both lines");
        Assert.Equal(
            FirstThenFromClient,
            _client.History.Select(line => line.Text).ToList());
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AClientFactoryThatLogsBackFromCreateLoggerDoesNotDeadlock()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        _client.OnCreate = category =>
        {
            if (category == "test")
            {
                logger.Warning("from create");
            }
        };

        logger.Warning("first");
        await _client.WaitForLinesAsync(2, "both lines");
        Assert.Equal(
            FirstThenFromCreate,
            _client.History.Select(line => line.Text).ToList());
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AClientLoggerThatLogsBackFromIsEnabledDoesNotDeadlock()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        int calls = 0;
        _client.OnIsEnabled = level =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                logger.Warning("from enabled");
            }
        };

        logger.Warning("first");
        await _client.WaitForLinesAsync(2, "both lines");
        Assert.Equal(
            FirstThenFromEnabled,
            _client.History.Select(line => line.Text).ToList());
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AClientLoggerThatLogsBackForEachLineKeepsTheQueueBounded()
    {
        const int total = 50;
        FeedLoggerFactory factory = Create(capacity: 4);
        ILogger logger = factory.CreateLogger("test");
        _client.OnLog = (call, category, level) =>
        {
            if (category == "test" && call < total)
            {
                logger.Warning("again " + call.ToString(CultureInfo.InvariantCulture));
            }
        };

        logger.Warning("start");
        await _client.WaitForLinesAsync(total, "the chain of lines");
        Assert.Equal(total, _client.History.Count(line => line.Category == "test"));
        Assert.Equal(0, factory.Dropped);
        Assert.Equal(0, factory.Failed);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheLossReportIsWrittenOnceWhenTheQueueEmpties()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }

                for (int i = 0; i < 3; i++)
                {
                    logger.Warning("dropped " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(3, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity + 1, "the lines and the report");
        IReadOnlyList<ClientLine> history = _client.History;
        ClientLine report = history[^1];
        Assert.Equal(ReportCategory, report.Category);
        Assert.Equal(LogLevel.Warning, report.Level);
        Assert.Equal(3L, Assert.IsType<long>(ValueOf(report, "Dropped")));
        Assert.Contains("3", report.Text);

        logger.Warning("after");
        await _client.WaitForLinesAsync(1 + capacity + 1 + 1, "the line after the report");
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        Assert.Equal(1, _client.History.Count(line => line.Category == ReportCategory));
    }

    [Fact]
    public async Task TheLossReportComesBeforeTheQueueEmptiesOnceTheCapacityIsLost()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }

                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("dropped " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(capacity, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity + 1, "the lines and the report");
        List<ClientLine> history = _client.History.ToList();
        int reportAt = history.FindIndex(line => line.Category == ReportCategory);
        int lastLineAt = history.FindLastIndex(line => line.Category == "test");
        Assert.True(reportAt >= 0, "the loss report was written");
        Assert.True(reportAt < lastLineAt, "the report came while the queue still had lines");
        Assert.Equal((long)capacity, Assert.IsType<long>(ValueOf(history[reportAt], "Dropped")));
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheLossReportIsNotRepeatedAfterAReportThatThrows()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        int reports = 0;
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }

            if (category == ReportCategory)
            {
                Interlocked.Increment(ref reports);
                reported.TrySetResult();
                throw new InvalidOperationException("report");
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }

                logger.Warning("dropped");
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(1, factory.Dropped);

        gate.Release();
        await reported.Task.OrHang("the report that throws");
        logger.Warning("after");
        await _client.WaitForLinesAsync(1 + capacity + 1, "the line after");
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        Assert.Equal(1, Volatile.Read(ref reports));
        Assert.Equal(1, factory.Failed);
        Assert.Equal(0, _client.History.Count(line => line.Category == ReportCategory));
    }

    [Fact]
    public async Task ALineAfterTheCloseIsCountedAsDropped()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        logger.Warning("before");
        await _client.NextAsync("the line before the close");

        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        logger.Warning("after");
        Assert.Equal(1, factory.Dropped);
        Assert.Equal(0, factory.Failed);
        Assert.Single(_client.History);
    }

    [Fact]
    public async Task CloseTwiceReturnsTheSameTask()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        logger.Warning("line");
        Task first = factory.CloseAsync(TimeSpan.FromSeconds(5));
        Task second = factory.CloseAsync(TimeSpan.FromSeconds(5));
        Assert.Same(first, second);
        await first.OrHang("the close");
        Task third = factory.CloseAsync(TimeSpan.FromSeconds(5));
        Assert.Same(first, third);
    }

    [Fact]
    public async Task CloseFromInsideTheClientLoggerReturnsAtOnceAndTheQueueIsDrainedAfterwards()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        Task? inside = null;
        bool insideCompleted = false;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
                inside = factory.CloseAsync(TimeSpan.FromSeconds(30));
                insideCompleted = inside.IsCompleted;
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity, "the drained lines");
        Assert.NotNull(inside);
        Assert.True(insideCompleted);
        Task close = factory.CloseAsync(TimeSpan.FromSeconds(5));
        await close.OrHang("the close after the drain");
        Assert.Equal(1 + capacity, _client.History.Count);
        Assert.Equal(0, factory.Dropped);
    }

    [Fact]
    public async Task CloseWithoutAnyLineNeedsNoThread()
    {
        FeedLoggerFactory factory = Create();
        Task close = factory.CloseAsync(TimeSpan.FromSeconds(5));
        Assert.True(close.IsCompleted);
        await close.OrHang("the close");
        Assert.False(factory.ThreadStarted());
        Assert.False(factory.Running());
        Assert.True(factory.Drained.IsCompleted);
    }

    [Fact]
    public async Task ExactlyTheCapacityOfWarningLinesFitWhileTheThreadIsStuckInOneMore()
    {
        const int capacity = 5;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < capacity; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }

                logger.Warning("dropped once");
                logger.Warning("dropped twice");
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(2, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity + 1, "the lines and the report");
        List<ClientLine> lines = _client.History.Where(line => line.Category == "test").ToList();
        Assert.Equal(1 + capacity, lines.Count);
        Assert.Equal("blocking", lines[0].Text);
        for (int i = 0; i < capacity; i++)
        {
            Assert.Equal("queued " + i.ToString(CultureInfo.InvariantCulture), lines[i + 1].Text);
        }

        ClientLine report = _client.History.Single(line => line.Category == ReportCategory);
        Assert.Equal(2L, Assert.IsType<long>(ValueOf(report, "Dropped")));
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheReserveStopsLowerLevelsAtNineTenthsAndLetsWarningAndErrorFillTheQueue()
    {
        const int capacity = 20;
        const int lower = capacity - (capacity / 10);
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < lower; i++)
                {
                    if (i % 2 == 0)
                    {
                        logger.Debug("lower debug " + i.ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        logger.Information("lower info " + i.ToString(CultureInfo.InvariantCulture));
                    }
                }

                logger.Debug("over the lower limit");
                logger.Information("over the lower limit too");
                logger.Warning("warning in the reserve");
                logger.Error("error in the reserve");
                logger.Warning("over the capacity");
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(3, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity + 1, "the lines and the report");
        List<ClientLine> lines = _client.History.Where(line => line.Category == "test").ToList();
        Assert.Equal(1 + capacity, lines.Count);
        Assert.Equal("blocking", lines[0].Text);
        Assert.Contains(lines, line => line.Text == "warning in the reserve" && line.Level == LogLevel.Warning);
        Assert.Contains(lines, line => line.Text == "error in the reserve" && line.Level == LogLevel.Error);
        Assert.DoesNotContain(lines, line => line.Text == "over the lower limit");
        Assert.DoesNotContain(lines, line => line.Text == "over the lower limit too");
        Assert.DoesNotContain(lines, line => line.Text == "over the capacity");
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheQueueIsBoundedInLinesPlusTheOneBeingWritten()
    {
        const int capacity = 3;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    logger.Warning(new InvalidOperationException("e" + i), "line " + i);
                }
            },
            cancellation).OrHang("the log calls return");
        Assert.Equal(7, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(1 + capacity + 1, "the lines and the report");
        List<ClientLine> lines = _client.History.Where(line => line.Category == "test").ToList();
        Assert.Equal(1 + capacity, lines.Count);
        for (int i = 0; i < capacity; i++)
        {
            Assert.Equal("line " + i, lines[i + 1].Text);
            Assert.Equal("e" + i, lines[i + 1].Exception!.Message);
        }

        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task TheFirstLineIsTakenFirstWhileTheThreadStarts()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        for (int i = 0; i < 100; i++)
        {
            logger.Warning("line " + i.ToString(CultureInfo.InvariantCulture));
        }

        await _client.WaitForLinesAsync(100, "all lines");
        Assert.Equal(
            Enumerable.Range(0, 100).Select(i => "line " + i.ToString(CultureInfo.InvariantCulture)).ToList(),
            _client.History.Select(line => line.Text).ToList());
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task AThreadThatCannotBeStartedLeavesTheLineQueuedAndTheNextLineTriesAgain()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        factory.RefuseThreadStart = true;
        logger.Warning("one");
        logger.Warning("two");
        Assert.False(factory.ThreadStarted());
        Assert.Equal(0, factory.Dropped);

        factory.RefuseThreadStart = false;
        logger.Warning("three");
        await _client.WaitForLinesAsync(3, "all three lines");
        Assert.Equal(
            OneTwoThree,
            _client.History.Select(line => line.Text).ToList());
        Assert.True(factory.ThreadStarted());
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task CloseAfterAThreadThatCannotBeStartedDiscardsAndCountsTheQueuedLines()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        factory.RefuseThreadStart = true;
        logger.Warning("one");
        logger.Warning("two");
        logger.Warning("three");

        Task close = factory.CloseAsync(TimeSpan.FromSeconds(5));
        Assert.True(close.IsCompleted);
        await close.OrHang("the close");
        Assert.Equal(3, factory.Dropped);
        Assert.False(factory.ThreadStarted());
        Assert.Empty(_client.History);
    }

    [Fact]
    public async Task LinesBeforeTheCloseAreDrainedAndLinesAfterItAreDropped()
    {
        const int capacity = 5;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < 3; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the queued lines");

        Task close = factory.CloseAsync(TimeSpan.FromSeconds(30));
        Assert.False(close.IsCompleted);
        logger.Warning("after close one");
        logger.Warning("after close two");
        Assert.Equal(2, factory.Dropped);

        gate.Release();
        await close.OrHang("the close");
        await _client.WaitForLinesAsync(1 + 3, "the drained lines");
        Assert.Equal(1 + 3, _client.History.Count);
        Assert.Equal(2, factory.Dropped);
        Assert.Equal(0, factory.Failed);
    }

    [Fact]
    public async Task DisposeSetsClosedAndPulsesWithoutWaitingAndDoesNotDisposeTheClientFactory()
    {
        const int capacity = 5;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        logger.Warning("queued");
        factory.Dispose();
        logger.Warning("after dispose");
        Assert.Equal(1, factory.Dropped);

        gate.Release();
        await _client.WaitForLinesAsync(2, "the blocking and the queued line");
        await factory.Drained.OrHang("the log thread's end");
        Assert.False(factory.Running());
        Assert.False(_clientFactory.Disposed);
        Assert.Equal(2, _client.History.Count);
    }

    [Fact]
    public void AFormatterThatThrowsIsCountedAsFailed()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        logger.Log(
            LogLevel.Warning,
            new EventId(1),
            "state",
            null,
            (_, _) => throw new InvalidOperationException("formatter"));
        Assert.Equal(1, factory.Failed);
        Assert.Equal(0, factory.Dropped);
        Assert.False(factory.ThreadStarted());
        Assert.Empty(_client.History);
        factory.Dispose();
    }

    [Fact]
    public async Task DisposeWakesAWaitingLogThread()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.BeforeWait = () => waiting.TrySetResult();
        logger.Warning("line");
        await _client.NextAsync("the line");
        await waiting.Task.OrHang("the log thread about to wait");

        factory.Dispose();
        await factory.Drained.OrHang("the log thread's end");
        Assert.False(factory.Running());
    }

    [Fact]
    public async Task CloseWakesAWaitingLogThread()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.BeforeWait = () => waiting.TrySetResult();
        logger.Warning("line");
        await _client.NextAsync("the line");
        await waiting.Task.OrHang("the log thread about to wait");

        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        Assert.False(factory.Running());
    }

    [Fact]
    public async Task APulseWakesTheWaitingThreadForANewLine()
    {
        FeedLoggerFactory factory = Create();
        ILogger logger = factory.CreateLogger("test");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.BeforeWait = () => waiting.TrySetResult();
        logger.Warning("first");
        await _client.NextAsync("the first line");
        await waiting.Task.OrHang("the log thread about to wait");

        logger.Warning("second");
        ClientLine line = await _client.NextAsync("the second line");
        Assert.Equal("second", line.Text);
        await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
    }

    [Fact]
    public async Task CloseWithZeroTimeoutDiscardsTheQueueAtOnce()
    {
        const int capacity = 4;
        FeedLoggerFactory factory = Create(capacity);
        ILogger logger = factory.CreateLogger("test");
        using var gate = new Gate();
        var cancellation = TestContext.Current.CancellationToken;
        _client.OnLog = (call, category, level) =>
        {
            if (call == 1)
            {
                gate.Enter(cancellation);
            }
        };

        logger.Warning("blocking");
        await gate.Entered.OrHang("the log thread in the client's logger");
        await Task.Run(
            () =>
            {
                for (int i = 0; i < 2; i++)
                {
                    logger.Warning("queued " + i.ToString(CultureInfo.InvariantCulture));
                }
            },
            cancellation).OrHang("the log calls return");

        Task close = factory.CloseAsync(TimeSpan.Zero);
        Assert.True(close.IsCompleted);
        await close.OrHang("the close");
        Assert.Equal(2, factory.Dropped);

        gate.Release();
        await factory.Drained.OrHang("the log thread's end");
        Assert.Single(_client.History);
    }

    [Fact]
    public void AddProviderThrowsNotSupported()
    {
        FeedLoggerFactory factory = Create();
        Assert.Throws<NotSupportedException>(() => factory.AddProvider(new NoProvider()));
        factory.Dispose();
    }

    private FeedLoggerFactory Create(int capacity = FeedLoggerFactory.Capacity)
        => new(_clientFactory, _clock, capacity);

    public void Dispose()
    {
        _clientFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private static object? ValueOf(ClientLine line, string key)
    {
        var state = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(line.State);
        foreach (var pair in state)
        {
            if (pair.Key == key)
            {
                return pair.Value;
            }
        }

        return null;
    }

    private sealed class NoProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
