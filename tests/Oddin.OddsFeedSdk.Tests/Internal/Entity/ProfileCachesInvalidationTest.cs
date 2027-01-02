using System.Globalization;
using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>
/// A change forgets the loads from before it: a read that starts after the change returned joins no
/// load from before, and an answer from before, released last, changes nothing.
/// </summary>
public class ProfileCachesInvalidationTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly URN Competitor = new("od:competitor:47214");
    private static readonly URN Player = new("od:player:9001");
    private static readonly URN Tournament = new("od:tournament:1042");
    private static readonly URN Lol = new("od:sport:1");
    private static readonly URN Cs2 = new("od:sport:2");
    private const string CompetitorProfileEn = "/v1/sports/en/competitors/od:competitor:47214/profile";
    private const string PlayerProfileEn = "/v1/sports/en/players/od:player:9001/profile";
    private const string TournamentInfoEn = "/v1/sports/en/tournaments/od:tournament:1042/info";
    private const string SportsEn = "/v1/sports/en/sports";
    private const string LolTournamentsEn = "/v1/sports/en/sports/od:sport:1/tournaments";
    private const string CompetitorProfileDe = "/v1/sports/de/competitors/od:competitor:47214/profile";
    private const string PlayerProfileDe = "/v1/sports/de/players/od:player:9001/profile";
    private const string TournamentInfoDe = "/v1/sports/de/tournaments/od:tournament:1042/info";
    private const string SportsDe = "/v1/sports/de/sports";
    private const string LolTournamentsDe = "/v1/sports/de/sports/od:sport:1/tournaments";

    [Fact]
    public async Task AClearCompetitorForgetsALoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var (first, release) = await StartHeldLoad(
            world,
            CompetitorProfileEn,
            CompetitorOlder(),
            CompetitorNewer(),
            () => caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask());
        caches.ClearCompetitor(Competitor);
        Entry second = await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask()
            .OrHang("the competitor read after the clear");
        Assert.Equal("Team Alpha Again", second.Get(CompetitorName, En));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Team Alpha Again", (await first.OrHang("the first read")).Get(CompetitorName, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Team Alpha Again", caches.CachedCompetitor(Competitor)!.Get(CompetitorName, En));
        Assert.Equal("Player One Again", caches.CachedPlayer(Player)!.Get(PlayerName, En));
        Assert.Equal("League of Legends Again", caches.CachedSport(Lol)!.Get(SportName, En));
        Assert.Equal(
            "Team Alpha Again",
            (await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask().OrHang("the competitor read again"))
                .Get(CompetitorName, En));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
    }

    [Fact]
    public async Task AClearPlayerForgetsALoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/player/player_profile.xml");
        string newer = older.Replace("Player One", "Player Uno", StringComparison.Ordinal);
        var (first, release) = await StartHeldLoad(
            world,
            PlayerProfileEn,
            older,
            newer,
            () => caches.PlayerAsync(Player, En, cancellation: token).AsTask());
        caches.ClearPlayer(Player);
        Entry second = await caches.PlayerAsync(Player, En, cancellation: token).AsTask()
            .OrHang("the player read after the clear");
        Assert.Equal("Player Uno", second.Get(PlayerName, En));
        Assert.Equal(2, world.Requests("GET", PlayerProfileEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Player Uno", (await first.OrHang("the first read")).Get(PlayerName, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Player Uno", caches.CachedPlayer(Player)!.Get(PlayerName, En));
        Assert.Equal(
            "Player Uno",
            (await caches.PlayerAsync(Player, En, cancellation: token).AsTask().OrHang("the player read again"))
                .Get(PlayerName, En));
        Assert.Equal(2, world.Requests("GET", PlayerProfileEn).Count);
    }

    [Fact]
    public async Task AClearTournamentForgetsALoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/tournament_info/tournament_info.xml");
        string newer = older
            .Replace("Test Tournament", "Test Again", StringComparison.Ordinal)
            .Replace("League of Legends", "League of Legends Again", StringComparison.Ordinal);
        var (first, release) = await StartHeldLoad(
            world,
            TournamentInfoEn,
            older,
            newer,
            () => caches.TournamentAsync(Tournament, En, cancellation: token).AsTask());
        caches.ClearTournament(Tournament);
        Entry second = await caches.TournamentAsync(Tournament, En, cancellation: token).AsTask()
            .OrHang("the tournament read after the clear");
        Assert.Equal("Test Again", second.Get(TournamentName, En));
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Test Again", (await first.OrHang("the first read")).Get(TournamentName, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Test Again", caches.CachedTournament(Tournament)!.Get(TournamentName, En));
        Assert.Equal("League of Legends Again", caches.CachedSport(Lol)!.Get(SportName, En));
        Assert.Equal(
            "Test Again",
            (await caches.TournamentAsync(Tournament, En, cancellation: token).AsTask().OrHang("the tournament read again"))
                .Get(TournamentName, En));
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
    }

    [Fact]
    public async Task AClearSportForgetsItsTournamentListLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml");
        string newer = older.Replace("od:tournament:1042", "od:tournament:7", StringComparison.Ordinal);
        var (first, release) = await StartHeldLoad(
            world,
            LolTournamentsEn,
            older,
            newer,
            () => caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask());
        caches.ClearSport(Lol);
        Entry second = await caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask()
            .OrHang("the sport tournaments read after the clear");
        Assert.Equal(
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") },
            second.Get(SportTournaments, null));
        Assert.Equal(2, world.Requests("GET", LolTournamentsEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal(
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") },
            (await first.OrHang("the first read")).Get(SportTournaments, null));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Null(caches.CachedTournament(new URN("od:tournament:1042")));
        Assert.NotNull(caches.CachedTournament(new URN("od:tournament:7")));
        Assert.Equal(
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") },
            caches.CachedSport(Lol)!.Get(SportTournaments, null));
        Assert.Equal(2, world.Requests("GET", LolTournamentsEn).Count);
    }

    [Fact]
    public async Task AClearSportForgetsEverySportListLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/sports/sports.xml");
        string newer = SportListNewer(older);
        var (first, release) = await StartHeldLoad(
            world,
            SportsEn,
            older,
            newer,
            () => caches.SportsAsync(En, cancellation: token).AsTask());
        caches.ClearSport(Lol);
        IReadOnlyList<URN> second = await caches.SportsAsync(En, cancellation: token).AsTask()
            .OrHang("the sport list read after the clear");
        Assert.Equal(new[] { Lol }, second);
        Assert.Equal(
            "League of Legends Again",
            (await caches.SportAsync(Lol, En, cancellation: token).AsTask().OrHang("the sport read after the clear"))
                .Get(SportName, En));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal(new[] { Lol }, await first.OrHang("the first read"));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal(new[] { Lol }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list again"));
        Assert.Equal("League of Legends Again", caches.CachedSport(Lol)!.Get(SportName, En));
        Assert.Null(caches.CachedSport(Cs2));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task AClearForgetsACompetitorLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var (first, release) = await StartHeldLoad(
            world,
            CompetitorProfileEn,
            CompetitorOlder(),
            CompetitorNewer(),
            () => caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask());
        caches.Clear();
        Entry second = await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask()
            .OrHang("the competitor read after the clear");
        Assert.Equal("Team Alpha Again", second.Get(CompetitorName, En));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Team Alpha Again", (await first.OrHang("the first read")).Get(CompetitorName, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Team Alpha Again", caches.CachedCompetitor(Competitor)!.Get(CompetitorName, En));
        Assert.Equal("Player One Again", caches.CachedPlayer(Player)!.Get(PlayerName, En));
        Assert.Equal("League of Legends Again", caches.CachedSport(Lol)!.Get(SportName, En));
        Assert.Equal(
            "Team Alpha Again",
            (await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask().OrHang("the competitor read again"))
                .Get(CompetitorName, En));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
    }

    [Fact]
    public async Task AClearForgetsAPlayerLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/player/player_profile.xml");
        string newer = older.Replace("Player One", "Player Uno", StringComparison.Ordinal);
        var (first, release) = await StartHeldLoad(
            world,
            PlayerProfileEn,
            older,
            newer,
            () => caches.PlayerAsync(Player, En, cancellation: token).AsTask());
        caches.Clear();
        Entry second = await caches.PlayerAsync(Player, En, cancellation: token).AsTask()
            .OrHang("the player read after the clear");
        Assert.Equal("Player Uno", second.Get(PlayerName, En));
        Assert.Equal(2, world.Requests("GET", PlayerProfileEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Player Uno", (await first.OrHang("the first read")).Get(PlayerName, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Player Uno", caches.CachedPlayer(Player)!.Get(PlayerName, En));
        Assert.Equal(
            "Player Uno",
            (await caches.PlayerAsync(Player, En, cancellation: token).AsTask().OrHang("the player read again"))
                .Get(PlayerName, En));
        Assert.Equal(2, world.Requests("GET", PlayerProfileEn).Count);
    }

    [Fact]
    public async Task AClearForgetsATournamentLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/tournament_info/tournament_info.xml");
        string newer = older
            .Replace("Test Tournament", "Test Again", StringComparison.Ordinal)
            .Replace("League of Legends", "League of Legends Again", StringComparison.Ordinal);
        var (first, release) = await StartHeldLoad(
            world,
            TournamentInfoEn,
            older,
            newer,
            () => caches.TournamentAsync(Tournament, En, cancellation: token).AsTask());
        caches.Clear();
        Entry second = await caches.TournamentAsync(Tournament, En, cancellation: token).AsTask()
            .OrHang("the tournament read after the clear");
        Assert.Equal("Test Again", second.Get(TournamentName, En));
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Test Again", (await first.OrHang("the first read")).Get(TournamentName, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Test Again", caches.CachedTournament(Tournament)!.Get(TournamentName, En));
        Assert.Equal("League of Legends Again", caches.CachedSport(Lol)!.Get(SportName, En));
        Assert.Equal(
            "Test Again",
            (await caches.TournamentAsync(Tournament, En, cancellation: token).AsTask().OrHang("the tournament read again"))
                .Get(TournamentName, En));
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
    }

    [Fact]
    public async Task AClearForgetsASportTournamentsLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml");
        string newer = older.Replace("od:tournament:1042", "od:tournament:7", StringComparison.Ordinal);
        var (first, release) = await StartHeldLoad(
            world,
            LolTournamentsEn,
            older,
            newer,
            () => caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask());
        caches.Clear();
        Entry second = await caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask()
            .OrHang("the sport tournaments read after the clear");
        Assert.Equal(
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") },
            second.Get(SportTournaments, null));
        Assert.Equal(2, world.Requests("GET", LolTournamentsEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal(
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") },
            (await first.OrHang("the first read")).Get(SportTournaments, null));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Null(caches.CachedTournament(new URN("od:tournament:1042")));
        Assert.NotNull(caches.CachedTournament(new URN("od:tournament:7")));
        Assert.Equal(
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") },
            caches.CachedSport(Lol)!.Get(SportTournaments, null));
        Assert.Equal(2, world.Requests("GET", LolTournamentsEn).Count);
    }

    [Fact]
    public async Task AClearForgetsASportListLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/sports/sports.xml");
        string newer = SportListNewer(older);
        var (first, release) = await StartHeldLoad(
            world,
            SportsEn,
            older,
            newer,
            () => caches.SportsAsync(En, cancellation: token).AsTask());
        caches.Clear();
        IReadOnlyList<URN> second = await caches.SportsAsync(En, cancellation: token).AsTask()
            .OrHang("the sport list read after the clear");
        Assert.Equal(new[] { Lol }, second);
        Assert.Equal(
            "League of Legends Again",
            (await caches.SportAsync(Lol, En, cancellation: token).AsTask().OrHang("the sport read after the clear"))
                .Get(SportName, En));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal(new[] { Lol }, await first.OrHang("the first read"));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal(new[] { Lol }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list again"));
        Assert.Equal("League of Legends Again", caches.CachedSport(Lol)!.Get(SportName, En));
        Assert.Null(caches.CachedSport(Cs2));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ASportListAClearOvertookIsNeverServed()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/sports/sports.xml");
        string newer = SportListNewer(older);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            SportsEn,
            new Reply(200, older).After(release.Task),
            new Reply(200, newer));
        var loading = caches.SportsAsync(En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportsEn);
        caches.Clear();
        release.TrySetResult();
        IReadOnlyList<URN> served = await loading.OrHang("the overtaken list read");
        Assert.Equal(new[] { Lol }, served);
        Assert.Equal(new[] { Lol }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list after the overtaken load"));
        Assert.Equal(
            "League of Legends Again",
            (await caches.SportAsync(Lol, En, cancellation: token).AsTask().OrHang("the sport after the overtaken load"))
                .Get(SportName, En));
        Assert.Null(caches.CachedSport(Cs2));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ASportListLoadedBeforeAClearIsNotServedAfterIt()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string older = Fixtures.Read("rest/sports/sports.xml");
        string newer = SportListNewer(older);
        world.Api.Respond(SportsEn, new Reply(200, older), new Reply(200, newer));
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the first sport list"));
        caches.Clear();
        Assert.Equal(new[] { Lol }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list after the clear"));
        Assert.Equal(
            "League of Legends Again",
            (await caches.SportAsync(Lol, En, cancellation: token).AsTask().OrHang("the sport after the clear"))
                .Get(SportName, En));
        Assert.Null((await caches.SportAsync(Cs2, En, cancellation: token).AsTask().OrHang("the sport not in the list"))
            .Get(SportName, En));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task AFreshReadOfEachOfTheSixMethodsCompletesSynchronouslyAndSendsNoRequest()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        world.Api.Respond(PlayerProfileEn, 200, Fixtures.Read("rest/player/player_profile.xml"));
        world.Api.Respond(TournamentInfoEn, 200, Fixtures.Read("rest/tournament_info/tournament_info.xml"));
        world.Api.Respond(SportsEn, 200, Fixtures.Read("rest/sports/sports.xml"));
        world.Api.Respond(LolTournamentsEn, 200, Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml"));
        await caches.CompetitorAsync(Competitor, En, cancellation: token);
        await caches.PlayerAsync(Player, En, cancellation: token);
        await caches.TournamentAsync(Tournament, En, cancellation: token);
        await caches.SportTournamentsAsync(Lol, En, cancellation: token);
        await caches.SportsAsync(En, cancellation: token);
        await caches.SportAsync(Cs2, En, cancellation: token);
        int requests = world.Requests().Count;

        ValueTask<Entry> competitor = caches.CompetitorAsync(Competitor, En, cancellation: token);
        Assert.True(competitor.IsCompletedSuccessfully);
        Assert.Equal("Team Alpha", (await competitor).Get(CompetitorName, En));

        ValueTask<Entry> player = caches.PlayerAsync(Player, En, cancellation: token);
        Assert.True(player.IsCompletedSuccessfully);
        Assert.Equal("Player One", (await player).Get(PlayerName, En));

        ValueTask<Entry> tournament = caches.TournamentAsync(Tournament, En, cancellation: token);
        Assert.True(tournament.IsCompletedSuccessfully);
        Assert.Equal("Test Tournament", (await tournament).Get(TournamentName, En));

        ValueTask<Entry> sport = caches.SportAsync(Cs2, En, cancellation: token);
        Assert.True(sport.IsCompletedSuccessfully);
        Assert.Equal("Counter-Strike 2", (await sport).Get(SportName, En));

        ValueTask<Entry> sportTournaments = caches.SportTournamentsAsync(Lol, En, cancellation: token);
        Assert.True(sportTournaments.IsCompletedSuccessfully);
        Assert.Equal(
            new[] { Tournament, new URN("od:tournament:1043") },
            (await sportTournaments).Get(SportTournaments, null));

        ValueTask<IReadOnlyList<URN>> sports = caches.SportsAsync(En, cancellation: token);
        Assert.True(sports.IsCompletedSuccessfully);
        Assert.Equal(new[] { Lol, Cs2 }, await sports);

        Assert.Equal(requests, world.Requests().Count);
    }

    [Fact]
    public async Task ACancelledCallerEndsItsOwnWaitAndAnotherCallerOfTheSameLoadGetsTheValue()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            CompetitorProfileEn,
            new Reply(200, Fixtures.Read("rest/competitor/competitor_profile.xml")).After(release.Task));
        using var cancellation = new CancellationTokenSource();
        var cancelled = caches.CompetitorAsync(Competitor, En, cancellation: cancellation.Token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileEn);
        var other = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.OrHang("the cancelled caller"));
        release.TrySetResult();
        Entry entry = await other.OrHang("the other caller");
        Assert.Equal("Team Alpha", entry.Get(CompetitorName, En));
        Assert.Single(world.Requests("GET", CompetitorProfileEn));
        Assert.Equal("Team Alpha", caches.CachedCompetitor(Competitor)!.Get(CompetitorName, En));
    }

    [Fact]
    public async Task ACompetitorProfileFillsTheSportItNamesAndWritesBothInOneLoad()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string profile = Fixtures.Read("rest/competitor/competitor_profile.xml");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(CompetitorProfileEn, new Reply(200, profile).After(release.Task));
        var loading = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileEn);
        Assert.Null(caches.CachedCompetitor(Competitor));
        Assert.Null(caches.CachedSport(Lol));
        release.TrySetResult();
        Entry competitor = await loading.OrHang("the competitor profile");
        Assert.Equal(new[] { Lol }, competitor.Get(CompetitorSports, null));
        Entry? sport = caches.CachedSport(Lol);
        Assert.NotNull(sport);
        Assert.Equal("League of Legends", sport!.Get(SportName, En));
        Assert.Equal("LoL", sport.Get(SportAbbreviation, En));
        Assert.False(sport.IsAuthoritative(SportName, En));
        Assert.Empty(world.Requests("GET", SportsEn));
        Assert.Single(world.Requests("GET", CompetitorProfileEn));

        string withoutSport = Regex.Replace(
            profile.Replace("od:competitor:47214", "od:competitor:47215", StringComparison.Ordinal),
            "\\s*<sport [^>]*/>",
            string.Empty);
        var other = new URN("od:competitor:47215");
        world.Api.Respond("/v1/sports/en/competitors/od:competitor:47215/profile", 200, withoutSport);
        Entry plain = await caches.CompetitorAsync(other, En, cancellation: token).AsTask()
            .OrHang("the competitor without a sport");
        Assert.Null(plain.Get(CompetitorSports, null));
    }

    [Fact]
    public async Task ACompetitorProfileDoesNotFillAPlayerClearedWhileItRuns()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(CompetitorProfileEn, new Reply(200, CompetitorOlder()).After(release.Task));
        var loading = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileEn);
        caches.ClearPlayer(Player);
        release.TrySetResult();
        Entry competitor = await loading.OrHang("the competitor profile");
        Assert.Equal("Team Alpha", competitor.Get(CompetitorName, En));
        Assert.Null(caches.CachedPlayer(Player));
        Assert.Equal("League of Legends", caches.CachedSport(Lol)!.Get(SportName, En));
    }

    [Fact]
    public async Task ACompetitorProfileDoesNotFillASportClearedWhileItRuns()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(CompetitorProfileEn, new Reply(200, CompetitorOlder()).After(release.Task));
        var loading = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileEn);
        caches.ClearSport(Lol);
        release.TrySetResult();
        Entry competitor = await loading.OrHang("the competitor profile");
        Assert.Equal("Team Alpha", competitor.Get(CompetitorName, En));
        Assert.Null(caches.CachedSport(Lol));
        Assert.Equal("Player One", caches.CachedPlayer(Player)!.Get(PlayerName, En));
    }

    [Fact]
    public async Task ATournamentInfoDoesNotFillACompetitorClearedWhileItRuns()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string info = TournamentOlder().Replace(
            "</tournament>",
            "<competitors><competitor id=\"od:competitor:2\" name=\"Two\" abbreviation=\"T2\" underage=\"0\"/>"
            + "</competitors></tournament>",
            StringComparison.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(TournamentInfoEn, new Reply(200, info).After(release.Task));
        var loading = caches.TournamentAsync(Tournament, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", TournamentInfoEn);
        caches.ClearCompetitor(new URN("od:competitor:2"));
        release.TrySetResult();
        Entry tournament = await loading.OrHang("the tournament info");
        Assert.Equal("Test Tournament", tournament.Get(TournamentName, En));
        Assert.Null(caches.CachedCompetitor(new URN("od:competitor:2")));
        Assert.Equal("League of Legends", caches.CachedSport(Lol)!.Get(SportName, En));
    }

    [Fact]
    public async Task ATournamentInfoDoesNotFillASportClearedWhileItRuns()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(TournamentInfoEn, new Reply(200, TournamentOlder()).After(release.Task));
        var loading = caches.TournamentAsync(Tournament, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", TournamentInfoEn);
        caches.ClearSport(Lol);
        release.TrySetResult();
        Entry tournament = await loading.OrHang("the tournament info");
        Assert.Equal("Test Tournament", tournament.Get(TournamentName, En));
        Assert.Null(caches.CachedSport(Lol));
    }

    [Fact]
    public async Task ASportTournamentsDoesNotFillATournamentClearedWhileItRuns()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(LolTournamentsEn, new Reply(200, LolTournamentsOlder()).After(release.Task));
        var loading = caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", LolTournamentsEn);
        caches.ClearTournament(Tournament);
        release.TrySetResult();
        Entry sport = await loading.OrHang("the sport tournaments");
        Assert.Equal(new[] { Tournament, new URN("od:tournament:1043") }, sport.Get(SportTournaments, null));
        Assert.Null(caches.CachedTournament(Tournament));
        Assert.NotNull(caches.CachedTournament(new URN("od:tournament:1043")));
    }

    [Fact]
    public async Task OfTwoLocalesTheLaterCompetitorLoadDecidesTheSharedFields()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string de = CompetitorDeOlder().Replace("country_code=\"CZE\"", "country_code=\"DEU\"", StringComparison.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(CompetitorProfileDe, new Reply(200, de).After(release.Task));
        world.Api.Respond(CompetitorProfileEn, 200, CompetitorOlder());
        var deRead = caches.CompetitorAsync(Competitor, De, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileDe);
        Entry en = await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask()
            .OrHang("the competitor in en");
        Assert.Equal("CZE", en.Get(CountryCode, null));
        release.TrySetResult();
        Entry deEntry = await deRead.OrHang("the competitor in de");
        Assert.Equal("CZE", deEntry.Get(CountryCode, null));
        Assert.Equal("Team Alpha DE", deEntry.Get(CompetitorName, De));
        Assert.Equal("Team Alpha", deEntry.Get(CompetitorName, En));
    }

    [Fact]
    public async Task OfTwoLocalesTheLaterPlayerLoadDecidesTheSharedFields()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string de = PlayerDeOlder().Replace("underage=\"1\"", "underage=\"0\"", StringComparison.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(PlayerProfileDe, new Reply(200, de).After(release.Task));
        world.Api.Respond(PlayerProfileEn, 200, PlayerOlder());
        var deRead = caches.PlayerAsync(Player, De, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", PlayerProfileDe);
        Entry en = await caches.PlayerAsync(Player, En, cancellation: token).AsTask()
            .OrHang("the player in en");
        Assert.Equal(1, en.Get(PlayerUnderage, null));
        release.TrySetResult();
        Entry deEntry = await deRead.OrHang("the player in de");
        Assert.Equal(1, deEntry.Get(PlayerUnderage, null));
        Assert.Equal("Player Eins", deEntry.Get(PlayerName, De));
        Assert.Equal("Player One", deEntry.Get(PlayerName, En));
    }

    [Fact]
    public async Task OfTwoLocalesTheLaterTournamentLoadDecidesTheSharedFields()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string de = TournamentDeOlder().Replace("risk_tier=\"1\"", "risk_tier=\"2\"", StringComparison.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(TournamentInfoDe, new Reply(200, de).After(release.Task));
        world.Api.Respond(TournamentInfoEn, 200, TournamentOlder());
        var deRead = caches.TournamentAsync(Tournament, De, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", TournamentInfoDe);
        Entry en = await caches.TournamentAsync(Tournament, En, cancellation: token).AsTask()
            .OrHang("the tournament in en");
        Assert.Equal(1, en.Get(RiskTier, null));
        release.TrySetResult();
        Entry deEntry = await deRead.OrHang("the tournament in de");
        Assert.Equal(1, deEntry.Get(RiskTier, null));
        Assert.Equal("Test Turnier", deEntry.Get(TournamentName, De));
        Assert.Equal("Test Tournament", deEntry.Get(TournamentName, En));
    }

    [Fact]
    public async Task OfTwoLocalesTheLaterSportTournamentsLoadDecidesTheSharedFields()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsDe, 200, SportsDeOlder());
        await caches.SportsAsync(De, cancellation: token).AsTask().OrHang("the sport list in de");
        string deList = LolTournamentsOlder().Replace("od:tournament:1042", "od:tournament:7", StringComparison.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(LolTournamentsDe, new Reply(200, deList).After(release.Task));
        world.Api.Respond(LolTournamentsEn, 200, LolTournamentsOlder());
        var deRead = caches.SportTournamentsAsync(Lol, De, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", LolTournamentsDe);
        Entry en = await caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask()
            .OrHang("the sport tournaments in en");
        Assert.Equal(new[] { Tournament, new URN("od:tournament:1043") }, en.Get(SportTournaments, null));
        release.TrySetResult();
        Entry deEntry = await deRead.OrHang("the sport tournaments in de");
        Assert.Equal(new[] { Tournament, new URN("od:tournament:1043") }, deEntry.Get(SportTournaments, null));
        Assert.Equal("League of Legends DE", deEntry.Get(SportName, De));
    }

    [Fact]
    public async Task OfTwoLocalesTheLaterSportListLoadDecidesTheSharedFields()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(SportsDe, new Reply(200, SportsDeOlder()).After(release.Task));
        world.Api.Respond(SportsEn, 200, SportsOlder());
        var deRead = caches.SportsAsync(De, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportsDe);
        IReadOnlyList<URN> en = await caches.SportsAsync(En, cancellation: token).AsTask()
            .OrHang("the sport list in en");
        Assert.Equal(new[] { Lol, Cs2 }, en);
        release.TrySetResult();
        Assert.Equal(new[] { Lol, Cs2 }, await deRead.OrHang("the sport list in de"));
        Entry cs2 = caches.CachedSport(Cs2)!;
        Assert.Equal("/icons/cs2.svg", cs2.Get(SportIconPath, null));
        Assert.Equal("Gegenschlag 2", cs2.Get(SportName, De));
        Assert.Equal("Counter-Strike 2", cs2.Get(SportName, En));
    }

    [Fact]
    public async Task ASportListsAgeCountsFromTheStartOfItsLoad()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            SportsEn,
            new Reply(200, SportsOlder()).After(release.Task),
            new Reply(200, SportsOlder()));
        var loading = caches.SportsAsync(En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportsEn);
        world.Time.Advance(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        Assert.Equal(new[] { Lol, Cs2 }, await loading.OrHang("the sport list"));
        // past 24 hours from the start of the load, but not from its release
        world.Time.Advance(ProfileCaches.ProfileAge - TimeSpan.FromSeconds(2));
        Assert.Equal(
            new[] { Lol, Cs2 },
            await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list again"));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ASportListAnswerThatComesTooLateStoresNoList()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        string empty = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<sports/>";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            SportsEn,
            new Reply(200, empty).After(release.Task),
            new Reply(200, SportsOlder()));
        var first = caches.SportsAsync(En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportsEn);
        caches.ClearSport(Lol);
        Assert.Equal(
            new[] { Lol, Cs2 },
            await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the second sport list"));
        release.TrySetResult();
        Assert.Equal(new[] { Lol, Cs2 }, await first.OrHang("the first sport list"));
        Assert.Equal(
            new[] { Lol, Cs2 },
            await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list after the late answer"));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task ASportListIsNotReplacedByOneWhoseLoadStartedEarlier()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsEn, 200, SportsOlder());
        // a load that saw itself not forgotten, and keeps its list only after the next load ended
        long at = world.Clock.MonoMillis();
        var earlier = caches.StartMany(() => false).Sports;
        caches.ClearSport(Lol);
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the list"));
        caches.KeepSportList(En, [Cs2], at, earlier);
        Assert.Equal(
            new[] { Lol, Cs2 },
            await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the list after the earlier one"));
        // and one that started later is taken
        caches.KeepSportList(En, [Cs2], at, caches.StartMany(() => false).Sports);
        Assert.Equal(
            new[] { Cs2 },
            await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the list after the later one"));
        Assert.Single(world.Requests("GET", SportsEn));
    }

    [Fact]
    public async Task ReadersOfALoadThatFailsShareItsFailureAndTheNextReadLoadsAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            CompetitorProfileEn,
            new Reply(404, "<response/>").After(release.Task),
            new Reply(200, CompetitorOlder()));
        world.Api.Respond(SportsEn, new Reply(404, "<response/>"), new Reply(200, SportsOlder()));
        var first = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", CompetitorProfileEn);
        var second = caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask();
        release.TrySetResult();
        await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first reader"));
        await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second reader"));
        Assert.Single(world.Requests("GET", CompetitorProfileEn));
        Assert.Null(caches.CachedCompetitor(Competitor));
        Entry entry = await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask().OrHang("the next reader");
        Assert.Equal("Team Alpha", entry.Get(CompetitorName, En));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);

        await Assert.ThrowsAsync<CommunicationException>(
            () => caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list that fails"));
        Assert.Equal(new[] { Lol, Cs2 }, await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the next list"));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task AReadWhoseDeadlinePassedStartsNoRequest()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var passed = Deadline.In(TimeSpan.Zero, world.Clock.MonoNanos);
        Func<Task>[] reads =
        [
            () => caches.CompetitorAsync(Competitor, En, passed, token).AsTask(),
            () => caches.PlayerAsync(Player, En, passed, token).AsTask(),
            () => caches.TournamentAsync(Tournament, En, passed, token).AsTask(),
            () => caches.SportAsync(Lol, En, passed, token).AsTask(),
            () => caches.SportsAsync(En, passed, token).AsTask(),
            () => caches.SportTournamentsAsync(Lol, En, passed, token).AsTask(),
        ];
        foreach (Func<Task> read in reads)
            await Assert.ThrowsAsync<CommunicationException>(() => read().OrHang("a read past its deadline"));
        Assert.Empty(world.Requests());
    }

    [Fact]
    public async Task AnAnswerWithoutItsElementWritesNothingAndIsAskedForTwiceAtMost()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(CompetitorProfileEn, 200, "<competitor_profile/>");
        world.Api.Respond(TournamentInfoEn, 200, "<tournament_info/>");
        Assert.Same(
            Entry.None,
            await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask().OrHang("the competitor"));
        Assert.Same(
            Entry.None,
            await caches.TournamentAsync(Tournament, En, cancellation: token).AsTask().OrHang("the tournament"));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
    }

    [Fact]
    public async Task ATournamentIsFreshForTwelveHoursAndAProfileForADay()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(TournamentInfoEn, 200, Fixtures.Read("rest/tournament_info/tournament_info.xml"));
        world.Api.Respond(PlayerProfileEn, 200, Fixtures.Read("rest/player/player_profile.xml"));
        world.Api.Respond(SportsEn, 200, SportsOlder());
        await ReadAll();
        world.Time.Advance(TimeSpan.FromHours(12) - TimeSpan.FromMinutes(1));
        await ReadAll();
        Assert.Single(world.Requests("GET", TournamentInfoEn));
        world.Time.Advance(TimeSpan.FromMinutes(2));
        await ReadAll();
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
        world.Time.Advance(TimeSpan.FromHours(12) - TimeSpan.FromMinutes(2));
        await ReadAll();
        Assert.Single(world.Requests("GET", PlayerProfileEn));
        Assert.Single(world.Requests("GET", SportsEn));
        world.Time.Advance(TimeSpan.FromMinutes(2));
        await ReadAll();
        Assert.Equal(2, world.Requests("GET", PlayerProfileEn).Count);
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);

        async Task ReadAll()
        {
            await caches.TournamentAsync(Tournament, En, cancellation: token).AsTask().OrHang("the tournament");
            await caches.PlayerAsync(Player, En, cancellation: token).AsTask().OrHang("the player");
            await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list");
        }
    }

    [Fact]
    public async Task ASportReadWhoseLoadAChangeOvertookLoadsAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            SportsEn,
            new Reply(200, SportsOlder()).After(release.Task),
            new Reply(200, SportsOlder()));
        var loading = caches.SportAsync(Cs2, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SportsEn);
        caches.ClearSport(Cs2);
        release.TrySetResult();
        Entry sport = await loading.OrHang("the sport read");
        Assert.Equal("Counter-Strike 2", sport.Get(SportName, En));
        Assert.Equal(2, world.Requests("GET", SportsEn).Count);
    }

    [Fact]
    public async Task AClearCompetitorForgetsTheLoadsOfEveryLanguage()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var (firstEn, releaseEn) = await StartHeldLoad(
            world,
            CompetitorProfileEn,
            CompetitorOlder(),
            CompetitorNewer(),
            () => caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask());
        var (firstDe, releaseDe) = await StartHeldLoad(
            world,
            CompetitorProfileDe,
            CompetitorDeOlder(),
            CompetitorDeNewer(),
            () => caches.CompetitorAsync(Competitor, De, cancellation: token).AsTask());
        caches.ClearCompetitor(Competitor);
        Entry en = await caches.CompetitorAsync(Competitor, En, cancellation: token).AsTask()
            .OrHang("the competitor in en after the clear");
        Assert.Equal("Team Alpha Again", en.Get(CompetitorName, En));
        Entry de = await caches.CompetitorAsync(Competitor, De, cancellation: token).AsTask()
            .OrHang("the competitor in de after the clear");
        Assert.Equal("Team Alpha DE Again", de.Get(CompetitorName, De));
        Assert.Equal(2, world.Requests("GET", CompetitorProfileEn).Count);
        Assert.Equal(2, world.Requests("GET", CompetitorProfileDe).Count);
        releaseEn.TrySetResult();
        releaseDe.TrySetResult();
        Assert.Equal("Team Alpha Again", (await firstEn.OrHang("the first competitor read in en")).Get(CompetitorName, En));
        Assert.Equal("Team Alpha DE Again", (await firstDe.OrHang("the first competitor read in de")).Get(CompetitorName, De));
    }

    [Fact]
    public async Task AClearPlayerForgetsTheLoadsOfEveryLanguage()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var (firstEn, releaseEn) = await StartHeldLoad(
            world,
            PlayerProfileEn,
            PlayerOlder(),
            PlayerNewer(),
            () => caches.PlayerAsync(Player, En, cancellation: token).AsTask());
        var (firstDe, releaseDe) = await StartHeldLoad(
            world,
            PlayerProfileDe,
            PlayerDeOlder(),
            PlayerDeNewer(),
            () => caches.PlayerAsync(Player, De, cancellation: token).AsTask());
        caches.ClearPlayer(Player);
        Entry en = await caches.PlayerAsync(Player, En, cancellation: token).AsTask()
            .OrHang("the player in en after the clear");
        Assert.Equal("Player Uno", en.Get(PlayerName, En));
        Entry de = await caches.PlayerAsync(Player, De, cancellation: token).AsTask()
            .OrHang("the player in de after the clear");
        Assert.Equal("Player Eins Again", de.Get(PlayerName, De));
        Assert.Equal(2, world.Requests("GET", PlayerProfileEn).Count);
        Assert.Equal(2, world.Requests("GET", PlayerProfileDe).Count);
        releaseEn.TrySetResult();
        releaseDe.TrySetResult();
        Assert.Equal("Player Uno", (await firstEn.OrHang("the first player read in en")).Get(PlayerName, En));
        Assert.Equal("Player Eins Again", (await firstDe.OrHang("the first player read in de")).Get(PlayerName, De));
    }

    [Fact]
    public async Task AClearTournamentForgetsTheLoadsOfEveryLanguage()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var (firstEn, releaseEn) = await StartHeldLoad(
            world,
            TournamentInfoEn,
            TournamentOlder(),
            TournamentNewer(),
            () => caches.TournamentAsync(Tournament, En, cancellation: token).AsTask());
        var (firstDe, releaseDe) = await StartHeldLoad(
            world,
            TournamentInfoDe,
            TournamentDeOlder(),
            TournamentDeNewer(),
            () => caches.TournamentAsync(Tournament, De, cancellation: token).AsTask());
        caches.ClearTournament(Tournament);
        Entry en = await caches.TournamentAsync(Tournament, En, cancellation: token).AsTask()
            .OrHang("the tournament in en after the clear");
        Assert.Equal("Test Again", en.Get(TournamentName, En));
        Entry de = await caches.TournamentAsync(Tournament, De, cancellation: token).AsTask()
            .OrHang("the tournament in de after the clear");
        Assert.Equal("Test Turnier Again", de.Get(TournamentName, De));
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
        Assert.Equal(2, world.Requests("GET", TournamentInfoDe).Count);
        releaseEn.TrySetResult();
        releaseDe.TrySetResult();
        Assert.Equal("Test Again", (await firstEn.OrHang("the first tournament read in en")).Get(TournamentName, En));
        Assert.Equal("Test Turnier Again", (await firstDe.OrHang("the first tournament read in de")).Get(TournamentName, De));
    }

    [Fact]
    public async Task AClearSportForgetsTheTournamentListLoadsOfEveryLanguage()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        var (firstEn, releaseEn) = await StartHeldLoad(
            world,
            LolTournamentsEn,
            LolTournamentsOlder(),
            LolTournamentsNewer(),
            () => caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask());
        var (firstDe, releaseDe) = await StartHeldLoad(
            world,
            LolTournamentsDe,
            LolTournamentsOlder(),
            LolTournamentsNewer(),
            () => caches.SportTournamentsAsync(Lol, De, cancellation: token).AsTask());
        caches.ClearSport(Lol);
        Entry en = await caches.SportTournamentsAsync(Lol, En, cancellation: token).AsTask()
            .OrHang("the sport tournaments in en after the clear");
        Assert.Equal(new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") }, en.Get(SportTournaments, null));
        Entry de = await caches.SportTournamentsAsync(Lol, De, cancellation: token).AsTask()
            .OrHang("the sport tournaments in de after the clear");
        Assert.Equal(new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") }, de.Get(SportTournaments, null));
        Assert.Equal(2, world.Requests("GET", LolTournamentsEn).Count);
        Assert.Equal(2, world.Requests("GET", LolTournamentsDe).Count);
        releaseEn.TrySetResult();
        releaseDe.TrySetResult();
        Assert.Equal(
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") },
            (await firstEn.OrHang("the first sport tournaments read in en")).Get(SportTournaments, null));
        Assert.Equal(
            new[] { new URN("od:tournament:7"), new URN("od:tournament:1043") },
            (await firstDe.OrHang("the first sport tournaments read in de")).Get(SportTournaments, null));
    }

    [Fact]
    public async Task AClearSportForgetsTheSportListLoadOfAnotherLanguageToo()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Profiles;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SportsEn, 200, SportsOlder());
        await caches.SportsAsync(En, cancellation: token).AsTask().OrHang("the sport list in en");
        // one load is held, not one per language: a forgotten request keeps its catalog permit until it
        // ends, and there are two of them
        var (firstDe, releaseDe) = await StartHeldLoad(
            world,
            SportsDe,
            SportsDeOlder(),
            SportsDeNewer(),
            () => caches.SportsAsync(De, cancellation: token).AsTask());
        caches.ClearSport(Lol);
        Assert.Equal(
            new[] { Lol, Cs2 },
            await caches.SportsAsync(De, cancellation: token).AsTask().OrHang("the sport list in de after the clear"));
        Assert.Equal("League of Legends DE Again", caches.CachedSport(Lol)!.Get(SportName, De));
        Assert.Equal(2, world.Requests("GET", SportsDe).Count);
        releaseDe.TrySetResult();
        Assert.Equal(new[] { Lol, Cs2 }, await firstDe.OrHang("the first sport list read in de"));
        Assert.Equal("League of Legends DE Again", caches.CachedSport(Lol)!.Get(SportName, De));
    }

    private static async Task<(Task<T> First, TaskCompletionSource Release)> StartHeldLoad<T>(
        EntityWorld world,
        string path,
        string older,
        string newer,
        Func<Task<T>> read)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(path, new Reply(200, older).After(release.Task), new Reply(200, newer));
        var first = read();
        await world.Api.AwaitRequestAsync("GET", path);
        return (first, release);
    }

    private static string CompetitorOlder() => Fixtures.Read("rest/competitor/competitor_profile.xml");

    private static string CompetitorNewer()
    {
        return CompetitorOlder()
            .Replace("Team Alpha", "Team Alpha Again", StringComparison.Ordinal)
            .Replace("Player One", "Player One Again", StringComparison.Ordinal)
            .Replace("League of Legends", "League of Legends Again", StringComparison.Ordinal);
    }

    private static string CompetitorDeOlder() =>
        CompetitorOlder().Replace("Team Alpha", "Team Alpha DE", StringComparison.Ordinal);

    private static string CompetitorDeNewer() =>
        CompetitorDeOlder().Replace("Team Alpha DE", "Team Alpha DE Again", StringComparison.Ordinal);

    private static string PlayerOlder() => Fixtures.Read("rest/player/player_profile.xml");

    private static string PlayerNewer() =>
        PlayerOlder().Replace("Player One", "Player Uno", StringComparison.Ordinal);

    private static string PlayerDeOlder() =>
        PlayerOlder().Replace("Player One", "Player Eins", StringComparison.Ordinal);

    private static string PlayerDeNewer() =>
        PlayerDeOlder().Replace("Player Eins", "Player Eins Again", StringComparison.Ordinal);

    private static string TournamentOlder() => Fixtures.Read("rest/tournament_info/tournament_info.xml");

    private static string TournamentNewer()
    {
        return TournamentOlder()
            .Replace("Test Tournament", "Test Again", StringComparison.Ordinal)
            .Replace("League of Legends", "League of Legends Again", StringComparison.Ordinal);
    }

    private static string TournamentDeOlder() =>
        TournamentOlder().Replace("Test Tournament", "Test Turnier", StringComparison.Ordinal);

    private static string TournamentDeNewer() =>
        TournamentDeOlder().Replace("Test Turnier", "Test Turnier Again", StringComparison.Ordinal);

    private static string LolTournamentsOlder() => Fixtures.Read("rest/sport_tournaments/sport_tournaments.xml");

    private static string LolTournamentsNewer() =>
        LolTournamentsOlder().Replace("od:tournament:1042", "od:tournament:7", StringComparison.Ordinal);

    private static string SportsOlder() => Fixtures.Read("rest/sports/sports.xml");

    private static string SportsDeOlder()
    {
        return SportsOlder()
            .Replace("League of Legends", "League of Legends DE", StringComparison.Ordinal)
            .Replace("Counter-Strike 2", "Gegenschlag 2", StringComparison.Ordinal)
            .Replace("/icons/cs2.svg", "/icons/de-cs2.svg", StringComparison.Ordinal);
    }

    private static string SportsDeNewer() =>
        SportsDeOlder().Replace("League of Legends DE", "League of Legends DE Again", StringComparison.Ordinal);

    private static string SportListNewer(string older)
    {
        return older
            .Replace(
                "<sport id=\"od:sport:2\" name=\"Counter-Strike 2\" abbreviation=\"CS2\" icon_path=\"/icons/cs2.svg\"/>",
                string.Empty,
                StringComparison.Ordinal)
            .Replace("League of Legends", "League of Legends Again", StringComparison.Ordinal);
    }
}
