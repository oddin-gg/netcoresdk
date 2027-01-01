using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>
/// The dispatchers on their own threads behind a real broker: what the fake feed publishes reaches the
/// session's callbacks in order, on the session's thread, and is acknowledged on the broker; the
/// SDK's own alives reach the recovery side through the alive dispatcher.
/// </summary>
public class DispatchOverABrokerTest : ScenarioTest
{
    private const string OddsChange = "feed/odds_change/odds_change_markets_only.xml";
    private const string BetStop = "feed/bet_stop/bet_stop_all_groups.xml";
    private const string BetSettlement = "feed/bet_settlement/bet_settlement.xml";
    private const string BetCancel = "feed/bet_cancel/bet_cancel.xml";
    private const string FixtureChange = "feed/fixture_change/fixture_change.xml";

    public DispatchOverABrokerTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task WhatTheFeedPublishesReachesTheSessionsCallbacksInOrderAndIsAcknowledged()
    {
        await using Run run = await StartAsync();
        long epoch = run.Session.Epoch();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        int calls = 0;
        run.OnOdds = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                release.Wait(TestContext.Current.CancellationToken);
            }
        };
        try
        {
            foreach (string fixture in new[] { OddsChange, BetStop, BetSettlement, BetCancel, FixtureChange })
            {
                await Broker.PublishAsync(Fixtures.Read(fixture)).OrHang(fixture);
            }

            await entered.Task.OrHang("the first handler entered");
            await WaitUntilAsync(
                async () => await Broker.UnacknowledgedAsync().OrHang("the unacknowledged count") >= 1,
                "the first message unacknowledged on the broker");
        }
        finally
        {
            release.Set();
        }

        var heard = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            heard.Add(await run.NextHeardAsync());
        }

        Assert.Equal(
            [
                "OnOddsChange oddsfeed-session-1",
                "OnBetStop oddsfeed-session-1",
                "OnBetSettlement oddsfeed-session-1",
                "OnBetCancel oddsfeed-session-1",
                "OnFixtureChange oddsfeed-session-1",
            ],
            heard);
        await WaitUntilAsync(
            async () => await Broker.UnacknowledgedAsync().OrHang("the unacknowledged count") == 0,
            "the messages acknowledged on the broker");
        Assert.Equal(epoch, run.Session.Epoch());
        Assert.True(run.Session.IsOpen());
        Assert.Equal(0, run.Session.SkippedAcks);
        Assert.True(run.Dispatcher.Handled >= 5);
    }

    [Fact]
    public async Task TheSdksAlivesReachTheRecoverySideAndTheSessionsItsFacts()
    {
        await using Run run = await StartAsync();
        await Broker.PublishAsync("<alive product=\"2\" timestamp=\"0\" subscribed=\"1\"/>")
            .OrHang("publishing the alive");
        Assert.Equal("2 true", await run.NextAliveAsync());
        Assert.StartsWith("alive 2 ", await run.NextHeardAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACallbackThatClosesTheSessionDoesNotWaitForItself()
    {
        await using Run run = await StartAsync();
        long epoch = run.Session.Epoch();
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        run.OnBetStop = () =>
        {
            run.Dispatcher.Stop();
#pragma warning disable VSTHRD002 // The callback's own thread waits for its own end, which returns at once without awaiting anything.
            bool ended = run.Dispatcher.AwaitStop(run.FeedClock.MonoMillis() + 10_000, Thread.CurrentThread)
                .GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            closed.TrySetResult(ended);
        };
        await Broker.PublishAsync(Fixtures.Read(BetStop)).OrHang("publishing the bet stop");
        Assert.True(await closed.Task.OrHang("the close from the callback"));
        await WaitUntilAsync(
            async () => await Broker.UnacknowledgedAsync().OrHang("the unacknowledged count") == 0,
            "the bet stop acknowledged on the broker");
        Assert.Equal(epoch, run.Session.Epoch());
        Assert.True(run.Session.IsOpen());
        Assert.Equal(0, run.Session.SkippedAcks);
    }

    [Fact]
    public async Task TheOrderOfASessionsMessagesAcrossAConnectionCutWithAHandlerBlockedAtTheCut()
    {
        await using Run run = await StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        int calls = 0;
        run.OnOdds = _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                release.Wait(TestContext.Current.CancellationToken);
            }
        };
        try
        {
            string first = BrokerClient.EventMessage("od:match:1");
            await Broker.PublishAsync(first).OrHang("publishing the first message");
            await entered.Task.OrHang("the first handler entered");
            string oldChannel = BrokerClient.EventMessage("od:match:2");
            await Broker.PublishAsync(oldChannel).OrHang("publishing the old channel's next message");
            await WaitUntilAsync(() => run.Session.Queue.Size >= 1, "the old channel's message queued");
            long epochBefore = run.Session.Epoch();
            await Broker.CutConnectionsAsync().OrHang("the connection cut");
            await run.ConnectionEvents.WhenCountAsync("up", 2).OrHang("the second up");
            await WaitUntilAsync(
                () => run.Session.IsOpen() && run.Session.Epoch() > epochBefore,
                "the session's new channel");

            string nextChannel = BrokerClient.EventMessage("od:match:3");
            await Broker.PublishAsync(nextChannel).OrHang("publishing the first message of the new channel");
            await WaitUntilAsync(() => run.Session.Queue.Size >= 1, "the new channel's message queued");
            release.Set();
            Assert.Equal("OnOddsChange oddsfeed-session-1", await run.NextHeardAsync());
            Assert.Equal("OnOddsChange oddsfeed-session-1", await run.NextHeardAsync());
            string sentinel = BrokerClient.EventMessage("od:match:4");
            await Broker.PublishAsync(sentinel).OrHang("publishing the sentinel");
            Assert.Equal("OnOddsChange oddsfeed-session-1", await run.NextHeardAsync());
            await WaitUntilAsync(
                () => run.Dispatcher.Handled >= 3 && run.Session.Queue.Size == 0,
                "the three messages handled");
            Assert.Equal(["od:match:1", "od:match:3", "od:match:4"], run.EventIds);
            Assert.Equal(1, run.MaxConcurrentCallbacks);
        }
        finally
        {
            release.Set();
        }
    }

    private async Task<Run> StartAsync()
    {
        var run = new Run(this);
        await run.StartAsync();
        return run;
    }

    private async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        long started = Clock.GetTimestamp();
        while (!await condition())
        {
            if (Clock.GetElapsedTime(started) > TimeSpan.FromSeconds(30))
            {
                throw new TimeoutException($"waited 30 s for {what}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), Clock, TestContext.Current.CancellationToken);
        }
    }

    private sealed class Run : IAsyncDisposable
    {
        private readonly DispatchOverABrokerTest _test;
        private readonly GlobalEvents _events = new();
        private readonly Channel<string> _heard = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _alives = Channel.CreateUnbounded<string>();
        private readonly EventsDispatcher _eventsDispatcher;
        private readonly AliveDispatcher _alive;
        private readonly OddsFeedSession _session;
        private readonly Producers _producers;
        private readonly ClockOffsets _offsets;
        private readonly BrokerTransport _transport;
        private readonly RunFacts _facts;
        private int _runningCallbacks;
        private int _maxConcurrentCallbacks;

        internal Run(DispatchOverABrokerTest test)
        {
            _test = test;
            FeedClock = FeedClock.Of(test.Clock);
            _producers = new Producers(
                [
                    new ProducerDescription(
                        1, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", 4320),
                    new ProducerDescription(
                        2, "live", "Live feed", "https://api.example.invalid/v1/live", true, "live", 4320),
                ],
                test.Clock);
            _offsets = new ClockOffsets(_producers);
            _eventsDispatcher = new EventsDispatcher(
                _events,
                id => new FakeProducer((int)id),
                FeedClock);
            var pipeline = new Pipeline(
                new MessageMapper(new TestDependencies(), test.Clock),
                new NoCaches(),
                _producers,
                new FixtureChanges(FeedClock),
                _offsets,
                _eventsDispatcher,
                FeedClock,
                1 << 20);
            ConnectionEvents = new RecordedConnectionEvents();
            _transport = ScenarioTransports.Transport(
                test.Broker,
                test.Clock,
                ScenarioTransports.Settings(test.Broker, test.Broker.Token),
                ConnectionEvents,
                firstBackoff: TimeSpan.FromMilliseconds(100),
                maxBackoff: TimeSpan.FromSeconds(1));
            Session = _transport.AddSession(
                RoutingKeys.ForSession(MessageInterest.AllMessages, null),
                new NoSessionEvents());
            _alive = new AliveDispatcher(
                _transport.AliveQueue,
                1 << 20,
                _offsets,
                new RunAliveFacts(_alives),
                FeedClock);
            _facts = new RunFacts(_heard);
            _session = new OddsFeedSession(1, MessageInterest.AllMessages, new NoFeed(), NullLogger.Instance);
            Dispatcher = new SessionDispatcher(_session, Session, _facts, false, () => false, pipeline);
            _session.OnOddsChange += (_, args) => Callback(() =>
            {
                IOddsChange<ISportEvent> message = args.GetOddsChange();
                Heard("OnOddsChange", message.Event.Id.ToString());
                OnOdds?.Invoke(message);
            });
            _session.OnBetStop += (_, args) => Callback(() =>
            {
                Heard("OnBetStop", args.GetBetStop().Event.Id.ToString());
                OnBetStop?.Invoke();
            });
            _session.OnBetSettlement += (_, args) => Callback(() =>
                Heard("OnBetSettlement", args.GetBetSettlement().Event.Id.ToString()));
            _session.OnRollbackBetSettlement += (_, args) => Callback(() =>
                Heard("OnRollbackBetSettlement", args.GetRollbackBetSettlement().Event.Id.ToString()));
            _session.OnRollbackBetCancel += (_, args) => Callback(() =>
                Heard("OnRollbackBetCancel", args.GetRollbackBetCancel().Event.Id.ToString()));
            _session.OnBetCancel += (_, args) => Callback(() =>
                Heard("OnBetCancel", args.GetBetCancel().Event.Id.ToString()));
            _session.OnFixtureChange += (_, args) => Callback(() =>
                Heard("OnFixtureChange", args.GetFixtureChange().Event.Id.ToString()));
        }

        internal FeedClock FeedClock { get; }

        internal BrokerSession Session { get; }

        internal SessionDispatcher Dispatcher { get; }

        internal RecordedConnectionEvents ConnectionEvents { get; }

        internal ConcurrentQueue<string> EventIds { get; } = new();

        internal Action<IOddsChange<ISportEvent>>? OnOdds { get; set; }

        internal Action? OnBetStop { get; set; }

        internal int MaxConcurrentCallbacks => Volatile.Read(ref _maxConcurrentCallbacks);

        internal async Task StartAsync()
        {
            _eventsDispatcher.Start();
            _alive.Start();
            Dispatcher.Start();
            await _transport.OpenAsync(_test.Broker.VirtualHost, TestContext.Current.CancellationToken)
                .OrHang("the open");
        }

        internal async Task<string> NextHeardAsync()
            => await _heard.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a callback");

        internal async Task<string> NextAliveAsync()
            => await _alives.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("an alive");

        public async ValueTask DisposeAsync()
        {
            Dispatcher.Stop();
            _alive.Stop();
            _eventsDispatcher.Stop();
            TransportCloseReport report = await _transport.CloseAsync().OrHang("the close");
            Assert.True(report.AllEnded, report.NotEnded);
            await Dispatcher.Ended.OrHang("the session dispatcher ended");
            await _alive.Ended.OrHang("the alive dispatcher ended");
            await _eventsDispatcher.AwaitStop(FeedClock.MonoMillis() + 10_000, Thread.CurrentThread)
                .OrHang("the events dispatcher stopped");
        }

        private void Callback(Action body)
        {
            int running = Interlocked.Increment(ref _runningCallbacks);
            int seen = Volatile.Read(ref _maxConcurrentCallbacks);
            while (running > seen)
            {
                int previous = Interlocked.CompareExchange(ref _maxConcurrentCallbacks, running, seen);
                if (previous == seen)
                    break;
                seen = previous;
            }

            try
            {
                body();
            }
            finally
            {
                Interlocked.Decrement(ref _runningCallbacks);
            }
        }

        private void Heard(string callback, string eventId)
        {
            EventIds.Enqueue(eventId);
            _heard.Writer.TryWrite(callback + " " + (Thread.CurrentThread.Name ?? "null"));
        }
    }

    private sealed class NoCaches : IMessageCaches
    {
        public void OddsChange(
            URN matchId,
            long producerId,
            long generatedAt,
            long ageMillis,
            long receivedAt,
            bool mayTakeOver,
            sportEventStatus status)
        {
        }

        public void Replayed(
            URN matchId,
            long producerId,
            long generatedAt,
            long receivedAt,
            sportEventStatus status)
        {
        }

        public void MatchFixtureChange(URN matchId)
        {
        }

        public void TournamentFixtureChange(URN tournamentId)
        {
        }
    }

    private sealed class RunFacts : ISessionFacts
    {
        private readonly Channel<string> _heard;

        internal RunFacts(Channel<string> heard) => _heard = heard;

        public void Processed(
            long producerId,
            long generatedAt,
            long markAt,
            Stamp taken,
            long queueEpoch,
            long requestId,
            long done)
        {
        }

        public void Alive(
            long producerId,
            long generatedAt,
            long markAt,
            Stamp taken,
            long queueEpoch,
            bool subscribed)
            => _heard.Writer.TryWrite(
                "alive " + producerId.ToString(CultureInfo.InvariantCulture) + " "
                + (Thread.CurrentThread.Name ?? "null"));

        public void SnapshotComplete(long producerId, long requestId, long queueEpoch)
        {
        }

        public void RecoveryDiscarded(long producerId, long requestId)
        {
        }

        public void ChannelLost(long queueEpoch)
        {
        }

        public void ChannelReopened(long queueEpoch)
        {
        }

        public void Closed()
        {
        }
    }

    private sealed class RunAliveFacts : IAliveFacts
    {
        private readonly Channel<string> _alives;

        internal RunAliveFacts(Channel<string> alives) => _alives = alives;

        public void Alive(
            long producerId,
            long generatedAt,
            long markAt,
            Stamp received,
            bool subscribed,
            long stateChanges)
            => _alives.Writer.TryWrite(
                producerId.ToString(CultureInfo.InvariantCulture) + " " + (subscribed ? "true" : "false"));
    }

    private sealed class TestDependencies : IMessageDependencies
    {
        public IProducer Producer(int id) => new FakeProducer(id);

        public ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures) => new FakeEvent(id);

        public string? MarketName(
            int marketId,
            IReadOnlyDictionary<string, string> specifiers,
            ISportEvent sportEvent,
            CultureInfo culture)
            => null;

        public string? OutcomeName(
            int marketId,
            IReadOnlyDictionary<string, string> specifiers,
            ISportEvent sportEvent,
            string? outcomeId,
            CultureInfo culture)
            => null;
    }

    private sealed class FakeProducer : IProducer
    {
        internal FakeProducer(int id) => Id = id;

        public int Id { get; }

        public string Name => "producer";

        public string Description => "producer";

        public long LastMessageTimestamp => 0;

        public bool IsAvailable => true;

        public bool IsDisabled => false;

        public bool IsProducerDown => false;

        public string ApiUrl => "https://api.example.invalid";

        public IEnumerable<ProducerScope> ProducerScopes => [ProducerScope.Live, ProducerScope.Prematch];

        public long LastProcessedMessageGenTimestamp => 0;

        public long ProcessingQueDelay => 0;

        public long TimestampForRecovery => 0;

        public int StatefulRecoveryWindowInMinutes => 4320;

        public IRecoveryInfo? RecoveryInfo => null;
    }

    private sealed class FakeEvent : ISportEvent
    {
        internal FakeEvent(URN id) => Id = id;

        public URN Id { get; }

        [Obsolete("Do not use this field, it will be removed in future.")]
        public URN? RefId => null;

        public Task<string?> GetNameAsync(CultureInfo culture) => Task.FromResult<string?>(null);

        public Task<URN?> GetSportIdAsync() => Task.FromResult<URN?>(null);

        public Task<ISport?> GetSportAsync() => Task.FromResult<ISport?>(null);

        public Task<DateTime?> GetScheduledTimeAsync() => Task.FromResult<DateTime?>(null);

        public Task<DateTime?> GetScheduledEndTimeAsync() => Task.FromResult<DateTime?>(null);
    }

    private sealed class NoFeed : IOddsFeed
    {
        public IRecoveryManager RecoveryManager => throw new NotSupportedException();

        public IOddsFeedSessionBuilder CreateBuilder() => throw new NotSupportedException();

        public void Open() => throw new NotSupportedException();

        public void Close() => throw new NotSupportedException();

        public void Dispose()
        {
        }

        public event EventHandler<ConnectionExceptionEventArgs>? ConnectionException
        {
            add { }
            remove { }
        }

        public event EventHandler<EventArgs>? Disconnected
        {
            add { }
            remove { }
        }

        public event EventHandler<FeedCloseEventArgs>? Closed
        {
            add { }
            remove { }
        }

        public event EventHandler<EventRecoveryCompletedEventArgs>? EventRecoveryCompleted
        {
            add { }
            remove { }
        }

        public event EventHandler<ProducerStatusChangeEventArgs>? ProducerDown
        {
            add { }
            remove { }
        }

        public event EventHandler<ProducerStatusChangeEventArgs>? ProducerUp
        {
            add { }
            remove { }
        }
    }
}
