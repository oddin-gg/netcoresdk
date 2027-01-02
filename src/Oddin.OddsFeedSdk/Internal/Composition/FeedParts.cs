using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Descriptions;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Managers;
using ProducersStore = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// Everything of the feed that needs neither the API's answer nor a thread: the settings, the clock,
/// the guarded logger, the REST transport and its readers, the side loads, the caches and catalogs
/// with their managers, the global events and the session registry. It starts nothing and calls
/// nothing; <see cref="Core"/> builds the rest once the API has answered.
/// </summary>
internal sealed class FeedParts
{
    /// <summary>How many side loads each of the two queues holds.</summary>
    internal const int SideLoadCapacity = 1_000;

    /// <summary>The most side-load workers, however high the REST concurrency limit is set.</summary>
    internal const int MaxSideLoadWorkers = 16;

    internal FeedParts(
        IFeedConfiguration configuration,
        ILoggerFactory? loggerFactory,
        IOddsFeed owner,
        TimeProvider? timeProvider = null,
        HttpMessageHandler? handler = null)
    {
        // first, so a bad configuration throws before anything that needs disposing exists
        Settings = FeedSettings.From(configuration);
        ArgumentNullException.ThrowIfNull(owner);
#pragma warning disable RS0030 // The feed's clock defaults to the system's; a test passes its own.
        TimeProvider time = timeProvider ?? TimeProvider.System;
#pragma warning restore RS0030
        Clock = FeedClock.Of(time);
        ILoggerFactory logs = FeedLoggerFactory.For(loggerFactory, Settings.AccessToken, Clock.Wall());
        LoggerFactory = logs;
        LogFactory = logs as FeedLoggerFactory;
        Transport = handler is null
            ? new RestTransport(Settings, Clock, LoggerFactory)
            : new RestTransport(Settings, Clock, LoggerFactory, handler);
        LastSuccess = new LastSuccess();
        Reader = new ApiReader(Transport, Settings, LastSuccess);
        Results = new ApiResults(LoggerFactory);
        Client = new ApiClient(Reader, Settings, Results);
        RecoveryRequests = new RecoveryRequests(Transport, Settings, LastSuccess, LoggerFactory);
        SideLoads = new SideLoads(
            SideLoadCapacity,
            SideLoadWorkers(Settings.Options.RestConcurrencyLimit),
            Settings.HttpClientTimeout,
            Clock);
        CacheSizes sizes = CacheSizes.From(Settings.Options);
        Profiles = new ProfileCaches(Client, sizes, Settings.HttpClientTimeout, Clock);
        Matches = new MatchCaches(
            Client,
            Profiles,
            SideLoads,
            sizes,
            Settings.DefaultLocale,
            Settings.HttpClientTimeout,
            Clock,
            LoggerFactory,
            Takeover.From(Settings));
        Markets = new MarketDescriptions(Client, Settings.HttpClientTimeout, Clock);
        VoidReasons = new VoidReasons(Client, Settings.HttpClientTimeout, Clock);
        MatchStatuses = new MatchStatusDescriptions(Client, Settings.HttpClientTimeout, Clock);
        Heroes = new Heroes(Client, Settings.HttpClientTimeout, Clock);
        var strategy = new Strategy(
            Settings.ExceptionHandlingStrategy,
            LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.Entities"));
        StatusDescriptions = new StatusDescriptions(MatchStatuses, strategy);
        Entities = new Entities(
            Matches,
            Profiles,
            StatusDescriptions,
            strategy,
            Settings.Options.RestConcurrencyLimit);
        SportDataProvider = new SportDataProvider(
            Entities,
            Client,
            Settings.DefaultLocale,
            LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.SportDataProvider"));
        DescriptionManager = new DescriptionManager(
            Markets,
            VoidReasons,
            Settings.DefaultLocale,
            Settings.ExceptionHandlingStrategy,
            LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.DescriptionManager"));
        HeroManager = new HeroManager(Heroes, LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.HeroManager"));
        GlobalEvents = new GlobalEvents { Sender = owner };
        Sessions = new SessionRegistry(owner, LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.Session"));
    }

    internal FeedSettings Settings { get; }

    internal FeedClock Clock { get; }

    internal ILoggerFactory LoggerFactory { get; }

    /// <summary>The guarded logger factory, or null when the client gave no logger factory.</summary>
    internal FeedLoggerFactory? LogFactory { get; }

    internal RestTransport Transport { get; }

    internal LastSuccess LastSuccess { get; }

    internal ApiReader Reader { get; }

    internal ApiResults Results { get; }

    internal ApiClient Client { get; }

    internal RecoveryRequests RecoveryRequests { get; }

    internal SideLoads SideLoads { get; }

    internal ProfileCaches Profiles { get; }

    internal MatchCaches Matches { get; }

    internal MarketDescriptions Markets { get; }

    internal VoidReasons VoidReasons { get; }

    internal MatchStatusDescriptions MatchStatuses { get; }

    internal Heroes Heroes { get; }

    internal StatusDescriptions StatusDescriptions { get; }

    internal Entities Entities { get; }

    internal SportDataProvider SportDataProvider { get; }

    internal DescriptionManager DescriptionManager { get; }

    internal HeroManager HeroManager { get; }

    internal GlobalEvents GlobalEvents { get; }

    internal SessionRegistry Sessions { get; }

    /// <summary>How many side-load workers a REST concurrency limit allows: half of it, one at least, 16 at most.</summary>
    internal static int SideLoadWorkers(int restConcurrencyLimit) =>
        Math.Clamp(restConcurrencyLimit / 2, 1, MaxSideLoadWorkers);

    /// <summary>
    /// What the feed builds once the API has answered who the bookmaker is and which producers there
    /// are: the producers and their manager, the clock offsets, the events dispatcher (not started),
    /// the message dependencies and mapper, the fixture changes and the core record.
    /// </summary>
    internal FeedCoreParts Core(Bookmaker bookmaker, producers list)
    {
        ArgumentNullException.ThrowIfNull(bookmaker);
        ArgumentNullException.ThrowIfNull(list);
        ProducerDescription[] descriptions = list.producer.Select(ProducerDescription.From).ToArray();
        var producersStore = new ProducersStore(descriptions, Clock.Wall());
        var producerManager = new ProducerManager(producersStore, Settings, Clock.Wall());
        var clockOffsets = new ClockOffsets(
            producersStore,
            LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.ClockOffsets"));
        var eventsDispatcher = new EventsDispatcher(
            GlobalEvents,
            id => producerManager.Get(id),
            Clock,
            LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.Events"));
        var naming = new MarketNaming(
            Markets,
            new ProfileNames(Profiles),
            new Strategy(
                Settings.ExceptionHandlingStrategy,
                LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.MarketNames")),
            LoggerFactory.CreateLogger("Oddin.OddsFeedSdk.MarketNames"));
        var dependencies = new MessageDependencies(producerManager, Entities, naming, Settings.DefaultLocale);
        var mapper = new MessageMapper(dependencies, Clock.Wall());
        var fixtureChanges = new FixtureChanges(Clock);
        var core = new FeedCore(
            Settings,
            producersStore,
            clockOffsets,
            fixtureChanges,
            mapper,
            Matches,
            eventsDispatcher,
            RecoveryRequests,
            Clock,
            LoggerFactory);
        return new FeedCoreParts(core, bookmaker, producerManager);
    }
}

/// <summary>
/// The core the start built, with who the bookmaker is and the producers' manager, which the open and
/// the public feed need besides the core record.
/// </summary>
internal sealed record FeedCoreParts(FeedCore Core, Bookmaker Bookmaker, ProducerManager ProducerManager);
