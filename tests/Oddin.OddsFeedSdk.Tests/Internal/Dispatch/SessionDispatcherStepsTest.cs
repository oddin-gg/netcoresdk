using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// The dispatcher with the close, a replaced channel or a second session at every point between two of
/// its steps, acknowledgements and handlers that misbehave, and the limits with no room to spare.
/// </summary>
public class SessionDispatcherStepsTest : IAsyncLifetime
{
    private readonly SessionDispatchWorld _world = new();
    private int _sessionIds;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- harness

    /// <summary>Counts the points between the steps and does one thing at each chosen one.</summary>
    private sealed class Steps
    {
        private readonly Dictionary<int, Action> _at = new();
        private bool _inside;

        internal int Count { get; private set; }

        /// <summary>The setup reads the clock too: count from here.</summary>
        internal void Restart() => Count = 0;

        internal void At(int step, Action action) => _at[step] = action;

        internal void Tick()
        {
            if (_inside)
                return;
            Count++;
            if (_at.Remove(Count, out Action? action))
            {
                _inside = true;
                try
                {
                    action();
                }
                finally
                {
                    _inside = false;
                }
            }
        }
    }

    private sealed class TickingTime(TimeProvider inner, Action tick) : TimeProvider
    {
        public override long TimestampFrequency => inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow()
        {
            tick();
            return inner.GetUtcNow();
        }

        public override long GetTimestamp()
        {
            tick();
            return inner.GetTimestamp();
        }
    }

    private sealed class ProbeDeliveries(FakeDeliveries inner, Action tick) : ISessionDeliveries
    {
        /// <summary>Set: takes the acknowledgements instead of the point and the inner deliveries.</summary>
        internal Action<ulong>? Acking { get; set; }

        public RawDelivery? Take() => inner.Take();

        public void StopTaking() => inner.StopTaking();

        public long Epoch()
        {
            tick();
            return inner.Epoch();
        }

        public Task AckAsync(RawDelivery delivery)
        {
            if (Acking is not null)
            {
                Acking(delivery.DeliveryTag);
                return Task.CompletedTask;
            }

            tick();
            return inner.AckAsync(delivery);
        }
    }

    private sealed class Side
    {
        internal required SessionDispatcher Dispatcher { get; init; }

        internal required SessionListener Listener { get; init; }

        internal required RecordingSessionFacts Facts { get; init; }

        internal required FakeDeliveries Deliveries { get; init; }

        internal bool Closed { get; set; }

        internal bool Flipped { get; set; }

        internal bool Got => Listener.Messages.Count > 0;

        internal bool ToldProcessed => Facts.Facts.Any(f => f.StartsWith("processed", StringComparison.Ordinal));

        internal void Flip(bool close)
        {
            Flipped = true;
            if (close)
                Closed = true;
            else
                Deliveries.ReplaceChannel(1);
        }
    }

    private Side NewSide(Steps steps, FixtureChanges memory, FeedClock clock, MessageInterest? interest = null)
    {
        var session = new OddsFeedSession(
            ++_sessionIds, interest ?? MessageInterest.AllMessages, _world.Feed, NullLogger.Instance);
        var listener = new SessionListener();
        listener.Attach(session);
        var facts = new RecordingSessionFacts { BeforePost = steps.Tick };
        var deliveries = new FakeDeliveries();
        Side? side = null;
        var pipeline = new Pipeline(
            _world.Mapper,
            _world.Caches,
            _world.Producers,
            memory,
            _world.Offsets,
            _world.Events,
            clock,
            SessionDispatchWorld.MaxMessageSize);
        var dispatcher = new SessionDispatcher(
            session,
            new ProbeDeliveries(deliveries, steps.Tick),
            facts,
            false,
            () =>
            {
                steps.Tick();
                return side!.Closed;
            },
            pipeline);
        listener.OnRaw = steps.Tick;
        listener.OnFixture = _ => steps.Tick();
        listener.OnOdds = _ => steps.Tick();
        side = new Side { Dispatcher = dispatcher, Listener = listener, Facts = facts, Deliveries = deliveries };
        return side;
    }

    private RawDelivery Delivery(string xml)
        => _world.Delivery(Encoding.UTF8.GetBytes(xml), FeedMessages.RoutingKey(xml));

    private static string Change() => Fixtures.Read(SessionDispatchWorld.FixtureChange);

    // ---- close / channel flipped between any two steps

    public static TheoryData<string, bool, bool, bool> Flips()
    {
        var data = new TheoryData<string, bool, bool, bool>();
        foreach (string kind in new[] { "fixture", "odds" })
            foreach (bool close in new[] { false, true })
                foreach (bool cacheThrows in new[] { false, true })
                    foreach (bool memoryClockTicks in new[] { false, true })
                        data.Add(kind, close, cacheThrows, memoryClockTicks);
        return data;
    }

    [Theory]
    [MemberData(nameof(Flips))]
    public void AFlipBetweenAnyTwoStepsBreaksNothing(string kind, bool close, bool cacheThrows, bool memoryClockTicks)
    {
        string xml = kind == "fixture" ? Change() : Fixtures.Read(SessionDispatchWorld.WithStatus);
        var violations = new List<string>();
        int swept = 0;
        for (int step = 1; step < 200; step++)
        {
            var steps = new Steps();
            var never = new Steps();
            var clock = FeedClock.Of(new TickingTime(_world.Split, steps.Tick));
            var memory = new FixtureChanges(memoryClockTicks ? clock : _world.Clock);
            Side a = NewSide(steps, memory, clock);
            Side b = NewSide(never, memory, _world.Clock);
            _world.Caches.OnWrite = cacheThrows
                ? _ =>
                {
                    steps.Tick();
                    throw new InvalidOperationException("landed and threw");
                }
            : _ => steps.Tick();
            steps.Restart();
            steps.At(step, () => a.Flip(close));

            a.Dispatcher.Handle(Delivery(xml));
            if (!a.Flipped)
                break;
            swept++;
            _world.Caches.OnWrite = null;
            b.Dispatcher.Handle(Delivery(xml));

            string at = "step " + step + ": ";
            bool repeated = a.Dispatcher.RepeatedFixtureChanges > 0;
            if (!a.Got && a.ToldProcessed && !cacheThrows && !repeated)
                violations.Add(at + "processed told for a message A's client did not get");
            if (a.Deliveries.Acked.Count > 1)
                violations.Add(at + "acked twice");
            if (close && a.Got && a.Deliveries.Acked.Count != 1)
                violations.Add(at + "got but not acked");
            if (!close && a.Deliveries.Acked.Count + a.Dispatcher.StaleDrops != 1)
                violations.Add(at + "acks " + a.Deliveries.Acked.Count + " stale drops " + a.Dispatcher.StaleDrops);
            if (close && a.Deliveries.Acked.Count == 0 && a.ToldProcessed && !cacheThrows)
                violations.Add(at + "dropped by the close and told processed");
            if (kind == "fixture" && !a.Got && !b.Got)
                violations.Add(at + "no client got the fixture change");
        }

        Assert.True(swept > 3, "swept only " + swept);
        Assert.Empty(violations);
    }

    // ---- two sessions, one dropped at each step

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TwoSessionsOneDroppedAtEachStepNeverLoseTheFixtureChange(bool closeA, bool closeB)
    {
        var violations = new List<string>();
        int runs = 0;
        // i: the step of A at which B runs; j: at which A is flipped; m: at which B is flipped. 0: never
        for (int i = 1; i < 40; i++)
        {
            bool bRanInside = false;
            for (int j = 0; j < 40; j++)
            {
                for (int m = 0; m < 30; m++)
                {
                    var stepsA = new Steps();
                    var stepsB = new Steps();
                    var clockA = FeedClock.Of(new TickingTime(_world.Split, stepsA.Tick));
                    var clockB = FeedClock.Of(new TickingTime(_world.Split, stepsB.Tick));
                    var memory = new FixtureChanges(_world.Clock);
                    Side a = NewSide(stepsA, memory, clockA);
                    Side b = NewSide(stepsB, memory, clockB);
                    bool bRan = false;
                    void RunB()
                    {
                        bRan = true;
                        b.Dispatcher.Handle(Delivery(Change()));
                    }

                    stepsA.Restart();
                    stepsB.Restart();
                    if (j == i)
                    {
                        stepsA.At(i, () =>
                        {
                            a.Flip(closeA);
                            RunB();
                        });
                    }
                    else
                    {
                        stepsA.At(i, RunB);
                        if (j > 0)
                            stepsA.At(j, () => a.Flip(closeA));
                    }

                    if (m > 0)
                        stepsB.At(m, () => b.Flip(closeB));

                    a.Dispatcher.Handle(Delivery(Change()));
                    if (!bRan)
                        break;
                    bRanInside = true;
                    runs++;

                    string at = $"B at {i}, A flipped at {j}, B flipped at {m}: ";
                    if (!a.Got && !b.Got && memory.Size != 0)
                        violations.Add(at + "no client got it, yet it is remembered");
                    if (!a.Flipped && !a.Got && !b.Got)
                        violations.Add(at + "A was not dropped, no client got it");
                    if (!b.Flipped && !a.Got && !b.Got)
                        violations.Add(at + "B was not dropped, no client got it");
                    if (a.Got && b.Got)
                        violations.Add(at + "both got it");
                    if (!a.Got && !b.Got && (a.ToldProcessed || b.ToldProcessed))
                        violations.Add(at + "processed told, no client got it");

                    if (m > 0 && !b.Flipped)
                        break;
                }
            }

            if (!bRanInside)
                break;
        }

        Assert.True(runs > 100, "only " + runs);
        Assert.True(violations.Count == 0, string.Join("\n", violations.Take(10)));
    }

    // ---- alive, snapshot complete, discarded

    [Theory]
    [InlineData("alive", false)]
    [InlineData("alive", true)]
    [InlineData("complete", false)]
    [InlineData("complete", true)]
    [InlineData("discarded", false)]
    [InlineData("discarded", true)]
    [InlineData("discardedComplete", false)]
    [InlineData("discardedComplete", true)]
    public void AControlMessageIsToldAndAckedTogetherUnderAClose(string kind, bool throwing)
    {
        string xml = kind switch
        {
            "alive" => SessionDispatchWorld.Alive(2, true),
            "complete" or "discardedComplete" => SessionDispatchWorld.SnapshotComplete(2, 77),
            // the fixture is of producer 2 and carries a request id
            _ => Fixtures.Read(SessionDispatchWorld.OddsChange),
        };
        if (kind.StartsWith("discarded", StringComparison.Ordinal))
        {
            xml = xml.Replace("product=\"1\"", "product=\"2\"");
            _world.Producers.SetProducerState(2, false);
        }

        var violations = new List<string>();
        int swept = 0;
        for (int step = 1; step < 100; step++)
        {
            var steps = new Steps();
            var clock = FeedClock.Of(new TickingTime(_world.Split, steps.Tick));
            Side a = NewSide(steps, _world.FixtureChanges, clock);
            bool reached = false;
            if (throwing)
                a.Facts.BeforePost = () =>
                {
                    steps.Tick();
                    reached = true;
                    throw new InvalidOperationException("the facts threw");
                };
            steps.Restart();
            steps.At(step, () => a.Flip(true));

            a.Dispatcher.Handle(Delivery(xml));
            if (!a.Flipped)
                break;
            swept++;

            bool told = a.Facts.Facts.Count > 0;
            if (throwing)
            {
                if (reached != (a.Deliveries.Acked.Count == 1))
                    violations.Add(
                        $"step {step}: fact {(reached ? "reached" : "not reached")} acks {a.Deliveries.Acked.Count}");
            }
            else if (told != (a.Deliveries.Acked.Count == 1))
            {
                violations.Add($"step {step}: told [{string.Join(", ", a.Facts.Facts)}] acks {a.Deliveries.Acked.Count}");
            }
        }

        Assert.True(swept > 1, "swept only " + swept);
        Assert.Empty(violations);
    }

    // ---- acknowledgements

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureNoStepGuardsIsAcknowledgedUnlessTheCloseBegan(bool close)
    {
        var deliveries = new FakeDeliveries();
        var probe = new ProbeDeliveries(deliveries, () =>
        {
            _world.FeedClosed = close;
            throw new InvalidOperationException("no step expects this");
        });
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: probe);
        var acks = new List<ulong>();
        probe.Acking = acks.Add;

        dispatcher.Handle(Delivery(Fixtures.Read(SessionDispatchWorld.BetStop)));

        Assert.Equal(close ? [] : [1UL], acks);
        Assert.Equal("dispatch", (await _world.NextFailureAsync()).Callback);
        Assert.Empty(_world.Listener.Messages);
    }

    private sealed class ScriptedAcks(Func<ulong, Task> ack) : ISessionDeliveries
    {
        private readonly FakeDeliveries _inner = new();

        internal void Offer(RawDelivery delivery) => _inner.Offer(delivery);

        public RawDelivery? Take() => _inner.Take();

        public void StopTaking() => _inner.StopTaking();

        public long Epoch() => 0;

        public Task AckAsync(RawDelivery delivery) => ack(delivery.DeliveryTag);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("faulted")]
    [InlineData("cancelled")]
    [InlineData("interruptedThenFaulted")]
    [InlineData("interruptedThenCancelled")]
    public async Task ABadAcknowledgementDoesNotStopTheSession(string kind)
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = new ScriptedAcks(tag =>
        {
            if (tag != 1)
            {
                secondAsked.TrySetResult();
                return Task.CompletedTask;
            }

            asked.TrySetResult(Thread.CurrentThread);
            return kind switch
            {
                "throws" => throw new InvalidOperationException("at once"),
                "faulted" => Task.FromException(new InvalidOperationException("faulted")),
                "cancelled" => Task.FromCanceled(new CancellationToken(true)),
                _ => pending.Task,
            };
        });
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: deliveries);
        deliveries.Offer(Delivery(Fixtures.Read(SessionDispatchWorld.OddsChange)));
        deliveries.Offer(Delivery(Fixtures.Read(SessionDispatchWorld.BetStop)));
        dispatcher.Start();
        try
        {
            Thread thread = await asked.Task.OrHang("the acknowledgement asked");
            if (kind.StartsWith("interrupted", StringComparison.Ordinal))
            {
                await Wait.UntilAsync(
                    () => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    "the dispatcher waiting in the acknowledgement");
                thread.Interrupt();
                if (kind == "interruptedThenFaulted")
                    pending.SetException(new InvalidOperationException("later"));
                else
                    pending.SetCanceled(Ct);
            }

            await secondAsked.Task.OrHang("the second delivery acked");
        }
        finally
        {
            pending.TrySetResult();
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the end");
        }

        Assert.Equal(1, dispatcher.SdkFailures);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("ack", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Equal(2, _world.Listener.Messages.Count);
        Assert.Equal(2, dispatcher.Handled);
    }

    // ---- handlers that misbehave

    public static TheoryData<string> Bad() => new()
    {
        "outOfMemory", "interruptedException", "cancelled", "interruptSelf", "interruptAndThrow", "stackOfExceptions",
    };

    [Theory]
    [MemberData(nameof(Bad))]
    public async Task AHandlerThatMisbehavesLosesNothing(string kind)
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        void Misbehave()
        {
            switch (kind)
            {
                case "outOfMemory":
                    throw new InsufficientMemoryException();
                case "interruptedException":
                    throw new ThreadInterruptedException();
                case "cancelled":
                    throw new OperationCanceledException();
                case "interruptSelf":
                    Thread.CurrentThread.Interrupt();
                    break;
                case "interruptAndThrow":
                    Thread.CurrentThread.Interrupt();
                    throw new InvalidOperationException("both");
                default:
                    throw new AggregateException(new InsufficientMemoryException(), new ThreadInterruptedException());
            }
        }

        _world.Listener.OnRaw = Misbehave;
        _world.Listener.OnOdds = _ =>
        {
            calls++;
            Misbehave();
        };
        _world.Sessions[0].OnOddsChange += (_, _) =>
        {
            if (calls == 2)
                second.TrySetResult();
        };
        _world.Deliveries.Offer(Delivery(Fixtures.Read(SessionDispatchWorld.OddsChange)));
        _world.Deliveries.Offer(Delivery(Fixtures.Read(SessionDispatchWorld.OddsChange)));
        dispatcher.Start();

        await second.Task.OrHang("the second message at the second subscriber");
        await _world.Facts.WhenFactsAsync(2).OrHang("both processed");
        await Wait.UntilAsync(() => _world.Deliveries.Acked.Count == 2, "both acked");
        dispatcher.Stop();
        await dispatcher.Ended.OrHang("the end");
    }

    [Fact]
    public async Task AHandlerThatClosesAndChangesSubscribersAcksItsMessageAndTheThreadEnds()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        int late = 0;
        _world.Listener.OnOdds = _ =>
        {
            _world.Sessions[0].OnOddsChange += (_, _) => late++;
            dispatcher.Stop();
            Thread.CurrentThread.Interrupt();
        };
        _world.Deliveries.Offer(Delivery(Fixtures.Read(SessionDispatchWorld.OddsChange)));
        _world.Deliveries.Offer(Delivery(Fixtures.Read(SessionDispatchWorld.OddsChange)));
        dispatcher.Start();

        await dispatcher.Ended.OrHang("the end");

        Assert.Equal(0, late);
        Assert.Equal([1UL], _world.Deliveries.Acked);
        Assert.Single(_world.Facts.Facts);
    }

    // ---- the fixture changes' bound

    [Fact]
    public void TheBoundEvictsExactlyTheOldestAtItsEdge()
    {
        var memory = new FixtureChanges(_world.Clock);
        var id = new URN(SessionDispatchWorld.Match);
        for (int i = 0; i < FixtureChanges.Capacity; i++)
            Assert.True(memory.First(2, id, i));

        Assert.Equal(0, memory.Evicted);
        Assert.False(memory.First(2, id, 0));
        Assert.Equal(0, memory.Evicted);
        Assert.True(memory.First(2, id, FixtureChanges.Capacity));
        Assert.Equal(1, memory.Evicted);
        Assert.False(memory.Delivered(2, id, 0));
        Assert.True(memory.Delivered(2, id, 1));
        Assert.True(memory.Delivered(2, id, FixtureChanges.Capacity));
        Assert.Equal(FixtureChanges.Capacity, memory.Size);
    }

    // ---- exactly the reserved capacity

    [Fact]
    public async Task ACloseWhileAnAcknowledgementNeverEndsAndIsInterruptedEndsTheSession()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _world.Clock = FeedClock.Of(time);
        var broker = new FakeBroker();
        var transport = new BrokerTransport(
            OnePrefetch(), broker, "oddinfeed", _world.Clock, new RecordingConnectionEvents(), new RecordingLogger());
        BrokerSession session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", Ct).OrHang("the open");
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: session);
        broker.Script(FakeBroker.AckStep, StepScript.Hold());
        string one = Fixtures.Read(SessionDispatchWorld.OddsChange);
        dispatcher.Start();
        broker.Channels[1].Deliver(1, FeedMessages.RoutingKey(one), Encoding.UTF8.GetBytes(one));
        await broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");

        dispatcher.Thread.Interrupt();
        dispatcher.Stop();
        dispatcher.Thread.Interrupt();
        Task<TransportCloseReport> closing = transport.CloseAsync();
        await Wait.UntilAsync(
            () =>
            {
                time.Advance(TimeSpan.FromMilliseconds(500));
                return closing.IsCompleted && dispatcher.Ended.IsCompleted;
            },
            "the session and the transport ended");

        Assert.Equal(1, dispatcher.Handled);
        Assert.Single(_world.Facts.Facts);
    }

    private static AmqpSettings OnePrefetch()
        => new(
            "mq.example.invalid",
            5671,
            "secret-token",
            "of-sdk-test",
            null,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(5),
            1 << 20,
            1,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData("handler")]
    [InlineData("ack")]
    public async Task WithAPrefetchOfOneAReconnectWhileTheOldMessageIsHeldDeliversTheNewOne(string heldIn)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _world.Clock = FeedClock.Of(time);
        var broker = new FakeBroker();
        var transport = new BrokerTransport(
            OnePrefetch(), broker, "oddinfeed", _world.Clock, new RecordingConnectionEvents(), new RecordingLogger());
        BrokerSession session = transport.AddSession(["#"], new RecordingSessionEvents());
        await transport.OpenAsync("/vhost", Ct).OrHang("the open");
        using var release = new ManualResetEventSlim();
        try
        {
            SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, deliveries: session);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var seen = new List<string>();
            _world.Listener.OnOdds = message =>
            {
                lock (seen)
                    seen.Add(message.Event.Id.ToString());
                entered.TrySetResult();
                if (heldIn == "handler")
                    release.Wait(Ct);
            };
            if (heldIn == "ack")
                broker.Script(FakeBroker.AckStep, StepScript.Hold());
            string one = Fixtures.Read(SessionDispatchWorld.OddsChange);
            string two = one.Replace("od:match:198314", "od:match:2");
            FakeBrokerChannel old = broker.Channels[1];
            dispatcher.Start();
            old.Deliver(1, FeedMessages.RoutingKey(one), Encoding.UTF8.GetBytes(one));
            await entered.Task.OrHang("the old message in the handler");
            if (heldIn == "ack")
                await broker.WhenStepCountAsync(FakeBroker.AckStep, 1).OrHang("the held ack");

            old.LoseChannel();
            await Wait.UntilAsync(
                () =>
                {
                    time.Advance(TimeSpan.FromMilliseconds(500));
                    return broker.Channels.Count > 2 && broker.Channels[^1].Consuming && session.IsOpen();
                },
                "the reopened channel");
            FakeBrokerChannel fresh = broker.Channels[^1];
            fresh.Deliver(1, FeedMessages.RoutingKey(two), Encoding.UTF8.GetBytes(two));
            release.Set();

            await Wait.UntilAsync(
                () =>
                {
                    time.Advance(TimeSpan.FromMilliseconds(500));
                    return fresh.Acks.Count == 1 && dispatcher.Handled == 2;
                },
                "the new message acked");
            lock (seen)
                Assert.Equal([SessionDispatchWorld.Match, "od:match:2"], seen);
            Assert.Empty(old.Acks);
            Assert.Equal(0, session.Queue.Overflowed);
            Assert.Equal(2, dispatcher.Handled);
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the end");
        }
        finally
        {
            release.Set();
            Task<TransportCloseReport> closing = transport.CloseAsync();
            await Wait.UntilAsync(
                () =>
                {
                    time.Advance(TimeSpan.FromMilliseconds(500));
                    return closing.IsCompleted;
                },
                "the close");
        }
    }
}
