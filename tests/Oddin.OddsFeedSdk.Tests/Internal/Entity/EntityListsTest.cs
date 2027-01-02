using System.Collections.Concurrent;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The lists of members of tournaments and sports, and the warm-ups they queue, over the caches and the fake API.</summary>
public class EntityListsTest
{
    /// <summary>How many of the 4 workers <see cref="EntityWorld.WarmAsync"/> gives the side-loads run warm-ups at once.</summary>
    private const int IdleSlots = 2;

    [Fact]
    public async Task ATournamentsCompetitorIdsAreItsInfosInItsOrderAndLoadNoCompetitor()
    {
        // with the side-load workers, which a load the ids queued would reach
        await using var world = await EntityWorld.WarmAsync();
        world.Api.Respond(TournamentEn, 200, TwoCompetitorsInReverse());
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, Cs2, [En]);
        var view = Assert.IsType<TournamentView>(tournament);
        var token = TestContext.Current.CancellationToken;

        var ids = Assert.IsType<List<URN>>(await view.CompetitorIdsAsync(token));
        Assert.Equal(new[] { new URN("od:competitor:2"), new URN("od:competitor:1") }, ids);
        await DrainSideLoadsAsync(world);
        Assert.Single(world.Requests()); // the info, and no competitor's profile, in the background either
        Assert.Single(world.Requests("GET", TournamentEn));
        var competitors = Assert.IsType<List<ICompetitor>>(tournament.GetCompetitors());
        Assert.Equal(ids, competitors.Select(competitor => competitor.Id)); // the ids its competitors have
        await DrainSideLoadsAsync(world);
        ids.Clear();
        Assert.Equal(2, (await view.CompetitorIdsAsync(token))!.Count); // the caller's own list
    }

    [Fact]
    public async Task ATournamentsIconPathIsItsInfosInEveryLocale()
    {
        var info = Fixtures.Read("rest/tournament_info/tournament_info.xml");
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            TournamentEn,
            200,
            info.Replace("risk_tier=\"1\"", "risk_tier=\"1\" icon_path=\"/icons/tt.svg\"", StringComparison.Ordinal));
        world.Api.Respond(TournamentDe, 200, info);
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, Cs2, [En, De]);
        Assert.Empty(world.Requests()); // built, not loaded

        Assert.Equal("/icons/tt.svg", tournament.IconPath);
        Assert.Single(world.Requests("GET", TournamentEn));
        Assert.Single(world.Requests("GET", TournamentDe)); // and in German
    }

    [Fact]
    public async Task ATournamentWhoseInfoSendsNoIconPathHasNone()
    {
        await using var world = await EntityWorld.StartAsync();
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, Cs2, [En]);
        Assert.Null(tournament.IconPath);
    }

    [Fact]
    public async Task ATournamentWhoseInfoCannotLoadFailsItsIconPathAsItsOtherGetters()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await EntityWorld.StartAsync();
            world.Api.Respond(TournamentEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var tournament = world.Entities(strategy).Tournament(Tournament, Cs2, [En]);
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                var thrown = Assert.Throws<ItemNotFoundException>(() => tournament.IconPath);
                Assert.IsType<CommunicationException>(thrown.InnerException);
            }
            else
            {
                Assert.Null(tournament.IconPath);
            }
        }
    }

    [Fact]
    public async Task ATournamentWhoseInfoListsNoCompetitorsHasNoCompetitorIds()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(TournamentEn, 200, WithLength(Fixtures.Read("rest/tournament_info/tournament_info.xml")));
        var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, null, [En]);
        var view = Assert.IsType<TournamentView>(tournament);
        var ids = await view.CompetitorIdsAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(ids);
        Assert.Empty(ids);
        Assert.Empty(tournament.GetCompetitors()!);
    }

    [Fact]
    public async Task ATournamentWhoseInfoCannotLoadFailsItsCompetitorIdsAsItsCompetitors()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await EntityWorld.StartAsync();
            world.Api.Respond(TournamentEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var tournament = world.Entities(strategy).Tournament(Tournament, Cs2, [En]);
            var view = Assert.IsType<TournamentView>(tournament);
            var token = TestContext.Current.CancellationToken;
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                Assert.Throws<ItemNotFoundException>(() => tournament.GetCompetitors());
                var thrown = await Assert.ThrowsAsync<ItemNotFoundException>(
                    () => view.CompetitorIdsAsync(token).AsTask());
                Assert.IsType<CommunicationException>(thrown.InnerException);
            }
            else
            {
                Assert.Null(tournament.GetCompetitors());
                Assert.Null(await view.CompetitorIdsAsync(token));
            }
        }
    }

    [Fact]
    public async Task ATournamentListsManyCompetitorsWithoutWaitingForProfilesThatHang()
    {
        await using var world = await EntityWorld.WarmAsync();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            int many = 40;
            world.Api.Respond(TournamentEn, 200, TournamentListing(many));
            for (int i = 1; i <= many; i++)
            {
                world.Api.Respond(CompetitorProfileUrl(i), new Reply(200, Profile).After(hold.Task));
            }

            var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, Cs2, [En]);
            await tournament.GetNameAsync(En);
            var competitors = Assert.IsType<List<ICompetitor>>(
                await Task.Run(() => tournament.GetCompetitors()).OrHang("the competitors"));
            Assert.Equal(many, competitors.Count);
            Assert.False(hold.Task.IsCompleted); // returned without waiting for a profile
        }
        finally
        {
            hold.TrySetResult();
        }
    }

    [Fact]
    public async Task AMemberIsQueuedForItsWarmUpOnceAtATime()
    {
        await using var world = await EntityWorld.StartAsync(sideLoadWorkers: 1);
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        int loads = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Load(string member, CultureInfo locale, Deadline deadline, CancellationToken token)
        {
            Interlocked.Increment(ref loads);
            started.TrySetResult();
            return release.Task;
        }

        entities.WarmEach(["one"], [En], (_, _) => false, Load);
        entities.WarmEach(["one"], [En], (_, _) => false, Load);
        await started.Task.OrHang("the warm load to start");
        Assert.Equal(1, Volatile.Read(ref loads)); // queued once while the first was queued or running
        release.SetResult();
        await AwaitIdleAsync(world);
        Assert.Equal(1, Volatile.Read(ref loads));
        entities.WarmEach(["one"], [En], (_, _) => false, Load);
        await AwaitIdleAsync(world);
        Assert.Equal(2, Volatile.Read(ref loads)); // queued again once it ended
    }

    [Fact]
    public async Task AMemberWhoseWarmUpFailedIsQueuedAgainByALaterList()
    {
        await using var world = await EntityWorld.StartAsync(sideLoadWorkers: 1);
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        int loads = 0;
        Task Load(string member, CultureInfo locale, Deadline deadline, CancellationToken token)
        {
            Interlocked.Increment(ref loads);
            throw new InvalidOperationException("the API said no");
        }

        entities.WarmEach(["one"], [En], (_, _) => false, Load);
        await AwaitIdleAsync(world);
        Assert.Equal(1, world.SideLoads.Failed);
        entities.WarmEach(["one"], [En], (_, _) => false, Load);
        await AwaitIdleAsync(world);
        Assert.Equal(2, world.SideLoads.Failed);
        Assert.Equal(2, Volatile.Read(ref loads)); // not left marked as under way
    }

    [Fact]
    public async Task ThePerLocaleMapsAreANewOneTheCallerCanChange()
    {
        await using var world = await EntityWorld.StartAsync();
        var competitor = world.Entities(ExceptionHandlingStrategy.THROW).Competitor(Competitor, [En]);
        var names = Assert.IsAssignableFrom<IDictionary<CultureInfo, string>>(competitor.Names);
        names[De] = "added by the client";
        var countries = Assert.IsAssignableFrom<IDictionary<CultureInfo, string>>(competitor.Countries);
        countries.Clear();
        AssertMap(new (CultureInfo, string)[] { (En, "Team Alpha") }, competitor.Names); // its own copy
        AssertMap(new (CultureInfo, string)[] { (En, "Czechia") }, competitor.Countries);
    }

    [Fact]
    public async Task AMemberAFullQueueDroppedIsQueuedByALaterList()
    {
        // one warm-up runs at a time with two workers, and the idle queue holds one more
        await using var world = await EntityWorld.WithSideLoadsAsync(1, 2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var droppedRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        Task Load(string member, CultureInfo locale, Deadline deadline, CancellationToken token)
        {
            ran[member] = 0;
            if (member == "running")
            {
                running.TrySetResult();
            }

            if (member == "queued")
            {
                queuedRan.TrySetResult();
            }

            if (member == "dropped")
            {
                droppedRan.TrySetResult();
            }

            return release.Task;
        }

        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        entities.WarmEach(["running"], [En], (_, _) => false, Load);
        await running.Task.OrHang("the warm-up to start");
        entities.WarmEach(["queued", "dropped"], [En], (_, _) => false, Load);
        Assert.Equal(1, world.SideLoads.Dropped); // no room for the third

        release.SetResult();
        await queuedRan.Task.OrHang("the queued warm-up");
        entities.WarmEach(["dropped"], [En], (_, _) => false, Load);
        await droppedRan.Task.OrHang("the dropped warm-up");
        Assert.True(ran.ContainsKey("dropped")); // not left marked as queued
    }

    [Fact]
    public async Task AMatchAndATournamentWarmOneCompetitorOnce()
    {
        // one idle worker is held, so the warm-ups wait in its queue, which holds one
        await using var world = await EntityWorld.WithSideLoadsAsync(1, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(world.SideLoads.OfferWhenIdle(async (_, cancellation) =>
            {
                holding.TrySetResult();
                await release.Task.WaitAsync(cancellation).ConfigureAwait(false);
            }));
            await holding.Task.OrHang("the held idle worker");
            var competitor = new URN("od:competitor:1");
            world.Api.Respond(TournamentEn, 200, TournamentListing(1));
            world.Api.Respond(
                "/v1/sports/en/sport_events/od:match:198314/summary",
                200,
                "<match_summary generated_at=\"2026-08-26T12:00:00\">"
                + "<sport_event id=\"od:match:198314\" name=\"One\" scheduled=\"2026-08-26T18:00:00\" status=\"not_started\">"
                + "<competitors>"
                + "<competitor id=\"od:competitor:1\" name=\"One\" abbreviation=\"T1\" underage=\"0\" qualifier=\"home\"/>"
                + "</competitors></sport_event></match_summary>");
            var entities = world.Entities(ExceptionHandlingStrategy.THROW);
            var tournament = entities.Tournament(Tournament, Cs2, [En]);
            Assert.Equal(new[] { competitor }, tournament.GetCompetitors()!.Select(competitor => competitor.Id));
            var match = entities.Match(new URN("od:match:198314"), [En]);
            Assert.Equal(new[] { competitor }, match.Competitors.Select(competitor => competitor.Id));
            Assert.Equal(0, world.SideLoads.Dropped); // the match's list queued no second warm-up of it
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ABurstOfMemberWarmUpsLeavesRoomForAMessagesPreload()
    {
        await using var world = await EntityWorld.WarmAsync();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            int many = 40;
            world.Api.Respond(TournamentEn, 200, TournamentListing(many));
            for (int i = 1; i <= many; i++)
            {
                world.Api.Respond(CompetitorProfileUrl(i), new Reply(200, Profile).After(hold.Task));
            }

            var tournament = world.Entities(ExceptionHandlingStrategy.THROW).Tournament(Tournament, Cs2, [En]);
            var competitors = Assert.IsType<List<ICompetitor>>(
                await Task.Run(() => tournament.GetCompetitors()).OrHang("the competitors"));
            Assert.Equal(many, competitors.Count);
            await world.Api.AwaitRequestAsync("GET", CompetitorProfileUrl(1)).OrHang("the first competitor's profile");

            const string summary = "/v1/sports/en/sport_events/od:match:198314/summary";
            world.Matches.Preload(new URN("od:match:198314"), [En]);
            await world.Api.AwaitRequestAsync("GET", summary).OrHang("the preload's request");
            Assert.False(hold.Task.IsCompleted); // the preload ran on a worker the warm-ups left free
            Assert.Equal(0, world.SideLoads.Dropped); // nor was it dropped
        }
        finally
        {
            hold.TrySetResult();
        }
    }

    [Fact]
    public async Task ASportReadsTheSportListAndItsTournamentsLoadNothingUntilRead()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            SportsDe,
            200,
            Fixtures.Read("rest/sports/sports.xml")
                .Replace("Counter-Strike 2", "Gegenschlag 2", StringComparison.Ordinal));
        var sport = world.Entities(ExceptionHandlingStrategy.THROW).Sport(Cs2, [En, De]);
#pragma warning disable CS0618 // The reference id is read, to show it loads nothing.
        Assert.Null(sport.RefId);
#pragma warning restore CS0618
        Assert.Empty(world.Requests());
        AssertMap(new (CultureInfo, string)[] { (En, "Counter-Strike 2"), (De, "Gegenschlag 2") }, sport.Names);
        var view = Assert.IsType<SportView>(sport);
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("CS2", await view.AbbreviationAsync(En, token));
        Assert.Equal("/icons/cs2.svg", sport.IconPath); // .NET reads the icon from the first locale's list

        var tournaments = Assert.IsType<List<ITournament>>(sport.Tournaments);
        Assert.Equal(
            new[] { Tournament, new URN("od:tournament:1043") },
            tournaments.Select(tournament => tournament.Id));
        Assert.Equal(Cs2, await tournaments[0].GetSportIdAsync());
        Assert.Single(world.Requests("GET", Cs2TournamentsEn));
        Assert.Empty(world.Requests("GET", Cs2TournamentsDe)); // the first locale's list is the list
        Assert.Empty(world.Requests("GET", TournamentEn)); // a tournament loads when read
    }

    [Fact]
    public async Task ASportsTournamentIdsAreItsListsInItsOrderAndBuildAndLoadNoTournament()
    {
        await using var world = await EntityWorld.StartAsync();
        var sport = Assert.IsType<SportView>(world.Entities(ExceptionHandlingStrategy.THROW).Sport(Cs2, [En, De]));
        var token = TestContext.Current.CancellationToken;

        var ids = Assert.IsType<List<URN>>(await sport.TournamentIdsAsync(token));
        Assert.Equal(new[] { Tournament, new URN("od:tournament:1043") }, ids);
        Assert.Single(world.Requests()); // the first locale's tournament list, and no tournament's info
        Assert.Single(world.Requests("GET", Cs2TournamentsEn));
        var tournaments = Assert.IsType<List<ITournament>>(sport.Tournaments);
        Assert.Equal(ids, tournaments.Select(tournament => tournament.Id)); // the ids its tournaments have
        ids.Clear();
        Assert.Equal(2, (await sport.TournamentIdsAsync(token))!.Count); // the caller's own list
    }

    [Fact]
    public async Task ASportTheApiListsNoTournamentsForHasNoTournamentIds()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(Cs2TournamentsEn, 200, NoTournamentsList());
        var sport = Assert.IsType<SportView>(world.Entities(ExceptionHandlingStrategy.THROW).Sport(Cs2, [En]));
        var ids = await sport.TournamentIdsAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(ids);
        Assert.Empty(ids);
        Assert.Empty(sport.Tournaments!);
    }

    [Fact]
    public async Task ASportWhoseTournamentListCannotLoadFailsItsTournamentIdsAsItsTournaments()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await EntityWorld.StartAsync();
            world.Api.Respond(Cs2TournamentsEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var sport = world.Entities(strategy).Sport(Cs2, [En]);
            var view = Assert.IsType<SportView>(sport);
            var token = TestContext.Current.CancellationToken;
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                Assert.Throws<ItemNotFoundException>(() => sport.Tournaments);
                var thrown = await Assert.ThrowsAsync<ItemNotFoundException>(
                    () => view.TournamentIdsAsync(token).AsTask());
                Assert.IsType<CommunicationException>(thrown.InnerException);
            }
            else
            {
                Assert.Null(sport.Tournaments);
                Assert.Null(await view.TournamentIdsAsync(token));
            }
        }
    }

    [Fact]
    public async Task ASportTheListDoesNotNameIsNotFound()
    {
        await using (var world = await EntityWorld.StartAsync())
        {
            var sport = world.Entities(ExceptionHandlingStrategy.THROW).Sport(new URN("od:sport:99"), [En]);
            Assert.Throws<ItemNotFoundException>(() => sport.GetName(En));
            Assert.Single(world.Requests("GET", SportsEn));
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            Assert.Null(world.Entities(ExceptionHandlingStrategy.CATCH).Sport(new URN("od:sport:99"), [En]).GetName(En));
        }
    }

    [Fact]
    public async Task AnEntityIsReadInOneLocaleAtLeastAndEachLocaleOnce()
    {
        await using var world = await EntityWorld.StartAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        Assert.Throws<ArgumentException>(() => entities.Competitor(Competitor, []));
        AssertMap(new (CultureInfo, string)[] { (En, "Team Alpha") }, entities.Competitor(Competitor, [En, En]).Names);
        Assert.Single(world.Requests("GET", ProfileEn));
    }

    /// <summary>
    /// Returns once every warm-up queued so far has run to its end. They run on the side-loads' idle
    /// slots, in the order queued: as many loads as there are slots are queued behind them, and each
    /// waits for the others, so all of them run at once only when every slot is free of the loads
    /// from before. A request a load made is in the API's log by then.
    /// </summary>
    private static async Task DrainSideLoadsAsync(EntityWorld world)
    {
        int left = IdleSlots;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (int slot = 0; slot < IdleSlots; slot++)
        {
            Assert.True(world.SideLoads.OfferWhenIdle((_, _) =>
            {
                if (Interlocked.Decrement(ref left) == 0)
                {
                    arrived.TrySetResult();
                }

                return arrived.Task;
            }));
        }

        await arrived.Task.OrHang("every idle slot of the side-loads free");
    }

    /// <summary>Waits until the one worker has ended everything queued before.</summary>
    private static async Task AwaitIdleAsync(EntityWorld world)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(world.SideLoads.OfferWhenIdle((_, _) =>
        {
            reached.TrySetResult();
            return Task.CompletedTask;
        }));
        await reached.Task.OrHang("the side-loads before");
    }

    private static string TwoCompetitorsInReverse() =>
        Fixtures.Read("rest/tournament_info/tournament_info.xml").Replace(
            "</tournament>",
            "<competitors><competitor id=\"od:competitor:2\" name=\"Two\" abbreviation=\"T2\""
            + " underage=\"0\"/><competitor id=\"od:competitor:1\" name=\"One\""
            + " abbreviation=\"T1\" underage=\"0\"/></competitors></tournament>",
            StringComparison.Ordinal);

    private static string NoTournamentsList() =>
        "<sport_tournaments generated_at=\"2026-08-26T12:00:00\">"
        + "<sport id=\"od:sport:2\" name=\"Counter-Strike 2\" abbreviation=\"CS2\"/>"
        + "</sport_tournaments>";
}
