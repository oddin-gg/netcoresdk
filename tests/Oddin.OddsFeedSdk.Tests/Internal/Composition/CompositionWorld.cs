using System.Collections.Immutable;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Configuration;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Oddin.OddsFeedSdk.Tests.Internal.Logging;
using Oddin.OddsFeedSdk.Tests.Internal.Messages;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Session;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;
using SessionRules = Oddin.OddsFeedSdk.Internal.Session.Sessions;

namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>
/// What a composition test needs: the feed's core over a clock the test moves, a fake broker, a fake
/// API and a recording logger factory. One per test.
/// </summary>
internal sealed class CompositionWorld : IAsyncDisposable
{
    internal const string Token = "dummy-secret-7Qx9";
    internal const string Exchange = "feed";
    internal const string VirtualHost = "vhost";
    internal const string OddsChange = "feed/odds_change/odds_change_markets_only.xml";

    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<long, ImmutableHashSet<ProducerScope>> ProducerScopes =
        new Dictionary<long, ImmutableHashSet<ProducerScope>>
        {
            [1] = ImmutableHashSet.Create(ProducerScope.Prematch),
            [2] = ImmutableHashSet.Create(ProducerScope.Live),
        };

    private readonly TestClientFactory _clientFactory;
    private readonly List<OpenFeed> _feeds = [];
    private ulong _tag;

    internal CompositionWorld(bool useSsl = true, int shutdownTimeoutSeconds = 5)
    {
        Time = new ManualTimeProvider(Start);
        Clock = FeedClock.Of(Time);
        Settings = FeedSettings.From(new TestFeedOptionsConfiguration
        {
            AccessToken = Token,
            UseSsl = useSsl,
            Options = new FeedOptions { ShutdownTimeout = TimeSpan.FromSeconds(shutdownTimeoutSeconds) },
        });
        _clientFactory = new TestClientFactory(Client);
        LoggerFactory = new FeedLoggerFactory(_clientFactory, new TokenMask(Token), Time);
        Producers = new ProducersType(ProducerList(), Time);
        Offsets = new ClockOffsets(Producers);
        FixtureChanges = new FixtureChanges(Clock);
        Mapper = new MessageMapper(new FakeDependencies(), Time);
        EventsDispatcher = new EventsDispatcher(
            GlobalEvents,
            id => new FakeProducer((int)id),
            Clock,
            LoggerFactory.CreateLogger("test.events"));
        Amqp = new AmqpSettings(
            Settings.Host,
            Settings.Port,
            Token,
            "of-sdk-test",
            null,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(10),
            1 << 20,
            10,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(8));
        Requests.LastSuccess = LastSuccess;
    }

    internal ClientRecorder Client { get; } = new();

    internal ManualTimeProvider Time { get; }

    internal FeedClock Clock { get; }

    internal FeedSettings Settings { get; }

    internal FeedLoggerFactory LoggerFactory { get; }

    internal ProducersType Producers { get; }

    internal ClockOffsets Offsets { get; }

    internal FixtureChanges FixtureChanges { get; }

    internal MessageMapper Mapper { get; }

    internal FakeMessageCaches Caches { get; } = new();

    internal GlobalEvents GlobalEvents { get; } = new();

    internal EventsDispatcher EventsDispatcher { get; }

    internal FakeRequests Requests { get; } = new();

    internal LastSuccess LastSuccess { get; } = new();

    internal FakeBroker Broker { get; } = new();

    internal AmqpSettings Amqp { get; }

    internal SessionListener Listener { get; } = new();

    internal FeedCore Core => new(
        Settings,
        Producers,
        Offsets,
        FixtureChanges,
        Mapper,
        Caches,
        EventsDispatcher,
        Requests,
        Clock,
        LoggerFactory);

    internal long Now() => Time.GetUtcNow().ToUnixTimeMilliseconds();

    internal SessionRules.PlanResult Plan(params MessageInterest[] interests)
    {
        if (interests.Length == 0)
        {
            interests = [MessageInterest.AllMessages];
        }

        var sessions = new List<OddsFeedSession>();
        for (int i = 0; i < interests.Length; i++)
        {
            var session = new OddsFeedSession(i + 1, interests[i], new FakeFeed(), NullLogger.Instance);
            Listener.Attach(session);
            sessions.Add(session);
        }

        return SessionRules.Plan(sessions, ProducerScopes, null);
    }

    internal OpenFeed BuildFeed(
        MessageInterest? interest = null,
        bool recovery = true,
        Func<bool>? feedClosed = null,
        IBrokerConnector? connector = null)
        => BuildFeed(Plan(interest ?? MessageInterest.AllMessages), recovery, feedClosed, connector);

    internal OpenFeed BuildFeed(
        SessionRules.PlanResult plan,
        bool recovery = true,
        Func<bool>? feedClosed = null,
        IBrokerConnector? connector = null)
    {
        OpenFeed open = OpenFeed.Build(
            Core,
            plan,
            Amqp,
            connector ?? Broker,
            Exchange,
            VirtualHost,
            feedClosed ?? (() => false),
            recovery,
            firstBackoff: TimeSpan.FromMilliseconds(10),
            maxBackoff: TimeSpan.FromMilliseconds(100),
            resourceBackoff: TimeSpan.FromMilliseconds(100));
        _feeds.Add(open);
        return open;
    }

    /// <summary>The session's channel: the one opened with a prefetch; the alive channel has none.</summary>
    internal FakeBrokerChannel SessionChannel(int index = 0)
        => Broker.Channels.Where(channel => channel.Prefetch is not null).ElementAt(index);

    /// <summary>The SDK's own alive channel: the one opened without a prefetch.</summary>
    internal FakeBrokerChannel AliveChannel()
        => Broker.Channels.Single(channel => channel.Prefetch is null);

    internal string StampedOddsChange()
        => FeedMessages.Stamped(Fixtures.Read(OddsChange), Now(), TimeSpan.Zero);

    internal void Deliver(FakeBrokerChannel channel, string xml)
        => channel.Deliver(++_tag, FeedMessages.RoutingKey(xml), Encoding.UTF8.GetBytes(xml));

    internal void DeliverAlives(int count, long timestamp, long producer = 1)
    {
        FakeBrokerChannel alive = AliveChannel();
        byte[] body = Encoding.UTF8.GetBytes(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"<alive product=\"{producer}\" timestamp=\"{timestamp}\" subscribed=\"1\"/>"));
        for (int i = 0; i < count; i++)
        {
            alive.Deliver(++_tag, "-.-.-.alive.-.-.-.-", body);
        }
    }

    /// <summary>No thread of the composition runs, no broker connection or channel stays open, nothing was asked of the API.</summary>
    internal static void AssertNothingRuns(CompositionWorld world, OpenFeed open)
    {
        Assert.False(open.Actor?.Running() ?? false);
        if (open.Alives is not null)
        {
            Assert.False(open.Alives.Thread.IsAlive && !open.Alives.Ended.IsCompleted);
        }

        foreach (SessionDispatcher dispatcher in open.Sessions)
        {
            Assert.False(dispatcher.Thread.IsAlive && !dispatcher.Ended.IsCompleted);
        }

        Assert.Equal(0, world.Broker.OpenConnections);
        Assert.Equal(0, world.Broker.OpenChannels);
        Assert.Equal(0, world.Requests.Count);
        Assert.Equal(0, world.Requests.CheckCount);
    }

    public async ValueTask DisposeAsync()
    {
        Broker.LetEverythingPass();
        List<Exception> hung = [];
        foreach (OpenFeed open in _feeds)
        {
            // the call itself can block on the feed's lock while a start hangs
            Task<bool> closing = Task.Run(() => open.CloseAsync());
            try
            {
                await closing.OrHang("the close of a feed at the world's dispose").ConfigureAwait(false);
            }
            catch (Exception failure) when (!closing.IsCompleted)
            {
                hung.Add(failure);
            }
            catch (Exception)
            {
                // what the close itself throws is the test's business
            }
        }

        EventsDispatcher.Stop();
        await EventsDispatcher.AwaitStop(Clock.MonoMillis() + 10_000, Thread.CurrentThread);
        await LoggerFactory.CloseAsync(TimeSpan.FromSeconds(5));
        _clientFactory.Dispose();

        if (hung.Count > 0)
        {
            throw new AggregateException(hung);
        }
    }

    private static ProducerDescription[] ProducerList() =>
    [
        new ProducerDescription(
            1, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", 4320),
        new ProducerDescription(
            2, "live", "Live feed", "https://api.example.invalid/v1/live", true, "live", 4320),
    ];
}
