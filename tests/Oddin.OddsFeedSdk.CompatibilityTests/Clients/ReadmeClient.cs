// Usage from the README of 1.1.39, one top-level class per part.
// Each Run() does no network I/O.

public static class ReadmeUrn
{
    public static void Run()
    {
        var match1 = new Oddin.OddsFeedSdk.Common.URN("od:match:1");
        var match2 = new Oddin.OddsFeedSdk.Common.URN("od:match:2");
        var parsed = new Oddin.OddsFeedSdk.Common.URN("od", "match", 1);
        var eventsInQueue = new System.Collections.Generic.List<Oddin.OddsFeedSdk.Common.URN> { match1 };
        var found = false;
        foreach (var queued in eventsInQueue)
        {
            if (queued == match1)
            {
                found = true;
            }
        }
        string asText = match1;
        bool same = match1 == match2;
        bool different = match1 != match2;
        string formatted = match1.ToString();
        bool equals = match1.Equals(match2);
        int hash = match1.GetHashCode();
        string prefix = parsed.Prefix;
        string type = parsed.Type;
        long id = parsed.Id;
    }
}

public static class ReadmeConfiguration
{
    public static void Run()
    {
        var config = Oddin.OddsFeedSdk.Feed
            .GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectIntegration()
            .Build();
        string accessToken = config.AccessToken;
        System.Globalization.CultureInfo locale = config.DefaultLocale;
        Oddin.OddsFeedSdk.Configuration.Abstractions.ExceptionHandlingStrategy strategy = config.ExceptionHandlingStrategy;
        string host = config.Host;
        int port = config.Port;
        string apiHost = config.ApiHost;
        bool useSsl = config.UseSsl;
        bool useApiSsl = config.UseApiSsl;
        int? nodeId = config.NodeId;
        int maxInactivity = config.MaxInactivitySeconds;
        int maxRecovery = config.MaxRecoveryExecutionMinutes;
        int timeout = config.HttpClientTimeout;
        int snapshot = config.InitialSnapshotTimeInMinutes;

        var replayConfig = Oddin.OddsFeedSdk.Feed
            .GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectReplay()
            .SetNodeId(1)
            .Build();
    }
}

public static class ReadmeExceptions
{
    public static void Run()
    {
        try
        {
            throw new Oddin.OddsFeedSdk.Exceptions.CommunicationException("message");
        }
        catch (Oddin.OddsFeedSdk.Exceptions.SdkException)
        {
        }

        try
        {
            throw new Oddin.OddsFeedSdk.Exceptions.ItemNotFoundException("id", "message");
        }
        catch (Oddin.OddsFeedSdk.Exceptions.SdkException)
        {
        }

        try
        {
            throw new Oddin.OddsFeedSdk.Exceptions.MappingException("message", new System.Exception("inner"));
        }
        catch (Oddin.OddsFeedSdk.Exceptions.SdkException)
        {
        }

        try
        {
            throw new Oddin.OddsFeedSdk.Exceptions.SdkException("message");
        }
        catch (System.Exception)
        {
        }

        var communication = new Oddin.OddsFeedSdk.Exceptions.CommunicationException("message", "url", new System.Exception("inner"));
        string url = communication.Url;
        string response = communication.Response;
        var item = new Oddin.OddsFeedSdk.Exceptions.ItemNotFoundException("id", "message");
        string id = item.Id;
    }
}

public static class ReadmeMessageInterest
{
    public static void Run()
    {
        var all = Oddin.OddsFeedSdk.Sessions.MessageInterest.AllMessages;
        var live = Oddin.OddsFeedSdk.Sessions.MessageInterest.LiveMessagesOnly;
        var prematch = Oddin.OddsFeedSdk.Sessions.MessageInterest.PrematchMessagesOnly;
        var high = Oddin.OddsFeedSdk.Sessions.MessageInterest.HighPriorityMessages;
        var low = Oddin.OddsFeedSdk.Sessions.MessageInterest.LowPriorityMessages;
        var alive = Oddin.OddsFeedSdk.Sessions.MessageInterest.SystemAliveOnlyMessages;
        var specific = Oddin.OddsFeedSdk.Sessions.MessageInterest.SpecificEventsOnly(
            new[] { new Oddin.OddsFeedSdk.Common.URN("od:match:1") });
        string name = all.Name;
        System.Collections.Generic.IReadOnlyCollection<string> keys = all.RoutingKeys;
        bool equal = all.Equals(live);
        int hash = all.GetHashCode();
        string typeMatch = Oddin.OddsFeedSdk.Common.URN.TypeMatch;
        string typeTournament = Oddin.OddsFeedSdk.Common.URN.TypeTournament;
        string typePlayer = Oddin.OddsFeedSdk.Common.URN.TypePlayer;
    }
}

public static class ReadmeConfigurationConstants
{
    public static void Run()
    {
        string region = Oddin.OddsFeedSdk.Configuration.Abstractions.Region.DEFAULT;
        int defaultPort = Oddin.OddsFeedSdk.SdkDefaults.DefaultPort;
        int unknownProducer = Oddin.OddsFeedSdk.SdkDefaults.UnknownProducerId;
    }
}

public static class ReadmeSubscribe
{
    public static void Run()
    {
        var config = Oddin.OddsFeedSdk.Feed
            .GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectIntegration()
            .Build();
        var feed = new Oddin.OddsFeedSdk.Feed(config, null);
        var session = feed
            .CreateBuilder()
            .SetMessageInterest(Oddin.OddsFeedSdk.Sessions.MessageInterest.AllMessages)
            .Build();
        Subscribe(feed, session);
    }

    private static void Subscribe(
        Oddin.OddsFeedSdk.Abstractions.IOddsFeed feed,
        Oddin.OddsFeedSdk.Sessions.Abstractions.IOddsFeedSession session)
    {
        feed.EventRecoveryCompleted += OnEventRecoveryComplete;
        feed.ProducerDown += OnProducerDown;
        feed.ProducerUp += OnProducerUp;
        feed.ConnectionException += OnConnectionException;
        feed.Disconnected += OnDisconnected;
        feed.Closed += OnClosed;

        session.OnOddsChange += OnOddsChangeReceived;
        session.OnBetStop += OnBetStopReceived;
        session.OnBetSettlement += OnBetSettlement;
        session.OnRollbackBetSettlement += OnRollbackBetSettlement;
        session.OnRollbackBetCancel += OnRollbackBetCancel;
        session.OnUnparsableMessageReceived += OnUnparsableMessageReceived;
        session.OnBetCancel += Session_OnBetCancel;
        session.OnFixtureChange += Session_OnFixtureChange;
        session.OnRawFeedMessageReceived += OnRawFeedMessageReceived;
    }

    private static void OnEventRecoveryComplete(object sender, Oddin.OddsFeedSdk.Dispatch.EventArguments.EventRecoveryCompletedEventArgs e)
    {
    }

    private static void OnProducerDown(object sender, Oddin.OddsFeedSdk.Dispatch.EventArguments.ProducerStatusChangeEventArgs e)
    {
    }

    private static void OnProducerUp(object sender, Oddin.OddsFeedSdk.Dispatch.EventArguments.ProducerStatusChangeEventArgs e)
    {
    }

    private static void OnConnectionException(object sender, Oddin.OddsFeedSdk.Dispatch.EventArguments.ConnectionExceptionEventArgs e)
    {
    }

    private static void OnDisconnected(object sender, System.EventArgs e)
    {
    }

    private static void OnClosed(object sender, Oddin.OddsFeedSdk.Dispatch.EventArguments.FeedCloseEventArgs e)
    {
    }

    private static void OnOddsChangeReceived(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.OddsChangeEventArgs<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> e)
    {
    }

    private static void OnBetStopReceived(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.BetStopEventArgs<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> e)
    {
    }

    private static void OnBetSettlement(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.BetSettlementEventArgs<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> e)
    {
    }

    private static void OnRollbackBetSettlement(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.RollbackBetSettlementEventArgs<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> e)
    {
    }

    private static void OnRollbackBetCancel(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.RollbackBetCancelEventArgs<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> e)
    {
    }

    private static void OnUnparsableMessageReceived(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.UnparsableMessageEventArgs e)
    {
    }

    private static void Session_OnBetCancel(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.BetCancelEventArgs<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> e)
    {
    }

    private static void Session_OnFixtureChange(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.FixtureChangeEventArgs<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> e)
    {
    }

    private static void OnRawFeedMessageReceived(object sender, Oddin.OddsFeedSdk.AMQP.EventArguments.RawMessageEventArgs e)
    {
    }
}

public static class ReadmeOddsChange
{
    public static void Run()
    {
    }

    private static void OnOddsChangeReceived(
        object sender,
        Oddin.OddsFeedSdk.AMQP.EventArguments.OddsChangeEventArgs<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> e)
    {
        Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions.IOddsChange<Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent> change = e.GetOddsChange();
        var sportEvent = change.Event;
        var producer = change.Producer;
        var timestamps = change.Timestamps;
        var requestId = change.RequestId;
        var rawMessage = change.RawMessage;
        var betStopReason = change.BetStopReason;
        var bettingStatus = change.BettingStatus;
        foreach (var market in change.Markets)
        {
            int id = market.Id;
            int refId = market.RefId;
            System.Collections.Generic.IReadOnlyDictionary<string, string> specifiers = market.Specifiers;
            string extendedSpecifiers = market.ExtendedSpecifiers;
            System.Collections.Generic.IEnumerable<string> groups = market.Groups;
            string marketName = market.GetName(System.Globalization.CultureInfo.GetCultureInfo("en"));
            Oddin.OddsFeedSdk.AMQP.Enums.MarketStatus status = market.Status;
            bool isFavorite = market.IsFavorite;
            Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions.IMarketMetadata metadata = market.MarketMetadata;
            foreach (var outcome in market.OutcomeOdds)
            {
                string outcomeId = outcome.Id;
                long outcomeRefId = outcome.RefId;
                string outcomeName = outcome.GetName(System.Globalization.CultureInfo.GetCultureInfo("en"));
                bool? active = outcome.Active;
                double? probabilities = outcome.Probabilities;
                double? odds = outcome.GetOdds();
                Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions.IAdditionalProbabilities additional = outcome.AdditionalProbabilities;
            }
        }
    }
}
