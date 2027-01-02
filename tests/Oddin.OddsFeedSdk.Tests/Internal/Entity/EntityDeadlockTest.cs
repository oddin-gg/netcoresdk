using System.Collections.Concurrent;
using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using FeedStatus = Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>
/// Cold loads of caches that write each other, all at once, through the facades: the sport and
/// tournament pair of the 0.0.54 incident, a match with its competitors and their players, and a
/// match with its fixture and its live state. One signal lets every reader go at the same moment,
/// and the fake API holds each reply behind a gate, so the responses - and what they write into the
/// other cache - land together. Every reader must finish in time, and no reader may fail.
/// </summary>
public class EntityDeadlockTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly URN Match = new("od:match:198314");
    private static readonly URN Competitor = new("od:competitor:47214");
    private static readonly URN Player = new("od:player:9001");
    private static readonly URN Tournament = new("od:tournament:1042");
    private static readonly URN Lol = new("od:sport:1");
    private const int Rounds = 5;

    private const string SummaryEn = "/v1/sports/en/sport_events/od:match:198314/summary";
    private const string SummaryDe = "/v1/sports/de/sport_events/od:match:198314/summary";
    private const string FixtureEn = "/v1/sports/en/sport_events/od:match:198314/fixture";
    private const string CompetitorEn = "/v1/sports/en/competitors/od:competitor:47214/profile";
    private const string CompetitorDe = "/v1/sports/de/competitors/od:competitor:47214/profile";
    private const string PlayerEn = "/v1/sports/en/players/od:player:9001/profile";
    private const string PlayerDe = "/v1/sports/de/players/od:player:9001/profile";

    [Fact]
    public async Task TheSportAndTournamentCachesLoadedAtOnceDoNotDeadlock()
    {
        await using var world = await EntityWorld.WarmAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        await RaceAsync(
            world,
            [],
            [
                "/v1/sports/en/sports",
                "/v1/sports/en/sports/od:sport:1/tournaments",
                "/v1/sports/de/sports/od:sport:1/tournaments",
                "/v1/sports/en/tournaments/od:tournament:1042/info",
                "/v1/sports/de/tournaments/od:tournament:1042/info",
            ],
            gate =>
            {
                Slow(world, gate, "/v1/sports/{lang}/sports", "rest/sports/sports.xml");
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/sports/od:sport:1/tournaments",
                    "rest/sport_tournaments/sport_tournaments.xml");
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/tournaments/od:tournament:1042/info",
                    "rest/tournament_info/tournament_info.xml");
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/tournaments/od:tournament:1043/info",
                    "rest/tournament_info/tournament_info.xml");
            },
            () =>
            {
                _ = Wait(entities.Tournament(Tournament, null, [En, De]).GetSportAsync())!.Names;
            },
            () =>
            {
                foreach (ITournament tournament in entities.Sport(Lol, [En, De]).Tournaments!)
                {
                    _ = Wait(tournament.GetNameAsync(De));
                }
            },
            () => ActiveTournaments(entities, En),
            () => { _ = entities.Tournament(Tournament, Lol, [De]).GetCompetitors(); },
            () => AvailableTournaments(entities, Lol, De));
    }

    [Fact]
    public async Task TheMatchCompetitorAndPlayerCachesLoadedAtOnceDoNotDeadlock()
    {
        await using var world = await EntityWorld.WarmAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        await RaceAsync(
            world,
            [],
            [
                SummaryEn,
                SummaryDe,
                CompetitorEn,
                CompetitorDe,
                PlayerEn,
                PlayerDe,
            ],
            gate =>
            {
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/sport_events/od:match:198314/summary",
                    "rest/match_summary/match_summary.xml");
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/competitors/od:competitor:47214/profile",
                    "rest/competitor/competitor_profile.xml");
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/competitors/od:competitor:47215/profile",
                    "rest/competitor/competitor_profile.xml");
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/players/od:player:9001/profile",
                    "rest/player/player_profile.xml");
            },
            () =>
            {
                foreach (ITeamCompetitor competitor in entities.Match(Match, [En, De]).Competitors)
                {
                    foreach (IPlayer player in competitor.GetPlayers())
                    {
                        _ = player.Names;
                    }
                }
            },
            () => { _ = entities.Competitor(Competitor, [De, En]).GetPlayers(); },
            () => { _ = entities.Player(Player, [En, De]).FullNames; },
            () => { _ = entities.Match(Match, [De]).HomeCompetitor!.Names; },
            () => world.Matches.Preload(Match, [En, De]));
    }

    [Fact]
    public async Task TheMatchFixtureAndLiveStateLoadedAndWrittenAtOnceDoNotDeadlock()
    {
        // THROW: a read that failed, or timed out waiting, must fail the round, not read as null
        await using var world = await EntityWorld.WarmAsync();
        var entities = world.Entities(ExceptionHandlingStrategy.THROW);
        long timestamps = 0;
        // the summary in German, which the name reader always needs: the status reader may find the
        // live state the writer made and ask for no summary at all
        await RaceAsync(
            world,
            [SummaryDe, FixtureEn],
            [SummaryDe, FixtureEn],
            gate =>
            {
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/sport_events/od:match:198314/summary",
                    "rest/match_summary/match_summary.xml");
                Slow(
                    world,
                    gate,
                    "/v1/sports/{lang}/sport_events/od:match:198314/fixture",
                    "rest/fixtures_fixture/fixtures_fixture.xml");
            },
            Gone(() => { _ = entities.Match(Match, [En]).Fixture.TvChannels; }),
            Gone(() => { _ = Wait(entities.Match(Match, [En, De]).GetNameAsync(De)); }),
            Gone(() => { _ = entities.Match(Match, [En]).Status.Status; }),
            () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    var live = new FeedStatus
                    {
                        status = (int)EventStatus.Live,
                        statusSpecified = true,
                    };
                    world.Matches.OddsChange(
                        Match,
                        1,
                        Interlocked.Increment(ref timestamps),
                        0,
                        world.Clock.MonoMillis(),
                        true,
                        live);
                }
            },
            () => world.Matches.MatchFixtureChange(Match));
        Assert.Equal(Rounds * 2 * 20, timestamps);
    }

    /// <summary>The sport list and each sport's tournament list, as the sport data provider reads them.</summary>
    private static void ActiveTournaments(Entities entities, CultureInfo locale)
    {
        IReadOnlyList<URN> sports = Wait(entities.Profiles.SportsAsync(locale).AsTask());
        IReadOnlyList<Entry> lists = Wait(entities.EachAsync(
            sports,
            (sport, token) => entities.Profiles.SportTournamentsAsync(sport, locale, cancellation: token)).AsTask());
        for (int i = 0; i < sports.Count; i++)
        {
            Entities.Found(lists[i], ProfileFields.SportTournamentList, locale, "sport " + sports[i]);
        }
    }

    /// <summary>A sport's tournament list, as the sport data provider reads it.</summary>
    private static void AvailableTournaments(Entities entities, URN sport, CultureInfo locale)
    {
        Entry entry = Wait(entities.Profiles.SportTournamentsAsync(sport, locale).AsTask());
        Entities.Found(entry, ProfileFields.SportTournamentList, locale, "sport " + sport);
    }

    /// <summary>The synchronous getter Java has; the 1.1.39 interface offers only the task.</summary>
    private static T Wait<T>(Task<T> task)
    {
#pragma warning disable VSTHRD002 // the readers block as a client's synchronous getters do
        return task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    /// <summary>
    /// The one outcome a reader may have here: the match found gone because a fixture change dropped
    /// it between two of the reader's own reads, which is no deadlock. That is an
    /// <see cref="ItemNotFoundException"/> with no cause; one that carries the API's failure - a load
    /// that failed or a wait that timed out - and every other throwable fails the round.
    /// </summary>
    private static Action Gone(Action reader) => () =>
    {
        try
        {
            reader();
        }
        catch (ItemNotFoundException failure) when (failure.InnerException is null)
        {
        }
    };

    /// <summary>Answers the path in every locale once the gate opens, so that loads started together land together.</summary>
    private static void Slow(EntityWorld world, Task gate, string path, string fixture)
    {
        foreach (string language in new[] { "en", "de" })
        {
            world.Api.Respond(
                path.Replace("{lang}", language, StringComparison.Ordinal),
                new Reply(200, Fixtures.Read(fixture)).After(gate));
        }
    }

    /// <summary>
    /// Each reader twice, on threads of their own, all let go by one signal, for <see cref="Rounds"/>
    /// rounds on cold caches: every one finishes within the hang guard, without failing, and each
    /// round loads every one of <paramref name="loaded"/> at least once. A round starts on cold
    /// caches with no load of the round before under way, so the first reader of each path must ask
    /// the API for it; this is what shows the race reached the loads whose writes it is about, not
    /// only that nothing failed. The replies of a round wait behind one gate, released once the
    /// first requests of <paramref name="gateOn"/> have arrived, so the loads started together land
    /// together.
    /// </summary>
    private static async Task RaceAsync(
        EntityWorld world,
        string[] loaded,
        string[] gateOn,
        Action<Task> slow,
        params Action[] readers)
    {
        for (int round = 0; round < Rounds; round++)
        {
            world.Matches.Clear();
            world.Profiles.Clear();
            var before = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string path in loaded)
            {
                before[path] = world.Requests("GET", path).Count;
            }

            var beforeGate = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string path in gateOn)
            {
                beforeGate[path] = world.Requests("GET", path).Count;
            }

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var go = new ManualResetEventSlim(false);
            try
            {
                slow(gate.Task);
                var failures = new ConcurrentQueue<Exception>();
                var running = new List<Task>();
                foreach (Action reader in readers)
                {
                    for (int copy = 0; copy < 2; copy++)
                    {
                        running.Add(Task.Factory.StartNew(
                            () =>
                            {
                                try
                                {
                                    go.Wait();
                                    reader();
                                }
                                catch (Exception failure)
                                {
                                    failures.Enqueue(failure);
                                }
                            },
                            CancellationToken.None,
                            TaskCreationOptions.LongRunning,
                            TaskScheduler.Default));
                    }
                }

                go.Set();
                foreach (string path in gateOn)
                {
                    await world.Api.AwaitRequestsAsync("GET", path, beforeGate[path] + 1)
                        .OrHang($"round {round} first request {path}");
                }

                gate.TrySetResult();
                await Task.WhenAll(running).OrHang($"round {round} readers");
                Assert.Empty(failures);
            }
            finally
            {
                go.Set();
                gate.TrySetResult();
            }

            await world.SideLoadsEndAsync();
            foreach (string path in loaded)
            {
                Assert.True(
                    world.Requests("GET", path).Count > before[path],
                    $"round {round} loaded {path}");
            }
        }
    }
}
