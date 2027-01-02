using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The sport data provider asked in German: every request and every entity read are German.</summary>
public class SportDataProviderLocaleTest
{
    private static readonly DateTime Day = new(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc);
    private const string LolTournamentsDe = "/v1/sports/de/sports/od:sport:1/tournaments";
    private const string SummaryDe = "/v1/sports/de/sport_events/od:match:198314/summary";
    private const string ScheduleDe = "/v1/sports/de/schedules/2026-08-26/schedule";
    private const string LiveDe = "/v1/sports/de/schedules/live/schedule";
    private const string PreDe = "/v1/sports/de/schedules/pre/schedule";
    private const string ChangesDe = "/v1/sports/de/fixtures/changes";
    private const string TournamentInfoDe = "/v1/sports/de/tournaments/od:tournament:1042/info";
    private const string CompetitorHomeDe = "/v1/sports/de/competitors/od:competitor:47214/profile";
    private const string CompetitorAwayDe = "/v1/sports/de/competitors/od:competitor:47215/profile";

    public static TheoryData<string, bool> Calls => new()
    {
        { "GetActiveTournaments", false },
        { "GetActiveTournaments", true },
        { "GetActiveTournamentsByName", false },
        { "GetActiveTournamentsByName", true },
        { "GetAvailableTournaments", false },
        { "GetAvailableTournaments", true },
        { "GetMatchesFor", false },
        { "GetMatchesFor", true },
        { "GetLiveMatches", false },
        { "GetLiveMatches", true },
        { "GetListOfMatches", false },
        { "GetListOfMatches", true },
        { "GetFixtureChanges", false },
        { "GetFixtureChanges", true },
    };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task EveryCallInGermanAsksOnlyTheGermanApiAndReadsTheEntityInGerman(string call, bool asynchronous)
    {
        await using var world = await EntityWorld.WarmAsync();
        InGerman(world);
        ISportDataProvider sync = world.Provider(ExceptionHandlingStrategy.THROW);
        IAsyncSportDataProvider async = (IAsyncSportDataProvider)sync;
        var token = TestContext.Current.CancellationToken;
        string[] expected;
        switch (call)
        {
            case "GetActiveTournaments":
                {
                    IEnumerable<ITournament> list = asynchronous
                        ? await async.GetActiveTournamentsAsync(De, token)
                        : sync.GetActiveTournaments(De);
                    var tournaments = list.ToList();
                    Assert.NotEmpty(tournaments);
                    // the German info has risk tier 2
                    Assert.Equal(2, tournaments[0].RiskTier());
                    expected = [SportsDe, LolTournamentsDe, Cs2TournamentsDe, TournamentInfoDe];
                    break;
                }

            case "GetActiveTournamentsByName":
                {
                    IEnumerable<ITournament> list = asynchronous
                        ? await async.GetActiveTournamentsAsync("Counter-Strike 2", De, token)
                        : sync.GetActiveTournaments("Counter-Strike 2", De);
                    var tournaments = list.ToList();
                    Assert.NotEmpty(tournaments);
                    Assert.Equal(2, tournaments[0].RiskTier());
                    expected = [SportsDe, Cs2TournamentsDe, TournamentInfoDe];
                    break;
                }

            case "GetAvailableTournaments":
                {
                    IEnumerable<ITournament>? list = asynchronous
                        ? await async.GetAvailableTournamentsAsync(Lol, De, token)
                        : sync.GetAvailableTournaments(Lol, De);
                    var tournaments = list!.ToList();
                    Assert.NotEmpty(tournaments);
                    Assert.Equal(2, tournaments[0].RiskTier());
                    expected = [LolTournamentsDe, TournamentInfoDe];
                    break;
                }

            case "GetMatchesFor":
                {
                    IEnumerable<IMatch>? list = asynchronous
                        ? await async.GetMatchesForAsync(Day, De, token)
                        : sync.GetMatchesFor(Day, De);
                    var matches = list!.ToList();
                    Assert.NotEmpty(matches);
                    // the schedule fills the match's name in German, before any summary is read
                    Assert.Equal(
                        "Spielplan Alpha gegen Beta",
                        world.Matches.CachedMatch(new URN("od:match:198314"))!.Get(MatchFields.Name, De));
                    Assert.Empty(world.Requests("GET", SummaryDe));
                    // the German summary's extra info
                    Assert.Equal(SportFormat.Race, matches[0].SportFormat);
                    Assert.Equal("Mannschaft Alpha gegen Beta", await matches[0].GetNameAsync(De));
                    await world.SideLoadsEndAsync();
                    expected = [ScheduleDe, SummaryDe, CompetitorHomeDe, CompetitorAwayDe];
                    break;
                }

            case "GetLiveMatches":
                {
                    IEnumerable<IMatch>? list = asynchronous
                        ? await async.GetLiveMatchesAsync(De, token)
                        : sync.GetLiveMatches(De);
                    var matches = list!.ToList();
                    Assert.NotEmpty(matches);
                    // the schedule fills the match's name in German, before any summary is read
                    Assert.Equal(
                        "Spielplan Alpha gegen Beta",
                        world.Matches.CachedMatch(new URN("od:match:198314"))!.Get(MatchFields.Name, De));
                    Assert.Empty(world.Requests("GET", SummaryDe));
                    Assert.Equal(SportFormat.Race, matches[0].SportFormat);
                    Assert.Equal("Mannschaft Alpha gegen Beta", await matches[0].GetNameAsync(De));
                    await world.SideLoadsEndAsync();
                    expected = [LiveDe, SummaryDe, CompetitorHomeDe, CompetitorAwayDe];
                    break;
                }

            case "GetListOfMatches":
                {
                    IEnumerable<IMatch>? list = asynchronous
                        ? await async.GetListOfMatchesAsync(0, 10, De, token)
                        : sync.GetListOfMatches(0, 10, De);
                    var matches = list!.ToList();
                    Assert.NotEmpty(matches);
                    // the schedule fills the match's name in German, before any summary is read
                    Assert.Equal(
                        "Spielplan Alpha gegen Beta",
                        world.Matches.CachedMatch(new URN("od:match:198314"))!.Get(MatchFields.Name, De));
                    Assert.Empty(world.Requests("GET", SummaryDe));
                    Assert.Equal(SportFormat.Race, matches[0].SportFormat);
                    Assert.Equal("Mannschaft Alpha gegen Beta", await matches[0].GetNameAsync(De));
                    await world.SideLoadsEndAsync();
                    expected = [PreDe, SummaryDe, CompetitorHomeDe, CompetitorAwayDe];
                    break;
                }

            case "GetFixtureChanges":
                {
                    IEnumerable<IFixtureChange>? changes = asynchronous
                        ? await async.GetFixtureChangesAsync(De, token)
                        : sync.GetFixtureChanges(De);
                    Assert.NotEmpty(changes!);
                    expected = [ChangesDe];
                    break;
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(call), call, "unknown call");
        }

        Assert.All(
            world.Requests(),
            request => Assert.StartsWith("/v1/sports/de/", request.Path, StringComparison.Ordinal));
        Assert.Equal(
            expected.OrderBy(path => path, StringComparer.Ordinal),
            world.Requests().Select(request => request.Path).OrderBy(path => path, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(
        "GetAvailableTournaments",
        "tournaments of sport od:sport:1 de not read, null returned as the exception handling strategy is CATCH")]
    [InlineData(
        "GetMatchesFor",
        "matches for 2026-08-26 de not read, null returned as the exception handling strategy is CATCH")]
    [InlineData(
        "GetLiveMatches",
        "live matches de not read, null returned as the exception handling strategy is CATCH")]
    [InlineData(
        "GetListOfMatches",
        "list of matches de not read, null returned as the exception handling strategy is CATCH")]
    [InlineData(
        "GetFixtureChanges",
        "fixture changes de not read, null returned as the exception handling strategy is CATCH")]
    public async Task AListThatCannotBeLoadedInGermanIsNullAndLoggedAtDebug(string call, string expected)
    {
        using var loggers = new RecordingLoggerFactory();
        await using var world = await EntityWorld.StartAsync(loggers: loggers);
        ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.CATCH);
        switch (call)
        {
            case "GetAvailableTournaments":
                world.Api.Respond(LolTournamentsDe, 404, Fixtures.Read("rest/error/not_found.xml"));
                Assert.Null(provider.GetAvailableTournaments(Lol, De));
                break;
            case "GetMatchesFor":
                world.Api.Respond(ScheduleDe, 404, Fixtures.Read("rest/error/not_found.xml"));
                Assert.Null(provider.GetMatchesFor(Day, De));
                break;
            case "GetLiveMatches":
                world.Api.Respond(LiveDe, 404, Fixtures.Read("rest/error/not_found.xml"));
                Assert.Null(provider.GetLiveMatches(De));
                break;
            case "GetListOfMatches":
                world.Api.Respond(PreDe, 404, Fixtures.Read("rest/error/not_found.xml"));
                Assert.Null(provider.GetListOfMatches(0, 10, De));
                break;
            case "GetFixtureChanges":
                world.Api.Respond(ChangesDe, 404, Fixtures.Read("rest/error/not_found.xml"));
                Assert.Null(provider.GetFixtureChanges(De));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(call), call, "unknown call");
        }

        RecordedLine line = Assert.Single(loggers.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal(expected, line.Text);
    }

    /// <summary>The German answers; the sport keeps its name "Counter-Strike 2", the info and the summary differ.</summary>
    private static void InGerman(EntityWorld world)
    {
        world.Api.Respond(SportsDe, 200, Fixtures.Read("rest/sports/sports.xml"));
        string tournaments = Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml");
        world.Api.Respond(LolTournamentsDe, 200, tournaments);
        world.Api.Respond(Cs2TournamentsDe, 200, tournaments);
        string info = Fixtures.Read("rest/tournament_info/tournament_info.xml")
            .Replace("risk_tier=\"1\"", "risk_tier=\"2\"", StringComparison.Ordinal);
        world.Api.Respond(TournamentInfoDe, 200, info);
        world.Api.Respond(
            "/v1/sports/de/tournaments/od:tournament:1043/info",
            200,
            info.Replace("od:tournament:1042", "od:tournament:1043", StringComparison.Ordinal));
        string summary = Fixtures.Read("rest/match_summary/match_summary.xml")
            .Replace("Team Alpha vs Team Beta", "Mannschaft Alpha gegen Beta", StringComparison.Ordinal)
            .Replace(
                "</competitors>",
                "</competitors><extra_info><info key=\"sport_format\" value=\"race\"/></extra_info>",
                StringComparison.Ordinal);
        world.Api.Respond(SummaryDe, 200, summary);
        string schedule = Fixtures.Read("rest/schedule/schedule.xml")
            .Replace("Team Alpha vs Team Beta", "Spielplan Alpha gegen Beta", StringComparison.Ordinal);
        world.Api.Respond(ScheduleDe, 200, schedule);
        world.Api.Respond(LiveDe, 200, schedule);
        world.Api.Respond(PreDe, 200, schedule);
        world.Api.Respond(ChangesDe, 200, Fixtures.Read("rest/fixture_changes/fixture_changes.xml"));
        world.Api.Respond(CompetitorHomeDe, 200, German(Profile));
        world.Api.Respond(CompetitorAwayDe, 200, German(Profile));
    }
}
