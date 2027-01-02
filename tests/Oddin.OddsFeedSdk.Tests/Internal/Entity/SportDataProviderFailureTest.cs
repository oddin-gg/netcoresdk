using System.Text;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The sport data provider's failures: the ids, the messages and the log lines they leave.</summary>
public class SportDataProviderFailureTest
{
    private const string NotFoundMessage = "ERROR. Invalid market ID.. Not Found - Invalid market ID.. Not Found";
    private const string LolTournamentsEn = "/v1/sports/en/sports/od:sport:1/tournaments";

    [Fact]
    public async Task TheActiveTournamentsOfASportFailWithItsIdAndMessageUnderThrow()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider sync = world.Provider(ExceptionHandlingStrategy.THROW);
        IAsyncSportDataProvider async = (IAsyncSportDataProvider)sync;
        world.Api.Respond(Cs2TournamentsEn, 404, Fixtures.Read("rest/error/not_found.xml"));

        var thrown = Assert.Throws<ItemNotFoundException>(() => sync.GetActiveTournaments("Counter-Strike 2"));
        Assert.Equal("od:sport:2", thrown.Id);
        Assert.Equal(
            "active tournaments of Counter-Strike 2, sport od:sport:2 could not be loaded: " + NotFoundMessage,
            thrown.Message);
        Assert.IsType<CommunicationException>(thrown.InnerException);

        var thrownAsync = await Assert.ThrowsAsync<ItemNotFoundException>(
            () => async.GetActiveTournamentsAsync("Counter-Strike 2", En, CancellationToken.None));
        Assert.Equal("od:sport:2", thrownAsync.Id);
        Assert.Equal(
            "active tournaments of Counter-Strike 2, sport od:sport:2 could not be loaded: " + NotFoundMessage,
            thrownAsync.Message);
        Assert.IsType<CommunicationException>(thrownAsync.InnerException);
    }

    [Fact]
    public async Task TheActiveTournamentsByNameFailWithTheSportWhenItsNameCannotBeLoadedUnderThrow()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(
            SportsEn,
            new Reply(200, SportsWithFirstEvicted(Cs2, "Counter-Strike 2")),
            new Reply(404, Fixtures.Read("rest/error/not_found.xml")));

#pragma warning disable VSTHRD103 // The synchronous member is under test.
        var thrown = Assert.Throws<ItemNotFoundException>(() => provider.GetActiveTournaments("Counter-Strike 2"));
#pragma warning restore VSTHRD103

        Assert.Equal("od:sport:2", thrown.Id);
        Assert.Equal(
            "active tournaments of Counter-Strike 2, sport od:sport:2 could not be loaded: " + NotFoundMessage,
            thrown.Message);
        Assert.IsType<CommunicationException>(thrown.InnerException);
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
        Assert.Empty(world.Requests("GET", Cs2TournamentsEn));
    }

    [Fact]
    public async Task TheActiveTournamentsByNameAreNoneWhenTheSportsNameCannotBeLoadedUnderCatch()
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        SportDataProvider provider = Provider(world, ExceptionHandlingStrategy.CATCH, loggers);
        world.Api.Respond(
            SportsEn,
            new Reply(200, SportsWithFirstEvicted(Cs2, "Counter-Strike 2")),
            new Reply(404, Fixtures.Read("rest/error/not_found.xml")));

#pragma warning disable VSTHRD103 // The synchronous member is under test.
        var active = Assert.IsType<List<ITournament>>(provider.GetActiveTournaments("Counter-Strike 2"));
#pragma warning restore VSTHRD103

        Assert.Empty(active);
        RecordedLine line = Assert.Single(loggers.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal(
            "active tournaments of Counter-Strike 2, sport od:sport:2 not read, null returned as the exception handling strategy is CATCH",
            line.Text);
        Assert.Equal(2, world.Requests().Count);
        Assert.All(world.Requests(), request => Assert.Equal(SportsEn, request.Path));
    }

    [Fact]
    public async Task TheActiveTournamentsByNameStopAtTheFirstFailedSportUnderCatch()
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        SportDataProvider provider = Provider(world, ExceptionHandlingStrategy.CATCH, loggers);
        world.Api.Respond(
            SportsEn,
            200,
            "<sports generated_at=\"2026-08-26T12:00:00\">"
            + "<sport id=\"od:sport:2\" name=\"Counter-Strike 2\" abbreviation=\"CS2\" icon_path=\"\"/>"
            + "<sport id=\"od:sport:1\" name=\"Counter-Strike 2\" abbreviation=\"LoL\" icon_path=\"\"/>"
            + "</sports>");
        world.Api.Respond(Cs2TournamentsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        world.Api.Respond(LolTournamentsEn, 200, Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"));

#pragma warning disable VSTHRD103 // The synchronous member is under test.
        var active = Assert.IsType<List<ITournament>>(provider.GetActiveTournaments("Counter-Strike 2"));
#pragma warning restore VSTHRD103

        Assert.Empty(active);
        RecordedLine line = Assert.Single(loggers.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal(
            "active tournaments of Counter-Strike 2, sport od:sport:2 not read, null returned as the exception handling strategy is CATCH",
            line.Text);
        Assert.Single(world.Requests("GET", Cs2TournamentsEn));
        Assert.Empty(world.Requests("GET", LolTournamentsEn));
    }

    [Fact]
    public async Task TheActiveTournamentsByNameShowALongNameOnOneLineUnderThrow()
    {
        await using var world = await EntityWorld.StartAsync();
        ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
        string name = "Counter\nStrike 2 " + new string('x', 120);
        string shown = "Counter?Strike 2 " + new string('x', 82) + "…";
        Assert.Equal(100, shown.Length);
        world.Api.Respond(SportsEn, 200, SportsXml(Cs2, name.Replace("\n", "&#10;", StringComparison.Ordinal)));
        world.Api.Respond(Cs2TournamentsEn, 404, Fixtures.Read("rest/error/not_found.xml"));

#pragma warning disable VSTHRD103 // The synchronous member is under test.
        var thrown = Assert.Throws<ItemNotFoundException>(() => provider.GetActiveTournaments(name));
#pragma warning restore VSTHRD103

        Assert.Equal("od:sport:2", thrown.Id);
        Assert.Equal(
            "active tournaments of " + shown + ", sport od:sport:2 could not be loaded: " + NotFoundMessage,
            thrown.Message);
        Assert.DoesNotContain('\n', thrown.Message);
        Assert.DoesNotContain('\r', thrown.Message);
    }

    [Fact]
    public async Task TheActiveTournamentsByNameShowALongNameOnOneLineUnderCatch()
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        SportDataProvider provider = Provider(world, ExceptionHandlingStrategy.CATCH, loggers);
        string name = "Counter\nStrike 2 " + new string('x', 120);
        string shown = "Counter?Strike 2 " + new string('x', 82) + "…";
        Assert.Equal(100, shown.Length);
        world.Api.Respond(SportsEn, 200, SportsXml(Cs2, name.Replace("\n", "&#10;", StringComparison.Ordinal)));
        world.Api.Respond(Cs2TournamentsEn, 404, Fixtures.Read("rest/error/not_found.xml"));

#pragma warning disable VSTHRD103 // The synchronous member is under test.
        var active = Assert.IsType<List<ITournament>>(provider.GetActiveTournaments(name));
#pragma warning restore VSTHRD103

        Assert.Empty(active);
        RecordedLine line = Assert.Single(loggers.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal(
            "active tournaments of " + shown
            + ", sport od:sport:2 not read, null returned as the exception handling strategy is CATCH",
            line.Text);
        Assert.DoesNotContain('\n', line.Text);
        Assert.DoesNotContain('\r', line.Text);
    }

    [Fact]
    public async Task TheAvailableTournamentsShowALongSportIdOnOneLineUnderCatch()
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        SportDataProvider provider = Provider(world, ExceptionHandlingStrategy.CATCH, loggers);
        var sportId = new URN("od\n" + new string('p', 60), "sport\r" + new string('t', 60), 1);
        string shown = "od?" + new string('p', 60) + ":sport?" + new string('t', 29) + "…";
        Assert.Equal(100, shown.Length);
        world.Api.StartOutage(404);

#pragma warning disable VSTHRD103 // The synchronous member is under test.
        var tournaments = provider.GetAvailableTournaments(sportId, En);
#pragma warning restore VSTHRD103

        Assert.Null(tournaments);
        RecordedLine line = Assert.Single(loggers.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal(
            "tournaments of sport " + shown
            + " en not read, null returned as the exception handling strategy is CATCH",
            line.Text);
        Assert.DoesNotContain('\n', line.Text);
        Assert.DoesNotContain('\r', line.Text);
        RecordedRequest request = Assert.Single(world.Requests());
        Assert.Equal(HttpMethod.Get.Method, request.Method);
    }

    /// <summary>
    /// The sport data provider over its own entities, so that the strategy's log lines reach
    /// <paramref name="loggers"/>: the world's entities log to a null logger.
    /// </summary>
    private static SportDataProvider Provider(
        EntityWorld world,
        ExceptionHandlingStrategy strategy,
        RecordingLoggerFactory loggers)
    {
        var entities = new Entities(
            world.Matches,
            world.Profiles,
            world.Statuses,
            new Strategy(strategy, loggers.CreateLogger("Entities")),
            16);
        return new SportDataProvider(entities, world.Client, En, loggers.CreateLogger("SportDataProvider"));
    }

    /// <summary>
    /// A sport list whose first sport is <paramref name="first"/>: the cache holds only
    /// <see cref="ProfileCaches.Size"/> sports, so the sports after it push its entry out.
    /// </summary>
    private static string SportsWithFirstEvicted(URN first, string firstName)
    {
        var xml = new StringBuilder("<sports generated_at=\"2026-08-26T12:00:00\">");
        xml.Append("<sport id=\"").Append(first).Append("\" name=\"").Append(firstName)
            .Append("\" abbreviation=\"CS2\" icon_path=\"\"/>");
        for (int i = 0; i < ProfileCaches.Size; i++)
        {
            xml.Append("<sport id=\"od:sport:").Append(1000 + i)
                .Append("\" name=\"Sport ").Append(i).Append("\" abbreviation=\"S").Append(i)
                .Append("\" icon_path=\"\"/>");
        }

        xml.Append("</sports>");
        return xml.ToString();
    }

    private static string SportsXml(URN id, string name) =>
        "<sports generated_at=\"2026-08-26T12:00:00\">"
        + "<sport id=\"" + id + "\" name=\"" + name + "\" abbreviation=\"CS2\" icon_path=\"\"/>"
        + "</sports>";
}
