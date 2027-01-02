using System.Globalization;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The sport data provider: its async members, its argument checks, and its lists.</summary>
public class SportDataProviderTest
{
    private static readonly URN Match = new("od:match:198314");
    private static readonly URN SecondTournament = new("od:tournament:1043");
    private static readonly URN ThirdTournament = new("od:tournament:1044");
    private static readonly DateTime Day = new(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc);
    private const string LolTournaments = "/v1/sports/en/sports/od:sport:1/tournaments";

    public static TheoryData<string> Members => new()
    {
        "GetSports",
        "GetSport",
        "GetActiveTournaments",
        "GetActiveTournamentsByName",
        "GetAvailableTournaments",
        "GetMatchesFor",
        "GetLiveMatches",
        "GetListOfMatches",
        "GetFixtureChanges",
    };

    [Theory]
    [MemberData(nameof(Members))]
    public async Task EachAsyncMemberGivesTheSameAsItsSynchronousOneAndPassesItsTokenOn(string member)
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sync = world.Provider(ExceptionHandlingStrategy.THROW);
        IAsyncSportDataProvider async = (IAsyncSportDataProvider)sync;

        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DescribeAsync(async, member, cancelled));
        Assert.Empty(world.Requests());

        string expected = await DescribeSyncAsync(sync, member);
        string actual = await DescribeAsync(async, member, TestContext.Current.CancellationToken);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task ANullUrnOrSportNameIsRefusedAtTheCallAndANullCultureIsTheDefaultLocale(
        ExceptionHandlingStrategy strategy)
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sync = world.Provider(strategy);
        IAsyncSportDataProvider async = (IAsyncSportDataProvider)sync;

        var token = TestContext.Current.CancellationToken;
        Assert.Throws<ArgumentNullException>(() => Discard(sync.GetSportAsync(null!)));
        Assert.Throws<ArgumentNullException>(() => Discard(async.GetSportAsync(null!, null, token)));
        Assert.Throws<ArgumentNullException>(() => sync.GetActiveTournaments((string)null!));
        Assert.Throws<ArgumentNullException>(() => Discard(async.GetActiveTournamentsAsync((string)null!, null, token)));
        Assert.Throws<ArgumentNullException>(() => sync.GetAvailableTournaments(null!, null));
        Assert.Throws<ArgumentNullException>(() => Discard(async.GetAvailableTournamentsAsync(null!, null, token)));
        Assert.Throws<ArgumentNullException>(() => sync.GetMatch(null!));
        Assert.Throws<ArgumentNullException>(() => sync.GetCompetitor(null!));
        Assert.Throws<ArgumentNullException>(() => sync.GetPlayer(null!));
        Assert.Throws<ArgumentNullException>(() => sync.DeleteMatchFromCache(null!));
        Assert.Throws<ArgumentNullException>(() => sync.DeleteTournamentFromCache(null!));
        Assert.Throws<ArgumentNullException>(() => sync.DeleteCompetitorFromCache(null!));
        Assert.Throws<ArgumentNullException>(() => sync.DeletePlayerFromCache(null!));
        Assert.Empty(world.Requests());

        Assert.Equal(new[] { Lol, Cs2 }, (await sync.GetSportsAsync(null)).Select(sport => sport.Id));
        Assert.Single(world.Requests("GET", SportsEn));
        Assert.Equal(Cs2, (await sync.GetSportAsync(Cs2, null))!.Id);
        Assert.Equal(
            new[] { Tournament, SecondTournament },
            sync.GetActiveTournaments((CultureInfo?)null).Select(tournament => tournament.Id));
        Assert.Equal(
            new[] { Tournament, SecondTournament },
            sync.GetActiveTournaments("Counter-Strike 2", null).Select(tournament => tournament.Id));
        Assert.Equal(
            new[] { Tournament, SecondTournament },
            sync.GetAvailableTournaments(Lol, null)!.Select(tournament => tournament.Id));
        Assert.Equal(2, sync.GetMatchesFor(Day, null)!.Count());
        Assert.Equal(2, sync.GetLiveMatches(null)!.Count());
        Assert.Equal(2, sync.GetListOfMatches(0, 10, null)!.Count());
        Assert.Equal(2, sync.GetFixtureChanges(null)!.Count());
        Assert.Equal(Match, sync.GetMatch(Match, null).Id);
        Assert.Equal(new URN("od:competitor:1"), sync.GetCompetitor(new URN("od:competitor:1"), null).Id);
        Assert.Equal(new URN("od:player:1"), sync.GetPlayer(new URN("od:player:1"), null).Id);
        Assert.All(world.Requests(), request => Assert.DoesNotContain("/de/", request.Path));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AfterTheFeedIsClosedEveryGetterThatLoadsPassesTheObjectDisposedException(
        ExceptionHandlingStrategy strategy)
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sync = world.Provider(strategy);
        IAsyncSportDataProvider async = (IAsyncSportDataProvider)sync;
        world.CloseClient();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => sync.GetSportsAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => sync.GetSportAsync(Cs2));
        Assert.Throws<ObjectDisposedException>(() => sync.GetActiveTournaments());
        Assert.Throws<ObjectDisposedException>(() => sync.GetActiveTournaments("Counter-Strike 2"));
        Assert.Throws<ObjectDisposedException>(() => sync.GetAvailableTournaments(Lol, null));
        Assert.Throws<ObjectDisposedException>(() => sync.GetMatchesFor(Day));
        Assert.Throws<ObjectDisposedException>(() => sync.GetLiveMatches());
        Assert.Throws<ObjectDisposedException>(() => sync.GetListOfMatches(0, 10));
        Assert.Throws<ObjectDisposedException>(() => sync.GetFixtureChanges());

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetSportsAsync(null, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetSportAsync(Cs2, null, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetActiveTournamentsAsync(null, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetActiveTournamentsAsync("Counter-Strike 2", null, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetAvailableTournamentsAsync(Lol, null, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetMatchesForAsync(Day, null, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetLiveMatchesAsync(null, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetListOfMatchesAsync(0, 10, null, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => async.GetFixtureChangesAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task TheActiveTournamentsListEachTournamentIdOnceInTheOrderOfTheSports()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(
            Cs2TournamentsEn,
            200,
            Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml").Replace(
                "</tournaments>",
                "<tournament id=\"od:tournament:1044\" name=\"Third Tournament\" abbreviation=\"\" risk_tier=\"3\">"
                + "<sport id=\"od:sport:2\" name=\"Counter-Strike 2\" abbreviation=\"CS2\"/></tournament></tournaments>",
                StringComparison.Ordinal));
        var active = Assert.IsType<List<ITournament>>(provider.GetActiveTournaments());
        Assert.Equal(new[] { Tournament, SecondTournament, ThirdTournament }, active.Select(t => t.Id));
        Assert.Equal(
            new URN?[] { Lol, Lol, Cs2 },
            await SportIdsAsync(active));
        Assert.Single(world.Requests("GET", LolTournaments));
        Assert.Single(world.Requests("GET", Cs2TournamentsEn));
    }

    [Fact]
    public async Task AMatchDayIsTheCalendarDayAsWrittenWhateverTheKindOfTheTime()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
        var times = new[]
        {
            new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 8, 26, 0, 30, 0, DateTimeKind.Local),
            new DateTime(2026, 8, 26, 23, 30, 0, DateTimeKind.Unspecified),
        };
        foreach (DateTime time in times)
        {
            Assert.Equal(2, provider.GetMatchesFor(time)!.Count());
        }

        var requests = world.Requests();
        Assert.Equal(3, requests.Count);
        Assert.All(
            requests,
            request => Assert.Equal("/v1/sports/en/schedules/2026-08-26/schedule", request.Path));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task APageIsRefusedAtTheCallWithTheParametersNameAndText(ExceptionHandlingStrategy strategy)
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sync = world.Provider(strategy);
        IAsyncSportDataProvider async = (IAsyncSportDataProvider)sync;

        var start = Assert.Throws<ArgumentException>(() => sync.GetListOfMatches(-1, 10));
        Assert.Equal("startIndex", start.ParamName);
        Assert.StartsWith("Requires startIndex >= 0", start.Message, StringComparison.Ordinal);
        var low = Assert.Throws<ArgumentException>(() => sync.GetListOfMatches(0, 0));
        Assert.Equal("limit", low.ParamName);
        Assert.StartsWith("Requires limit <= 1000 && limit >= 1", low.Message, StringComparison.Ordinal);
        var high = Assert.Throws<ArgumentException>(() => sync.GetListOfMatches(0, 1001, En));
        Assert.Equal("limit", high.ParamName);
        Assert.StartsWith("Requires limit <= 1000 && limit >= 1", high.Message, StringComparison.Ordinal);
        var token = TestContext.Current.CancellationToken;
        var asyncStart = Assert.Throws<ArgumentException>(
            () => Discard(async.GetListOfMatchesAsync(-1, 10, null, token)));
        Assert.Equal("startIndex", asyncStart.ParamName);
        var asyncLow = Assert.Throws<ArgumentException>(
            () => Discard(async.GetListOfMatchesAsync(0, 0, null, token)));
        Assert.Equal("limit", asyncLow.ParamName);
        var asyncHigh = Assert.Throws<ArgumentException>(
            () => Discard(async.GetListOfMatchesAsync(0, 1001, En, token)));
        Assert.Equal("limit", asyncHigh.ParamName);
        Assert.Empty(world.Requests());

        Assert.Equal(2, sync.GetListOfMatches(0, 1)!.Count());
        Assert.Equal(2, (await async.GetListOfMatchesAsync(0, 1000, En, CancellationToken.None))!.Count());
    }

    [Fact]
    public async Task FixtureChangesLeaveOutAChangeWithoutAUrnIdOrItsTimeAndKeepTimesInUtc()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(
            "/v1/sports/en/fixtures/changes",
            200,
            "<fixture_changes generated_at=\"2026-08-26T12:00:00\">"
            + "<fixture_change sport_event_id=\"od:match:198314\" update_time=\"2026-08-26T11:59:00\"/>"
            + "<fixture_change sport_event_id=\"not-a-urn\" update_time=\"2026-08-26T11:58:00\"/>"
            + "<fixture_change sport_event_id=\"od:tournament:1042\"/>"
            + "<fixture_change sport_event_id=\"od:tournament:1043\" update_time=\"2026-08-26T13:00:00+02:00\"/>"
            + "</fixture_changes>");
        var changes = Assert.IsType<List<IFixtureChange>>(provider.GetFixtureChanges());
        Assert.Equal(
            new[] { Match, SecondTournament },
            changes.Select(change => change.SportEventId));
        Assert.Equal(
            new[]
            {
                new DateTime(2026, 8, 26, 11, 59, 0, DateTimeKind.Utc),
                new DateTime(2026, 8, 26, 11, 0, 0, DateTimeKind.Utc),
            },
            changes.Select(change => change.UpdateTime));
        Assert.All(changes, change => Assert.Equal(DateTimeKind.Utc, change.UpdateTime.Kind));
    }

    [Fact]
    public async Task EveryReturnedListIsAFinishedListAndASecondEnumerationAsksNothing()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sync = world.Provider(ExceptionHandlingStrategy.THROW);

        await AssertFinishedListAsync(world, () => sync.GetSportsAsync());
        await AssertFinishedListAsync(world, () => Task.FromResult(sync.GetActiveTournaments()));
        await AssertFinishedListAsync(world, () => Task.FromResult(sync.GetActiveTournaments("Counter-Strike 2")));
        await AssertFinishedListAsync(world, () => Task.FromResult(sync.GetAvailableTournaments(Lol, null)!));
        await AssertFinishedListAsync(world, () => Task.FromResult(sync.GetMatchesFor(Day)!));
        await AssertFinishedListAsync(world, () => Task.FromResult(sync.GetLiveMatches()!));
        await AssertFinishedListAsync(world, () => Task.FromResult(sync.GetListOfMatches(0, 10)!));
        await AssertFinishedListAsync(world, () => Task.FromResult(sync.GetFixtureChanges()!));
    }

    private static async Task AssertFinishedListAsync<T>(EntityWorld world, Func<Task<IEnumerable<T>>> get)
    {
        IEnumerable<T> first = await get();
        var list = Assert.IsType<List<T>>(first);
        int before = world.Requests().Count;
        Assert.Equal(list.Count, Enumerate(list));
        Assert.Equal(list.Count, Enumerate(list));
        Assert.Equal(before, world.Requests().Count); // a second enumeration asks nothing
        Assert.NotSame(first, await get()); // a new list each time
    }

    [Fact]
    public async Task AnEntityByIdIsReadInTheLocaleAsked()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
        Assert.NotNull(provider.GetMatch(Match, De).SportFormat);
        Assert.Single(world.Requests("GET", "/v1/sports/de/sport_events/od:match:198314/summary"));
        Assert.Equal(
            "Czechia",
            provider.GetCompetitor(new URN("od:competitor:1"), De).GetCountry(De));
        Assert.Single(world.Requests("GET", "/v1/sports/de/competitors/od:competitor:1/profile"));
        Assert.Equal(
            UnderageStatus.Yes,
            provider.GetPlayer(new URN("od:player:1"), De).Underage);
        Assert.Single(world.Requests("GET", "/v1/sports/de/players/od:player:1/profile"));
    }

    [Fact]
    public async Task ASportListThatCannotBeLoadedIsNoneAndLoggedAtDebug()
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        ISportDataProvider provider = world.Provider(
            ExceptionHandlingStrategy.THROW,
            loggers.CreateLogger("SportDataProvider"));
        world.Api.Respond(SportsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        Assert.Empty(await provider.GetSportsAsync());
        RecordedLine line = Assert.Single(loggers.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal("The sports in en could not be loaded; none, as in 0.0.x", line.Text);
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task ASportByIdIsNullWhenTheSportListCannotBeLoadedUnderEitherStrategy(ExceptionHandlingStrategy strategy)
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(strategy);
        world.Api.Respond(SportsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        Assert.Null(await provider.GetSportAsync(Cs2));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AvailableTournamentsThatWriteNothingAreNotFoundOrNullByTheStrategy(
        ExceptionHandlingStrategy strategy)
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(strategy);
        string list = Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml");
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            Cs2TournamentsEn,
            new Reply(200, list).After(first.Task),
            new Reply(200, list).After(second.Task));
        var call = Task.Run(() => provider.GetAvailableTournaments(Cs2, En));
        await world.Api.AwaitRequestAsync("GET", Cs2TournamentsEn);
        world.Profiles.ClearSport(Cs2);
        first.SetResult();
        await world.Api.AwaitRequestsAsync("GET", Cs2TournamentsEn, 2);
        world.Profiles.ClearSport(Cs2);
        second.SetResult();
        if (strategy == ExceptionHandlingStrategy.THROW)
        {
            var thrown = await Assert.ThrowsAsync<ItemNotFoundException>(() => call.OrHang("the available tournaments"));
            Assert.Equal("sport od:sport:2", thrown.Id);
        }
        else
        {
            Assert.Null(await call.OrHang("the available tournaments"));
        }
    }

    [Fact]
    public async Task ASportByIdStaysTheListsThoughATournamentNamedItAfterTheListWasCleared()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
        var sport = await provider.GetSportAsync(Cs2);
        Assert.Equal("Counter-Strike 2", sport!.GetName(En));
        world.Profiles.ClearSport(Cs2);
        world.Api.Respond(
            TournamentEn,
            200,
            Fixtures.Read("rest/tournament_info/tournament_info.xml").Replace(
                "<sport id=\"od:sport:1\" name=\"League of Legends\" abbreviation=\"LoL\"/>",
                "<sport id=\"od:sport:2\" name=\"Counter-Strike 2\" abbreviation=\"CS2\"/>",
                StringComparison.Ordinal));
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [En]);
        Assert.Equal("Test Tournament", await tournament.GetNameAsync(En)); // fills the sport's name
        world.Api.Respond(
            SportsEn,
            200,
            "<sports generated_at=\"2026-08-26T12:00:00\">"
            + "<sport id=\"od:sport:1\" name=\"League of Legends\" abbreviation=\"LoL\" icon_path=\"\"/>"
            + "</sports>");
        Assert.Throws<ItemNotFoundException>(() => sport.GetName(En)); // the list, loaded again, does not name it
    }

    private static void Discard(Task task) => _ = task.IsCompleted;

    private static int Enumerate<T>(IEnumerable<T> items)
    {
        int count = 0;
        foreach (T _ in items)
        {
            count++;
        }

        return count;
    }

    private static async Task<URN?[]> SportIdsAsync(IEnumerable<ITournament> tournaments)
    {
        var ids = new List<URN?>();
        foreach (ITournament tournament in tournaments)
        {
            ids.Add(await tournament.GetSportIdAsync());
        }

        return ids.ToArray();
    }

    private static async Task<string> DescribeSyncAsync(ISportDataProvider provider, string member)
    {
        switch (member)
        {
            case "GetSports":
                return Ids((await provider.GetSportsAsync()).Select(sport => sport.Id));
            case "GetSport":
                return Ids([(await provider.GetSportAsync(Cs2))!.Id]);
            case "GetActiveTournaments":
                return Ids(provider.GetActiveTournaments().Select(tournament => tournament.Id));
            case "GetActiveTournamentsByName":
                return Ids(provider.GetActiveTournaments("Counter-Strike 2").Select(tournament => tournament.Id));
            case "GetAvailableTournaments":
                return Ids(provider.GetAvailableTournaments(Lol, null)!.Select(tournament => tournament.Id));
            case "GetMatchesFor":
                return Ids(provider.GetMatchesFor(Day)!.Select(match => match.Id));
            case "GetLiveMatches":
                return Ids(provider.GetLiveMatches()!.Select(match => match.Id));
            case "GetListOfMatches":
                return Ids(provider.GetListOfMatches(0, 10)!.Select(match => match.Id));
            case "GetFixtureChanges":
                return Changes(provider.GetFixtureChanges()!);
            default:
                throw new ArgumentOutOfRangeException(nameof(member), member, "unknown member");
        }
    }

    private static async Task<string> DescribeAsync(
        IAsyncSportDataProvider provider,
        string member,
        CancellationToken cancellationToken)
    {
        switch (member)
        {
            case "GetSports":
                return Ids((await provider.GetSportsAsync(null, cancellationToken)).Select(sport => sport.Id));
            case "GetSport":
                return Ids([(await provider.GetSportAsync(Cs2, null, cancellationToken))!.Id]);
            case "GetActiveTournaments":
                return Ids((await provider.GetActiveTournamentsAsync(null, cancellationToken))
                    .Select(tournament => tournament.Id));
            case "GetActiveTournamentsByName":
                return Ids((await provider.GetActiveTournamentsAsync("Counter-Strike 2", null, cancellationToken))
                    .Select(tournament => tournament.Id));
            case "GetAvailableTournaments":
                return Ids((await provider.GetAvailableTournamentsAsync(Lol, null, cancellationToken))!
                    .Select(tournament => tournament.Id));
            case "GetMatchesFor":
                return Ids((await provider.GetMatchesForAsync(Day, null, cancellationToken))!
                    .Select(match => match.Id));
            case "GetLiveMatches":
                return Ids((await provider.GetLiveMatchesAsync(null, cancellationToken))!.Select(match => match.Id));
            case "GetListOfMatches":
                return Ids((await provider.GetListOfMatchesAsync(0, 10, null, cancellationToken))!
                    .Select(match => match.Id));
            case "GetFixtureChanges":
                return Changes((await provider.GetFixtureChangesAsync(null, cancellationToken))!);
            default:
                throw new ArgumentOutOfRangeException(nameof(member), member, "unknown member");
        }
    }

    private static string Ids(IEnumerable<URN> ids) => string.Join(",", ids);

    private static string Changes(IEnumerable<IFixtureChange> changes) => string.Join(
        ",",
        changes.Select(change => change.SportEventId + "@"
            + change.UpdateTime.ToString("O", CultureInfo.InvariantCulture)));
}
