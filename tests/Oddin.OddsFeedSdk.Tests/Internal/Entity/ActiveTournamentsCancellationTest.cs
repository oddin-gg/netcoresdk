using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>Cancelling a caller of the active tournaments: only its wait ends, never the shared fetch.</summary>
public class ActiveTournamentsCancellationTest
{
    private static readonly URN SecondTournament = new("od:tournament:1043");
    private const string LolTournamentsEn = "/v1/sports/en/sports/od:sport:1/tournaments";
    private const string Cs2TournamentsEn = "/v1/sports/en/sports/od:sport:2/tournaments";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingWhileTheTournamentsLoadEndsOnlyTheWaitAndTheFetchIsShared(bool byName)
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string list = Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml");
            world.Api.Respond(LolTournamentsEn, new Reply(200, list).After(release.Task));
            world.Api.Respond(Cs2TournamentsEn, new Reply(200, list).After(release.Task));
            ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
            IAsyncSportDataProvider async = (IAsyncSportDataProvider)provider;
            using var cancel = new CancellationTokenSource();
            Task<IEnumerable<ITournament>> call = byName
                ? async.GetActiveTournamentsAsync(
                    name: "Counter-Strike 2",
                    culture: null,
                    cancellationToken: cancel.Token)
                : async.GetActiveTournamentsAsync(culture: null, cancellationToken: cancel.Token);
            if (byName)
            {
                await world.Api.AwaitRequestAsync("GET", Cs2TournamentsEn).OrHang("the sport's list");
            }
            else
            {
                await world.Api.AwaitRequestAsync("GET", LolTournamentsEn).OrHang("the first sport's list");
                await world.Api.AwaitRequestAsync("GET", Cs2TournamentsEn).OrHang("the second sport's list");
            }

            await cancel.CancelAsync();
            OperationCanceledException stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => call.OrHang("the cancelled active tournaments"));
            Assert.Equal(cancel.Token, stopped.CancellationToken);

            release.TrySetResult();
            Task<IEnumerable<ITournament>> again = byName
                ? async.GetActiveTournamentsAsync(
                    name: "Counter-Strike 2",
                    culture: null,
                    cancellationToken: CancellationToken.None)
                : async.GetActiveTournamentsAsync(culture: null, cancellationToken: CancellationToken.None);
            var tournaments = (await again.OrHang("the active tournaments again")).ToList();
            Assert.Equal(new[] { Tournament, SecondTournament }, tournaments.Select(tournament => tournament.Id));
            Assert.Single(world.Requests("GET", Cs2TournamentsEn));
            if (byName)
            {
                Assert.Empty(world.Requests("GET", LolTournamentsEn));
            }
            else
            {
                Assert.Single(world.Requests("GET", LolTournamentsEn));
            }
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task TheCallerOfAllSportsGetsItsCancellationAndTheWaitsForTheSportsEnd()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string list = Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml");
            world.Api.Respond(LolTournamentsEn, new Reply(200, list).After(release.Task));
            world.Api.Respond(Cs2TournamentsEn, new Reply(200, list).After(release.Task));
            ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
            IAsyncSportDataProvider async = (IAsyncSportDataProvider)provider;
            using var cancel = new CancellationTokenSource();
            Task<IEnumerable<ITournament>> call = async.GetActiveTournamentsAsync(
                culture: null,
                cancellationToken: cancel.Token);
            await world.Api.AwaitRequestAsync("GET", LolTournamentsEn).OrHang("the first sport's list");
            await world.Api.AwaitRequestAsync("GET", Cs2TournamentsEn).OrHang("the second sport's list");
            // the sport list's own wait ended before the sports' lists were asked for; only the
            // LoadAsync waits hold a timer longer than the fetch's deadline (deadline plus the margin)
            await world.Time.WaitForDisposedTimersAsync(
                1,
                EntityWorld.Timeout,
                "the sport list's wait to end");

            await cancel.CancelAsync();
            OperationCanceledException stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => call.OrHang("the cancelled active tournaments"));
            Assert.Equal(cancel.Token, stopped.CancellationToken);
            await world.Time.WaitForDisposedTimersAsync(
                3,
                EntityWorld.Timeout,
                "the waits of both sports to end");

            release.TrySetResult();
            var tournaments = (await async.GetActiveTournamentsAsync(
                culture: null,
                cancellationToken: CancellationToken.None).OrHang("the active tournaments again")).ToList();
            Assert.Equal(new[] { Tournament, SecondTournament }, tournaments.Select(tournament => tournament.Id));
            Assert.Single(world.Requests("GET", LolTournamentsEn));
            Assert.Single(world.Requests("GET", Cs2TournamentsEn));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingWhileTheSportListLoadsEndsTheWaitAndTheFetchIsShared(bool byName)
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            world.Api.Respond(
                SportsEn,
                new Reply(200, Fixtures.Read("rest/sports/sports.xml")).After(release.Task));
            ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
            IAsyncSportDataProvider async = (IAsyncSportDataProvider)provider;
            using var cancel = new CancellationTokenSource();
            Task<IEnumerable<ITournament>> call = byName
                ? async.GetActiveTournamentsAsync(
                    name: "Counter-Strike 2",
                    culture: null,
                    cancellationToken: cancel.Token)
                : async.GetActiveTournamentsAsync(culture: null, cancellationToken: cancel.Token);
            await world.Api.AwaitRequestAsync("GET", SportsEn).OrHang("the sport list");

            await cancel.CancelAsync();
            OperationCanceledException stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => call.OrHang("the cancelled active tournaments"));
            Assert.Equal(cancel.Token, stopped.CancellationToken);
            await world.Time.WaitForDisposedTimersAsync(
                1,
                EntityWorld.Timeout,
                "the wait for the sport list to end");

            release.TrySetResult();
            Task<IEnumerable<ITournament>> again = byName
                ? async.GetActiveTournamentsAsync(
                    name: "Counter-Strike 2",
                    culture: null,
                    cancellationToken: CancellationToken.None)
                : async.GetActiveTournamentsAsync(culture: null, cancellationToken: CancellationToken.None);
            var tournaments = (await again.OrHang("the active tournaments again")).ToList();
            Assert.Equal(new[] { Tournament, SecondTournament }, tournaments.Select(tournament => tournament.Id));
            Assert.Single(world.Requests("GET", SportsEn));
            Assert.Single(world.Requests("GET", Cs2TournamentsEn));
            if (!byName)
            {
                Assert.Single(world.Requests("GET", LolTournamentsEn));
            }
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task CancellingWhileTheNamedSportsEntryLoadsEndsTheWait()
    {
        // CacheSizes has no size for sports; the sport cache holds ProfileCaches.Size entries, so a list
        // of one more sport drops the first, and the name overload finds that listed sport missing and
        // loads the sport list again.
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var sports = new StringBuilder("<sports generated_at=\"2026-08-26T12:00:00\">");
            for (var i = 1; i <= ProfileCaches.Size + 1; i++)
            {
                string name = i == 1 ? "Counter-Strike 2" : "Sport " + i.ToString(CultureInfo.InvariantCulture);
                sports.Append(
                    CultureInfo.InvariantCulture,
                    $"<sport id=\"od:sport:{i}\" name=\"{name}\" abbreviation=\"S{i}\" icon_path=\"\"/>");
            }

            sports.Append("</sports>");
            string list = sports.ToString();
            world.Api.Respond(SportsEn, new Reply(200, list), new Reply(200, list).After(release.Task));
            ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
            IAsyncSportDataProvider async = (IAsyncSportDataProvider)provider;
            using var cancel = new CancellationTokenSource();
            Task<IEnumerable<ITournament>> call = async.GetActiveTournamentsAsync(
                name: "Counter-Strike 2",
                culture: null,
                cancellationToken: cancel.Token);
            await world.Api.AwaitRequestsAsync("GET", SportsEn, 2).OrHang("the second sport list answer");

            await cancel.CancelAsync();
            OperationCanceledException stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => call.OrHang("the cancelled active tournaments"));
            Assert.Equal(cancel.Token, stopped.CancellationToken);
            // the first list's wait ended before the name was looked for; the second is this one
            await world.Time.WaitForDisposedTimersAsync(
                2,
                EntityWorld.Timeout,
                "the wait for the named sport's entry to end");
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
