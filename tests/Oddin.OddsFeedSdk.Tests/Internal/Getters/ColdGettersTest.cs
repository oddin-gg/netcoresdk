using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Oddin.OddsFeedSdk.Tests.Internal.Entity;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Getters;

/// <summary>
/// Every synchronous getter of the entity views, and every synchronous call of the sport data provider,
/// that loads, read with a cold cache on a thread whose synchronization context never runs what is
/// posted to it, on a one-thread task scheduler, and inside an odds change handler. The table of
/// members is checked against the interfaces by reflection.
/// </summary>
public sealed class ColdGettersTest : IAsyncLifetime
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly URN MatchId = new("od:match:198314");
    private static readonly URN OtherMatchId = new("od:match:198315");
    private static readonly URN TournamentId = new("od:tournament:1042");
    private static readonly URN CompetitorId = new("od:competitor:47214");
    private static readonly URN PlayerId = new("od:player:9001");
    private static readonly URN SportId = new("od:sport:2");

    private const string SummaryPath = "/v1/sports/en/sport_events/od:match:198314/summary";
    private const string FixturePath = "/v1/sports/en/sport_events/od:match:198314/fixture";
    private const string TournamentPath = "/v1/sports/en/tournaments/od:tournament:1042/info";
    private const string CompetitorPath = "/v1/sports/en/competitors/od:competitor:47214/profile";
    private const string PlayerPath = "/v1/sports/en/players/od:player:9001/profile";
    private const string SportsPath = "/v1/sports/en/sports";
    private const string DayPath = "/v1/sports/en/schedules/2026-08-26/schedule";
    private const string PagePath = "/v1/sports/en/schedules/pre/schedule";
    private const string LivePath = "/v1/sports/en/schedules/live/schedule";
    private const string ChangesPath = "/v1/sports/en/fixtures/changes";
    private const string SportTournamentsPath = "/v1/sports/en/sports/od:sport:2/tournaments";

    private static readonly IReadOnlyDictionary<string, Type> Contracts = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        ["Match"] = typeof(IMatch),
        ["MatchStatus"] = typeof(IMatchStatus),
        ["Fixture"] = typeof(IFixture),
        ["Tournament"] = typeof(ITournament),
        ["Competitor"] = typeof(ICompetitor),
        ["TeamCompetitor"] = typeof(ITeamCompetitor),
        ["Player"] = typeof(IPlayer),
        ["Sport"] = typeof(ISport),
        ["Provider"] = typeof(ISportDataProvider),
    };

    private static readonly IReadOnlyList<Entry> Entries = BuildEntries();

    private static readonly IReadOnlyList<NeverLoad> NeverLoads =
    [
        new("Match", "Id", "the id the view was built with"),
        new("Match", "RefId", "always null"),
        new("Match", "Status", "builds a status view; its own getters load"),
        new("Match", "Fixture", "builds a fixture view; its own getters load"),
        new("Fixture", "Id", "the id the view was built with"),
        new("Tournament", "Id", "the id the view was built with"),
        new("Tournament", "RefId", "always null"),
        new("Competitor", "Id", "the id the view was built with"),
        new("Competitor", "RefId", "always null"),
        new("Competitor", "ShortName", "always null"),
        new("TeamCompetitor", "Id", "the id the view was built with"),
        new("TeamCompetitor", "RefId", "always null"),
        new("TeamCompetitor", "ShortName", "always null"),
        new("TeamCompetitor", "Qualifier", "the qualifier the view was built with"),
        new("Player", "Id", "the id the view was built with"),
        new("Sport", "Id", "the id the view was built with"),
        new("Sport", "RefId", "always null"),
        new("Provider", "GetMatch(URN, CultureInfo)", "builds a view; its own getters load"),
        new("Provider", "GetCompetitor(URN, CultureInfo)", "builds a view; its own getters load"),
        new("Provider", "GetPlayer(URN, CultureInfo)", "builds a view; its own getters load"),
        new("Provider", "DeleteMatchFromCache(URN)", "drops what is cached"),
        new("Provider", "DeleteTournamentFromCache(URN)", "drops what is cached"),
        new("Provider", "DeleteCompetitorFromCache(URN)", "drops what is cached"),
        new("Provider", "DeletePlayerFromCache(URN)", "drops what is cached"),
    ];

    private EntityWorld _world = null!;
    private SessionDispatchWorld? _dispatch;

    public async ValueTask InitializeAsync() => _world = await EntityWorld.StartAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dispatch is not null)
            await _dispatch.DisposeAsync();
        await _world.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string> MemberNames()
    {
        var names = new TheoryData<string>();
        foreach (Entry entry in Entries)
            names.Add(entry.Key);
        return names;
    }

    public static TheoryData<string> MatchMemberNames()
    {
        var names = new TheoryData<string>();
        foreach (Entry entry in Entries)
        {
            if (entry.View is "Match" or "MatchStatus" or "Fixture")
                names.Add(entry.Key);
        }

        return names;
    }

    [Theory]
    [MemberData(nameof(MemberNames))]
    public async Task AEveryMemberEndsOnAThreadWhoseSynchronizationContextNeverRuns(string name)
    {
        Entry entry = EntryOf(name);
        Clear();
        int before = Requests(entry.RequestPath);
        object view = entry.Build(_world);
        await OnOwnThread(entry, view);
        Assert.Equal(before + 1, Requests(entry.RequestPath));
    }

    [Theory]
    [MemberData(nameof(MemberNames))]
    public async Task BEveryMemberEndsOnAOneThreadTaskScheduler(string name)
    {
        Entry entry = EntryOf(name);
        Clear();
        int before = Requests(entry.RequestPath);
        object view = entry.Build(_world);
        await OnExclusiveScheduler(entry, view);
        Assert.Equal(before + 1, Requests(entry.RequestPath));
    }

    [Theory]
    [MemberData(nameof(MatchMemberNames))]
    public async Task CEveryMatchMemberEndsInsideAnOddsChangeHandler(string name)
    {
        Entry entry = EntryOf(name);
        _dispatch = new SessionDispatchWorld(entities: _world);
        _dispatch.Matches!.Clear();
        _world.Matches.Clear();
        _world.Profiles.Clear();
        var entities = new Entities(
            _dispatch.Matches,
            _world.Profiles,
            _world.Statuses,
            new Strategy(ExceptionHandlingStrategy.THROW, NullLogger.Instance),
            16);
        _dispatch.EventFactory = (id, sport, _) => entities.Match(id, sport, [En]);
        SessionDispatcher dispatcher = _dispatch.Dispatcher(MessageInterest.AllMessages);
        Exception? failure = null;
        _dispatch.Listener.OnOdds = message =>
        {
            try
            {
                var match = (IMatch)message.Event;
                _ = entry.Call(entry.View switch
                {
                    "MatchStatus" => match.Status,
                    "Fixture" => match.Fixture,
                    _ => match,
                });
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        };
        int before = Requests(entry.RequestPath);
        string xml = SessionDispatchWorld.WithStatusAt("4", _dispatch.Clock.WallMillis());
        await Task.Run(() => _dispatch.Handle(dispatcher, xml), TestContext.Current.CancellationToken)
            .OrHang("the odds change handler reading " + entry.Key);
        Assert.Null(failure);
        Assert.False(_dispatch.HasFailure);
        Assert.Single(_dispatch.Listener.Messages);

        // the message in hand brought the status, so its getters have nothing to load
        int loads = entry.View == "MatchStatus" ? 0 : 1;
        Assert.Equal(before + loads, Requests(entry.RequestPath));
    }

    [Theory]
    [MemberData(nameof(MemberNames))]
    public async Task DEveryMemberOfAnotherEntityEndsInsideAnOddsChangeHandler(string name)
    {
        Entry entry = EntryOf(name);
        _dispatch = new SessionDispatchWorld(entities: _world);
        _dispatch.Matches!.Clear();
        Clear();
        var entities = new Entities(
            _dispatch.Matches,
            _world.Profiles,
            _world.Statuses,
            new Strategy(ExceptionHandlingStrategy.THROW, NullLogger.Instance),
            16);
        bool isMatch = entry.View is "Match" or "MatchStatus" or "Fixture";
        URN matchId = isMatch ? OtherMatchId : MatchId;
        string path = isMatch
            ? entry.RequestPath.Replace(MatchId.ToString(), OtherMatchId.ToString(), StringComparison.Ordinal)
            : entry.RequestPath;
        object view = BuildView(entry, entities, _world, matchId);
        int before = Requests(path);
        Exception? failure = null;
        _dispatch.Listener.OnOdds = _ =>
        {
            try
            {
                entry.Call(view);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        };
        SessionDispatcher dispatcher = _dispatch.Dispatcher(MessageInterest.AllMessages);
        string xml = SessionDispatchWorld.WithStatusAt("4", _dispatch.Clock.WallMillis());
        await Task.Run(() => _dispatch.Handle(dispatcher, xml), TestContext.Current.CancellationToken)
            .OrHang("the odds change handler reading " + entry.Key + " of another entity");
        Assert.Null(failure);
        Assert.Single(_dispatch.Listener.Messages);
        Assert.Equal(before + 1, Requests(path));
    }

    private static object BuildView(Entry entry, Entities entities, EntityWorld world, URN matchId) =>
        entry.View switch
        {
            "Match" => entities.Match(matchId, [En]),
            "MatchStatus" => entities.Match(matchId, [En]).Status,
            "Fixture" => entities.Match(matchId, [En]).Fixture,
            "Tournament" => entities.Tournament(TournamentId, null, [En]),
            "Competitor" => entities.Competitor(CompetitorId, [En]),
            "TeamCompetitor" => new TeamCompetitorView(entities, CompetitorId, "home", [En]),
            "Player" => entities.Player(PlayerId, [En]),
            "Sport" => entities.Sport(SportId, [En]),
            "Provider" => new SportDataProvider(entities, world.Client, En, NullLogger.Instance),
            _ => throw new ArgumentOutOfRangeException(nameof(entry), entry.View, "no such view"),
        };

    [Fact]
    public void TheTableAndTheNeverLoadsCoverEverySynchronousMemberOfTheInterfaces()
    {
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string view, Type contract) in Contracts)
        {
            foreach (string member in SynchronousMembers(contract))
                expected.Add(view + "." + member);
        }

        var table = Entries.Select(entry => entry.Key).ToList();
        Assert.Equal(table.Count, table.Distinct(StringComparer.Ordinal).Count());
        var neverLoad = NeverLoads.Select(entry => entry.Key).ToList();
        Assert.Equal(neverLoad.Count, neverLoad.Distinct(StringComparer.Ordinal).Count());
        Assert.All(NeverLoads, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Reason)));

        var covered = table.Concat(neverLoad).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(expected.Except(covered));
        Assert.Empty(covered.Except(expected));
        Assert.Empty(table.Intersect(neverLoad, StringComparer.Ordinal));
    }

    private static List<Entry> BuildEntries()
    {
        var entries = new List<Entry>();
        void Add(string view, string name, string path, Func<EntityWorld, object> build, Func<object, object?> call) =>
            entries.Add(new Entry(view, name, path, build, call));

        Add("Match", "SportId", SummaryPath, MatchOf, m => ((IMatch)m).SportId);
        Add("Match", "LiveOddsAvailability", SummaryPath, MatchOf, m => ((IMatch)m).LiveOddsAvailability);
        Add("Match", "Competitors", SummaryPath, MatchOf, m => ((IMatch)m).Competitors);
        Add("Match", "HomeCompetitor", SummaryPath, MatchOf, m => ((IMatch)m).HomeCompetitor);
        Add("Match", "AwayCompetitor", SummaryPath, MatchOf, m => ((IMatch)m).AwayCompetitor);
        Add("Match", "Tournament", SummaryPath, MatchOf, m => ((IMatch)m).Tournament);
        Add("Match", "SportFormat", SummaryPath, MatchOf, m => ((IMatch)m).SportFormat);
        Add("Match", "ExtraInfo", SummaryPath, MatchOf, m => ((IMatch)m).ExtraInfo);

        Add("MatchStatus", "PeriodScores", SummaryPath, StatusOf, s => ((IMatchStatus)s).PeriodScores);
        Add("MatchStatus", "MatchStatusId", SummaryPath, StatusOf, s => ((IMatchStatus)s).MatchStatusId);
        Add("MatchStatus", "MatchStatus", SummaryPath, StatusOf, s => ((IMatchStatus)s).MatchStatus);
        Add("MatchStatus", "HomeScore", SummaryPath, StatusOf, s => ((IMatchStatus)s).HomeScore);
        Add("MatchStatus", "AwayScore", SummaryPath, StatusOf, s => ((IMatchStatus)s).AwayScore);
        Add("MatchStatus", "IsScoreboardAvailable", SummaryPath, StatusOf, s => ((IMatchStatus)s).IsScoreboardAvailable);
        Add("MatchStatus", "Scoreboard", SummaryPath, StatusOf, s => ((IMatchStatus)s).Scoreboard);
        Add("MatchStatus", "WinnerId", SummaryPath, StatusOf, s => ((IMatchStatus)s).WinnerId);
        Add("MatchStatus", "Status", SummaryPath, StatusOf, s => ((IMatchStatus)s).Status);
        Add("MatchStatus", "Properties", SummaryPath, StatusOf, s => ((IMatchStatus)s).Properties);
        Add(
            "MatchStatus",
            "GetMatchStatus(CultureInfo)",
            SummaryPath,
            StatusOf,
            s => ((IMatchStatus)s).GetMatchStatus(En));

        Add("Fixture", "StartTime", FixturePath, FixtureOf, f => ((IFixture)f).StartTime);
        Add("Fixture", "ExtraInfo", FixturePath, FixtureOf, f => ((IFixture)f).ExtraInfo);
        Add("Fixture", "TvChannels", FixturePath, FixtureOf, f => ((IFixture)f).TvChannels);

        Add("Tournament", "IconPath", TournamentPath, TournamentOf, t => ((ITournament)t).IconPath);
        Add("Tournament", "GetCompetitors()", TournamentPath, TournamentOf, t => ((ITournament)t).GetCompetitors());
        Add("Tournament", "GetEndDate()", TournamentPath, TournamentOf, t => ((ITournament)t).GetEndDate());
        Add("Tournament", "GetStartDate()", TournamentPath, TournamentOf, t => ((ITournament)t).GetStartDate());
        Add("Tournament", "RiskTier()", TournamentPath, TournamentOf, t => ((ITournament)t).RiskTier());

        AddCompetitor(entries, "Competitor", CompetitorOf);
        AddCompetitor(entries, "TeamCompetitor", TeamCompetitorOf);

        Add("Player", "Names", PlayerPath, PlayerOf, p => ((IPlayer)p).Names);
        Add("Player", "FullNames", PlayerPath, PlayerOf, p => ((IPlayer)p).FullNames);
        Add("Player", "SportIDs", PlayerPath, PlayerOf, p => ((IPlayer)p).SportIDs);
        Add("Player", "Underage", PlayerPath, PlayerOf, p => ((IPlayer)p).Underage);
        Add("Player", "GetName(CultureInfo)", PlayerPath, PlayerOf, p => ((IPlayer)p).GetName(En));
        Add("Player", "GetFullName(CultureInfo)", PlayerPath, PlayerOf, p => ((IPlayer)p).GetFullName(En));
        Add("Player", "GetSportID(CultureInfo)", PlayerPath, PlayerOf, p => ((IPlayer)p).GetSportID(En));

        Add("Sport", "Names", SportsPath, SportOf, s => ((ISport)s).Names);
        Add("Sport", "GetName(CultureInfo)", SportsPath, SportOf, s => ((ISport)s).GetName(En));
        Add("Sport", "Tournaments", SportTournamentsPath, SportOf, s => ((ISport)s).Tournaments);
        Add("Sport", "IconPath", SportsPath, SportOf, s => ((ISport)s).IconPath);

        var day = new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc);
        Add("Provider", "GetActiveTournaments(CultureInfo)", SportsPath, ProviderOf, p => ((ISportDataProvider)p).GetActiveTournaments());
        Add(
            "Provider",
            "GetActiveTournaments(String, CultureInfo)",
            SportTournamentsPath,
            ProviderOf,
            p => ((ISportDataProvider)p).GetActiveTournaments("Counter-Strike 2"));
        Add(
            "Provider",
            "GetAvailableTournaments(URN, CultureInfo)",
            SportTournamentsPath,
            ProviderOf,
            p => ((ISportDataProvider)p).GetAvailableTournaments(SportId, En));
        Add("Provider", "GetMatchesFor(DateTime, CultureInfo)", DayPath, ProviderOf, p => ((ISportDataProvider)p).GetMatchesFor(day));
        Add("Provider", "GetLiveMatches(CultureInfo)", LivePath, ProviderOf, p => ((ISportDataProvider)p).GetLiveMatches());
        Add("Provider", "GetFixtureChanges(CultureInfo)", ChangesPath, ProviderOf, p => ((ISportDataProvider)p).GetFixtureChanges());
        Add(
            "Provider",
            "GetListOfMatches(Int32, Int32, CultureInfo)",
            PagePath,
            ProviderOf,
            p => ((ISportDataProvider)p).GetListOfMatches(0, 10));

        return entries;
    }

    private static void AddCompetitor(List<Entry> entries, string view, Func<EntityWorld, object> build)
    {
        void Add(string name, Func<object, object?> call) =>
            entries.Add(new Entry(view, name, CompetitorPath, build, call));

        Add("Names", c => ((ICompetitor)c).Names);
        Add("Countries", c => ((ICompetitor)c).Countries);
        Add("Abbreviations", c => ((ICompetitor)c).Abbreviations);
        Add("IsVirtual", c => ((ICompetitor)c).IsVirtual);
        Add("CountryCode", c => ((ICompetitor)c).CountryCode);
        Add("Underage", c => ((ICompetitor)c).Underage);
        Add("IconPath", c => ((ICompetitor)c).IconPath);
        Add("GetName(CultureInfo)", c => ((ICompetitor)c).GetName(En));
        Add("GetCountry(CultureInfo)", c => ((ICompetitor)c).GetCountry(En));
        Add("GetAbbreviation(CultureInfo)", c => ((ICompetitor)c).GetAbbreviation(En));
        Add("GetSports()", c => ((ICompetitor)c).GetSports());
        Add("GetPlayers()", c => ((ICompetitor)c).GetPlayers());
    }

    private static Entities EntitiesOf(EntityWorld world) => world.Entities(ExceptionHandlingStrategy.THROW);

    private static object MatchOf(EntityWorld world) => EntitiesOf(world).Match(MatchId, [En]);

    private static object StatusOf(EntityWorld world) => EntitiesOf(world).Match(MatchId, [En]).Status;

    private static object FixtureOf(EntityWorld world) => EntitiesOf(world).Match(MatchId, [En]).Fixture;

    private static object TournamentOf(EntityWorld world) => EntitiesOf(world).Tournament(TournamentId, null, [En]);

    private static object CompetitorOf(EntityWorld world) => EntitiesOf(world).Competitor(CompetitorId, [En]);

    private static object TeamCompetitorOf(EntityWorld world) =>
        new TeamCompetitorView(EntitiesOf(world), CompetitorId, "home", [En]);

    private static object PlayerOf(EntityWorld world) => EntitiesOf(world).Player(PlayerId, [En]);

    private static object SportOf(EntityWorld world) => EntitiesOf(world).Sport(SportId, [En]);

    private static object ProviderOf(EntityWorld world) => world.Provider(ExceptionHandlingStrategy.THROW);

    private static Entry EntryOf(string name) =>
        Entries.First(entry => string.Equals(entry.Key, name, StringComparison.Ordinal));

    private static IEnumerable<string> SynchronousMembers(Type contract)
    {
        foreach (Type type in new[] { contract }.Concat(contract.GetInterfaces()))
        {
            foreach (PropertyInfo property in type.GetProperties(
                         BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (!IsAsync(property.PropertyType))
                    yield return property.Name;
            }

            foreach (MethodInfo method in type.GetMethods(
                         BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.IsSpecialName || IsAsync(method.ReturnType))
                    continue;
                yield return method.Name + "(" + string.Join(
                    ", ",
                    method.GetParameters().Select(parameter => parameter.ParameterType.Name)) + ")";
            }
        }
    }

    private static bool IsAsync(Type type) =>
        typeof(Task).IsAssignableFrom(type)
        || type == typeof(ValueTask)
        || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>));

    private static async Task OnOwnThread(Entry entry, object view)
    {
        var context = new NeverRunsContext();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                entry.Call(view);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
                done.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "cold getter",
        };
        thread.Start();
        await done.Task.OrHang(entry.Key + " on a thread whose synchronization context never runs");
        thread.Join();
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        Assert.Equal(0, context.Posts);
        Assert.Equal(0, context.Sends);
    }

    private static async Task OnExclusiveScheduler(Entry entry, object view)
    {
        var pair = new ConcurrentExclusiveSchedulerPair();
        try
        {
            await Task.Factory.StartNew(
                    () => entry.Call(view),
                    CancellationToken.None,
                    TaskCreationOptions.None,
                    pair.ExclusiveScheduler)
                .OrHang(entry.Key + " on a one-thread task scheduler");
        }
        finally
        {
            pair.Complete();
        }
    }

    private void Clear()
    {
        _world.Matches.Clear();
        _world.Profiles.Clear();
    }

    private int Requests(string path) => _world.Requests("GET", path).Count;

    private sealed record Entry(
        string View,
        string Name,
        string RequestPath,
        Func<EntityWorld, object> Build,
        Func<object, object?> Call)
    {
        internal string Key => View + "." + Name;
    }

    private sealed record NeverLoad(string View, string Name, string Reason)
    {
        internal string Key => View + "." + Name;
    }

    private sealed class NeverRunsContext : SynchronizationContext
    {
        private int _posts;
        private int _sends;

        internal int Posts => Volatile.Read(ref _posts);

        internal int Sends => Volatile.Read(ref _sends);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);

        public override void Send(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _sends);
    }
}
