using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Events;

/// <summary>
/// The guarantees of the events dispatcher that the Java tests do not state: losses told one by
/// one, the order across tellers, tellers that never wait, bounded failures and losses, the
/// machine's bound on completions, the one admission of an event, and item failures.
/// </summary>
public class EventsDispatcherGuaranteesTest : IAsyncLifetime
{
    private const long Producer = 1;
    private static readonly URN Match0 = new("od:match:1");
    private static readonly URN Match1 = new("od:match:2");
    private static readonly URN Sentinel = new("od:match:999999");
    private static readonly int[] StatusIds = [100, 101, 102, 103];
    private static readonly int[] CauseIds = [200, 201, 202, 203];

    private readonly ManualTimeProvider _time =
        new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly FeedClock _clock;
    private readonly GlobalEvents _events = new();
    private readonly EventsListener _listener;
    private readonly CapturingLogger _log = new();
    private readonly Dictionary<long, IProducer> _producers = new() { [Producer] = new TestProducer(1, "pre") };
    private EventsDispatcher? _dispatcher;

    public EventsDispatcherGuaranteesTest()
    {
        _clock = FeedClock.Of(_time);
        _listener = new EventsListener(_events);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _listener.Release();
        if (_dispatcher is not null)
        {
            _dispatcher.Stop();
            await _dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
                .OrHang("the events dispatcher stopped");
        }

        _listener.Dispose();
    }

    private EventsDispatcher Make(Func<long, IProducer?>? producers = null, ILogger? logger = null)
    {
        var made = new EventsDispatcher(
            _events,
            producers ?? (id => _producers.GetValueOrDefault(id)),
            _clock,
            logger ?? _log);
        _dispatcher = made;
        return made;
    }

    private EventsDispatcher Started(Func<long, IProducer?>? producers = null, ILogger? logger = null)
    {
        EventsDispatcher made = Make(producers, logger);
        made.Start();
        return made;
    }

    private async Task WedgeAsync(EventsDispatcher dispatcher)
    {
        _listener.Wedge();
        dispatcher.EventRecoveryCompleted(Producer, Match0, 0);
        await _listener.AwaitWedgedAsync();
    }

    [Fact]
    public async Task DownRaisesClosedWithItsReasonAndABlankReasonAsConnectionLost()
    {
        EventsDispatcher dispatcher = Started();
        dispatcher.Down("the broker went away");
        Assert.Equal("Closed the broker went away", await _listener.NextAsync());
        Assert.Equal("the broker went away", (await _listener.NextCloseAsync()).GetReason());

        dispatcher.Down("");
        Assert.Equal("Closed connection lost", await _listener.NextAsync());
        Assert.Equal("connection lost", (await _listener.NextCloseAsync()).GetReason());

        dispatcher.Down("   ");
        Assert.Equal("Closed connection lost", await _listener.NextAsync());
        Assert.Equal("connection lost", (await _listener.NextCloseAsync()).GetReason());

        dispatcher.Down(null!);
        Assert.Equal("Closed connection lost", await _listener.NextAsync());
        Assert.Equal("connection lost", (await _listener.NextCloseAsync()).GetReason());
    }

    [Fact]
    public async Task FatalRaisesReconnectingEndedAndTheNewestReplacesTheOld()
    {
        EventsDispatcher dispatcher = Started();
        var cause = new InvalidOperationException("refused");
        dispatcher.Fatal("first", cause);
        Assert.Equal("ReconnectingEnded first refused", await _listener.NextAsync());
        ReconnectingEndedEventArgs args = await _listener.NextReconnectAsync();
        Assert.Equal("first", args.Reason);
        Assert.Same(cause, args.Exception);

        await WedgeAsync(dispatcher);
        dispatcher.Fatal("second", null);
        dispatcher.Fatal("third", cause);
        _listener.Release();
        Assert.Equal(
            ["EventRecoveryCompleted od:match:1 0", "ReconnectingEnded third refused"],
            await _listener.TakeAsync(2));
        Assert.Equal("third", (await _listener.NextReconnectAsync()).Reason);
        _dispatcher!.EventRecoveryCompleted(Producer, Sentinel, long.MaxValue);
        Assert.Equal("EventRecoveryCompleted " + Sentinel + " " + long.MaxValue, await _listener.NextAsync());
    }

    [Fact]
    public async Task TheSenderOfEveryEventIsTheOneGlobalEventsHolds()
    {
        var sender = new object();
        _events.Sender = sender;
        var seen = new ConcurrentQueue<object?>();
        _events.ProducerDown += (s, _) => seen.Enqueue(s);
        _events.ProducerUp += (s, _) => seen.Enqueue(s);
        _events.ProducerCauseChanged += (s, _) => seen.Enqueue(s);
        _events.EventRecoveryCompleted += (s, _) => seen.Enqueue(s);
        _events.Closed += (s, _) => seen.Enqueue(s);
        _events.ReconnectingEnded += (s, _) => seen.Enqueue(s);
        _events.CallbackFailed += (s, _) => seen.Enqueue(s);

        EventsDispatcher dispatcher = Started();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.ProducerStatus(new ProducerStatusChange(2, false, false, StatusCause.RecoveryCompleted, 2));
        dispatcher.ProducerCause(new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, 3));
        dispatcher.EventRecoveryCompleted(Producer, Match1, 4);
        dispatcher.Down("lost");
        dispatcher.Fatal("refused", null);
        dispatcher.CallbackFailed("build", false, new InvalidOperationException("x"), null);
        dispatcher.EventRecoveryCompleted(Producer, Sentinel, long.MaxValue);

        Assert.Equal(8, (await _listener.TakeAsync(8)).Count);
        Assert.Equal(8, seen.Count);
        Assert.All(seen, s => Assert.Same(sender, s));
    }

    [Fact]
    public async Task TwoLossesBehindABlockedHandlerAreTwoClosedInTheirPlaceBetweenTheStatuses()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.Down("first");
        dispatcher.Down("second");
        dispatcher.ProducerStatus(new ProducerStatusChange(2, true, false, StatusCause.ConnectionLost, 2));

        _listener.Release();
        Assert.Equal(
            [
                "EventRecoveryCompleted od:match:1 0",
                "ProducerDown oddsfeed-events",
                "Closed first",
                "Closed second",
                "ProducerDown oddsfeed-events"
            ],
            await _listener.TakeAsync(5));
        Assert.Equal(0, dispatcher.DroppedLosses);
        _dispatcher!.EventRecoveryCompleted(Producer, Sentinel, long.MaxValue);
        Assert.Equal("EventRecoveryCompleted " + Sentinel + " " + long.MaxValue, await _listener.NextAsync());
    }

    [Fact]
    public async Task OrderAcrossAllKindsWithManyTellersKeepsEachTellersOrder()
    {
        for (int t = 0; t < 4; t++)
        {
            _producers[100 + t] = new TestProducer(100 + t, "p" + t);
        }

        EventsDispatcher dispatcher = Make();
        const int Count = 25;
        Task[] tellers = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < Count; i++)
            {
                dispatcher.EventRecoveryCompleted(t, new URN("od:match:" + ((t * 1_000) + i + 1)), i);
                dispatcher.Down("loss " + t + " " + i);
                dispatcher.ProducerStatus(
                    new ProducerStatusChange(100 + t, i % 2 == 0, false, StatusCause.Unsubscribed, i));
                dispatcher.ProducerCause(
                    new ProducerStatusChange(200 + t, true, false, StatusCause.Unsubscribed, i));
                dispatcher.CallbackFailed("cb " + t + " " + i, false, new InvalidOperationException("x"), null);
                if (t == 0)
                {
                    dispatcher.Fatal("fatal " + i, null);
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();
        await Task.WhenAll(tellers).OrHang("the tellers finished");
        dispatcher.Start();

        const int Expected = 4 * Count * 3 + 4 + 4 + 1;
        List<string> events = await _listener.TakeAsync(Expected);

        var lastCompletion = new int[4];
        var lastLoss = new int[4];
        var lastFailure = new int[4];
        Array.Fill(lastCompletion, -1);
        Array.Fill(lastLoss, -1);
        Array.Fill(lastFailure, -1);
        int completions = 0;
        int losses = 0;
        int failures = 0;
        foreach (string line in events)
        {
            string[] parts = line.Split(' ');
            if (line.StartsWith("EventRecoveryCompleted od:match:", StringComparison.Ordinal))
            {
                string[] id = parts[1].Split(':');
                int number = int.Parse(id[2], CultureInfo.InvariantCulture) - 1;
                int t = number / 1_000;
                int i = number % 1_000;
                Assert.Equal(lastCompletion[t] + 1, i);
                lastCompletion[t] = i;
                completions++;
            }
            else if (line.StartsWith("Closed loss ", StringComparison.Ordinal))
            {
                int t = int.Parse(parts[2], CultureInfo.InvariantCulture);
                int i = int.Parse(parts[3], CultureInfo.InvariantCulture);
                Assert.Equal(lastLoss[t] + 1, i);
                lastLoss[t] = i;
                losses++;
            }
            else if (line.StartsWith("CallbackFailed cb ", StringComparison.Ordinal))
            {
                int t = int.Parse(parts[2], CultureInfo.InvariantCulture);
                int i = int.Parse(parts[3], CultureInfo.InvariantCulture);
                Assert.Equal(lastFailure[t] + 1, i);
                lastFailure[t] = i;
                failures++;
            }
        }

        Assert.Equal(4 * Count, completions);
        Assert.Equal(4 * Count, losses);
        Assert.Equal(4 * Count, failures);
        Assert.All(lastCompletion, i => Assert.Equal(Count - 1, i));
        Assert.All(lastLoss, i => Assert.Equal(Count - 1, i));
        Assert.All(lastFailure, i => Assert.Equal(Count - 1, i));

        var statusIds = new HashSet<int>();
        for (int t = 0; t < 4; t++)
        {
            ProducerStatusChangeEventArgs args = await _listener.NextStatusAsync();
            IProducerStatusChange status = args.GetProducerStatusChange();
            statusIds.Add(status.Producer.Id);
            Assert.Equal(Count - 1, status.Timestamps.Created);
        }

        Assert.Equal(StatusIds, statusIds.Order());
        var causeIds = new HashSet<int>();
        for (int t = 0; t < 4; t++)
        {
            ProducerCauseChangeEventArgs cause = await _listener.NextCauseAsync();
            causeIds.Add(cause.ProducerId);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(Count - 1), cause.At);
        }

        Assert.Equal(CauseIds, causeIds.Order());
        ReconnectingEndedEventArgs reconnect = await _listener.NextReconnectAsync();
        Assert.Equal("fatal " + (Count - 1), reconnect.Reason);
        Assert.False(_listener.Reconnects.TryRead(out _));
    }

    [Fact]
    public async Task ATellerReturnsWhileAHandlerIsBlockedForEachKind()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        var tellers = new (string Name, Action Tell)[]
        {
            ("completion", () => dispatcher.EventRecoveryCompleted(Producer, Match1, 1)),
            ("closed", () => dispatcher.Down("lost")),
            ("status", () => dispatcher.ProducerStatus(
                new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, 1))),
            ("cause", () => dispatcher.ProducerCause(
                new ProducerStatusChange(Producer, true, false, StatusCause.Unsubscribed, 1))),
            ("fatal", () => dispatcher.Fatal("refused", null)),
            ("failure", () => dispatcher.CallbackFailed("build", false, new InvalidOperationException("x"), null))
        };
        foreach ((string name, Action tell) in tellers)
        {
            await Task.Run(tell, TestContext.Current.CancellationToken)
                .OrHang("the teller of " + name + " returned");
        }

        _listener.Release();
        dispatcher.Stop();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
    }

    [Fact]
    public async Task TheMachineRefusesAnEventRecoveryWhenTheCompletionsBehindABlockedHandlerReachItsBound()
    {
        EventsDispatcher dispatcher = Make();
        _listener.Wedge();
        dispatcher.Start();
        var feed = new Harness(dispatcher);
        feed.Open(1, MessageInterest.HighPriorityMessages);
        feed.Open(2, MessageInterest.LowPriorityMessages);
        feed.Start();
        feed.Alive(Harness.Pre);
        feed.Complete(feed.LastSnapshot(Harness.Pre), 1, 2);
        feed.RunWithAlives(TimeSpan.FromSeconds(30));
        Assert.False(feed.Producers.IsProducerDown(Harness.Pre));
        await _listener.AwaitWedgedAsync();

        feed.Machine.CompletionCapacity = 2;
        for (int i = 0; i < 2; i++)
        {
            TaskCompletionSource<EventRecoveryReply> reply = feed.RecoverEvent(Harness.Pre);
            IOutbox.Call call = feed.Calls[^1];
            feed.Accept(call);
            Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply));
            feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);
            feed.Machine.SnapshotComplete(2, Harness.Pre, call.RequestId);
        }

        Assert.Equal(2, dispatcher.UndeliveredCompletions());
        Assert.Equal(2, feed.Machine.PendingCompletions());
        int requests = feed.Calls.Count;
        TaskCompletionSource<EventRecoveryReply> third = feed.RecoverEvent(Harness.Pre);
        Assert.IsType<EventRecoveryReply.Refused>(Harness.Done(third));
        Assert.Equal(requests, feed.Calls.Count);
    }

    [Fact]
    public async Task AFloodOfFailuresBehindABlockedHandlerDropsTheOldestAndKeepsControlEventsInPlace()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.CallbackFailed("f0", false, new InvalidOperationException("x"), null);
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        for (int i = 1; i <= 1_000; i++)
        {
            dispatcher.CallbackFailed("f" + i, false, new InvalidOperationException("x"), null);
        }

        Assert.Equal(1, dispatcher.FailuresDropped);
        _listener.Release();
        List<string> events = await _listener.TakeAsync(1_002);
        Assert.Equal("EventRecoveryCompleted od:match:1 0", events[0]);
        Assert.Equal("EventRecoveryCompleted od:match:2 1", events[1]);
        Assert.Equal("CallbackFailed f1 false x", events[2]);
        Assert.Equal("CallbackFailed f1000 false x", events[^1]);
        Assert.Equal(0, dispatcher.Queued);
    }

    [Fact]
    public async Task AFloodOfLossesBehindABlockedHandlerDropsTheOldestAndKeepsCompletionsAndStatusesInPlace()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.Down("L0");
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        for (int i = 1; i <= 1_000; i++)
        {
            dispatcher.Down("L" + i);
        }

        dispatcher.EventRecoveryCompleted(Producer, Match1, 2);
        dispatcher.ProducerStatus(new ProducerStatusChange(2, true, false, StatusCause.ConnectionLost, 2));

        Assert.Equal(1, dispatcher.DroppedLosses);
        _listener.Release();
        List<string> events = await _listener.TakeAsync(1_005);
        Assert.Equal("EventRecoveryCompleted od:match:1 0", events[0]);
        Assert.Equal("EventRecoveryCompleted od:match:2 1", events[1]);
        Assert.Equal("ProducerDown oddsfeed-events", events[2]);
        Assert.Equal("Closed L1", events[3]);
        Assert.Equal("Closed L1000", events[1_002]);
        Assert.Equal("EventRecoveryCompleted od:match:2 2", events[1_003]);
        Assert.Equal("ProducerDown oddsfeed-events", events[1_004]);
        Assert.Equal(0, dispatcher.Queued);
    }

    [Fact]
    public async Task StopBetweenTheAdmissionAndTheSecondSubscriberStillCallsTheSecond()
    {
        EventsDispatcher dispatcher = Started();
        var secondCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.ProducerUp += (_, _) => dispatcher.Stop();
        _events.ProducerUp += (_, _) => secondCalled.TrySetResult();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 1));
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);

        await secondCalled.Task.OrHang("the second subscriber called");
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.Equal(["ProducerUp oddsfeed-events"], await _listener.TakeAsync(1));
        Assert.False(_listener.TryRead(out _));
    }

    [Fact]
    public async Task AHandlerThatClosesFromItsOwnThreadEndsTheDispatcher()
    {
        EventsDispatcher dispatcher = Started();
        var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _listener.OnClosed = () =>
        {
            dispatcher.Stop();
#pragma warning disable VSTHRD002 // The callback's own thread waits for its own end, which returns at once without awaiting anything.
            bool result = dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
                .GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            ended.TrySetResult(result);
        };
        dispatcher.Down("lost");
        Assert.Equal("Closed lost", await _listener.NextAsync());
        Assert.True(await ended.Task.OrHang("the handler's wait for its own thread"));
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.False(_listener.TryRead(out _));
    }

    [Fact]
    public async Task AnInterruptLeftBehindByAThrowingHandlerIsConsumed()
    {
        EventsDispatcher dispatcher = Started();
        _events.EventRecoveryCompleted += (_, _) =>
        {
            Thread.CurrentThread.Interrupt();
            throw new InvalidOperationException("interrupted and threw");
        };
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        Assert.Equal("EventRecoveryCompleted od:match:2 1", await _listener.NextAsync());
        Assert.Equal(
            "CallbackFailed EventRecoveryCompleted true interrupted and threw",
            await _listener.NextAsync());
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 2));
        Assert.Equal("ProducerUp oddsfeed-events", await _listener.NextAsync());
        Assert.False(_listener.InterruptedAfter);
        Assert.Equal(1, dispatcher.CallbackFailures);
    }

    [Fact]
    public async Task AnItemFailureInLookupOrBuildingTheArgsIsCountedLoggedAndTheThreadGoesOn()
    {
        EventsDispatcher dispatcher = Started(
            id => id == Producer ? throw new InvalidOperationException("lookup failed") : null);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        dispatcher.EventRecoveryCompleted(Producer, null!, 1);
        dispatcher.EventRecoveryCompleted(Producer, Match1, 2);

        Assert.Equal("EventRecoveryCompleted od:match:2 2", await _listener.NextAsync());
        Assert.Equal(2, dispatcher.SdkFailures);
        Assert.Contains(_log.Lines, line => line.StartsWith("ERROR ", StringComparison.Ordinal)
            && line.Contains("ProducerDown", StringComparison.Ordinal));
        Assert.Contains(_log.Lines, line => line.Contains("EventRecoveryCompleted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DroppedLossesAndFailuresAreLoggedAtTheFirstAndEachThousandthDrop()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        for (int i = 0; i < 2_000; i++)
        {
            dispatcher.Down("loss " + i);
        }

        Assert.Equal(1_000, dispatcher.DroppedLosses);
        for (int i = 0; i < 2_000; i++)
        {
            dispatcher.CallbackFailed("f" + i, false, new InvalidOperationException("x"), null);
        }

        Assert.Equal(1_000, dispatcher.FailuresDropped);
        List<string> warnings = _log.Lines.Where(line => line.StartsWith("WARN ", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, warnings.Count);
        Assert.Equal(2, warnings.Count(line => line.Contains("1000 so far", StringComparison.Ordinal)));
        Assert.Equal(2, warnings.Count(line => line.Contains("1 so far", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CallbackFailuresAreLoggedAtTheFirstAndEachThousandth()
    {
        EventsDispatcher dispatcher = Started();
        _listener.ThrowOn = "CallbackFailed";
        for (int i = 0; i < 1_000; i++)
        {
            dispatcher.CallbackFailed("f" + i, false, new InvalidOperationException("x"), null);
        }

        Assert.Equal(1_000, (await _listener.TakeAsync(1_000)).Count);
        dispatcher.Stop();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.Equal(1_000, dispatcher.CallbackFailures);
        Assert.Equal(2, _log.Lines.Count(line => line.StartsWith("ERROR ", StringComparison.Ordinal)));
        Assert.Equal(998, _log.Lines.Count(line => line.StartsWith("DEBUG ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task QueuedAndDeliveredReportTheWorkBehindAWedgedHandler()
    {
        EventsDispatcher dispatcher = Started();
        Assert.Equal(0, dispatcher.Queued);
        Assert.Equal(0, dispatcher.Delivered);
        await WedgeAsync(dispatcher);
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, false, false, StatusCause.RecoveryCompleted, 2));
        dispatcher.CallbackFailed("build", false, new InvalidOperationException("x"), null);
        Assert.Equal(3, dispatcher.Queued);
        Assert.Equal(0, dispatcher.Delivered);

        _listener.Release();
        Assert.Equal(
            [
                "EventRecoveryCompleted od:match:1 0",
                "EventRecoveryCompleted od:match:2 1",
                "ProducerUp oddsfeed-events",
                "CallbackFailed build false x"
            ],
            await _listener.TakeAsync(4));
        dispatcher.Stop();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.Equal(4, dispatcher.Delivered);
        Assert.Equal(0, dispatcher.Queued);
    }

    [Fact]
    public async Task AStoppedDispatcherStartedLaterHearsNothing()
    {
        EventsDispatcher dispatcher = Make();
        dispatcher.EventRecoveryCompleted(Producer, Match1, 1);
        dispatcher.Stop();
        dispatcher.Start();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.False(_listener.TryRead(out _));
        Assert.Equal(0, dispatcher.Queued);
    }

    [Fact]
    public async Task DeliveredLossesDoNotCountAgainstTheLossCapacity()
    {
        EventsDispatcher dispatcher = Started();
        for (int i = 0; i < EventsDispatcher.LossCapacity; i++)
        {
            dispatcher.Down("L" + i);
        }

        Assert.Equal(EventsDispatcher.LossCapacity, (await _listener.TakeAsync(EventsDispatcher.LossCapacity)).Count);
        dispatcher.Down("late");
        Assert.Equal("Closed late", await _listener.NextAsync());
        Assert.Equal(0, dispatcher.DroppedLosses);
    }

    [Fact]
    public async Task BusySinceIsNeverNullWhileACallbackRunsAtTheStartOfTheMonotonicClock()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var clock = FeedClock.Following(time);
        var dispatcher = new EventsDispatcher(_events, id => _producers.GetValueOrDefault(id), clock, _log);
        _dispatcher = dispatcher;
        dispatcher.Start();
        await WedgeAsync(dispatcher);
        Assert.NotNull(dispatcher.BusySince);
        Assert.True(dispatcher.BusySince > 0);
        _listener.Release();
        Assert.Equal("EventRecoveryCompleted od:match:1 0", await _listener.NextAsync());
        dispatcher.EventRecoveryCompleted(Producer, Sentinel, long.MaxValue);
        Assert.Equal("EventRecoveryCompleted " + Sentinel + " " + long.MaxValue, await _listener.NextAsync());
        Assert.Null(dispatcher.BusySince);
    }

    [Fact]
    public async Task StopDropsQueuedFailuresAndLosses()
    {
        EventsDispatcher dispatcher = Started();
        await WedgeAsync(dispatcher);
        dispatcher.CallbackFailed("build", false, new InvalidOperationException("x"), null);
        dispatcher.Down("lost");
        Assert.Equal(2, dispatcher.Queued);
        dispatcher.Stop();
        Assert.Equal(0, dispatcher.Queued);
        _listener.Release();
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.Equal(["EventRecoveryCompleted od:match:1 0"], await _listener.TakeAsync(1));
        Assert.False(_listener.TryRead(out _));
    }

    [Fact]
    public async Task AStopDuringTheLookupLeavesTheEventUnheard()
    {
        EventsDispatcher dispatcher = Make(id =>
        {
            _dispatcher!.Stop();
            return _producers.GetValueOrDefault(id);
        });
        dispatcher.Start();
        dispatcher.ProducerStatus(new ProducerStatusChange(Producer, true, false, StatusCause.ConnectionLost, 1));
        Assert.True(await dispatcher.AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
            .OrHang("the events dispatcher stopped"));
        Assert.False(_listener.TryRead(out _));
        Assert.Equal(0, dispatcher.Queued);
    }
}
