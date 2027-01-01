using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// The guarantees of one session's dispatcher that the Java tests do not cover: a delivery of a
/// replaced channel dropped at each of the four points, a fixture change across sessions, a blocked
/// handler that delays nothing else, and every way a step or a callback can fail.
/// </summary>
public class SessionDispatcherGuaranteesTest : IAsyncLifetime
{
    private static readonly string[] SecondThirdFourth = ["second", "third", "fourth"];
    private static readonly string[] MatchOneTwoThree = ["od:match:1", "od:match:2", "od:match:3"];

    private readonly SessionDispatchWorld _world = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    // ---- a delivery of a replaced channel is dropped at each of the four points

    [Fact]
    public void ADeliveryOfAReplacedChannelIsDroppedAtAdmission()
    {
        var deliveries = new FakeDeliveries { CurrentEpoch = 1 };
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);
        deliveries.ReplaceChannel(2);
        _world.Epoch = 1;

        Assert.Equal(
            Offer.Stale,
            deliveries.Offer(_world.Delivery(Encoding.UTF8.GetBytes(change), FeedMessages.RoutingKey(change))));
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(deliveries.Acked);
        Assert.Equal(0, dispatcher.StaleDrops);
        Assert.Equal(0, _world.FixtureChanges.Size);
        Assert.False(_world.FixtureChanges.Delivered(2, new URN(SessionDispatchWorld.Match), 1_000));
    }

    [Fact]
    public void ADeliveryOfAReplacedChannelIsDroppedBeforeTheCacheWrite()
    {
        var deliveries = new FakeDeliveries { CurrentEpoch = 1 };
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        _world.Epoch = 1;
        _world.Listener.OnRaw = () => deliveries.CurrentEpoch = 2;
        string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);

        _world.Handle(dispatcher, change);

        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(deliveries.Acked);
        Assert.Equal(1, dispatcher.StaleDrops);
        Assert.Equal(0, dispatcher.Handled);
        Assert.Empty(_world.Caches.Calls);
        Assert.Equal(0, _world.FixtureChanges.Size);
    }

    [Fact]
    public void ADeliveryOfAReplacedChannelIsDroppedBeforeTheCallback()
    {
        var deliveries = new FakeDeliveries { CurrentEpoch = 1 };
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        _world.Epoch = 1;
        _world.Caches.OnWrite = _ => deliveries.CurrentEpoch = 2;
        string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);

        _world.Handle(dispatcher, change);

        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(deliveries.Acked);
        Assert.Equal(1, dispatcher.StaleDrops);
        Assert.Equal(0, dispatcher.Handled);
        Assert.Contains("MatchFixtureChange od:match:198314", _world.Caches.Calls);
        Assert.Equal(0, _world.FixtureChanges.Size);
    }

    [Fact]
    public async Task ACacheWriteThatFailsAsTheChannelIsReplacedIsAStaleDrop()
    {
        var deliveries = new FakeDeliveries { CurrentEpoch = 1 };
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        _world.Epoch = 1;
        _world.Caches.OnWrite = _ =>
        {
            deliveries.CurrentEpoch = 2;
            throw new InvalidOperationException("the cache's bug");
        };

        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis()));

        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(deliveries.Acked);
        Assert.Equal(1, dispatcher.StaleDrops);
        Assert.Equal(0, dispatcher.Handled);
        Assert.Equal(1, dispatcher.SdkFailures);
        Assert.Equal("cache write", (await _world.NextFailureAsync()).Callback);
    }

    [Fact]
    public void ARepeatedFixtureChangeWhoseChannelIsReplacedIsAStaleDrop()
    {
        var deliveries = new FakeDeliveries { CurrentEpoch = 1 };
        SessionDispatcher first = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        _world.Epoch = 1;
        string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);
        _world.Handle(first, change);
        Assert.Single(_world.Listener.Messages);
        Assert.Single(deliveries.Acked);
        Assert.Single(_world.Facts.Facts);
        deliveries.ClearAcks();
        _world.Facts.Clear();
        SessionDispatcher second = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        _world.Listener.OnRaw = () => deliveries.CurrentEpoch = 2;

        _world.Handle(second, change);

        Assert.Single(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(deliveries.Acked);
        Assert.Equal(1, second.StaleDrops);
        Assert.Equal(0, second.Handled);
        Assert.Equal(1, second.RepeatedFixtureChanges);
    }

    [Fact]
    public async Task ADeliveryOfAReplacedChannelIsDroppedAtTheAck()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _world.Clock = FeedClock.Of(time);
        var broker = new FakeBroker();
        var transport = new BrokerTransport(
            Settings(),
            broker,
            "oddinfeed",
            _world.Clock,
            new RecordingConnectionEvents(),
            new RecordingLogger());
        BrokerSession brokerSession = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        try
        {
            string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);
            broker.Channels[1].Deliver(1, FeedMessages.RoutingKey(change), Encoding.UTF8.GetBytes(change));
            Assert.True(brokerSession.Queue.TryTake(out RawDelivery delivery));
            SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: brokerSession);
            _world.Listener.OnFixture = _ => brokerSession.Reset();

            dispatcher.Handle(delivery);

            Assert.Single(_world.Listener.Messages);
            Assert.Single(_world.Facts.Facts);
            Assert.Equal(0, dispatcher.StaleDrops);
            Assert.Equal(1, dispatcher.Handled);
            Assert.Equal(1, brokerSession.SkippedAcks);
            Assert.Equal(0, broker.StepCount(FakeBroker.AckStep));
            Assert.All(broker.Channels, channel => Assert.Empty(channel.Acks));
            Assert.Equal(1, _world.FixtureChanges.Size);
        }
        finally
        {
            TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
            Assert.True(report.AllEnded);
        }
    }

    // ---- fixture changes across sessions

    [Fact]
    public void AFixtureChangeDroppedForItsEpochIsDeliveredByTheOtherSession()
    {
        var firstDeliveries = new FakeDeliveries { CurrentEpoch = 2 };
        var secondDeliveries = new FakeDeliveries { CurrentEpoch = 1 };
        SessionDispatcher first = _world.Dispatcher(MessageInterest.AllMessages, deliveries: firstDeliveries);
        SessionDispatcher second = _world.Dispatcher(MessageInterest.AllMessages, deliveries: secondDeliveries);
        string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);

        _world.Epoch = 1;
        _world.Handle(first, change);
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(firstDeliveries.Acked);
        Assert.Equal(1, first.StaleDrops);
        Assert.Equal(0, _world.FixtureChanges.Size);

        _world.Epoch = 1;
        _world.Handle(second, change);
        Assert.Single(_world.Listener.Messages);
        Assert.Single(_world.Facts.Facts);
        Assert.Single(secondDeliveries.Acked);
        Assert.Equal(0, second.StaleDrops);
        Assert.Equal(1, _world.FixtureChanges.Size);
    }

    [Fact]
    public void AFixtureChangeTakenFirstByASessionNobodyListensToForThemIsDeliveredByTheOtherSession()
    {
        SessionDispatcher oddsOnly = _world.Dispatcher(MessageInterest.AllMessages, attach: false);
        oddsOnly.Session.OnOddsChange += (_, _) => { };
        SessionDispatcher listening = _world.Dispatcher(MessageInterest.AllMessages);
        string change = Fixtures.Read(SessionDispatchWorld.FixtureChange);

        _world.Handle(oddsOnly, change);
        Assert.Equal(0, _world.FixtureChanges.Size);
        Assert.Single(_world.Caches.Calls);

        _world.Handle(listening, change);
        Assert.Equal("OnFixtureChange", Assert.Single(_world.Listener.Messages).Callback);
        Assert.Equal(0, listening.RepeatedFixtureChanges);

        _world.Handle(oddsOnly, change);
        Assert.Equal(1, oddsOnly.RepeatedFixtureChanges);
        Assert.Equal(3, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public async Task TwoSessionsAtTheSameMomentDeliverAFixtureChangeOnce()
    {
        var firstDeliveries = new FakeDeliveries();
        var secondDeliveries = new FakeDeliveries();
        SessionDispatcher first = _world.Dispatcher(MessageInterest.AllMessages, deliveries: firstDeliveries);
        SessionDispatcher second = _world.Dispatcher(MessageInterest.AllMessages, deliveries: secondDeliveries);
        string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 2_000);
        string key = FeedMessages.RoutingKey(change);
        RawDelivery firstDelivery = _world.Delivery(Encoding.UTF8.GetBytes(change), key);
        RawDelivery secondDelivery = _world.Delivery(Encoding.UTF8.GetBytes(change), key);
        int inWrite = 0;
        var bothInWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        _world.Caches.OnWrite = call =>
        {
            if (call.StartsWith("MatchFixtureChange", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref inWrite) == 2)
                {
                    bothInWrite.TrySetResult();
                }

                release.Wait();
            }
        };
        Task one = Task.Run(() => first.Handle(firstDelivery), TestContext.Current.CancellationToken);
        Task two = Task.Run(() => second.Handle(secondDelivery), TestContext.Current.CancellationToken);

        await bothInWrite.Task.OrHang("both sessions in the cache write");
        release.Set();
        await Task.WhenAll(one, two).OrHang("both sessions handled");

        Assert.Single(_world.Listener.Messages);
        Assert.Equal(1, first.RepeatedFixtureChanges + second.RepeatedFixtureChanges);
        Assert.Equal(2, _world.Facts.Facts.Count);
        Assert.Equal(2, firstDeliveries.Acked.Count + secondDeliveries.Acked.Count);
        Assert.Equal(1, _world.FixtureChanges.Size);
    }

    // ---- a blocked handler delays nothing else

    [Fact]
    public async Task ABlockedHandlerOfOneSessionDelaysNeitherAnotherSessionNorTheAlivesNorAGlobalEvent()
    {
        var blockedDeliveries = new FakeDeliveries();
        var otherDeliveries = new FakeDeliveries();
        SessionDispatcher blocked = _world.Dispatcher(MessageInterest.AllMessages, deliveries: blockedDeliveries);
        SessionDispatcher other = _world.Dispatcher(MessageInterest.AllMessages, deliveries: otherDeliveries);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        blocked.Session.OnOddsChange += (_, _) =>
        {
            entered.TrySetResult();
            release.Wait();
        };
        var otherHeard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        other.Session.OnOddsChange += (_, _) => otherHeard.TrySetResult();
        blocked.Start();
        other.Start();
        try
        {
            string odds = Fixtures.Read(SessionDispatchWorld.OddsChange);
            Assert.Equal(
                Offer.Queued,
                blockedDeliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(odds),
                    FeedMessages.RoutingKey(odds))));
            await entered.Task.OrHang("the blocked handler entered");

            Assert.Equal(
                Offer.Queued,
                otherDeliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(odds),
                    FeedMessages.RoutingKey(odds))));
            await otherHeard.Task.OrHang("the other session's callback");

            var aliveQueue = new SessionQueue(1_000, 1L << 20, breaks: false);
            var aliveHeard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var alive = new AliveDispatcher(
                aliveQueue,
                SessionDispatchWorld.MaxMessageSize,
                new ClockOffsets(id => id == 1 || id == 2),
                new DelegateAliveFacts((_, _, _, _, _, _) => aliveHeard.TrySetResult()),
                _world.Clock);
            alive.Start();
            try
            {
                long wall = _world.Clock.WallMillis();
                string aliveXml = SessionDispatchWorld.Alive(2, true, wall);
                byte[] aliveBody = Encoding.UTF8.GetBytes(aliveXml);
                Assert.Equal(
                    Offer.Queued,
                    aliveQueue.Offer(new RawDelivery(
                        aliveBody,
                        aliveBody.Length,
                        "-.-.-.alive.-.-.-.-",
                        null,
                        0,
                        0,
                        new Stamp(wall, wall),
                        null)));
                await aliveHeard.Task.OrHang("the alive reached the actor");
            }
            finally
            {
                alive.Stop();
                await alive.Ended.OrHang("the alive dispatcher ended");
            }

            var globalHeard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _world.GlobalEvents.EventRecoveryCompleted += (_, _) => globalHeard.TrySetResult();
            _world.Events.EventRecoveryCompleted(2, new URN("od:match:1"), 1);
            await globalHeard.Task.OrHang("the global event");
        }
        finally
        {
            release.Set();
            blocked.Stop();
            other.Stop();
            await blocked.Ended.OrHang("the blocked dispatcher ended");
            await other.Ended.OrHang("the other dispatcher ended");
        }
    }

    [Fact]
    public async Task TheConsumerCallbackReturnsWhileAHandlerAndACacheWriteAreBlocked()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _world.Clock = FeedClock.Of(time);
        var broker = new FakeBroker();
        var transport = new BrokerTransport(
            Settings(),
            broker,
            "oddinfeed",
            _world.Clock,
            new RecordingConnectionEvents(),
            new RecordingLogger());
        BrokerSession sessionA = transport.AddSession(["#"], new RecordingSessionEvents());
        BrokerSession sessionB = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        var offsets = new RecordingOffsets(id => id == 1 || id == 2);
        SessionDispatcher dispatcherA = _world.Dispatcher(
            MessageInterest.AllMessages,
            deliveries: sessionA,
            offsets: offsets);
        SessionDispatcher dispatcherB = _world.Dispatcher(
            MessageInterest.AllMessages,
            deliveries: sessionB,
            offsets: offsets);
        var gate = new object();
        var handlerThreads = new List<int>();
        var cacheThreads = new List<int>();
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handlerRelease = new ManualResetEventSlim(false);
        dispatcherA.Session.OnOddsChange += (_, _) =>
        {
            lock (gate)
            {
                handlerThreads.Add(Environment.CurrentManagedThreadId);
            }

            handlerEntered.TrySetResult();
            handlerRelease.Wait();
        };
        var bHandlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcherB.Session.OnOddsChange += (_, _) =>
        {
            lock (gate)
            {
                handlerThreads.Add(Environment.CurrentManagedThreadId);
            }

            bHandlerEntered.TrySetResult();
        };
        var cacheEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cacheRelease = new ManualResetEventSlim(false);
        _world.Caches.OnWrite = call =>
        {
            lock (gate)
            {
                cacheThreads.Add(Environment.CurrentManagedThreadId);
            }

            if (call.StartsWith("MatchFixtureChange", StringComparison.Ordinal))
            {
                cacheEntered.TrySetResult();
                cacheRelease.Wait();
            }
        };
        dispatcherA.Start();
        dispatcherB.Start();
        var consumerThreads = new List<int>();
        try
        {
            string odds = Fixtures.Read(SessionDispatchWorld.OddsChange);
            consumerThreads.Add(Environment.CurrentManagedThreadId);
            broker.Channels[1].Deliver(1, FeedMessages.RoutingKey(odds), Encoding.UTF8.GetBytes(odds));
            await handlerEntered.Task.OrHang("the handler entered");

            string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);
            consumerThreads.Add(Environment.CurrentManagedThreadId);
            broker.Channels[2].Deliver(1, FeedMessages.RoutingKey(change), Encoding.UTF8.GetBytes(change));
            await cacheEntered.Task.OrHang("the cache write entered");

            consumerThreads.Add(await Task.Run(
                    () =>
                    {
                        int thread = Environment.CurrentManagedThreadId;
                        broker.Channels[1].Deliver(
                            2,
                            FeedMessages.RoutingKey(odds),
                            Encoding.UTF8.GetBytes(odds));
                        return thread;
                    },
                    TestContext.Current.CancellationToken)
                .OrHang("the session consumer callback returned"));
            Assert.Equal(1, sessionA.Queue.Size);

            consumerThreads.Add(await Task.Run(
                    () =>
                    {
                        int thread = Environment.CurrentManagedThreadId;
                        broker.Channels[2].Deliver(
                            2,
                            FeedMessages.RoutingKey(odds),
                            Encoding.UTF8.GetBytes(odds));
                        return thread;
                    },
                    TestContext.Current.CancellationToken)
                .OrHang("the second session's consumer callback returned"));
            Assert.Equal(1, sessionB.Queue.Size);

            long wall = _world.Clock.WallMillis();
            string alive = SessionDispatchWorld.Alive(2, true, wall);
            await Task.Run(
                    () => broker.Channels[0].Deliver(1, "-.-.-.alive.-.-.-.-", Encoding.UTF8.GetBytes(alive)),
                    TestContext.Current.CancellationToken)
                .OrHang("the alive consumer callback returned");
            Assert.Equal(1, transport.AliveQueue.Size);

            cacheRelease.Set();
            handlerRelease.Set();
            await bHandlerEntered.Task.OrHang("the second session's callback");
            await _world.Facts.WhenFactsAsync(4).OrHang("the four facts");
            List<int> recorded;
            lock (gate)
            {
                recorded = [.. handlerThreads, .. cacheThreads];
            }

            recorded.AddRange(offsets.Threads);
            recorded.AddRange(_world.Facts.Threads);
            Assert.DoesNotContain(recorded, thread => consumerThreads.Contains(thread));
        }
        finally
        {
            cacheRelease.Set();
            handlerRelease.Set();
            dispatcherA.Stop();
            dispatcherB.Stop();
            await dispatcherA.Ended.OrHang("the first dispatcher ended");
            await dispatcherB.Ended.OrHang("the second dispatcher ended");
            TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
            Assert.True(report.AllEnded);
        }
    }

    [Fact]
    public async Task AThreadWaitingInTakeEndsWithNullWhenTheSessionStopsTaking()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _world.Clock = FeedClock.Of(time);
        var broker = new FakeBroker();
        var transport = new BrokerTransport(
            Settings(),
            broker,
            "oddinfeed",
            _world.Clock,
            new RecordingConnectionEvents(),
            new RecordingLogger());
        BrokerSession brokerSession = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", TestContext.Current.CancellationToken).OrHang("the open");
        try
        {
            var taken = new TaskCompletionSource<RawDelivery?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() => taken.TrySetResult(brokerSession.Take())) { IsBackground = true };
            thread.Start();
            await Wait.UntilAsync(
                () => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                "the take waiting");
            brokerSession.StopTaking();
            Assert.Null(await taken.Task.OrHang("the take ended"));
        }
        finally
        {
            TransportCloseReport report = await transport.CloseAsync().OrHang("the close");
            Assert.True(report.AllEnded);
        }
    }

    // ---- failures of handlers and steps

    [Fact]
    public async Task AHandlerThatThrowsFromASecondSubscriberIsReportedAndTheNextSubscriberIsCalled()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        var order = new List<string>();
        dispatcher.Session.OnOddsChange += (_, _) => order.Add("second");
        dispatcher.Session.OnOddsChange += (_, _) =>
        {
            order.Add("third");
            throw new InvalidOperationException("the second subscriber's bug");
        };
        dispatcher.Session.OnOddsChange += (_, _) => order.Add("fourth");

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.Equal(SecondThirdFourth, order);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("OnOddsChange", failure.Callback);
        Assert.True(failure.IsClientCode);
        Assert.Equal("the second subscriber's bug", failure.Exception.Message);
        Assert.Equal(1, dispatcher.CallbackFailures);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Single(_world.Facts.Facts);
    }

    [Fact]
    public void AnAsyncVoidHandlerIsNotAwaited()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable VSTHRD100, VSTHRD101 // The client's async void handler is what the test exercises.
        dispatcher.Session.OnOddsChange += async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
#pragma warning restore VSTHRD100, VSTHRD101

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.True(entered.Task.IsCompleted);
        Assert.Equal(1, dispatcher.Handled);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Single(_world.Facts.Facts);
        release.TrySetResult();
    }

    [Fact]
    public async Task AHandlerThatClosesFromItsOwnThreadStillFinishesItsDelivery()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        Task<bool>? selfAwait = null;
        _world.Listener.OnOdds = _ =>
        {
            dispatcher.Stop();
            selfAwait = dispatcher.AwaitStop(_world.Clock.MonoMillis() + 10_000, Thread.CurrentThread);
        };
        dispatcher.Start();
        string xml = Fixtures.Read(SessionDispatchWorld.OddsChange);
        Assert.Equal(
            Offer.Queued,
            _world.Deliveries.Offer(_world.Delivery(Encoding.UTF8.GetBytes(xml), FeedMessages.RoutingKey(xml))));

        await dispatcher.Ended.OrHang("the dispatcher ended");

        Assert.NotNull(selfAwait);
        Assert.True(await selfAwait!.OrHang("the handler's own await"));
        Assert.Single(_world.Listener.Messages);
        Assert.Single(_world.Facts.Facts);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
    }

    [Fact]
    public async Task AnAckThatNeverCompletesUntilItsChannelEndsIsWaitedForOnceAndAnInterruptDoesNotRepeatIt()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Deliveries.HoldAck();
        dispatcher.Start();
        try
        {
            string xml = Fixtures.Read(SessionDispatchWorld.OddsChange);
            Assert.Equal(
                Offer.Queued,
                _world.Deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(xml),
                    FeedMessages.RoutingKey(xml))));
            await _world.Deliveries.WhenAckedAsync().OrHang("the acknowledgement recorded");
            Assert.Equal(0, dispatcher.Handled);
            Assert.NotNull(dispatcher.BusySince);

            await Wait.UntilAsync(
                () => (dispatcher.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                "the dispatcher waiting for the acknowledgement");
            dispatcher.Thread.Interrupt();
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the dispatcher ended");

            Assert.Single(_world.Deliveries.Acked);
            Assert.Equal(1, dispatcher.Handled);
            Assert.Equal(0, dispatcher.SdkFailures);
            Assert.Single(_world.Facts.Facts);
        }
        finally
        {
            dispatcher.Stop();
        }
    }

    [Fact]
    public async Task AnInterruptDoesNotEndTheWaitForAPendingAck()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Deliveries.HoldAck();
        // set on the dispatcher's own thread, so the wait for the pending ack always meets it
        _world.Deliveries.OnAcked = () => Thread.CurrentThread.Interrupt();
        dispatcher.Start();
        try
        {
            string xml = Fixtures.Read(SessionDispatchWorld.OddsChange);
            Assert.Equal(
                Offer.Queued,
                _world.Deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(xml),
                    FeedMessages.RoutingKey(xml))));
            await _world.Deliveries.WhenAckedAsync().OrHang("the acknowledgement recorded");

            // a dispatcher that gave up the wait counts the delivery and waits for the next one
            await Wait.UntilAsync(
                () => dispatcher.Handled > 0
                      || (dispatcher.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                "the dispatcher waiting again");
            Assert.Equal(0, dispatcher.Handled);
            Assert.NotNull(dispatcher.BusySince);

            _world.Deliveries.ReleaseAck();
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the dispatcher ended");
            Assert.Single(_world.Deliveries.Acked);
            Assert.Equal(1, dispatcher.Handled);
            Assert.Equal(0, dispatcher.SdkFailures);
        }
        finally
        {
            _world.Deliveries.ReleaseAck();
            dispatcher.Stop();
        }
    }

    [Fact]
    public async Task AnExceptionFromACacheIsReportedAndTheMessageIsAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Caches.OnWrite = _ => throw new InvalidOperationException("the cache's bug");
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.FixtureChange));

        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Listener.Unparsable);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("cache write", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Equal("the cache's bug", failure.Exception.Message);
        Assert.Equal(1, dispatcher.SdkFailures);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Single(_world.Facts.Facts);
        Assert.Equal(0, _world.FixtureChanges.Size);
    }

    [Fact]
    public async Task AnExceptionFromTheMapperIsReportedAndTheNextMessageArrives()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", "od:tournament:7"),
            "hi.-.live.bet_stop.-.od:tournament.7.-");
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("build", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Equal(1, dispatcher.SdkFailures);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Single(_world.Facts.Facts);
        Assert.Single(_world.Listener.Unparsable);

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Listener.Messages);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public async Task AnExceptionFromTheOffsetsIsReportedAndTheMessageIsAcknowledged()
    {
        var offsets = new ThrowingOffsets();
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, offsets: offsets);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("dispatch", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Equal("the offsets' bug", failure.Exception.Message);
        Assert.Equal(1, dispatcher.SdkFailures);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(_world.Listener.Messages);

        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, true));
        CallbackFailureEventArgs second = await _world.NextFailureAsync();
        Assert.Equal("dispatch", second.Callback);
        Assert.Equal(2, dispatcher.SdkFailures);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
        Assert.Empty(_world.Facts.Facts);

        offsets.Throw = false;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Listener.Messages);
        Assert.Single(_world.Facts.Facts);
        Assert.Equal(3, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public async Task AnExceptionFromTheFactsIsReportedAndTheMessageIsAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Facts.ThrowingFact = "processed";
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("dispatch", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Equal("the facts' bug", failure.Exception.Message);
        Assert.Equal(1, dispatcher.SdkFailures);
        Assert.Empty(_world.Facts.Facts);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
        Assert.Single(_world.Listener.Messages);

        _world.Facts.ThrowingFact = "alive";
        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, true));
        CallbackFailureEventArgs second = await _world.NextFailureAsync();
        Assert.Equal("dispatch", second.Callback);
        Assert.Equal(2, dispatcher.SdkFailures);
        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(2, _world.Deliveries.Acked.Count);

        _world.Facts.ThrowingFact = null;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Facts.Facts);
        Assert.Equal(2, _world.Listener.Messages.Count);
        Assert.Equal(3, _world.Deliveries.Acked.Count);
    }

    // ---- order across replaced channels

    [Fact]
    public async Task TheMessagesOfASessionArriveInOrderAcrossTwoReplacedChannelsWithTheHandlerBlockedAtEachReplacement()
    {
        var deliveries = new FakeDeliveries { CurrentEpoch = 1 };
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdHeard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFirst = new ManualResetEventSlim(false);
        using var releaseSecond = new ManualResetEventSlim(false);
        int calls = 0;
        _world.Listener.OnOdds = _ =>
        {
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                enteredFirst.TrySetResult();
                releaseFirst.Wait();
            }
            else if (call == 2)
            {
                enteredSecond.TrySetResult();
                releaseSecond.Wait();
            }
            else
            {
                thirdHeard.TrySetResult();
            }
        };
        dispatcher.Start();
        try
        {
            string first = OddsOf(1);
            string second = OddsOf(2);
            string third = OddsOf(3);
            _world.Epoch = 1;
            Assert.Equal(
                Offer.Queued,
                deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(first),
                    FeedMessages.RoutingKey(first))));
            await enteredFirst.Task.OrHang("the first callback entered");

            deliveries.ReplaceChannel(2);
            _world.Epoch = 2;
            Assert.Equal(
                Offer.Queued,
                deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(second),
                    FeedMessages.RoutingKey(second))));
            releaseFirst.Set();
            await enteredSecond.Task.OrHang("the second callback entered");

            deliveries.ReplaceChannel(3);
            _world.Epoch = 3;
            Assert.Equal(
                Offer.Queued,
                deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(third),
                    FeedMessages.RoutingKey(third))));
            releaseSecond.Set();
            await thirdHeard.Task.OrHang("the third callback");
            await _world.Facts.WhenFactsAsync(3).OrHang("three facts");
        }
        finally
        {
            releaseFirst.Set();
            releaseSecond.Set();
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the dispatcher ended");
        }

        Assert.Equal(
            MatchOneTwoThree,
            _world.Listener.Messages.Select(
                received => ((IEventMessage<ISportEvent>)received.Message!).Event.Id.ToString()));
        Assert.Equal(new ulong[] { 1, 2, 3 }, deliveries.Acked);
        Assert.Equal(3, dispatcher.Handled);
    }

    // ---- more ways a step drops or fails

    [Fact]
    public void AStaleDeliveryReachesNoRawCallbackAndNoFact()
    {
        var deliveries = new FakeDeliveries { CurrentEpoch = 2 };
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        _world.Epoch = 1;

        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, true));

        Assert.Empty(_world.Listener.RawCalls);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(deliveries.Acked);
        Assert.Equal(1, dispatcher.StaleDrops);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public void AStaleUnparsableMessageReachesNoCallback()
    {
        var deliveries = new FakeDeliveries { CurrentEpoch = 1 };
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        _world.Epoch = 1;
        _world.Listener.OnRaw = () => deliveries.CurrentEpoch = 2;
        byte[] broken = Encoding.UTF8.GetBytes("<odds_change product=\"2\"");

        dispatcher.Handle(_world.Delivery(broken, "hi.-.live.odds_change.-.od:match.198314.-"));

        Assert.Empty(_world.Listener.Unparsable);
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(deliveries.Acked);
        Assert.Equal(1, dispatcher.StaleDrops);
        Assert.Equal(1, dispatcher.Unparsable);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public void ARepeatedFixtureChangeWritesNoCache()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);

        _world.Handle(dispatcher, change);
        _world.Handle(dispatcher, change);

        Assert.Single(_world.Listener.Messages);
        Assert.Equal(1, dispatcher.RepeatedFixtureChanges);
        Assert.Equal(
            1,
            _world.Caches.Calls.Count(call => call.StartsWith("MatchFixtureChange", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ACacheWriteThatFailsAsTheCloseBeginsPostsNoFactAndIsNotAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Caches.OnWrite = _ =>
        {
            dispatcher.Stop();
            throw new InvalidOperationException("the cache's bug");
        };

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.FixtureChange));

        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(_world.Deliveries.Acked);
        Assert.Equal(0, dispatcher.Handled);
        Assert.Equal(1, dispatcher.SdkFailures);
        Assert.Equal("cache write", (await _world.NextFailureAsync()).Callback);
    }

    [Fact]
    public void ACloseDuringTheRawEventOfAnUnknownProducerDropsTheDeliveryUnacknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnRaw = dispatcher.Stop;

        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("product=\"2\"", "product=\"7\""));

        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(_world.Deliveries.Acked);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public void ACloseBeforeADisabledProducersDiscardPostsNoFactAndIsNotAcknowledged()
    {
        _world.Producers.SetProducerState(2, false);
        foreach (string message in new[]
                 {
                     Fixtures.Read(SessionDispatchWorld.OddsChange),
                     SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest),
                 })
        {
            SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
            _world.Listener.OnRaw = dispatcher.Stop;

            _world.Handle(dispatcher, message);

            Assert.Empty(_world.Facts.Facts);
            Assert.Empty(_world.Deliveries.Acked);
            Assert.Equal(0, dispatcher.Handled);
        }
    }

    [Fact]
    public void AClosedFeedReachesNoRawCallback()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.FeedClosed = true;

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.Empty(_world.Listener.RawCalls);
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(_world.Deliveries.Acked);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public async Task AMessageWhoseRoutingKeyNamesAnotherEventIsUnparsableAndWritesNoCache()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string change = SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis());
        string routed = FeedMessages.RoutingKey(change).Replace("od:match.198314", "od:match.198315");

        _world.Handle(dispatcher, change, routed);

        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Caches.Calls);
        Assert.Empty(_world.Facts.Facts);
        Assert.Single(_world.Deliveries.Acked);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Equal(
            "the routing key names od:match:198315 and the message names od:match:198314",
            failure.Exception.Message);

        string fixture = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);
        string fixtureKey = FeedMessages.RoutingKey(fixture).Replace("od:match.198314", "od:match.198315");
        _world.Handle(dispatcher, fixture, fixtureKey);
        Assert.Equal(2, _world.Listener.Unparsable.Count);
        Assert.Equal(0, _world.FixtureChanges.Size);
        Assert.Equal("decode", (await _world.NextFailureAsync()).Callback);
    }

    [Fact]
    public void AnInterruptACallbackLeavesIsConsumedBeforeTheNextSubscriber()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        dispatcher.Session.OnOddsChange += (_, _) => Thread.CurrentThread.Interrupt();
        bool interrupted = false;
        dispatcher.Session.OnOddsChange += (_, _) =>
        {
            try
            {
                using var probe = new ManualResetEvent(true);
                probe.WaitOne();
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }
        };

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.False(interrupted);
    }

    [Fact]
    public void AnInterruptLeftByAFactIsConsumedAtTheEndOfTheDelivery()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Facts.BeforePost = () => Thread.CurrentThread.Interrupt();

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Facts.BeforePost = null;

        using var probe = new ManualResetEvent(true);
        Assert.True(probe.WaitOne());
    }

    [Fact]
    public void AnInterruptLeftByTheRawCallbackOfADeliveryDroppedByTheCloseIsConsumed()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnRaw = () =>
        {
            Thread.CurrentThread.Interrupt();
            dispatcher.Stop();
        };

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.Empty(_world.Deliveries.Acked);
        Assert.Equal(0, dispatcher.Handled);
        using var probe = new ManualResetEvent(true);
        Assert.True(probe.WaitOne());
    }

    [Fact]
    public void AnInterruptSetDuringTheAckIsConsumedAtTheEndOfTheDelivery()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        // the session's raise consumes the raw callback's own interrupt first, so the ack sets it
        _world.Deliveries.OnAck = () => Thread.CurrentThread.Interrupt();

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
        using var probe = new ManualResetEvent(true);
        Assert.True(probe.WaitOne());
    }

    [Fact]
    public async Task AFailureSinkConsumesAnInterruptBeforeLogging()
    {
        var logger = new InterruptProbeLogger();
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, logger: logger);
        dispatcher.Session.OnOddsChange += (_, _) =>
        {
            Thread.CurrentThread.Interrupt();
            throw new InvalidOperationException("the client's bug");
        };

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.Equal("OnOddsChange", (await _world.NextFailureAsync()).Callback);
        Assert.False(logger.Interrupted);
    }

    [Fact]
    public void AnOddsChangeThatAnswersARecoveryRequestDoesNotTakeOver()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long now = _world.Clock.WallMillis();

        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("5", now));
        _world.Handle(
            dispatcher,
            SessionDispatchWorld.WithStatusAt("5", now + 1).Replace("<odds_change ", "<odds_change request_id=\"77\" "));

        IReadOnlyList<string> calls = _world.Caches.Calls;
        Assert.Equal(2, calls.Count);
        Assert.EndsWith(" True 5", calls[0], StringComparison.Ordinal);
        Assert.EndsWith(" False 5", calls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void AReplaySessionWritesItsStatusAsReplayed()
    {
        SessionDispatcher replay = _world.Dispatcher(MessageInterest.AllMessages, replay: true);
        _world.Handle(replay, SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis()));

        string call = Assert.Single(_world.Caches.Calls);
        Assert.StartsWith("Replayed od:match:198314 2 ", call, StringComparison.Ordinal);
        Assert.EndsWith(" 5", call, StringComparison.Ordinal);
    }

    private sealed class InterruptProbeLogger : Microsoft.Extensions.Logging.ILogger
    {
        internal bool Interrupted { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            try
            {
                using var probe = new ManualResetEvent(true);
                probe.WaitOne();
            }
            catch (ThreadInterruptedException)
            {
                Interrupted = true;
            }
        }
    }

    private static AmqpSettings Settings()
        => new(
            "mq.example.invalid",
            5671,
            "secret-token",
            "of-sdk-test",
            null,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(5),
            1 << 20,
            10,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10));

    private static string OddsOf(int matchId)
        => Fixtures.Read(SessionDispatchWorld.OddsChange).Replace(
            "od:match:198314",
            "od:match:" + matchId.ToString(CultureInfo.InvariantCulture));

    private sealed class RecordingOffsets : ClockOffsets
    {
        private readonly object _gate = new();
        private readonly List<int> _threads = new();

        internal RecordingOffsets(Func<long, bool> known)
            : base(known)
        {
        }

        internal IReadOnlyList<int> Threads
        {
            get
            {
                lock (_gate)
                {
                    return [.. _threads];
                }
            }
        }

        internal override long Mark(long producerId, long generatedAt, Stamp received)
        {
            lock (_gate)
            {
                _threads.Add(Environment.CurrentManagedThreadId);
            }

            return base.Mark(producerId, generatedAt, received);
        }

        internal override long MarkAliveCopy(long producerId, long generatedAt, Stamp received)
        {
            lock (_gate)
            {
                _threads.Add(Environment.CurrentManagedThreadId);
            }

            return base.MarkAliveCopy(producerId, generatedAt, received);
        }
    }

    private sealed class ThrowingOffsets : ClockOffsets
    {
        internal ThrowingOffsets()
            : base(id => id == 1 || id == 2)
        {
        }

        internal bool Throw { get; set; } = true;

        internal override long Mark(long producerId, long generatedAt, Stamp received)
            => Throw
                ? throw new InvalidOperationException("the offsets' bug")
                : base.Mark(producerId, generatedAt, received);

        internal override long MarkAliveCopy(long producerId, long generatedAt, Stamp received)
            => Throw
                ? throw new InvalidOperationException("the offsets' bug")
                : base.MarkAliveCopy(producerId, generatedAt, received);
    }
}
