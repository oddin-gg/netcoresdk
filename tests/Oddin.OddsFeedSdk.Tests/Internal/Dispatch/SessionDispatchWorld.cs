using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Entity;
using Oddin.OddsFeedSdk.Tests.Internal.Messages;
using Oddin.OddsFeedSdk.Tests.Internal.Session;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// What a session dispatcher test needs: the producers, the mapper, the events dispatcher, the shared
/// fixture-change memory and the fakes. One per test.
/// </summary>
internal sealed class SessionDispatchWorld : IAsyncDisposable
{
    internal const long FixedTimestamp = 1_777_832_981_632;
    internal const string OddsChange = "feed/odds_change/odds_change_markets_only.xml";
    internal const string WithStatus = "feed/odds_change/odds_change_closed_with_winner.xml";
    internal const long OddsChangeRequest = 2049987833L;
    internal const string BetStop = "feed/bet_stop/bet_stop_all_groups.xml";
    internal const string FixtureChange = "feed/fixture_change/fixture_change.xml";
    internal const string Match = "od:match:198314";
    internal const int MaxMessageSize = 1 << 20;

    private int _feedClosed;
    private Exception? _sentinel;

    internal SessionDispatchWorld(ILogger? offsetsLogger = null, EntityWorld? entities = null)
    {
        Split = new SplitClock(FixedTimestamp, 0);
        Clock = FeedClock.Of(Split);
        Producers = new ProducersType(ProducerList(), Split);
        Offsets = new ClockOffsets(Producers, offsetsLogger);
        FixtureChanges = new FixtureChanges(Clock);
        Mapper = new MessageMapper(new TestDependencies(this), Split);
        Entities = entities;
        if (entities is not null)
        {
            Matches = new MatchCaches(
                entities.Client,
                entities.Profiles,
                entities.SideLoads,
                CacheSizes.Defaults,
                CultureInfo.GetCultureInfo("en"),
                EntityWorld.Timeout,
                Clock,
                NullLoggerFactory.Instance);
        }

        Events = new EventsDispatcher(GlobalEvents, id => new FakeProducer((int)id), Clock);
        GlobalEvents.CallbackFailed += (_, args) =>
        {
            if (!ReferenceEquals(args.Exception, Volatile.Read(ref _sentinel)))
                Failures.Writer.TryWrite(args);
        };
        Events.Start();
    }

    internal SplitClock Split { get; set; }

    internal FeedClock Clock { get; set; }

    internal ProducersType Producers { get; }

    internal ClockOffsets Offsets { get; }

    internal FixtureChanges FixtureChanges { get; }

    internal FakeMessageCaches Caches { get; } = new();

    /// <summary>The fake API and its real caches, when the test gave the world an entity world.</summary>
    internal EntityWorld? Entities { get; }

    /// <summary>The real match caches over the fake API; null unless the test gave the world an entity world.</summary>
    internal MatchCaches? Matches { get; }

    internal GlobalEvents GlobalEvents { get; } = new();

    internal Channel<CallbackFailureEventArgs> Failures { get; } = Channel.CreateUnbounded<CallbackFailureEventArgs>();

    internal EventsDispatcher Events { get; }

    internal FakeDeliveries Deliveries { get; } = new();

    internal SessionListener Listener { get; } = new();

    internal RecordingSessionFacts Facts { get; } = new();

    internal MessageMapper Mapper { get; }

    /// <summary>Builds the event a message names; the fake event when null.</summary>
    internal Func<URN, URN?, IEnumerable<CultureInfo>, ISportEvent>? EventFactory { get; set; }

    internal FakeFeed Feed { get; } = new();

    internal List<SessionDispatcher> Dispatchers { get; } = new();

    internal List<OddsFeedSession> Sessions { get; } = new();

    internal ulong Tag { get; set; }

    /// <summary>The epoch of the channel the next delivery comes from.</summary>
    internal long Epoch { get; set; }

    internal long LastReceived { get; set; }

    internal bool FeedClosed
    {
        get => Volatile.Read(ref _feedClosed) != 0;
        set => Volatile.Write(ref _feedClosed, value ? 1 : 0);
    }

    internal bool HasFailure => Failures.Reader.TryPeek(out _);

    internal SessionDispatcher Dispatcher(
        MessageInterest interest,
        bool replay = false,
        ILogger? logger = null,
        ISessionDeliveries? deliveries = null,
        ClockOffsets? offsets = null,
        bool attach = true,
        int maxMessageSize = MaxMessageSize)
    {
        var session = new OddsFeedSession(Sessions.Count + 1, interest, Feed, NullLogger.Instance);
        Sessions.Add(session);
        if (attach)
            Listener.Attach(session);
        IMessageCaches caches = Matches is not null ? Matches : Caches;
        var pipeline = new Pipeline(
            Mapper,
            caches,
            Producers,
            FixtureChanges,
            offsets ?? Offsets,
            Events,
            Clock,
            maxMessageSize);
        var dispatcher = new SessionDispatcher(
            session,
            deliveries ?? Deliveries,
            Facts,
            replay,
            () => FeedClosed,
            pipeline,
            logger);
        Dispatchers.Add(dispatcher);
        return dispatcher;
    }

    internal RawDelivery Delivery(
        byte[] body,
        string routingKey,
        string? contentEncoding = null,
        Stamp? receivedAt = null)
    {
        Stamp received = receivedAt ?? Clock.Stamp();
        long wall = received.Wall;
        LastReceived = wall;
        return new RawDelivery(
            body,
            body.Length,
            routingKey,
            contentEncoding,
            ++Tag,
            Epoch,
            received,
            wall - 500);
    }

    internal void Handle(SessionDispatcher dispatcher, string xml)
        => Handle(dispatcher, xml, FeedMessages.RoutingKey(xml));

    internal void Handle(SessionDispatcher dispatcher, string xml, string routingKey)
        => dispatcher.Handle(Delivery(Encoding.UTF8.GetBytes(xml), routingKey));

    internal void Handle(SessionDispatcher dispatcher, string xml, string routingKey, Stamp receivedAt)
        => dispatcher.Handle(Delivery(Encoding.UTF8.GetBytes(xml), routingKey, receivedAt: receivedAt));

    internal async Task<CallbackFailureEventArgs> NextFailureAsync()
        => await Failures.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a failure reported");

    /// <summary>
    /// Waits until every failure reported before now has reached the events: the events thread reports
    /// failures in order, so one raised after them is heard only once they all were.
    /// </summary>
    internal async Task FlushEventsAsync()
    {
        var sentinel = new InvalidOperationException("the events thread is here");
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFailure(object? sender, CallbackFailureEventArgs args)
        {
            if (ReferenceEquals(args.Exception, sentinel))
                heard.TrySetResult();
        }

        GlobalEvents.CallbackFailed += OnFailure;
        try
        {
            Volatile.Write(ref _sentinel, sentinel);
            Events.CallbackFailed("sentinel", false, sentinel, null);
            await heard.Task.OrHang("the events thread flushed");
        }
        finally
        {
            GlobalEvents.CallbackFailed -= OnFailure;
            Volatile.Write(ref _sentinel, null);
        }
    }

    /// <summary>Clears what the test recorded so far, for a test that compares two runs in one world.</summary>
    internal void Forget()
    {
        Facts.Clear();
        Deliveries.ClearAcks();
        Listener.Clear();
        while (Failures.Reader.TryRead(out _))
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (SessionDispatcher dispatcher in Dispatchers)
        {
            dispatcher.Stop();
        }

        foreach (SessionDispatcher dispatcher in Dispatchers)
        {
            if (dispatcher.Started)
            {
                await dispatcher.Ended.OrHang("the session dispatcher ended");
            }
        }

        Events.Stop();
        await Events.AwaitStop(Clock.MonoMillis() + 10_000, Thread.CurrentThread).OrHang("the events dispatcher stopped");
        Feed.Dispose();
        GC.SuppressFinalize(this);
    }

    internal static string FromLiveProducer(string xml)
        => System.Text.RegularExpressions.Regex.Replace(
            xml,
            "product=\"\\d+\"",
            "product=\"2\"",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1));

    internal static string Alive(long product, bool subscribed, long timestamp = FixedTimestamp)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"<alive product=\"{product}\" timestamp=\"{timestamp}\" subscribed=\"{(subscribed ? 1 : 0)}\"/>");

    internal static string SnapshotComplete(long product, long requestId, long timestamp = FixedTimestamp)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"<snapshot_complete product=\"{product}\" request_id=\"{requestId}\" timestamp=\"{timestamp}\"/>");

    internal static string Stamped(string xml, long timestamp)
        => FeedMessages.Stamped(xml, timestamp, TimeSpan.Zero);

    internal static string WithStatusAt(string status, long timestamp)
        => Stamped(Fixtures.Read(WithStatus).Replace("status=\"4\"", "status=\"" + status + "\""), timestamp);

    internal static string WithoutStatusAttribute(long timestamp)
        => Stamped(Fixtures.Read(WithStatus).Replace(" status=\"4\"", string.Empty), timestamp);

    internal static byte[] CutGzip(string xml)
    {
        using var output = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(
                   output,
                   System.IO.Compression.CompressionLevel.Optimal,
                   leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(xml));
        }

        return output.ToArray()[..(int)(output.Length / 2)];
    }

    private static ProducerDescription[] ProducerList() =>
    [
        new ProducerDescription(
            1, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", 4320),
        new ProducerDescription(
            2, "live", "Live feed", "https://api.example.invalid/v1/live", true, "live", 4320),
    ];

    private sealed class TestDependencies : IMessageDependencies
    {
        private readonly SessionDispatchWorld _world;

        internal TestDependencies(SessionDispatchWorld world) => _world = world;

        public IProducer Producer(int id) => new FakeProducer(id);

        public ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures)
            => _world.EventFactory?.Invoke(id, sport, cultures)
               ?? (id.Type == URN.TypeTournament ? new FakeTournament(id) : new FakeEvent(id));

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
}
