using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Abstractions;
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
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;
using Xunit;

namespace Oddin.OddsFeedSdk.TimingTests.Internal.Dispatch;

/// <summary>
/// What goes on while client code holds every thread of the pool: the other session, the alives and
/// the acknowledgements go on while one session's handler is blocked. The pool's limit is the
/// process's, so this runs here, where no other test runs beside it.
/// </summary>
public class SessionDispatcherTimingTest
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheOtherSessionTheAlivesAndTheAcksGoOnWhileOneSessionsHandlerIsBlockedAndNoPoolThreadIsFree()
    {
        var ended = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        // on a thread of its own: a test on a thread of the pool would itself wait for a free one
        var body = new Thread(() =>
        {
            try
            {
                ended.SetResult(SessionsWithAStarvedPool());
            }
            catch (Exception failure)
            {
                ended.SetException(failure);
            }
        });
        body.Start();
        Task left = await ended.Task;
        await left.WaitAsync(Limit, TestContext.Current.CancellationToken);
    }

    /// <returns>The end of every thread the test held.</returns>
    private static Task SessionsWithAStarvedPool()
    {
        ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
        ThreadPool.GetMinThreads(out int workers, out _);
        workers = Math.Max(workers, Environment.ProcessorCount);
        var release = new ManualResetEventSlim(false);
        var held = new CountdownEvent(workers);
        var blocked = new Task[workers];
        var clock = FeedClock.Of(TimeProvider.System);
        var producers = new ProducersType(
            [
                new ProducerDescription(1, "pre", "pre", "https://api.example.invalid/pre", true, "prematch", 4320),
                new ProducerDescription(2, "live", "live", "https://api.example.invalid/live", true, "live", 4320),
            ],
            TimeProvider.System);
        var offsets = new ClockOffsets(producers);
        var events = new EventsDispatcher(
            new GlobalEvents(),
            id => new TestProducer((int)id),
            clock);
        var pipeline = new Pipeline(
            new MessageMapper(new TestDependencies(), TimeProvider.System),
            new NoCaches(),
            producers,
            new FixtureChanges(clock),
            offsets,
            events,
            clock,
            1 << 20);
        var feed = new FakeFeed();
        var sessionA = new OddsFeedSession(1, MessageInterest.AllMessages, feed, NullLogger.Instance);
        var sessionB = new OddsFeedSession(2, MessageInterest.AllMessages, feed, NullLogger.Instance);
        using var deliveriesA = new FakeDeliveries();
        using var deliveriesB = new FakeDeliveries { HoldFirstAck = true };
        var facts = new NoFacts();
        var dispatcherA = new SessionDispatcher(sessionA, deliveriesA, facts, false, () => false, pipeline);
        var dispatcherB = new SessionDispatcher(sessionB, deliveriesB, facts, false, () => false, pipeline);
        using var enteredA = new ManualResetEventSlim(false);
        using var releaseA = new ManualResetEventSlim(false);
        using var enteredB = new ManualResetEventSlim(false);
        using var enteredBSecond = new ManualResetEventSlim(false);
        sessionA.OnOddsChange += (_, _) =>
        {
            enteredA.Set();
            releaseA.Wait();
        };
        int callsB = 0;
        sessionB.OnOddsChange += (_, _) =>
        {
            if (Interlocked.Increment(ref callsB) == 1)
                enteredB.Set();
            else
                enteredBSecond.Set();
        };
        var aliveQueue = new SessionQueue(1_000, 1L << 20, breaks: false);
        using var aliveHeard = new ManualResetEventSlim(false);
        var alive = new AliveDispatcher(
            aliveQueue,
            1 << 20,
            offsets,
            new SignalFacts(aliveHeard),
            clock);

        Assert.True(ThreadPool.SetMaxThreads(workers, maxIo));
        try
        {
            for (int i = 0; i < workers; i++)
            {
                blocked[i] = Task.Run(() =>
                {
                    held.Signal();
                    release.Wait();
                });
            }

            Assert.True(held.Wait(Limit), "every thread of the pool is held");
            Task waitsForAThread = Task.Run(() => { });

            events.Start();
            alive.Start();
            dispatcherA.Start();
            dispatcherB.Start();

            string odds = ReadOddsChange();
            Stamp receipt = clock.Stamp();
            Assert.Equal(
                Offer.Queued,
                deliveriesA.Offer(Delivery(odds, receipt)));
            Assert.True(enteredA.Wait(Limit), "the blocked handler entered");

            Assert.Equal(
                Offer.Queued,
                deliveriesB.Offer(Delivery(odds, receipt)));
            Assert.True(enteredB.Wait(Limit), "the other session's callback");
            Assert.True(deliveriesB.Acked.Wait(Limit), "the other session's acknowledgement");
            Assert.Equal(
                Offer.Queued,
                deliveriesB.Offer(Delivery(odds, receipt)));
            // a dispatcher that does not wait for the acknowledgement counts the delivery and
            // sleeps over its queue instead
            Assert.True(
                SpinWait.SpinUntil(
                    () => dispatcherB.Handled > 0
                          || (dispatcherB.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    Limit),
                "the dispatcher waiting for the acknowledgement");
            Assert.Equal(0, dispatcherB.Handled);
            Assert.False(enteredBSecond.IsSet);
            // this thread, not a pool thread, completes the pending acknowledgement while the pool is held
            deliveriesB.CompleteFirstAck();
            Assert.True(enteredBSecond.Wait(Limit), "the next delivery's callback");
            // the first one is counted; the second may be by now
            Assert.InRange(dispatcherB.Handled, 1, 2);

            byte[] aliveBody = Encoding.UTF8.GetBytes(string.Create(
                CultureInfo.InvariantCulture,
                $"<alive product=\"2\" timestamp=\"{receipt.Wall}\" subscribed=\"1\"/>"));
            Assert.Equal(
                Offer.Queued,
                aliveQueue.Offer(new RawDelivery(
                    aliveBody,
                    aliveBody.Length,
                    "-.-.-.alive.-.-.-.-",
                    null,
                    0,
                    0,
                    receipt,
                    null)));
            Assert.True(aliveHeard.Wait(Limit), "the alive reached the actor");
            Assert.False(waitsForAThread.IsCompleted);
        }
        finally
        {
            releaseA.Set();
            dispatcherA.Stop();
            dispatcherB.Stop();
            deliveriesB.CompleteFirstAck();
            alive.Stop();
            events.Stop();
            release.Set();
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
        }

        return Task.WhenAll(
        [
            .. blocked,
            dispatcherA.Ended,
            dispatcherB.Ended,
            alive.Ended,
            events.AwaitStop(clock.MonoMillis() + 10_000, Thread.CurrentThread),
        ]);
    }

    private static string ReadOddsChange()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", "odds_change_rounds_scoreboard.xml");
        return File.ReadAllText(path).Replace("product=\"3\"", "product=\"2\"");
    }

    private static RawDelivery Delivery(string xml, Stamp receipt)
    {
        byte[] body = Encoding.UTF8.GetBytes(xml);
        return new RawDelivery(
            body,
            body.Length,
            "-.-.live.odds_change.-.od:match.198314.-",
            null,
            1,
            0,
            receipt,
            receipt.Wall - 500);
    }

    private sealed class FakeDeliveries : ISessionDeliveries, IDisposable
    {
        private readonly object _gate = new();
        private readonly SessionQueue _queue = new(10);
        private readonly List<ulong> _acked = new();
        private readonly ManualResetEventSlim _ackSignal = new(false);
        private readonly TaskCompletionSource _firstAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _acks;

        internal ManualResetEventSlim Acked => _ackSignal;

        internal bool HoldFirstAck { get; set; }

        public void Dispose() => _ackSignal.Dispose();

        internal Offer Offer(RawDelivery delivery) => _queue.Offer(delivery);

        internal void CompleteFirstAck() => _firstAck.TrySetResult();

        public RawDelivery? Take() => _queue.Take();

        public void StopTaking() => _queue.Close();

        public long Epoch() => 0;

        public Task AckAsync(RawDelivery delivery)
        {
            lock (_gate)
            {
                _acked.Add(delivery.DeliveryTag);
            }

            _ackSignal.Set();
            int ack = Interlocked.Increment(ref _acks);
            return HoldFirstAck && ack == 1 ? _firstAck.Task : Task.CompletedTask;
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

    private sealed class NoFacts : ISessionFacts
    {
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
        {
        }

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

    private sealed class SignalFacts : IAliveFacts
    {
        private readonly ManualResetEventSlim _heard;

        internal SignalFacts(ManualResetEventSlim heard) => _heard = heard;

        public void Alive(
            long producerId,
            long generatedAt,
            long markAt,
            Stamp received,
            bool subscribed,
            long stateChanges)
            => _heard.Set();
    }

    private sealed class TestDependencies : IMessageDependencies
    {
        public IProducer Producer(int id) => new TestProducer(id);

        public ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures) => new TestEvent(id);

        public IMarketNames Names(
            int marketId,
            IReadOnlyDictionary<string, string> specifiers,
            ISportEvent sportEvent) => NoNames.Instance;

        private sealed class NoNames : IMarketNames
        {
            internal static readonly NoNames Instance = new();

            public ValueTask<string?> MarketAsync(CultureInfo culture, CancellationToken cancellation) =>
                ValueTask.FromResult<string?>(null);

            public ValueTask<string?> OutcomeAsync(string? id, CultureInfo culture, CancellationToken cancellation) =>
                ValueTask.FromResult<string?>(null);
        }
    }

    private sealed class TestProducer : IProducer
    {
        internal TestProducer(int id) => Id = id;

        public int Id { get; }

        public string Name => "producer";

        public string Description => "producer";

        public long LastMessageTimestamp => 0;

        public bool IsAvailable => true;

        public bool IsDisabled => false;

        public bool IsProducerDown => false;

        public string ApiUrl => "https://api.example.invalid";

        public IEnumerable<ProducerScope> ProducerScopes => [];

        public long LastProcessedMessageGenTimestamp => 0;

        public long ProcessingQueDelay => 0;

        public long TimestampForRecovery => 0;

        public int StatefulRecoveryWindowInMinutes => 4320;

        public IRecoveryInfo? RecoveryInfo => null;
    }

    private sealed class TestEvent : ISportEvent
    {
        internal TestEvent(URN id) => Id = id;

        public URN Id { get; }

        [Obsolete("Do not use this field, it will be removed in future.")]
        public URN? RefId => null;

        public Task<string?> GetNameAsync(CultureInfo culture) => Task.FromResult<string?>(null);

        public Task<URN?> GetSportIdAsync() => Task.FromResult<URN?>(null);

        public Task<ISport?> GetSportAsync() => Task.FromResult<ISport?>(null);

        public Task<DateTime?> GetScheduledTimeAsync() => Task.FromResult<DateTime?>(null);

        public Task<DateTime?> GetScheduledEndTimeAsync() => Task.FromResult<DateTime?>(null);
    }

    private sealed class FakeFeed : IOddsFeed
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
