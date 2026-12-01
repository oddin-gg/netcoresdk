using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Managers.Recovery;

// A snapshot_complete reaches the recovery manager through the real OddsFeedSession.OnReceived of a
// session with the given message interest. An event recovery has to complete for the same sessions
// and producer scopes as a producer recovery does.
[Collection(SerialOutputCollection.Name)]
public class EventRecoveryCompletedTests
{
    private const int ProducerId = 7;
    private static readonly URN EventId = new("od:match:1");
    private static readonly URN OtherEventId = new("od:match:2");

    // producer scopes, the interests of the sessions the snapshot_complete arrives on, whether that completes
    private static readonly (string Scopes, string Interests, bool Completes)[] Matrix =
    {
        ("live|prematch", "all", true),
        ("live|prematch", "live", false),
        ("live|prematch", "prematch", false),
        ("live|prematch", "live,prematch", true),
        ("live|prematch", "prematch,live", true),
        ("live|prematch", "live,live", false),
        ("live|prematch", "prematch,prematch", false),
        ("live|prematch", "live,live,prematch", true),
        ("live|prematch", "live,prematch,live", true),
        ("live|prematch", "alive", false),
        ("live|prematch", "alive,live", false),
        ("live|prematch", "alive,live,prematch", true),
        ("live", "all", true),
        ("live", "live", true),
        ("live", "prematch", false),
        ("live", "live,prematch", true),
        ("live", "prematch,live", true),
        ("live", "alive", false),
        ("live", "alive,live", true),
        ("prematch", "all", true),
        ("prematch", "live", false),
        ("prematch", "prematch", true),
        ("prematch", "live,prematch", true),
        ("prematch", "prematch,live", true),
        ("prematch", "alive", false),
        ("prematch", "alive,prematch", true)
    };

    public static IEnumerable<object[]> Cases() =>
        from stateful in new[] { false, true }
        from c in Matrix
        select new object[] { stateful, c.Scopes, c.Interests, c.Completes };

    [Theory]
    [MemberData(nameof(Cases))]
    public void EventRecoveryCompletesWhenAProducerRecoveryWould(bool stateful, string producerScopes,
        string interests, bool completes)
    {
        var sequence = interests.Split(',').Select(Interest).ToArray();

        var producerCompleted = RunProducerRecovery(producerScopes, sequence);
        Assert.Equal(completes, producerCompleted);

        var h = new Harness(producerScopes);
        var requestId = h.Initiate(EventId, stateful);
        foreach (var interest in sequence)
            h.Deliver(interest, SnapshotComplete(requestId));

        Assert.Equal(producerCompleted ? 1 : 0, h.Completed.Count);
        if (producerCompleted)
        {
            Assert.Equal(requestId, h.Completed[0].GetRequestId());
            Assert.Equal(EventId, h.Completed[0].GetEventId());
        }
    }

    [Fact]
    public void ACompletedEventRecoveryIsForgotten()
    {
        var h = new Harness("live|prematch");
        var requestId = h.Initiate(EventId, false);

        h.Deliver(MessageInterest.AllMessages, SnapshotComplete(requestId));
        h.Deliver(MessageInterest.AllMessages, SnapshotComplete(requestId));

        Assert.Single(h.Completed);
    }

    [Fact]
    public void ASnapshotCompleteOfAnotherRequestDoesNotCompleteAnEventRecovery()
    {
        var h = new Harness("live|prematch");
        var first = h.Initiate(EventId, false);
        var second = h.Initiate(OtherEventId, true);

        h.Deliver(MessageInterest.AllMessages, SnapshotComplete(second + 1));
        Assert.Empty(h.Completed);

        h.Deliver(MessageInterest.AllMessages, SnapshotComplete(second));
        var completed = Assert.Single(h.Completed);
        Assert.Equal(second, completed.GetRequestId());
        Assert.Equal(OtherEventId, completed.GetEventId());

        h.Deliver(MessageInterest.AllMessages, SnapshotComplete(first));
        Assert.Equal(2, h.Completed.Count);
        Assert.Equal(first, h.Completed[1].GetRequestId());
        Assert.Equal(EventId, h.Completed[1].GetEventId());
    }

    [Fact]
    public void LiveAndPrematchSnapshotCompletesOfDifferentRequestsDoNotAddUp()
    {
        var h = new Harness("live|prematch");
        var first = h.Initiate(EventId, false);
        var second = h.Initiate(OtherEventId, false);

        h.Deliver(MessageInterest.LiveMessagesOnly, SnapshotComplete(first));
        h.Deliver(MessageInterest.PrematchMessagesOnly, SnapshotComplete(second));
        Assert.Empty(h.Completed);

        h.Deliver(MessageInterest.PrematchMessagesOnly, SnapshotComplete(first));
        Assert.Equal(first, Assert.Single(h.Completed).GetRequestId());
    }

    [Fact]
    public void AnAliveOnlySessionCompletesRecoveriesInAFeedWithNoOtherSession()
    {
        var h = new Harness("live|prematch");
        h.Recovery.Open(false, true);
        try
        {
            var producerRequest = h.StartProducerRecovery();
            var eventRequest = h.Initiate(EventId, false);

            h.Deliver(MessageInterest.SystemAliveOnlyMessages, SnapshotComplete(eventRequest));
            h.Deliver(MessageInterest.SystemAliveOnlyMessages, SnapshotComplete(producerRequest));

            Assert.Equal(eventRequest, Assert.Single(h.Completed).GetRequestId());
            Assert.Equal(1, h.ProducerUps);
        }
        finally
        {
            h.Recovery.Close();
        }
    }

    [Fact]
    public void ProducerAndEventRecoveriesCompleteOnlyOnTheirOwnRequestIds()
    {
        var h = new Harness("live|prematch");
        h.Recovery.Open(false, false);
        try
        {
            var producerRequest = h.StartProducerRecovery();
            var eventRequest = h.Initiate(EventId, false);

            h.Deliver(MessageInterest.LiveMessagesOnly, SnapshotComplete(eventRequest));
            h.Deliver(MessageInterest.PrematchMessagesOnly, SnapshotComplete(producerRequest));
            Assert.Equal(0, h.ProducerUps);
            Assert.Empty(h.Completed);

            h.Deliver(MessageInterest.PrematchMessagesOnly, SnapshotComplete(eventRequest));
            Assert.Equal(eventRequest, Assert.Single(h.Completed).GetRequestId());
            Assert.Equal(0, h.ProducerUps);

            h.Deliver(MessageInterest.LiveMessagesOnly, SnapshotComplete(producerRequest));
            Assert.Equal(1, h.ProducerUps);
            Assert.Single(h.Completed);
        }
        finally
        {
            h.Recovery.Close();
        }
    }

    // The handler waits for a lock that another thread holds while it calls the recovery manager. The
    // delivery has to finish: the handler must not run while the delivery holds the manager's lock.
    [Fact]
    public void AnEventRecoveryCompletedHandlerCanWaitForAThreadThatCallsTheManager()
    {
        var h = new Harness("live|prematch");
        var requestId = h.Initiate(EventId, false);
        var (handler, client) = LockedClient(h);
        h.Recovery.EventRecoveryCompleted += handler;

        var delivery = Task.Run(() => h.Deliver(MessageInterest.AllMessages, SnapshotComplete(requestId)));

        Assert.True(delivery.Wait(TimeSpan.FromSeconds(10)), "the delivery is deadlocked");
        Assert.True(client.Join(TimeSpan.FromSeconds(10)), "the client thread is deadlocked");
        Assert.Equal(requestId, h.Completed[0].GetRequestId());
    }

    [Fact]
    public void AProducerUpHandlerCanWaitForAThreadThatCallsTheManager()
    {
        var h = new Harness("live|prematch");
        h.Recovery.Open(false, false);
        try
        {
            var requestId = h.StartProducerRecovery();
            var (handler, client) = LockedClient(h);
            h.Recovery.EventProducerUp += (s, _) => handler(s, null);

            var delivery = Task.Run(() => h.Deliver(MessageInterest.AllMessages, SnapshotComplete(requestId)));

            Assert.True(delivery.Wait(TimeSpan.FromSeconds(10)), "the delivery is deadlocked");
            Assert.True(client.Join(TimeSpan.FromSeconds(10)), "the client thread is deadlocked");
            Assert.Equal(1, h.ProducerUps);
        }
        finally
        {
            h.Recovery.Close();
        }
    }

    // Two deliveries on two threads: the second event is raised only after the handler of the first returns.
    [Fact]
    public void EventsQueuedOnDifferentThreadsAreRaisedInOrder()
    {
        var h = new Harness("live|prematch");
        var first = h.Initiate(EventId, false);
        var second = h.Initiate(OtherEventId, false);
        var started = new List<long>();
        var firstRuns = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        h.Recovery.EventRecoveryCompleted += (_, e) =>
        {
            lock (started) started.Add(e.GetRequestId());
            if (e.GetRequestId() != first) return;
            firstRuns.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var a = Task.Run(() => h.Deliver(MessageInterest.AllMessages, SnapshotComplete(first)));
        Assert.True(firstRuns.Wait(TimeSpan.FromSeconds(10)));
        var b = Task.Run(() => h.Deliver(MessageInterest.AllMessages, SnapshotComplete(second)));
        b.Wait(TimeSpan.FromMilliseconds(500));
        lock (started) Assert.Equal(new[] { first }, started);

        release.Set();
        Assert.True(Task.WaitAll(new[] { a, b }, TimeSpan.FromSeconds(10)));
        Assert.Equal(new[] { first, second }, started);
    }

    // A client thread takes its own lock and, once the returned handler runs, calls the recovery
    // manager while still holding it; the handler waits for that lock.
    private static (EventHandler<EventRecoveryCompletedEventArgs> Handler, Thread Client) LockedClient(Harness h)
    {
        var clientLock = new object();
        var locked = new ManualResetEventSlim();
        var handlerRuns = new ManualResetEventSlim();
        var client = new Thread(() =>
        {
            lock (clientLock)
            {
                locked.Set();
                handlerRuns.Wait();
                h.Recovery.InitiateEventOddsMessagesRecovery(h.Producer, OtherEventId);
            }
        }) { IsBackground = true };
        client.Start();
        Assert.True(locked.Wait(TimeSpan.FromSeconds(10)));
        return ((_, _) =>
        {
            handlerRuns.Set();
            lock (clientLock)
            {
            }
        }, client);
    }

    private static MessageInterest Interest(string name) => name switch
    {
        "all" => MessageInterest.AllMessages,
        "live" => MessageInterest.LiveMessagesOnly,
        "prematch" => MessageInterest.PrematchMessagesOnly,
        "alive" => MessageInterest.SystemAliveOnlyMessages,
        _ => throw new ArgumentException(name)
    };

    // The reference: whether the same snapshot_complete sequence completes a producer snapshot recovery.
    private static bool RunProducerRecovery(string producerScopes, MessageInterest[] sequence)
    {
        var h = new Harness(producerScopes);
        h.Recovery.Open(false, false);
        try
        {
            var requestId = h.StartProducerRecovery();
            foreach (var interest in sequence)
                h.Deliver(interest, SnapshotComplete(requestId));
            return h.ProducerUps > 0;
        }
        finally
        {
            h.Recovery.Close();
        }
    }

    private static string SnapshotComplete(long requestId) =>
        $"<snapshot_complete product=\"{ProducerId}\" request_id=\"{requestId}\" timestamp=\"{Timestamp.Now()}\"/>";

    private sealed class Harness
    {
        private readonly CacheManager _cache = new(null, null, null, null, null, null, null, null, null);
        private readonly StubConfiguration _config = new();
        private readonly Ids _ids = new();
        private readonly StubProducerManager _producers = new();
        public readonly List<EventRecoveryCompletedEventArgs> Completed = new();
        public readonly RecoveryManager Recovery;

        public Harness(string producerScopes)
        {
            _producers.Known = new Producer(new ProducerData(ProducerId, "producer", "producer", true,
                "http://localhost", producerScopes, 10));
            Recovery = new RecoveryManager(_config, _producers, DispatchProxy.Create<IApiClient, OkApi>(), _ids);
            Recovery.EventRecoveryCompleted += (_, e) => Completed.Add(e);
        }

        public long LastRequestId => _ids.Last;
        public IProducer Producer => _producers.Known;
        public int ProducerUps { get; private set; }

        // an unsubscribed system alive makes the manager start a producer snapshot recovery
        public long StartProducerRecovery()
        {
            Recovery.EventProducerUp += (_, _) => ProducerUps++;
            Deliver(MessageInterest.SystemAliveOnlyMessages,
                $"<alive product=\"{ProducerId}\" timestamp=\"{Timestamp.Now()}\" subscribed=\"0\"/>",
                "-.-.-.alive.-.-.-.-");
            return _ids.Last;
        }

        public long Initiate(URN eventId, bool stateful)
        {
            var status = stateful
                ? Recovery.InitiateEventStatefulMessagesRecovery(_producers.Known, eventId)
                : Recovery.InitiateEventOddsMessagesRecovery(_producers.Known, eventId);
            Assert.Equal(HttpStatusCode.OK, status);
            return _ids.Last;
        }

        public void Deliver(MessageInterest interest, string xml,
            string routingKey = "-.-.-.snapshot_complete.-.-.-.-")
        {
            var session = new OddsFeedSession(null, _config, DispatchProxy.Create<IFeedMessageMapper, Defaults>(),
                interest, _producers, Recovery, _cache, null, null, null, null);
            session.OnReceived(null, new BasicDeliverEventArgs("tag", 1, false, "exchange", routingKey,
                DispatchProxy.Create<IBasicProperties, Defaults>(), Encoding.UTF8.GetBytes(xml)));
        }
    }

    private class Defaults : DispatchProxy
    {
        protected override object Invoke(MethodInfo m, object[] args) =>
            m.ReturnType.IsValueType && m.ReturnType != typeof(void) ? Activator.CreateInstance(m.ReturnType) : null;
    }

    private class OkApi : DispatchProxy
    {
        protected override object Invoke(MethodInfo m, object[] args)
        {
            if (m.ReturnType == typeof(Task<HttpStatusCode>)) return Task.FromResult(HttpStatusCode.OK);
            if (m.ReturnType == typeof(Task<bool>)) return Task.FromResult(true);
            return null;
        }
    }

    private sealed class Ids : IRequestIdFactory
    {
        public long Last { get; private set; }
        public long GetNext() => ++Last;
    }

    private sealed class StubProducerManager : IProducerManager
    {
        public IProducer Known { get; set; }
        public IReadOnlyCollection<IProducer> Producers => new[] { Known };
        public IProducer Get(int id) => Known;
        public IProducer Get(string name) => Known;
        public void DisableProducer(int id) { }
        public bool Exists(int id) => true;
        public bool Exists(string name) => true;
        public void AddTimestampBeforeDisconnect(int id, DateTime timestamp) { }
        public void RemoveTimestampBeforeDisconnect(int id) { }
        public void Lock() { }
    }

    private sealed class StubConfiguration : IFeedConfiguration
    {
        public string AccessToken => "token";
        public CultureInfo DefaultLocale => new("en");
        public int MaxInactivitySeconds => 20;
        public int MaxRecoveryExecutionMinutes => 60;
        public int? NodeId => null;
        public ExceptionHandlingStrategy ExceptionHandlingStrategy => ExceptionHandlingStrategy.CATCH;
        public string Host => "localhost";
        public int Port => 5672;
        public bool UseSsl => false;
        public string ApiHost => "localhost";
        public bool UseApiSsl => false;
        public int HttpClientTimeout => 10;
        public int InitialSnapshotTimeInMinutes => 5;
    }
}
