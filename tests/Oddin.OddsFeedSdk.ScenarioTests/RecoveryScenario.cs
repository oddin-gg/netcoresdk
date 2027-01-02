using System.Collections.Immutable;
using System.Globalization;
using System.Net.Security;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using SessionRules = Oddin.OddsFeedSdk.Internal.Session.Sessions;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>
/// The feed's open over a scenario's broker, REST server and clock: the real transport, REST client,
/// recovery requests, events dispatcher and session dispatchers, built on <see cref="OpenFeed"/>.
/// It records the messages the sessions deliver, the producer status events and the connection events,
/// each with a signal to wait for, and closes the feed before the REST client when disposed.
/// </summary>
internal sealed class RecoveryScenario : IAsyncDisposable
{
    internal const long PrematchProducer = 1;
    internal const long LiveProducer = 3;
    internal const string PrematchRecoveryPath = "/v1/pre/recovery/initiate_request";
    internal const string LiveRecoveryPath = "/v1/live/recovery/initiate_request";

    /// <summary>The start the settings give the first recovery of each producer.</summary>
    internal static readonly TimeSpan InitialSnapshotInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a producer may send no alive before the recovery calls it silent, gives up what it asked for and
    /// waits for the next alive. An hour instead of the SDK's 20 s: a scenario sends an alive only where it means
    /// one, and on a busy computer its steps take longer than that.
    /// </summary>
    private const int MaxInactivitySeconds = 3600;

    private static readonly TimeSpan FirstBackoff = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ResourceBackoff = TimeSpan.FromMilliseconds(300);

    private static readonly IReadOnlyDictionary<long, ImmutableHashSet<ProducerScope>> ProducerScopes =
        new Dictionary<long, ImmutableHashSet<ProducerScope>>
        {
            [PrematchProducer] = ImmutableHashSet.Create(ProducerScope.Prematch),
            [LiveProducer] = ImmutableHashSet.Create(ProducerScope.Live),
        };

    private readonly BrokerSpace _broker;
    private readonly FakeRestServer _restServer;
    private readonly RunningClock _runningClock;
    private readonly FeedClock _clock;
    private readonly FeedSettings _settings;
    private readonly LastSuccess _lastSuccess = new();
    private readonly RestTransport _rest;
    private readonly RecoveryRequests _requests;
    private readonly ApiReader _reader;
    private readonly Producers _producers;
    private readonly GlobalEvents _globalEvents = new();
    private readonly EventsDispatcher _events;
    private readonly List<OddsFeedSession> _sessions = [];
    private readonly SessionRules.PlanResult _plan;
    private readonly OpenFeed _open;
    private readonly RecordedConnectionEvents _connection = new();
    private readonly SignalLog<ProducerStatusRecord> _status = new();
    private readonly SignalLog<MessageRecord> _messages = new();
    private readonly SignalLog<Fact> _facts = new();
    private long _startWallMillis;
    private int _disposed;

    internal RecoveryScenario(
        BrokerSpace broker,
        FakeRestServer restServer,
        RunningClock runningClock,
        bool recovery,
        IReadOnlyList<MessageInterest> interests,
        int? sampleCapacity = null)
    {
        _broker = broker;
        _restServer = restServer;
        _runningClock = runningClock;
        _clock = FeedClock.Of(runningClock);
        _settings = new FeedSettings(
            broker.Token,
            CultureInfo.GetCultureInfo("en"),
            ExceptionHandlingStrategy.THROW,
            broker.Host,
            restServer.ApiHost,
            broker.Port,
            UseSsl: true,
            UseApiSsl: true,
            NodeId: null,
            HttpClientTimeout: TimeSpan.FromSeconds(30),
            MaxInactivitySeconds: MaxInactivitySeconds,
            MaxRecoveryExecutionMinutes: 360,
            RaisedMaxRecoveryExecutionMinutes: null,
            InitialSnapshotInterval: InitialSnapshotInterval,
            Options: new FeedOptions { ShutdownTimeout = TimeSpan.FromSeconds(5) });
        ILoggerFactory loggerFactory = FeedLoggerFactory.For(null, broker.Token, runningClock);
        _rest = new RestTransport(
            _settings,
            _clock,
            loggerFactory,
            handler =>
            {
                handler.UseProxy = false;
                handler.SslOptions = new SslClientAuthenticationOptions
                {
                    CertificateChainPolicy = TestCertificates.CreateChainPolicy(),
                };
            });
        _requests = new RecoveryRequests(_rest, _settings, _lastSuccess, loggerFactory);
        _reader = new ApiReader(_rest, _settings, _lastSuccess);
        _producers = new Producers(ProducerList(), runningClock);
        var offsets = new ClockOffsets(_producers);
        var fixtureChanges = new FixtureChanges(_clock);
        var mapper = new MessageMapper(new TestDependencies(), runningClock);
        var caches = new NoCaches();
        _events = new EventsDispatcher(
            _globalEvents,
            id => new FakeProducer((int)id),
            _clock,
            loggerFactory.CreateLogger("test.events"));
        _globalEvents.ProducerUp += (_, args) => RecordStatus(args);
        _globalEvents.ProducerDown += (_, args) => RecordStatus(args);
        if (!recovery)
        {
            // without an actor the client's own connection-down event is the one connection event there is
            _globalEvents.Closed += (_, args) => _connection.Down(args.GetReason());
        }

        for (int i = 0; i < interests.Count; i++)
        {
            var session = new OddsFeedSession(i + 1, interests[i], new NoFeed(), NullLogger.Instance);
            Subscribe(session);
            _sessions.Add(session);
        }

        _plan = SessionRules.Plan(_sessions, ProducerScopes, null);
        var core = new FeedCore(
            _settings,
            _producers,
            offsets,
            fixtureChanges,
            mapper,
            caches,
            _events,
            _requests,
            _clock,
            loggerFactory);
        AmqpSettings amqp = ScenarioTransports.Settings(broker, broker.Token);
        var connector = new RecordingConnector(
            new RabbitBrokerConnector(amqp, loggerFactory.CreateLogger("test.broker"), runningClock),
            _connection,
            _sessions.Count + 1,
            recordUp: !recovery);
        _open = OpenFeed.Build(
            core,
            _plan,
            amqp,
            connector,
            BrokerSpace.Exchange,
            broker.VirtualHost,
            () => false,
            recovery,
            firstBackoff: FirstBackoff,
            maxBackoff: MaxBackoff,
            resourceBackoff: ResourceBackoff,
            sampleCapacity: sampleCapacity);
        if (_open.Actor is { } actor)
        {
            actor.BeforeHandle = fact =>
            {
                if (fact is Fact.Start start)
                {
                    Volatile.Write(ref _startWallMillis, start.At.Wall);
                }

                if (fact is Fact.Connection connection)
                {
                    if (connection.Up)
                    {
                        _connection.Up();
                    }
                    else
                    {
                        _connection.Down("the connection was lost");
                    }
                }

                _facts.Add(fact);
                OnFact?.Invoke(fact);
            };
        }
    }

    /// <summary>A test's hook, run on the actor's thread as it handles each fact; it must not block.</summary>
    internal Action<Fact>? OnFact { get; set; }

    /// <summary>The feed's open; for a test that sets a hook on the actor or the transport.</summary>
    internal OpenFeed Open => _open;

    /// <summary>The feed's one clock, shared by the transport, the REST client, the actor and the dispatchers.</summary>
    internal FeedClock Clock => _clock;

    /// <summary>The producers the feed knows, 1 prematch and 3 live.</summary>
    internal Producers Producers => _producers;

    /// <summary>The one record of the API's last success, shared by the recovery and the reader.</summary>
    internal LastSuccess LastSuccess => _lastSuccess;

    /// <summary>The API reader the client's data calls use, with the same transport and last success.</summary>
    internal ApiReader Reader => _reader;

    /// <summary>The connection events the feed's transport produces, with signals to wait for.</summary>
    internal RecordedConnectionEvents Connection => _connection;

    /// <summary>The producer status events the client hears, with signals to wait for.</summary>
    internal SignalLog<ProducerStatusRecord> Status => _status;

    /// <summary>The messages the sessions deliver to their handlers, with signals to wait for.</summary>
    internal SignalLog<MessageRecord> Messages => _messages;

    /// <summary>The facts the recovery actor handles, the ticks included, with signals to wait for.</summary>
    internal SignalLog<Fact> Facts => _facts;

    /// <summary>The sessions the feed opened, in the order they were built.</summary>
    internal IReadOnlyList<OddsFeedSession> Sessions => _sessions;

    /// <summary>The wall reading of the actor's start fact, epoch millis.</summary>
    internal long StartWallMillis => Volatile.Read(ref _startWallMillis);

    internal async Task StartAsync()
    {
        _events.Start();
        try
        {
            await _open.StartAsync(CancellationToken.None).OrHang("the feed's start");
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var errors = new List<Exception>();
        try
        {
            bool stopped = await _open.CloseAsync().OrHang("the feed's close");
            Assert.True(stopped, "the feed's close reported that something did not end");
        }
        catch (Exception error)
        {
            errors.Add(error);
        }

        try
        {
            _events.Stop();
            bool stopped = await _events
                .AwaitStop(_clock.MonoMillis() + 10_000, Thread.CurrentThread)
                .OrHang("the events dispatcher stopped");
            Assert.True(stopped, "the events dispatcher did not end");
        }
        catch (Exception error)
        {
            errors.Add(error);
        }

        try
        {
            _rest.Dispose();
        }
        catch (Exception error)
        {
            errors.Add(error);
        }

        if (errors.Count == 1)
        {
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }

        if (errors.Count > 1)
        {
            throw new AggregateException("disposing the feed failed", errors);
        }
    }

    internal static string RecoveryPath(long producerId) => producerId switch
    {
        PrematchProducer => PrematchRecoveryPath,
        LiveProducer => LiveRecoveryPath,
        _ => throw new ArgumentOutOfRangeException(nameof(producerId), producerId, "no recovery path"),
    };

    internal static long RequestId(RecordedRequest request)
    {
        string? value = Query(request, "request_id");
        return value is null
            ? throw new InvalidOperationException($"the request {request.RawTarget} has no request_id")
            : long.Parse(value, CultureInfo.InvariantCulture);
    }

    internal static long? After(RecordedRequest request)
    {
        string? value = Query(request, "after");
        return value is null ? null : long.Parse(value, CultureInfo.InvariantCulture);
    }

    internal int RecoveryCount(long producerId)
    {
        string path = RecoveryPath(producerId);
        return _restServer.Requests().Count(request =>
            string.Equals(request.Method, "POST", StringComparison.Ordinal)
            && string.Equals(request.Path, path, StringComparison.Ordinal));
    }

    internal async Task<RecordedRequest> WaitForRecoveryAsync(long producerId, int count)
    {
        IReadOnlyList<RecordedRequest> requests = await _restServer
            .AwaitRequestsAsync("POST", RecoveryPath(producerId), count)
            .OrHang($"recovery request {count} of producer {producerId}");
        return requests[count - 1];
    }

    internal Task<ProducerStatusRecord> WaitForStatusAsync(long producerId, bool down, int count = 1) =>
        _status.WhenAsync(record => record.ProducerId == producerId && record.Down == down, count);

    internal Task<MessageRecord> WaitForMessageAsync(int sessionId, string eventId, int count = 1) =>
        _messages.WhenAsync(record => record.SessionId == sessionId && record.EventId == eventId, count);

    internal Task<Fact> WaitForFactAsync(Func<Fact, bool> match, int count = 1) =>
        _facts.WhenAsync(match, count);

    /// <summary>
    /// Waits until the actor has finished handling the <paramref name="count"/>-th fact that matches: the
    /// hook of the fact handled after it runs only once its handling ended.
    /// </summary>
    internal async Task WaitForFactHandledAsync(Func<Fact, bool> match, int count = 1)
    {
        Fact anchor = await _facts.WhenAsync(match, count).OrHang("the fact handled");
        await _facts.WhenAfterAsync(anchor, _ => true).OrHang("the actor past the fact");
    }

    internal Task WaitForAliveHandledAsync(long producerId, int count) =>
        WaitForFactHandledAsync(fact => fact is Fact.Alives alives && alives.ProducerId == producerId, count);

    internal Task WaitForProcessedAsync(long producerId, long generatedAt) =>
        WaitForFactHandledAsync(fact =>
            fact is Fact.Processed processed
            && processed.ProducerId == producerId
            && processed.GeneratedAt == generatedAt);

    /// <summary>
    /// Waits for the first snapshot complete of the producer and request at <paramref name="from"/> or later
    /// in the log of facts, and until the actor has finished handling it: the hook of the fact handled after
    /// it runs only once its handling ended. Gives that fact.
    /// </summary>
    internal async Task<Fact.SnapshotComplete> WaitForSnapshotCompleteHandledAsync(
        long producerId,
        long requestId,
        int from)
    {
        Fact.SnapshotComplete complete = (Fact.SnapshotComplete)await _facts
            .WhenFromAsync(from, fact =>
                fact is Fact.SnapshotComplete snapshot
                && snapshot.ProducerId == producerId
                && snapshot.RequestId == requestId)
            .OrHang("the snapshot complete handled");
        await _facts.WhenAfterAsync(complete, _ => true).OrHang("the actor past the fact");
        return complete;
    }

    /// <summary>The queue epoch of the newest channel reopened fact of the session.</summary>
    internal long NewestChannelReopenedEpoch(int sessionId)
    {
        IReadOnlyList<Fact> facts = _facts.Items;
        for (int i = facts.Count - 1; i >= 0; i--)
        {
            if (facts[i] is Fact.ChannelReopened reopened && reopened.Session == sessionId)
            {
                return reopened.QueueEpoch;
            }
        }

        throw new InvalidOperationException($"no channel reopened fact for session {sessionId}");
    }

    /// <summary>The queue of the session at <paramref name="sessionIndex"/>, found by the keys it bound.</summary>
    internal async Task<string> SessionQueueAsync(int sessionIndex)
    {
        IReadOnlyList<string> keys = _plan.Sessions[sessionIndex].RoutingKeys;
        IReadOnlyDictionary<string, IReadOnlyList<string>> bindings = await _broker
            .ClientBindingsAsync()
            .OrHang("the queue bindings");
        string[] queues =
        [
            .. bindings
                .Where(pair => keys.All(key => pair.Value.Contains(key, StringComparer.Ordinal)))
                .Select(pair => pair.Key)
        ];
        return Assert.Single(queues);
    }

    internal Task PublishAliveAsync(long producerId, bool subscribed = true) =>
        _broker
            .PublishAsync(AliveMessage(producerId, subscribed))
            .OrHang($"publishing the alive of producer {producerId}");

    internal Task PublishSnapshotCompleteAsync(long producerId, long requestId) =>
        _broker
            .PublishAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"<snapshot_complete product=\"{producerId}\" request_id=\"{requestId}\" timestamp=\"0\"/>"))
            .OrHang($"publishing the snapshot complete of producer {producerId} for request {requestId}");

    /// <summary>Publishes a live odds change stamped with the clock's now and gives its stamp.</summary>
    internal async Task<long> PublishLiveOddsChangeAsync(long producerId, string eventId)
    {
        long timestamp = _runningClock.GetUtcNow().ToUnixTimeMilliseconds();
        string message = string.Create(
            CultureInfo.InvariantCulture,
            $"<odds_change product=\"{producerId}\" event_id=\"{eventId}\" timestamp=\"{timestamp}\"/>");
        string routingKey = MessageRoutingKey(producerId, "odds_change", eventId);
        await _broker
            .PublishWithKeyAsync(routingKey, message)
            .OrHang($"publishing the odds change {eventId} of producer {producerId}");
        return timestamp;
    }

    private static string AliveMessage(long producerId, bool subscribed) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"<alive product=\"{producerId}\" timestamp=\"0\" subscribed=\"{(subscribed ? 1 : 0)}\"/>");

    // The fake feed maps only the fixture producers 1 and 2 to a scope; a producer 3 of the live scope is
    // routed as the feed routes it.
    private static string MessageRoutingKey(long producerId, string type, string eventId)
    {
        string scope = producerId switch
        {
            PrematchProducer => "pre.-",
            LiveProducer => "-.live",
            _ => throw new ArgumentOutOfRangeException(nameof(producerId), producerId, "no scope"),
        };
        int split = eventId.LastIndexOf(':');
        string eventPart = split < 0 ? "-.-" : eventId[..split] + "." + eventId[(split + 1)..];
        return $"hi.{scope}.{type}.-.{eventPart}.-";
    }

    private static string? Query(RecordedRequest request, string name)
    {
        if (request.Query is null)
        {
            return null;
        }

        foreach (string pair in request.Query.Split('&'))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0 || !string.Equals(pair[..equals], name, StringComparison.Ordinal))
            {
                continue;
            }

            return Uri.UnescapeDataString(pair[(equals + 1)..]);
        }

        return null;
    }

    private static ProducerDescription[] ProducerList() =>
    [
        new ProducerDescription(
            PrematchProducer, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", 4320),
        new ProducerDescription(
            LiveProducer, "live", "Live feed", "https://api.example.invalid/v1/live", true, "live", 4320),
    ];

    private void Subscribe(OddsFeedSession session)
    {
        int id = session.Id;
        session.OnOddsChange += (_, args) => RecordMessage(id, "odds_change", args.GetOddsChange().Event.Id);
        session.OnBetStop += (_, args) => RecordMessage(id, "bet_stop", args.GetBetStop().Event.Id);
        session.OnBetSettlement += (_, args) => RecordMessage(id, "bet_settlement", args.GetBetSettlement().Event.Id);
        session.OnRollbackBetSettlement += (_, args) =>
            RecordMessage(id, "rollback_bet_settlement", args.GetRollbackBetSettlement().Event.Id);
        session.OnRollbackBetCancel += (_, args) =>
            RecordMessage(id, "rollback_bet_cancel", args.GetRollbackBetCancel().Event.Id);
        session.OnBetCancel += (_, args) => RecordMessage(id, "bet_cancel", args.GetBetCancel().Event.Id);
        session.OnFixtureChange += (_, args) => RecordMessage(id, "fixture_change", args.GetFixtureChange().Event.Id);
    }

    private void RecordMessage(int sessionId, string kind, URN eventId) =>
        _messages.Add(new MessageRecord(sessionId, kind, eventId.ToString()));

    private void RecordStatus(ProducerStatusChangeEventArgs args)
    {
        IProducerStatusChange change = args.GetProducerStatusChange();
        _status.Add(new ProducerStatusRecord(change.Producer.Id, change.IsDown, change.ProducerStatusReason));
    }
}

/// <summary>A producer's status as the client heard it.</summary>
internal sealed record ProducerStatusRecord(long ProducerId, bool Down, ProducerStatusReason Reason);

/// <summary>A message a session delivered to its handlers.</summary>
internal sealed record MessageRecord(int SessionId, string Kind, string EventId);

/// <summary>
/// A list of signals with waiters: a test waits for the n-th item that matches, never polling. Safe from
/// any thread; the waiters run on the threads that add.
/// </summary>
internal sealed class SignalLog<T>
{
    private readonly object _gate = new();
    private readonly List<T> _items = [];
    private readonly List<Waiter> _waiters = [];

    internal IReadOnlyList<T> Items
    {
        get
        {
            lock (_gate)
            {
                return [.. _items];
            }
        }
    }

    /// <summary>How many items are logged now: a position for <see cref="WhenFromAsync"/>.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    internal void Add(T item)
    {
        lock (_gate)
        {
            _items.Add(item);
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                Waiter waiter = _waiters[i];
                if (!waiter.Match(item))
                {
                    continue;
                }

                waiter.Seen++;
                if (waiter.Seen >= waiter.Count)
                {
                    waiter.Signal.TrySetResult(item);
                    _waiters.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>Completes with the <paramref name="count"/>-th item that matches, one already logged included.</summary>
    internal Task<T> WhenAsync(Func<T, bool> match, int count = 1)
    {
        ArgumentNullException.ThrowIfNull(match);
        if (count < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "a wait is for the first match at least");
        }

        lock (_gate)
        {
            int seen = 0;
            foreach (T item in _items)
            {
                if (match(item) && ++seen == count)
                {
                    return Task.FromResult(item);
                }
            }

            var waiter = new Waiter(match, count - seen);
            _waiters.Add(waiter);
            return waiter.Signal.Task;
        }
    }

    /// <summary>
    /// Completes with the first item at <paramref name="position"/> or later that matches, one already
    /// logged included.
    /// </summary>
    internal Task<T> WhenFromAsync(int position, Func<T, bool> match)
    {
        ArgumentNullException.ThrowIfNull(match);
        lock (_gate)
        {
            if (position < 0 || position > _items.Count)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(position),
                    position,
                    "the position is outside the log");
            }

            for (int i = position; i < _items.Count; i++)
            {
                if (match(_items[i]))
                {
                    return Task.FromResult(_items[i]);
                }
            }

            var waiter = new Waiter(match, 1);
            _waiters.Add(waiter);
            return waiter.Signal.Task;
        }
    }

    /// <summary>
    /// Completes with the first item added after <paramref name="after"/> that matches. The anchor must be
    /// in the log already; items added later come after it.
    /// </summary>
    internal Task<T> WhenAfterAsync(T after, Func<T, bool> match)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(match);
        lock (_gate)
        {
            int index = _items.FindIndex(item => ReferenceEquals(item, after));
            if (index < 0)
            {
                throw new InvalidOperationException("the anchor is not in the log");
            }

            for (int i = index + 1; i < _items.Count; i++)
            {
                if (match(_items[i]))
                {
                    return Task.FromResult(_items[i]);
                }
            }

            var waiter = new Waiter(match, 1);
            _waiters.Add(waiter);
            return waiter.Signal.Task;
        }
    }

    private sealed class Waiter
    {
        internal Waiter(Func<T, bool> match, int count)
        {
            Match = match;
            Count = count;
        }

        internal Func<T, bool> Match { get; }

        internal int Count { get; }

        internal int Seen { get; set; }

        internal TaskCompletionSource<T> Signal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>
/// The broker connector the scenario's feed uses: the real connector, with the connection attempts and
/// failed attempts recorded. Without recovery, where no actor hears the transport's up, it also records
/// the moment every channel of a connection is open as the transport's up; with recovery the actor's
/// connection facts are the up and down.
/// </summary>
internal sealed class RecordingConnector : IBrokerConnector
{
    private readonly IBrokerConnector _inner;
    private readonly RecordedConnectionEvents _events;
    private readonly int _channels;
    private readonly bool _recordUp;

    internal RecordingConnector(
        IBrokerConnector inner,
        RecordedConnectionEvents events,
        int channels,
        bool recordUp)
    {
        _inner = inner;
        _events = events;
        _channels = channels;
        _recordUp = recordUp;
    }

    public async Task<IBrokerConnection> ConnectAsync(
        string virtualHost,
        IConnectionListener listener,
        CancellationToken cancellationToken)
    {
        _events.Connecting();
        IBrokerConnection connection;
        try
        {
            connection = await _inner
                .ConnectAsync(virtualHost, listener, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            _events.Recovering(0, TimeSpan.Zero, failure.Message);
            throw;
        }

        return _recordUp ? new RecordingConnection(connection, _events, _channels) : connection;
    }

    private sealed class RecordingConnection : IBrokerConnection
    {
        private readonly IBrokerConnection _inner;
        private readonly RecordedConnectionEvents _events;
        private readonly int _channels;
        private int _opened;

        internal RecordingConnection(IBrokerConnection inner, RecordedConnectionEvents events, int channels)
        {
            _inner = inner;
            _events = events;
            _channels = channels;
        }

        public async Task<IBrokerChannel> OpenChannelAsync(
            IChannelListener listener,
            CancellationToken cancellationToken)
        {
            IBrokerChannel channel = await _inner
                .OpenChannelAsync(listener, cancellationToken)
                .ConfigureAwait(false);
            if (Interlocked.Increment(ref _opened) == _channels)
            {
                _events.Up();
            }

            return channel;
        }

        public void Cut() => _inner.Cut();

        public Task<CloseReport> CloseAsync() => _inner.CloseAsync();
    }
}
