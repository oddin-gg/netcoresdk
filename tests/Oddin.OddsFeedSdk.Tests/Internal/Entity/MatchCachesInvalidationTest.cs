using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.MatchFields;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>
/// A change forgets the loads from before it: a read that starts after the change returned joins no
/// load from before, and an answer from before, released last, changes nothing.
/// </summary>
public class MatchCachesInvalidationTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly URN Match = new("od:match:198314");
    private const string SummaryEn = "/v1/sports/en/sport_events/od:match:198314/summary";
    private const string SummaryDe = "/v1/sports/de/sport_events/od:match:198314/summary";
    private const string FixtureEn = "/v1/sports/en/sport_events/od:match:198314/fixture";
    private const string TournamentInfoEn = "/v1/sports/en/tournaments/od:tournament:1042/info";
    private static readonly string Summary = Fixtures.Read("rest/match_summary/match_summary.xml");
    private static readonly string Fixture = Fixtures.Read("rest/fixtures_fixture/fixtures_fixture.xml");

    [Fact]
    public async Task AClearMatchForgetsASummaryLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var (first, release) = await StartHeldLoad(
            world,
            SummaryEn,
            Summary,
            SummaryNewer(),
            () => caches.MatchAsync(Match, En, cancellation: token).AsTask());
        caches.Clear(Match);
        Entry second = await caches.MatchAsync(Match, En, cancellation: token).AsTask()
            .OrHang("the match read after the clear");
        Assert.Equal("Team Alpha vs Team Gamma", second.Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Team Alpha vs Team Gamma", (await first.OrHang("the first read")).Get(Name, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Team Alpha vs Team Gamma", caches.CachedMatch(Match)!.Get(Name, En));
        Assert.Equal(
            "Team Alpha vs Team Gamma",
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match read again"))
                .Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
    }

    [Fact]
    public async Task AClearMatchForgetsAFixtureLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var (first, release) = await StartHeldLoad(
            world,
            FixtureEn,
            Fixture,
            FixtureNewer(),
            () => caches.FixtureAsync(Match, cancellation: token).AsTask());
        caches.Clear(Match);
        Entry second = await caches.FixtureAsync(Match, cancellation: token).AsTask()
            .OrHang("the fixture read after the clear");
        Assert.Equal(new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc), second.Get(StartTime, null));
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            (await first.OrHang("the first read")).Get(StartTime, null));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            caches.CachedFixture(Match)!.Get(StartTime, null));
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            (await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture read again"))
                .Get(StartTime, null));
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
    }

    [Fact]
    public async Task AMatchFixtureChangeForgetsASummaryLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var (first, release) = await StartHeldLoad(
            world,
            SummaryEn,
            Summary,
            SummaryNewer(),
            () => caches.MatchAsync(Match, En, cancellation: token).AsTask());
        caches.MatchFixtureChange(Match);
        Entry second = await caches.MatchAsync(Match, En, cancellation: token).AsTask()
            .OrHang("the match read after the change");
        Assert.Equal("Team Alpha vs Team Gamma", second.Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Team Alpha vs Team Gamma", (await first.OrHang("the first read")).Get(Name, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Team Alpha vs Team Gamma", caches.CachedMatch(Match)!.Get(Name, En));
        Assert.Equal(
            "Team Alpha vs Team Gamma",
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match read again"))
                .Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
    }

    [Fact]
    public async Task AMatchFixtureChangeForgetsAFixtureLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var (first, release) = await StartHeldLoad(
            world,
            FixtureEn,
            Fixture,
            FixtureNewer(),
            () => caches.FixtureAsync(Match, cancellation: token).AsTask());
        caches.MatchFixtureChange(Match);
        Entry second = await caches.FixtureAsync(Match, cancellation: token).AsTask()
            .OrHang("the fixture read after the change");
        Assert.Equal(new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc), second.Get(StartTime, null));
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            (await first.OrHang("the first read")).Get(StartTime, null));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            caches.CachedFixture(Match)!.Get(StartTime, null));
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            (await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture read again"))
                .Get(StartTime, null));
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
    }

    [Fact]
    public async Task AClearForgetsASummaryLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var (first, release) = await StartHeldLoad(
            world,
            SummaryEn,
            Summary,
            SummaryNewer(),
            () => caches.MatchAsync(Match, En, cancellation: token).AsTask());
        caches.Clear();
        Entry second = await caches.MatchAsync(Match, En, cancellation: token).AsTask()
            .OrHang("the match read after the clear");
        Assert.Equal("Team Alpha vs Team Gamma", second.Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal("Team Alpha vs Team Gamma", (await first.OrHang("the first read")).Get(Name, En));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal("Team Alpha vs Team Gamma", caches.CachedMatch(Match)!.Get(Name, En));
        Assert.Equal(
            "Team Alpha vs Team Gamma",
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match read again"))
                .Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
    }

    [Fact]
    public async Task AClearForgetsAFixtureLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var (first, release) = await StartHeldLoad(
            world,
            FixtureEn,
            Fixture,
            FixtureNewer(),
            () => caches.FixtureAsync(Match, cancellation: token).AsTask());
        caches.Clear();
        Entry second = await caches.FixtureAsync(Match, cancellation: token).AsTask()
            .OrHang("the fixture read after the clear");
        Assert.Equal(new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc), second.Get(StartTime, null));
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
        long discarded = caches.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            (await first.OrHang("the first read")).Get(StartTime, null));
        Assert.True(caches.DiscardedFetches > discarded);
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            caches.CachedFixture(Match)!.Get(StartTime, null));
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            (await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture read again"))
                .Get(StartTime, null));
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
    }

    [Fact]
    public async Task AClearMatchForgetsTheSummaryLoadsOfEveryLocale()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        string olderDe = Summary.Replace("Team Alpha vs Team Beta", "Mannschaft Alpha gegen Beta", StringComparison.Ordinal);
        string newerDe = olderDe.Replace("Mannschaft Alpha gegen Beta", "Mannschaft Alpha gegen Gamma", StringComparison.Ordinal);
        var (firstEn, releaseEn) = await StartHeldLoad(
            world,
            SummaryEn,
            Summary,
            SummaryNewer(),
            () => caches.MatchAsync(Match, En, cancellation: token).AsTask());
        var (firstDe, releaseDe) = await StartHeldLoad(
            world,
            SummaryDe,
            olderDe,
            newerDe,
            () => caches.MatchAsync(Match, De, cancellation: token).AsTask());
        caches.Clear(Match);
        Entry en = await caches.MatchAsync(Match, En, cancellation: token).AsTask()
            .OrHang("the match in en after the clear");
        Assert.Equal("Team Alpha vs Team Gamma", en.Get(Name, En));
        Entry de = await caches.MatchAsync(Match, De, cancellation: token).AsTask()
            .OrHang("the match in de after the clear");
        Assert.Equal("Mannschaft Alpha gegen Gamma", de.Get(Name, De));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
        Assert.Equal(2, world.Requests("GET", SummaryDe).Count);
        releaseEn.TrySetResult();
        releaseDe.TrySetResult();
        Assert.Equal("Team Alpha vs Team Gamma", (await firstEn.OrHang("the first match read in en")).Get(Name, En));
        Assert.Equal("Mannschaft Alpha gegen Gamma", (await firstDe.OrHang("the first match read in de")).Get(Name, De));
        Assert.Equal("Team Alpha vs Team Gamma", caches.CachedMatch(Match)!.Get(Name, En));
        Assert.Equal("Mannschaft Alpha gegen Gamma", caches.CachedMatch(Match)!.Get(Name, De));
    }

    [Fact]
    public async Task AClearMatchLeavesAnotherMatchsHeldLoadJoinedAsBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var other = new URN("od:match:198315");
        const string otherEn = "/v1/sports/en/sport_events/od:match:198315/summary";
        string otherSummary = Summary
            .Replace("od:match:198314", "od:match:198315", StringComparison.Ordinal)
            .Replace("Team Alpha vs Team Beta", "Team Gamma vs Team Delta", StringComparison.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(otherEn, new Reply(200, otherSummary).After(release.Task));
        var first = caches.MatchAsync(other, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", otherEn).OrHang("the other match request");
        caches.Clear(Match);
        var second = caches.MatchAsync(other, En, cancellation: token).AsTask();
        release.TrySetResult();
        Assert.Equal("Team Gamma vs Team Delta", (await first.OrHang("the first reader")).Get(Name, En));
        Assert.Equal("Team Gamma vs Team Delta", (await second.OrHang("the second reader")).Get(Name, En));
        Assert.Single(world.Requests("GET", otherEn));
        Assert.Equal(0, caches.DiscardedFetches);
        Assert.Equal("Team Gamma vs Team Delta", caches.CachedMatch(other)!.Get(Name, En));
    }

    [Fact]
    public async Task ATournamentFixtureChangeForgetsATournamentInfoLoadFromBefore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var tournament = new URN("od:tournament:1042");
        string older = Fixtures.Read("rest/tournament_info/tournament_info.xml");
        string newer = older.Replace("Test Tournament", "Test Again", StringComparison.Ordinal);
        var (first, release) = await StartHeldLoad(
            world,
            TournamentInfoEn,
            older,
            newer,
            () => world.Profiles.TournamentAsync(tournament, En, cancellation: token).AsTask());
        caches.TournamentFixtureChange(tournament);
        Entry second = await world.Profiles.TournamentAsync(tournament, En, cancellation: token).AsTask()
            .OrHang("the tournament read after the change");
        Assert.Equal("Test Again", second.Get(ProfileFields.TournamentName, En));
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
        long discarded = world.Profiles.DiscardedFetches;
        release.TrySetResult();
        Assert.Equal(
            "Test Again",
            (await first.OrHang("the first tournament read")).Get(ProfileFields.TournamentName, En));
        Assert.True(world.Profiles.DiscardedFetches > discarded);
        Assert.Equal(
            "Test Again",
            world.Profiles.CachedTournament(tournament)!.Get(ProfileFields.TournamentName, En));
        Assert.Equal(
            "Test Again",
            (await world.Profiles.TournamentAsync(tournament, En, cancellation: token).AsTask()
                .OrHang("the tournament read again")).Get(ProfileFields.TournamentName, En));
        Assert.Equal(2, world.Requests("GET", TournamentInfoEn).Count);
    }

    [Fact]
    public async Task AScheduleHeldWhileAMatchIsClearedFillsNothingOfThatMatch()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var schedule = RestDecoder.Decode<scheduleEndpoint>(
            Encoding.UTF8.GetBytes(Fixtures.Read("rest/schedule/schedule.xml")));
        var other = new URN("od:match:198315");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IReadOnlyList<URN>> loading = caches.ScheduleAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.OrHang("the schedule release").ConfigureAwait(false);
                return schedule;
            },
            En,
            token);
        await started.Task.OrHang("the schedule fetch starting");
        caches.Clear(Match);
        release.TrySetResult();
        IReadOnlyList<URN> ids = await loading.OrHang("the schedule held while the match was cleared");
        Assert.Equal(new[] { Match, other }, ids);
        Assert.Null(caches.CachedMatch(Match));
        Assert.Equal("Team Gamma vs Team Delta", caches.CachedMatch(other)!.Get(Name, En));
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
        await world.Api.AwaitRequestAsync("GET", path).OrHang("the held request");
        return (first, release);
    }

    private static string SummaryNewer() =>
        Summary.Replace("Team Alpha vs Team Beta", "Team Alpha vs Team Gamma", StringComparison.Ordinal);

    private static string FixtureNewer() =>
        Fixture.Replace(
            "start_time_tbd=\"false\" start_time=\"2026-08-26T18:00:00\"",
            "start_time_tbd=\"false\" start_time=\"2026-08-26T19:00:00\"",
            StringComparison.Ordinal);
}
