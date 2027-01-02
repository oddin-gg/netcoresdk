using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Descriptions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;
using FeedStatus = Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>A match, its status and its fixture as the client reads them, over the caches and the fake API.</summary>
public class MatchViewTest
{
    private static readonly URN Match = new("od:match:198314");
    private static readonly URN Home = new("od:competitor:47214");
    private static readonly URN Away = new("od:competitor:47215");
    private const string SummaryEn = "/v1/sports/en/sport_events/od:match:198314/summary";
    private const string SummaryDe = "/v1/sports/de/sport_events/od:match:198314/summary";
    private const string FixtureEn = "/v1/sports/en/sport_events/od:match:198314/fixture";
    private const string HomeEn = "/v1/sports/en/competitors/od:competitor:47214/profile";
    private const string AwayEn = "/v1/sports/en/competitors/od:competitor:47215/profile";
    private const string StatusesEn = "/v1/descriptions/en/match_status";
    private const string StatusesDe = "/v1/descriptions/de/match_status";
    private const string TournamentEn = "/v1/sports/en/tournaments/od:tournament:1042/info";
    private const string StatusesEnded =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\">"
        + "<match_status id=\"1\" description=\"Ended\"/></match_status_descriptions>";
    private const string StatusesEndedDe =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\">"
        + "<match_status id=\"1\" description=\"Beendet\"/></match_status_descriptions>";
    private static readonly string Summary = Fixtures.Read("rest/match_summary/match_summary.xml");
    private static readonly string Fixture = Fixtures.Read("rest/fixtures_fixture/fixtures_fixture.xml");
    private static readonly Reply Refused = new(404, Fixtures.Read("rest/error/not_found.xml"));
    private static readonly string[] Qualifiers = ["away", "home"];
    private static readonly int[] PeriodNumbers = [1, 2, 3, 4, 5];

    private const string SummaryWithoutStatus =
        "<match_summary generated_at=\"2026-08-26T12:00:00\">"
        + "<sport_event id=\"od:match:198314\" name=\"Team Alpha vs Team Beta\""
        + " scheduled=\"2026-08-26T18:00:00\" status=\"not_started\">"
        + "<tournament id=\"od:tournament:1042\" name=\"Test Tournament\" abbreviation=\"TT\" risk_tier=\"1\">"
        + "<sport id=\"od:sport:23\" name=\"PenaltyArena\" abbreviation=\"PA\"/></tournament>"
        + "<competitors>"
        + "<competitor id=\"od:competitor:47214\" name=\"Team Alpha\" abbreviation=\"TA\" underage=\"-1\" qualifier=\"home\"/>"
        + "<competitor id=\"od:competitor:47215\" name=\"Team Beta\" abbreviation=\"TB\" underage=\"-1\" qualifier=\"away\"/>"
        + "</competitors></sport_event></match_summary>";

    [Fact]
    public async Task AMatchReadsItsSummary()
    {
        await using var world = await EntityWorld.StartAsync();
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        Assert.Empty(world.Requests()); // built, not loaded
        Assert.Equal(Match, match.Id);
#pragma warning disable CS0618 // The reference id is read, to show it loads nothing.
        Assert.Null(match.RefId);
#pragma warning restore CS0618
        Assert.Empty(world.Requests()); // a reference id loads nothing

        Assert.Equal("Team Alpha vs Team Beta", await match.GetNameAsync(En));
        Assert.Equal(new URN("od:sport:23"), match.SportId);
        Assert.Equal(Utc(2026, 8, 26, 18, 0, 0), await match.GetScheduledTimeAsync());
        Assert.Null(await match.GetScheduledEndTimeAsync());
        Assert.Equal(
            LiveOddsAvailability.AVAILABLE,
            match.LiveOddsAvailability); // no liveodds: available, as 0.0.x read it
        Assert.Null(match.ExtraInfo);
        Assert.Equal(SportFormat.Classic, match.SportFormat); // none named: classic
        Assert.Equal(new URN("od:tournament:1042"), match.Tournament!.Id);
        Assert.Single(world.Requests("GET", SummaryEn)); // one summary for all of it
    }

    [Fact]
    public async Task AMatchsOwnScheduledEndIsReadAsUtcAndNotTheTournaments()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            SummaryEn,
            200,
            Summary.Replace(
                "scheduled=\"2026-08-26T18:00:00\" status=\"closed\"",
                "scheduled=\"2026-08-26T18:00:00\" scheduled_end=\"2026-08-26T19:30:00\" status=\"closed\"",
                StringComparison.Ordinal));
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        DateTime? sync = await ((ISportEvent)match).GetScheduledEndTimeAsync();
        Assert.Equal(Utc(2026, 8, 26, 19, 30, 0), sync);
        Assert.Equal(DateTimeKind.Utc, sync!.Value.Kind);
        DateTime? asyncEnd = await ((IAsyncMatch)match).GetScheduledEndTimeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(Utc(2026, 8, 26, 19, 30, 0), asyncEnd);
        Assert.Equal(DateTimeKind.Utc, asyncEnd!.Value.Kind);
    }

    [Fact]
    public async Task AMatchsSharedReadTakesTheCacheEntryOfNowWhenItHasTheSameGeneration()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(
            SummaryDe,
            new Reply(
                200,
                Summary.Replace(
                    "scheduled=\"2026-08-26T18:00:00\"",
                    "scheduled=\"2026-08-27T18:00:00\"",
                    StringComparison.Ordinal))
                .After(release.Task));
        var match = world.Entities(ExceptionHandlingStrategy.THROW, fanOutLimit: 1).Match(Match, [En, De]);
        var scheduled = ((IAsyncMatch)match).GetScheduledTimeAsync(TestContext.Current.CancellationToken);
        await world.Api.AwaitRequestAsync("GET", SummaryDe);
        Entry english = await world.Matches.MatchAsync(
            Match,
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(Utc(2026, 8, 26, 18, 0, 0), english.Get(MatchFields.Scheduled, null)); // the English load finished first
        release.TrySetResult();
        Assert.Equal(Utc(2026, 8, 27, 18, 0, 0), await scheduled.OrHang("the scheduled time"));
    }

    [Fact]
    public async Task AMatchNamedWithItsSportReadsItWithoutLoading()
    {
        await using var world = await EntityWorld.StartAsync();
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, new URN("od:sport:1"), [En]);
        Assert.Equal(new URN("od:sport:1"), match.SportId);
        Assert.Empty(world.Requests());
        Assert.Equal(
            new URN("od:sport:1"),
            await match.Tournament!.GetSportIdAsync()); // the tournament has the match's sport
    }

    [Fact]
    public async Task ATournamentOfAMatchBuiltWithoutASportHasTheSummarysSport()
    {
        await using var world = await EntityWorld.StartAsync();
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        ITournament tournament = match.Tournament!;
        Assert.Equal(new URN("od:sport:23"), await tournament.GetSportIdAsync());
        Assert.Empty(world.Requests("GET", TournamentEn)); // the tournament's info is not loaded for it
    }

    [Fact]
    public async Task LiveOddsTheSummarySaysAreNotAvailableAreNot()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            SummaryEn,
            200,
            Summary.Replace(
                "status=\"closed\">",
                "status=\"closed\" liveodds=\"not_available\">",
                StringComparison.Ordinal));
        Assert.Equal(
            LiveOddsAvailability.NOT_AVAILABLE,
            world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).LiveOddsAvailability);
    }

    [Fact]
    public async Task HomeAndAwayComeFromTheQualifiersNotThePositions()
    {
        await using var world = await EntityWorld.WithSideLoadsAsync(1, 1);
        HoldSideLoads(world);
        world.Api.Respond(SummaryEn, 200, Swapped(Summary));
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        ITeamCompetitor? home = match.HomeCompetitor;
        ITeamCompetitor? away = match.AwayCompetitor;
        Assert.NotNull(home);
        Assert.NotNull(away);
        Assert.Equal(Home, home.Id);
        Assert.Equal("home", home.Qualifier);
        Assert.Equal(Away, away.Id);
        Assert.Equal("away", away.Qualifier);
        Assert.Empty(world.Requests("GET", HomeEn)); // a side loads nothing until read
    }

    [Fact]
    public async Task AnEsportsMatchHasAnUnknownFormatAndStillItsHomeAndAway()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(SummaryEn, 200, WithExtraInfo(Summary, "esports"));
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        Assert.Equal(SportFormat.Unknown, match.SportFormat);
        IDictionary<string, string>? info = match.ExtraInfo;
        Assert.NotNull(info);
        Assert.Equal("esports", info["sport_format"]);
        ITeamCompetitor? home = match.HomeCompetitor;
        ITeamCompetitor? away = match.AwayCompetitor;
        Assert.NotNull(home);
        Assert.NotNull(away);
        Assert.Equal(Home, home.Id);
        Assert.Equal(Away, away.Id);
    }

    [Fact]
    public async Task ARaceOrAMatchWithoutBothQualifiersHasNoHomeOrAway()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(SummaryEn, 200, WithExtraInfo(Summary, "race"));
        var race = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        Assert.Equal(SportFormat.Race, race.SportFormat);
        Assert.Null(race.HomeCompetitor); // not a failure: a race has none
        Assert.Null(race.AwayCompetitor);

        world.Matches.Clear(Match);
        world.Api.Respond(
            SummaryEn,
            200,
            Summary.Replace(" qualifier=\"away\"", string.Empty, StringComparison.Ordinal));
        var unqualified = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        Assert.Null(unqualified.HomeCompetitor); // no away: no guess
        Assert.Null(unqualified.AwayCompetitor);
    }

    [Fact]
    public async Task AMatchOfThreeCompetitorsHasNoHomeOrAway()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            SummaryEn,
            200,
            Summary.Replace(
                "</competitors>",
                "<competitor id=\"od:competitor:47216\" name=\"Team Gamma\" abbreviation=\"TG\" underage=\"-1\"/>"
                + "</competitors>",
                StringComparison.Ordinal));
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        Assert.Equal(3, match.Competitors.Count());
        Assert.Null(match.HomeCompetitor);
        Assert.Null(match.AwayCompetitor);
    }

    [Fact]
    public async Task TheCompetitorsAreListedAtOnceAndTheirProfilesLoadSideBySideInTheBackground()
    {
        await using var world = await EntityWorld.WarmAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            world.Api.Respond(SummaryEn, 200, Swapped(Summary));
            string profile = Fixtures.Read("rest/competitor/competitor_profile.xml");
            world.Api.Respond(HomeEn, new Reply(200, profile).After(release.Task));
            world.Api.Respond(
                AwayEn,
                new Reply(200, profile.Replace("Team Alpha", "Team Beta", StringComparison.Ordinal)).After(release.Task));

            var competitors = Assert.IsType<List<ITeamCompetitor>>(
                await Task.Run(
                    () => world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Competitors)
                    .OrHang("the competitors"));
            Assert.Equal(
                new[] { Away, Home },
                competitors.Select(competitor => competitor.Id)); // the summary's order
            Assert.Equal(Qualifiers, competitors.Select(competitor => competitor.Qualifier));
            await world.Api.AwaitRequestAsync("GET", HomeEn).OrHang("the home profile");
            await world.Api.AwaitRequestAsync("GET", AwayEn).OrHang("the away profile");
            Assert.Equal(2, world.Api.MostInFlight); // both at once
            release.TrySetResult();
            Assert.Equal("Team Beta", competitors[0].GetName(En));
            Assert.Single(world.Requests("GET", AwayEn)); // the read joined the load under way
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ACompetitorWhoseProfileCannotLoadIsStillListedAndFailsOnItsOwn()
    {
        await using (var world = await EntityWorld.WarmAsync())
        {
            world.Api.Respond(AwayEn, Refused);
            var competitors = Assert.IsType<List<ITeamCompetitor>>(
                world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Competitors);
            Assert.Equal(
                new[] { Home, Away },
                competitors.Select(competitor => competitor.Id)); // the summary's ids, as 0.0.x listed them
            await world.Api.AwaitRequestAsync("GET", AwayEn).OrHang("the away profile");
            Assert.Equal("Team Alpha", competitors[0].GetName(En));
            var thrown = Assert.Throws<ItemNotFoundException>(() => competitors[1].GetName(En));
            Assert.IsType<CommunicationException>(thrown.InnerException);
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(AwayEn, Refused);
            var match = world.Entities(ExceptionHandlingStrategy.CATCH).Match(Match, [En]);
            var competitors = Assert.IsType<List<ITeamCompetitor>>(match.Competitors);
            Assert.Equal(new[] { Home, Away }, competitors.Select(competitor => competitor.Id));
            Assert.Null(competitors[1].GetName(En));
        }
    }

    [Fact]
    public async Task AMatchListsItsCompetitorsWithoutWaitingForProfilesThatHang()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string profile = Fixtures.Read("rest/competitor/competitor_profile.xml");
            world.Api.Respond(HomeEn, new Reply(200, profile).After(release.Task));
            world.Api.Respond(AwayEn, new Reply(200, profile).After(release.Task));
            var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
            await match.GetNameAsync(En);
            var competitors = Assert.IsType<List<ITeamCompetitor>>(
                await Task.Run(() => match.Competitors).OrHang("the competitors"));
            Assert.Equal(2, competitors.Count);
            Assert.False(release.Task.IsCompleted); // returned without waiting for a profile
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AnIdFromTheWireIsQuotedInTheTextOfAMatchStatusThatIsNotFound()
    {
        await using var world = await EntityWorld.StartAsync();
        var id = new URN("od:ma\ntch:198314");
        world.Api.RespondWith(_ => new Reply(200, "<match_summary generated_at=\"2026-08-26T12:00:00\"/>"));
        var status = world.Entities(ExceptionHandlingStrategy.THROW).Match(id, [En]).Status;
        var thrown = Assert.Throws<ItemNotFoundException>(() => { _ = status.HomeScore; });
        Assert.Equal("status of match od:ma?tch:198314 not found", thrown.Message);
        Assert.Equal("status of match " + id, thrown.Id); // as the feed sent it
    }

    [Fact]
    public async Task TheExtraInfoIsANewMapTheCallerCanChange()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            SummaryEn,
            200,
            Summary.Replace(
                "</competitors>",
                "</competitors><extra_info><info key=\"sport_format\" value=\"classic\"/></extra_info>",
                StringComparison.Ordinal));
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        var info = Assert.IsType<Dictionary<string, string>>(match.ExtraInfo);
        Assert.Equal(new KeyValuePair<string, string>("sport_format", "classic"), Assert.Single(info));
        info["added"] = "by the client";
        info.Remove("sport_format");
        Assert.Equal(
            new KeyValuePair<string, string>("sport_format", "classic"),
            Assert.Single(match.ExtraInfo!)); // its own copy
    }

    [Fact]
    public async Task TheCompetitorsAreANewListTheCallerCanChange()
    {
        await using var world = await EntityWorld.StartAsync();
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
        var competitors = Assert.IsType<List<ITeamCompetitor>>(match.Competitors);
        competitors.Sort((left, right) => string.CompareOrdinal(right.Id.ToString(), left.Id.ToString()));
        competitors.Add(competitors[0]);
        Assert.Equal(new[] { Away, Home, Away }, competitors.Select(competitor => competitor.Id));
        Assert.Equal(new[] { Home, Away }, match.Competitors.Select(competitor => competitor.Id));
        var channels = Assert.IsType<List<ITvChannel>>(match.Fixture.TvChannels);
        channels.Clear();
        Assert.Single(match.Fixture.TvChannels!);
        var fixtureInfo = Assert.IsAssignableFrom<IDictionary<string, string>>(match.Fixture.ExtraInfo);
        fixtureInfo["added"] = "by the client";
        Assert.False(match.Fixture.ExtraInfo.ContainsKey("added"));
        var periods = Assert.IsType<List<IPeriodScore>>(match.Status.PeriodScores);
        periods.Clear();
        Assert.Equal(5, match.Status.PeriodScores!.Count()); // its own copy
    }

    [Fact]
    public async Task AMatchOfTwoLocalesLoadsThemSideBySideAndFailsAsAWhole()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                world.Api.Respond(SummaryEn, new Reply(200, Summary).After(release.Task));
                world.Api.Respond(
                    SummaryDe,
                    new Reply(
                        200,
                        Summary.Replace("Team Alpha vs Team Beta", "Alpha gegen Beta", StringComparison.Ordinal))
                        .After(release.Task));
                var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En, De]);
                var scheduled = match.GetScheduledTimeAsync();
                await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the English summary");
                await world.Api.AwaitRequestAsync("GET", SummaryDe).OrHang("the German summary");
                Assert.Equal(2, world.Api.MostInFlight); // both locales at once
                release.TrySetResult();
                Assert.NotNull(await scheduled.OrHang("the scheduled time"));
                Assert.Equal("Alpha gegen Beta", await match.GetNameAsync(De));
                Assert.Single(world.Requests("GET", SummaryDe));
            }
            finally
            {
                release.TrySetResult();
            }
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                world.Api.Respond(SummaryEn, new Reply(200, Summary).After(release.Task));
                world.Api.Respond(SummaryDe, Refused);
                var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En, De]);
                var scheduled = match.GetScheduledTimeAsync();
                await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the English summary");
                await world.Api.AwaitRequestAsync("GET", SummaryDe).OrHang("the German summary");
                var thrown = await Assert.ThrowsAsync<ItemNotFoundException>(
                    () => scheduled.OrHang("the scheduled time"));
                Assert.IsType<CommunicationException>(thrown.InnerException);
                Assert.False(release.Task.IsCompleted); // the English answer is still held
                release.TrySetResult();
                Assert.NotNull(await match.GetNameAsync(En)); // another reader of English loads it once
                Assert.Single(world.Requests("GET", SummaryEn));
            }
            finally
            {
                release.TrySetResult();
            }
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(SummaryDe, Refused);
            var competitors = world.Entities(ExceptionHandlingStrategy.CATCH).Match(Match, [En, De]).Competitors;
            Assert.NotNull(competitors);
            Assert.Empty(competitors); // none, as 0.0.x had them
        }
    }

    [Fact]
    public async Task AMatchTheApiDoesNotDescribeIsNotFound()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(SummaryEn, 200, "<match_summary generated_at=\"2026-08-26T12:00:00\"/>");
            var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
            var thrown = await Assert.ThrowsAsync<ItemNotFoundException>(() => match.GetNameAsync(En));
            Assert.Contains(Match.ToString(), thrown.Message, StringComparison.Ordinal);
            var status = match.Status;
            var homeScore = Assert.Throws<ItemNotFoundException>(() => { _ = status.HomeScore; });
            Assert.Contains(Match.ToString(), homeScore.Message, StringComparison.Ordinal); // its status is not found either
            Assert.Throws<ItemNotFoundException>(() => { _ = status.Status; });
            Assert.Throws<ItemNotFoundException>(() => { _ = status.WinnerId; });
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(SummaryEn, 200, "<match_summary generated_at=\"2026-08-26T12:00:00\"/>");
            var match = world.Entities(ExceptionHandlingStrategy.CATCH).Match(Match, [En]);
            Assert.Null(await match.GetNameAsync(En));
            Assert.Null(match.Status.HomeScore); // null, not 0: there is no such match
        }
    }

    [Fact]
    public async Task TheStatusReadsTheSummaryUntilTheFeedWritesIt()
    {
        await using var world = await EntityWorld.StartAsync();
        var status = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En, De]).Status;
        Assert.Empty(world.Requests()); // built, not loaded
        Assert.Equal(EventStatus.Finished, status.Status);
        Assert.Equal(3.0, status.HomeScore);
        Assert.Equal(2.0, status.AwayScore);
        Assert.Equal(
            PeriodNumbers,
            status.PeriodScores!.Select(period => period.PeriodNumber));
        Assert.Equal(1, status.MatchStatusId);
        Assert.True(status.IsScoreboardAvailable);
        Assert.Null(status.Scoreboard);
        Assert.Equal(Home, status.WinnerId);
        Assert.Empty(status.Properties);
        Assert.Equal("Beendet", status.MatchStatus!.GetDescription(De)); // described in every locale of the match
        Assert.Equal("Ended", status.GetMatchStatus(En)!.Description);
        Assert.Single(world.Requests("GET", SummaryEn));

        var live = new FeedStatus
        {
            status = (int)EventStatus.Live,
            statusSpecified = true,
            home_score = 4.0,
            home_scoreSpecified = true,
        };
        world.Matches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, live);
        Assert.Equal(EventStatus.Live, status.Status); // read anew: the feed's
        Assert.Equal(4.0, status.HomeScore);
        Assert.Equal(2.0, status.AwayScore); // left out: kept
        Assert.Equal(Home, status.WinnerId); // the summary's: the message has none
    }

    [Fact]
    public async Task AScoreboardFromTheFeedIsReadThroughTheStatus()
    {
        await using var world = await EntityWorld.StartAsync();
        var status = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Status;
        Assert.Null(status.Scoreboard); // the summary has none

        var live = new FeedStatus
        {
            status = (int)EventStatus.Live,
            statusSpecified = true,
            scoreboard = new Oddin.OddsFeedSdk.AMQP.Messages.scoreboard
            {
                home_goals = 2,
                home_goalsSpecified = true,
                away_goals = 1,
                away_goalsSpecified = true,
                current_round = 3,
                current_roundSpecified = true,
            },
        };
        world.Matches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, live);

        IScoreboard? scoreboard = status.Scoreboard;
        Assert.NotNull(scoreboard);
        Assert.Equal(2, scoreboard.HomeGoals);
        Assert.Equal(1, scoreboard.AwayGoals);
        Assert.Equal(3, scoreboard.CurrentRound);
        var async = Assert.IsAssignableFrom<IAsyncMatchStatus>(status);
        IScoreboard? again = await async.GetScoreboardAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(again);
        Assert.Equal(2, again.HomeGoals);
        Assert.Equal(1, again.AwayGoals);
        Assert.Equal(3, again.CurrentRound);
    }

    [Fact]
    public async Task ASettlementRightAfterTheClosingOddsChangeReadsTheFeedsWinner()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            SummaryEn,
            200,
            Summary.Replace(" winner_id=\"od:competitor:47214\"", string.Empty, StringComparison.Ordinal));
        var status = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Status;
        Assert.Null(status.WinnerId); // loaded before the match ended

        var closing = new FeedStatus
        {
            status = (int)EventStatus.Finished,
            statusSpecified = true,
            winner_id = Away.ToString(),
        };
        world.Matches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, closing);
        // a settlement carries no status: its callback reads what the odds change wrote
        var settled = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Status;
        Assert.Equal(Away, settled.WinnerId);
        Assert.Equal(EventStatus.Finished, settled.Status);
        Assert.Single(world.Requests("GET", SummaryEn)); // the summary is not asked again for it
    }

    [Fact]
    public async Task AStatusNeverSentReadsAs0xDid()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(SummaryEn, 200, SummaryWithoutStatus);
        var status = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Status;
        Assert.Equal(EventStatus.Unknown, status.Status);
        Assert.Equal(0.0, status.HomeScore);
        Assert.Equal(0.0, status.AwayScore);
        Assert.NotNull(status.PeriodScores);
        Assert.Empty(status.PeriodScores);
        Assert.Null(status.MatchStatusId);
        Assert.False(status.IsScoreboardAvailable);
        Assert.Null(status.Scoreboard);
        Assert.Null(status.WinnerId);
        Assert.Empty(status.Properties);
        Assert.NotSame(status.Properties, status.Properties); // a new map per call
        Assert.Null(status.MatchStatus);
        Assert.Null(status.GetMatchStatus(En));
        Assert.Single(world.Requests("GET", SummaryEn));
    }

    [Fact]
    public async Task AStatusThatCouldNotLoadFollowsTheStrategy()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(SummaryEn, Refused);
            var status = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Status;
            var thrown = Assert.Throws<ItemNotFoundException>(() => { _ = status.HomeScore; });
            Assert.IsType<CommunicationException>(thrown.InnerException);
            var statusThrown = Assert.Throws<ItemNotFoundException>(() => { _ = status.Status; });
            Assert.IsType<CommunicationException>(statusThrown.InnerException);
            Assert.Throws<ItemNotFoundException>(() => { _ = status.WinnerId; });
            Assert.Throws<ItemNotFoundException>(() => { _ = status.PeriodScores; });
            Assert.Throws<ItemNotFoundException>(() => { _ = status.Properties; });
            Assert.Throws<ItemNotFoundException>(() => { _ = status.MatchStatus; });
            Assert.Throws<ItemNotFoundException>(() => { _ = status.GetMatchStatus(En); });
            Assert.Throws<ItemNotFoundException>(() => { _ = status.IsScoreboardAvailable; });
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(SummaryEn, Refused);
            var status = world.Entities(ExceptionHandlingStrategy.CATCH).Match(Match, [En]).Status;
            Assert.Equal(EventStatus.Unknown, status.Status);
            Assert.Null(status.HomeScore);
            Assert.Null(status.AwayScore);
            Assert.Null(status.PeriodScores);
            Assert.Null(status.MatchStatusId);
            Assert.False(status.IsScoreboardAvailable);
            Assert.Null(status.Scoreboard);
            Assert.Null(status.WinnerId);
            Assert.Empty(status.Properties);
            Assert.Null(status.MatchStatus);
            Assert.Null(status.GetMatchStatus(En));
        }
    }

    [Fact]
    public async Task AMatchStatusDescriptionAsyncGetterEndsWithTheCallersCancellationWhileTheCatalogIsHeld()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            world.Api.Respond(StatusesEn, new Reply(200, StatusesEnded).After(release.Task));
            var entities = WithRealStatuses(world, ExceptionHandlingStrategy.THROW);
            var status = entities.Match(Match, [En]).Status;
            Assert.Equal(1, status.MatchStatusId); // the live status is loaded
            var async = Assert.IsAssignableFrom<IAsyncMatchStatus>(status);
            using var cancellation = new CancellationTokenSource();
            var describing = async.GetMatchStatusAsync(En, cancellation.Token);
            await world.Api.AwaitRequestAsync("GET", StatusesEn).OrHang("the catalog's request");
            await cancellation.CancelAsync();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => describing.OrHang("the cancelled description"));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AMatchStatusDescriptionSyncGetterEndsOnceTheHeldCatalogAnswerIsReleased()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            world.Api.Respond(StatusesEn, new Reply(200, StatusesEnded).After(release.Task));
            var entities = WithRealStatuses(world, ExceptionHandlingStrategy.THROW);
            var status = entities.Match(Match, [En]).Status;
            Assert.Equal(1, status.MatchStatusId); // the live status is loaded
            var context = new NeverRunsContext();
            Task<ILocalizedNamedValue?> reading = Task.Run(
                () =>
                {
                    SynchronizationContext? previous = SynchronizationContext.Current;
                    SynchronizationContext.SetSynchronizationContext(context);
                    try
                    {
                        return status.MatchStatus;
                    }
                    finally
                    {
                        SynchronizationContext.SetSynchronizationContext(previous);
                    }
                },
                TestContext.Current.CancellationToken);
            await world.Api.AwaitRequestAsync("GET", StatusesEn).OrHang("the catalog's request");
            Assert.False(reading.IsCompleted);
            release.TrySetResult();
            var described = await reading.OrHang("the description");
            Assert.NotNull(described);
            Assert.Equal("Ended", described.Description);
            Assert.Equal(0, context.Posts);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AMatchStatusDescriptionIsNullWhenTheCatalogAnswers500(ExceptionHandlingStrategy strategy)
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(StatusesEn, 500, string.Empty);
        var entities = WithRealStatuses(world, strategy);
        var status = entities.Match(Match, [En]).Status;
        Assert.Equal(1, status.MatchStatusId); // the live status is loaded
        Task firstRetry = world.Time.WaitForShortTimersAsync(1, TimeSpan.FromSeconds(5), "the first retry's timer");
        Task secondRetry = world.Time.WaitForShortTimersAsync(2, TimeSpan.FromSeconds(5), "the second retry's timer");
        Task<ILocalizedNamedValue?> reading = Task.Run(
            () => status.MatchStatus,
            TestContext.Current.CancellationToken);
        await firstRetry;
        world.Time.Advance(TimeSpan.FromSeconds(2));
        await secondRetry;
        world.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(await reading.OrHang("the description"));
        Assert.Null(await ((IAsyncMatchStatus)status).GetMatchStatusAsync(En, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AMatchStatusIsDescribedInTheAskedLocaleOnly()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(StatusesDe, 200, StatusesEndedDe);
        world.Api.Respond(StatusesEn, 200, StatusesEnded);
        var entities = WithRealStatuses(world, ExceptionHandlingStrategy.THROW);
        var status = entities.Match(Match, [En, De]).Status;
        Assert.Equal(1, status.MatchStatusId); // the live status is loaded
        ILocalizedNamedValue? german = status.GetMatchStatus(De);
        Assert.NotNull(german);
        Assert.Equal("Beendet", german.Description);
        Assert.Equal(new[] { De }, german.Descriptions.Keys);
        var async = Assert.IsAssignableFrom<IAsyncMatchStatus>(status);
        ILocalizedNamedValue? germanAsync =
            await async.GetMatchStatusAsync(De, TestContext.Current.CancellationToken);
        Assert.NotNull(germanAsync);
        Assert.Equal("Beendet", germanAsync.Description);
        Assert.Equal(new[] { De }, germanAsync.Descriptions.Keys);
        Assert.Empty(world.Requests("GET", StatusesEn));
        Assert.Single(world.Requests("GET", StatusesDe));
    }

    [Fact]
    public async Task AMatchAndItsFixtureUnderCatchAfterAFailedLoad()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(SummaryEn, Refused);
        world.Api.Respond(FixtureEn, Refused);
        var match = world.Entities(ExceptionHandlingStrategy.CATCH).Match(Match, [En]);
        Assert.Null(await match.GetNameAsync(En));
        Assert.Null(match.SportId);
        Assert.Null(await match.GetScheduledTimeAsync());
        Assert.Null(await match.GetScheduledEndTimeAsync());
        Assert.Null(match.LiveOddsAvailability);
        Assert.Null(match.SportFormat);
        Assert.Null(match.Tournament);
        Assert.Null(match.HomeCompetitor);
        Assert.Null(match.AwayCompetitor);
        Assert.Null((await match.GetSportAsync())?.Id);
        Assert.Null(match.ExtraInfo);
        Assert.NotNull(match.Competitors);
        Assert.Empty(match.Competitors);
        var fixture = match.Fixture;
        Assert.Null(fixture.StartTime);
        Assert.NotNull(fixture.ExtraInfo);
        Assert.Empty(fixture.ExtraInfo);
        Assert.Null(fixture.TvChannels);
    }

    [Fact]
    public async Task TheCompetitorsAreWarmedInEveryLocaleOfTheMatch()
    {
        // the summary in German is loaded while the side-loads are full, so its own warm-ups are dropped
        await using var world = await EntityWorld.WithSideLoadsAsync(2, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Held(CancellationToken token, TaskCompletionSource? started = null)
        {
            started?.TrySetResult();
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = token.Register(() => ended.TrySetResult());
            await Task.WhenAny(release.Task, ended.Task);
        }

        Assert.True(world.SideLoads.Offer((_, token) => Held(token, running)));
        await running.Task.OrHang("the first held load to start");
        Assert.True(world.SideLoads.Offer((_, token) => Held(token)));
        Assert.True(world.SideLoads.Offer((_, token) => Held(token)));
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(SummaryDe, 200, Summary);
        await world.Matches.MatchAsync(Match, De, cancellation: TestContext.Current.CancellationToken);
        release.TrySetResult();
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(world.SideLoads.OfferWhenIdle((_, _) =>
        {
            idle.TrySetResult();
            return Task.CompletedTask;
        }));
        await idle.Task.OrHang("the held side-loads to end");

        var competitors = Assert.IsType<List<ITeamCompetitor>>(
            world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En, De]).Competitors);
        Assert.Equal(2, competitors.Count);
        await world.Api.AwaitRequestAsync("GET", "/v1/sports/de/competitors/od:competitor:47214/profile")
            .OrHang("the German profile warm-up");
    }

    [Fact]
    public async Task AMatchsAsyncTwinsGiveTheSameValuesAndPassTheirToken()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var token = TestContext.Current.CancellationToken;
            var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En, De]);
            var async = Assert.IsAssignableFrom<IAsyncMatch>(match);
            Assert.Equal(Match, match.Id);
#pragma warning disable CS0618 // The reference id is read, to show it loads nothing.
            Assert.Null(match.RefId);
#pragma warning restore CS0618
            Assert.Equal(await match.GetNameAsync(En), await async.GetNameAsync(En, token));
            Assert.Equal(match.SportId, await async.GetSportIdAsync(token));
            Assert.Equal(await match.GetScheduledTimeAsync(), await async.GetScheduledTimeAsync(token));
            Assert.Equal(await match.GetScheduledEndTimeAsync(), await async.GetScheduledEndTimeAsync(token));
            Assert.Equal(match.LiveOddsAvailability, await async.GetLiveOddsAvailabilityAsync(token));
            Assert.Equal(
                match.Competitors.Select(competitor => competitor.Id),
                (await async.GetCompetitorsAsync(token)).Select(competitor => competitor.Id));
            Assert.Equal(match.HomeCompetitor?.Id, (await async.GetHomeCompetitorAsync(token))?.Id);
            Assert.Equal(match.AwayCompetitor?.Id, (await async.GetAwayCompetitorAsync(token))?.Id);
            Assert.Equal(match.Tournament?.Id, (await async.GetTournamentAsync(token))?.Id);
            Assert.Equal(new URN("od:sport:23"), (await match.GetSportAsync())!.Id);
            Assert.Equal(new URN("od:sport:23"), (await async.GetSportAsync(token))!.Id);
            Assert.Equal(match.SportFormat, await async.GetSportFormatAsync(token));
            Assert.Null(match.ExtraInfo);
            Assert.Null(await async.GetExtraInfoAsync(token));
            Assert.Equal("match od:match:198314", match.ToString());
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]);
            var async = Assert.IsAssignableFrom<IAsyncMatch>(match);
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => async.GetNameAsync(En, cancellation.Token));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task AMatchStatussAsyncTwinsGiveTheSameValuesAndPassTheirToken()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var token = TestContext.Current.CancellationToken;
            var status = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En, De]).Status;
            var async = Assert.IsAssignableFrom<IAsyncMatchStatus>(status);
            Assert.Equal(
                status.PeriodScores!.Select(period => period.PeriodNumber),
                (await async.GetPeriodScoresAsync(token))!.Select(period => period.PeriodNumber));
            Assert.Equal(status.MatchStatusId, await async.GetMatchStatusIdAsync(token));
            Func<CancellationToken, Task<ILocalizedNamedValue?>> describeAll = async.GetMatchStatusAsync;
            Assert.Equal(status.MatchStatus!.Description, (await describeAll(token))!.Description);
            Assert.Equal(
                status.MatchStatus!.GetDescription(De),
                (await describeAll(token))!.GetDescription(De));
            Assert.Equal(
                status.GetMatchStatus(En)!.Description,
                (await async.GetMatchStatusAsync(En, token))!.Description);
            Assert.Equal(status.HomeScore, await async.GetHomeScoreAsync(token));
            Assert.Equal(status.AwayScore, await async.GetAwayScoreAsync(token));
            Assert.Equal(status.IsScoreboardAvailable, await async.GetIsScoreboardAvailableAsync(token));
            Assert.Equal(status.Scoreboard, await async.GetScoreboardAsync(token));
            Assert.Equal(status.WinnerId, await async.GetWinnerIdAsync(token));
            Assert.Equal(status.Status, await async.GetStatusAsync(token));
            Assert.Empty(status.Properties);
            Assert.Empty(await async.GetPropertiesAsync(token));
            Assert.Equal("status of match od:match:198314", status.ToString());
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            var status = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Status;
            var async = Assert.IsAssignableFrom<IAsyncMatchStatus>(status);
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => async.GetHomeScoreAsync(cancellation.Token));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task AFixturesAsyncTwinsGiveTheSameValuesAndPassTheirToken()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var token = TestContext.Current.CancellationToken;
            var fixture = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Fixture;
            var async = Assert.IsAssignableFrom<IAsyncFixture>(fixture);
            Assert.Equal(Match, fixture.Id);
            Assert.Equal(Utc(2026, 8, 26, 18, 0, 0), fixture.StartTime);
            Assert.Equal(fixture.StartTime, await async.GetStartTimeAsync(token));
            Assert.Equal("esports", fixture.ExtraInfo["sport_format"]);
            Assert.Equal(
                fixture.ExtraInfo.OrderBy(entry => entry.Key),
                (await async.GetExtraInfoAsync(token)).OrderBy(entry => entry.Key));
            Assert.Equal("Twitch EN", Assert.Single(fixture.TvChannels!).Name);
            Assert.Equal(
                fixture.TvChannels!.Select(channel => channel.Name),
                (await async.GetTvChannelsAsync(token))!.Select(channel => channel.Name));
            Assert.Equal("fixture of match od:match:198314", fixture.ToString());
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            var fixture = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En]).Fixture;
            var async = Assert.IsAssignableFrom<IAsyncFixture>(fixture);
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => async.GetStartTimeAsync(cancellation.Token));
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task ANullCultureIsRefusedAtTheCallUnderEitherStrategy()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await EntityWorld.StartAsync();
            var token = TestContext.Current.CancellationToken;
            var match = world.Entities(strategy).Match(Match, [En]);
            var status = match.Status;
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((ISportEvent)match).GetNameAsync(null!);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncMatch)match).GetNameAsync(null!, token);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = status.GetMatchStatus(null!);
            });
            Assert.Throws<ArgumentNullException>(() =>
            {
                _ = ((IAsyncMatchStatus)status).GetMatchStatusAsync(null!, token);
            });
            Assert.Empty(world.Requests());
        }
    }

    [Fact]
    public async Task TheFixtureIsLoadedOnceInTheDefaultLocale()
    {
        await using var world = await EntityWorld.StartAsync();
        var fixture = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [De]).Fixture;
        Assert.Empty(world.Requests()); // built, not loaded
        Assert.Equal(Utc(2026, 8, 26, 18, 0, 0), fixture.StartTime);
        Assert.Equal("esports", fixture.ExtraInfo["sport_format"]);
        ITvChannel channel = Assert.Single(fixture.TvChannels!);
        Assert.Equal("Twitch EN", channel.Name);
        Assert.Equal("https://example.invalid/stream", channel.StreamUrl);
        Assert.Equal(En, channel.Language);
        Assert.Single(world.Requests("GET", FixtureEn));
    }

    [Fact]
    public async Task AFixtureWithoutExtraInfoOrChannelsHasNoneAndAFailedOneFollowsTheStrategy()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            string bare = Regex.Replace(Fixture, "<extra_info>.*</extra_info>", string.Empty, RegexOptions.Singleline);
            bare = Regex.Replace(bare, "<tv_channels>.*</tv_channels>", string.Empty, RegexOptions.Singleline);
            world.Api.Respond(FixtureEn, 200, bare);
            var fixture = world.Entities(ExceptionHandlingStrategy.CATCH).Match(Match, [En]).Fixture;
            Assert.Empty(fixture.ExtraInfo);
            Assert.Empty(fixture.TvChannels!);
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(FixtureEn, Refused);
            var fixture = world.Entities(ExceptionHandlingStrategy.CATCH).Match(Match, [En]).Fixture;
            Assert.Null(fixture.TvChannels);
            Assert.Null(fixture.StartTime);
        }
    }

    [Fact]
    public async Task AnEagerPreloadLoadsTheMatchInEachLocaleAndItsCompetitors()
    {
        await using var world = await EntityWorld.WarmAsync();
        world.Matches.Preload(Match, [En, De]);
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the English summary");
        await world.Api.AwaitRequestAsync("GET", SummaryDe).OrHang("the German summary");
        await world.Api.AwaitRequestAsync("GET", HomeEn).OrHang("the home profile");
        await world.Api.AwaitRequestAsync("GET", AwayEn).OrHang("the away profile");
        await world.Api.AwaitRequestAsync("GET", "/v1/sports/de/competitors/od:competitor:47214/profile")
            .OrHang("the German home profile");
        await world.SideLoadsEndAsync();
        int before = world.Requests().Count;
        var match = world.Entities(ExceptionHandlingStrategy.THROW).Match(Match, [En, De]);
        Assert.NotNull(await match.GetNameAsync(De));
        Assert.Equal(2, match.Competitors.Count());
        Assert.Equal(before, world.Requests().Count); // all of it warm
    }

    [Fact]
    public async Task APreloadQueuesAndReturnsWhileTheApiIsSlow()
    {
        await using var world = await EntityWorld.WarmAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            world.Api.Respond(SummaryEn, new Reply(200, Summary).After(release.Task));
            Task preload = Task.Run(
                () => world.Matches.Preload(Match, [En]),
                TestContext.Current.CancellationToken);
            await preload.OrHang("the preload to return while the API waits");
            Assert.Equal(1, world.Matches.Preloading); // queued, not waited for
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the preload's request");
            Assert.False(release.Task.IsCompleted);
            release.TrySetResult();
            await world.SideLoadsEndAsync();
            Assert.Equal(0, world.Matches.Preloading); // done
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ABurstOfPreloadsOfOneMatchQueuesOneLoadPerLocale()
    {
        await using var world = await EntityWorld.WarmAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var slow = new Reply(200, Summary).After(release.Task);
            world.Api.Respond(SummaryEn, slow);
            world.Api.Respond(SummaryDe, slow);
            for (int i = 0; i < 50; i++)
            {
                world.Matches.Preload(Match, [En, De]);
            }

            Assert.Equal(2, world.Matches.Preloading); // one per locale, queued or under way
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the English summary");
            release.TrySetResult();
            await world.SideLoadsEndAsync();
            Assert.Single(world.Requests("GET", SummaryEn)); // English summaries
            Assert.Single(world.Requests("GET", SummaryDe)); // German summaries
            Assert.Equal(0, world.SideLoads.Dropped);
            Assert.Equal(0, world.Matches.Preloading);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task APreloadTheFullQueueRefusesIsDroppedCountedAndQueuedAgainNextTime()
    {
        // the one worker is held, so the one place is taken for good
        await using var world = await EntityWorld.WithSideLoadsAsync(1, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(world.SideLoads.Offer(async (_, cancellation) =>
            {
                holding.TrySetResult();
                await release.Task.WaitAsync(cancellation).ConfigureAwait(false);
            }));
            await holding.Task.OrHang("the held side-load");
            var other = new URN("od:match:1");
            world.Matches.Preload(Match, [En]);
            world.Matches.Preload(other, [En]);
            Assert.Equal(1, world.SideLoads.Dropped); // dropped for want of room
            Assert.Equal(1, world.Matches.Preloading); // only the one queued
            world.Matches.Preload(other, [En]);
            Assert.Equal(2, world.SideLoads.Dropped); // offered again, not taken for one still queued
            world.Matches.Preload(Match, [En]);
            Assert.Equal(2, world.SideLoads.Dropped); // the one queued is not queued twice
            Assert.Empty(world.Requests()); // nothing asked of the API
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task APreloadThatFailsIsLoggedAndCountedAndLoadedAgainNextTime()
    {
        await using var world = await EntityWorld.WarmAsync();
        using var loggers = new RecordingLoggerFactory();
        var sideLoads = new SideLoads(10, 1, EntityWorld.Timeout, world.Clock);
        try
        {
            var caches = new MatchCaches(
                world.Client,
                world.Profiles,
                sideLoads,
                CacheSizes.Defaults,
                En,
                EntityWorld.Timeout,
                world.Clock,
                loggers);
            world.Api.Respond(SummaryEn, Refused);
            caches.Preload(Match, [En]);
            await AwaitIdleAsync(sideLoads);
            Assert.Equal(1, sideLoads.Failed); // counted
            RecordedLine line = Assert.Single(loggers.Lines);
            Assert.Equal(LogLevel.Warning, line.Level);
            Assert.StartsWith(
                "The eager preload could not load match od:match:198314 in en, 1 so far: ",
                line.Text,
                StringComparison.Ordinal);
            Assert.Equal(0, caches.Preloading);

            world.Api.Respond(SummaryEn, 200, Summary);
            caches.Preload(Match, [En]);
            await world.Api.AwaitRequestsAsync("GET", SummaryEn, 2).OrHang("the second preload's request");
            await AwaitIdleAsync(sideLoads);
            Assert.Equal(0, caches.Preloading);
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }
    }

    /// <summary>Waits until the one worker has ended everything queued before.</summary>
    private static async Task AwaitIdleAsync(SideLoads sideLoads)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(sideLoads.Offer((_, _) =>
        {
            reached.TrySetResult();
            return Task.CompletedTask;
        }));
        await reached.Task.OrHang("the side-loads before");
    }

    /// <summary>Occupies the one side-load worker until the world closes, so no background load runs.</summary>
    private static void HoldSideLoads(EntityWorld world)
    {
        Assert.True(world.SideLoads.Offer(async (_, cancellation) =>
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = cancellation.Register(() => ended.TrySetResult());
            await ended.Task.ConfigureAwait(false);
        }));
    }

    private static string Swapped(string summary)
    {
        const string home =
            "<competitor id=\"od:competitor:47214\" name=\"Team Alpha\" abbreviation=\"TA\" underage=\"-1\" qualifier=\"home\"/>";
        const string away =
            "<competitor id=\"od:competitor:47215\" name=\"Team Beta\" abbreviation=\"TB\" underage=\"-1\" qualifier=\"away\"/>";
        int homeAt = summary.IndexOf(home, StringComparison.Ordinal);
        int awayAt = summary.IndexOf(away, StringComparison.Ordinal);
        Assert.True(homeAt >= 0 && awayAt > homeAt);
        return summary[..homeAt] + away + summary[(homeAt + home.Length)..awayAt] + home + summary[(awayAt + away.Length)..];
    }

    private static string WithExtraInfo(string summary, string format) =>
        summary.Replace(
            "</competitors>",
            "</competitors><extra_info><info key=\"sport_format\" value=\"" + format + "\"/></extra_info>",
            StringComparison.Ordinal);

    private static Entities WithRealStatuses(EntityWorld world, ExceptionHandlingStrategy strategy)
    {
        var catalog = new MatchStatusDescriptions(world.Client, EntityWorld.Timeout, world.Clock);
        var descriptions = new StatusDescriptions(catalog, new Strategy(strategy, NullLogger.Instance));
        return new Entities(
            world.Matches,
            world.Profiles,
            descriptions,
            new Strategy(strategy, NullLogger.Instance),
            16);
    }

    private sealed class NeverRunsContext : SynchronizationContext
    {
        private int _posts;

        internal int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);

        public override void Send(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);
    }
}
