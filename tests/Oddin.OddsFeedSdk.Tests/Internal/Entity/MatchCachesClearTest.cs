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
/// What one clear of the match caches does and what it leaves alone: it forgets the loads and drops
/// the entries in one step, and a clear of one match touches no other; and what a schedule fills of
/// the profiles.
/// </summary>
public class MatchCachesClearTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly URN Match = new("od:match:198314");
    private static readonly URN Cached = new("od:match:501");
    private static readonly URN Running = new("od:match:502");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneClearCostsAWaitingReaderOneLoadOnly(bool all)
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        string path = SummaryPath(Match);
        var (release, releaseSecond) = (Signal(), Signal());
        world.Api.Respond(
            path,
            new Reply(200, SummaryXml(Match)).After(release.Task),
            new Reply(200, SummaryXml(Match)).After(releaseSecond.Task));
        var reading = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", path);

        // the load from before ends while the clear is at the fixtures, which no summary touches: its
        // reader loads again at once, and the rest of the clear must not forget that load
        var hooked = false;
        world.Time.OnNextInstant(
            () =>
            {
                hooked = true;
                release.TrySetResult();
                AwaitRequests(world, path, 2);
            },
            skip: 1);
        if (all)
        {
            caches.Clear();
        }
        else
        {
            caches.Clear(Match);
        }

        Assert.True(hooked);
        releaseSecond.TrySetResult();

        Assert.Equal("Team Alpha vs Team Beta", (await reading.OrHang("the match read")).Get(Name, En));
        Assert.Equal(2, world.Requests("GET", path).Count);
    }

    [Fact]
    public async Task AClearOfOneMatchLeavesTheOthersAndTheirFixturesAlone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = Signal();
        world.Api.Respond(SummaryPath(Cached), 200, SummaryXml(Cached));
        world.Api.Respond(FixturePath(Cached), 200, FixtureXml(Cached));
        world.Api.Respond(FixturePath(Running), new Reply(200, FixtureXml(Running)).After(release.Task));
        await caches.MatchAsync(Cached, En, cancellation: token).AsTask().OrHang("the cached match");
        await caches.FixtureAsync(Cached, cancellation: token).AsTask().OrHang("the cached fixture");
        var first = caches.FixtureAsync(Running, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", FixturePath(Running));

        caches.Clear(Match);

        Entry match = await caches.MatchAsync(Cached, En, cancellation: token).AsTask().OrHang("the cached match again");
        Assert.NotNull(match.Get(Name, En));
        Entry fixture = await caches.FixtureAsync(Cached, cancellation: token).AsTask().OrHang("the cached fixture again");
        Assert.NotNull(fixture.Get(StartTime, null));
        var second = caches.FixtureAsync(Running, cancellation: token).AsTask();
        release.TrySetResult();
        Assert.NotNull((await first.OrHang("the running fixture")).Get(StartTime, null));
        Assert.NotNull((await second.OrHang("the fixture joined")).Get(StartTime, null));
        Assert.Single(world.Requests("GET", SummaryPath(Cached)));
        Assert.Single(world.Requests("GET", FixturePath(Cached)));
        Assert.Single(world.Requests("GET", FixturePath(Running)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALoadHeldWhileACompetitorIsClearedFillsNothingOfThatCompetitor(bool summary)
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        string path = summary ? SummaryPath(Match) : FixturePath(Match);
        var (release, profile) = (Signal(), Signal());
        world.Api.Respond(path, new Reply(200, summary ? SummaryXml(Match) : FixtureXml(Match)).After(release.Task));
        // the summary side-loads the competitors' profiles: the cleared one's reply is held until after the assertion
        const string clearedProfile = "/v1/sports/en/competitors/od:competitor:47215/profile";
        if (summary)
        {
            world.Api.Respond(
                clearedProfile,
                new Reply(200, Fixtures.Read("rest/competitor/competitor_profile.xml")).After(profile.Task));
        }

        var reading = summary
            ? caches.MatchAsync(Match, En, cancellation: token).AsTask()
            : caches.FixtureAsync(Match, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", path);
        var cleared = new URN("od:competitor:47215");
        world.Profiles.ClearCompetitor(cleared);
        release.TrySetResult();
        await reading.OrHang("the load held while the competitor was cleared");

        Assert.Null(world.Profiles.CachedCompetitor(cleared)?.Get(ProfileFields.CompetitorName, En));
        Assert.Equal(
            "Team Alpha",
            world.Profiles.CachedCompetitor(new URN("od:competitor:47214"))!.Get(ProfileFields.CompetitorName, En));
        if (summary)
        {
            await world.Api.AwaitRequestAsync("GET", clearedProfile).OrHang("the cleared competitor's profile request");
        }

        profile.TrySetResult();
    }

    [Fact]
    public async Task AScheduleFillsTheProfilesOfItsMatches()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        await world.Matches.ScheduleAsync(_ => Task.FromResult(Schedule()), En, token).OrHang("the schedule");

        Entry competitor = world.Profiles.CachedCompetitor(new URN("od:competitor:47217"))!;
        Assert.Equal("Team Delta", competitor.Get(ProfileFields.CompetitorName, En));
        Assert.False(competitor.IsAuthoritative(ProfileFields.CompetitorName, En)); // the schedule only fills
        Assert.Equal(
            "Test Tournament",
            world.Profiles.CachedTournament(new URN("od:tournament:1042"))!.Get(ProfileFields.TournamentName, En));
        Assert.Equal(
            "League of Legends",
            world.Profiles.CachedSport(new URN("od:sport:1"))!.Get(ProfileFields.SportName, En));
        Assert.Empty(world.Requests()); // a fill loads nothing
    }

    [Fact]
    public async Task AScheduleHeldWhileACompetitorIsClearedFillsNothingOfThatCompetitor()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        var (started, release) = (Signal(), Signal());
        var loading = world.Matches.ScheduleAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.OrHang("the schedule release").ConfigureAwait(false);
                return Schedule();
            },
            En,
            token);
        await started.Task.OrHang("the schedule fetch starting");
        var cleared = new URN("od:competitor:47217");
        world.Profiles.ClearCompetitor(cleared);
        release.TrySetResult();
        await loading.OrHang("the schedule held while the competitor was cleared");

        Assert.Null(world.Profiles.CachedCompetitor(cleared));
        Assert.Equal(
            "Team Gamma",
            world.Profiles.CachedCompetitor(new URN("od:competitor:47216"))!.Get(ProfileFields.CompetitorName, En));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Holds the calling thread, which is in the middle of a clear, until the requests have come.</summary>
    private static void AwaitRequests(EntityWorld world, string path, int count)
    {
#pragma warning disable VSTHRD002 // the clear is synchronous, and the wait is over within the fake's own time limit
        world.Api.AwaitRequestsAsync("GET", path, count).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    private static string SummaryPath(URN id) => $"/v1/sports/en/sport_events/{id}/summary";

    private static string FixturePath(URN id) => $"/v1/sports/en/sport_events/{id}/fixture";

    private static string SummaryXml(URN id) => Of("rest/match_summary/match_summary.xml", id);

    private static string FixtureXml(URN id) => Of("rest/fixtures_fixture/fixtures_fixture.xml", id);

    private static string Of(string fixture, URN id) =>
        Fixtures.Read(fixture).Replace($"\"{Match}\"", $"\"{id}\"", StringComparison.Ordinal);

    private static scheduleEndpoint Schedule() =>
        RestDecoder.Decode<scheduleEndpoint>(Encoding.UTF8.GetBytes(Fixtures.Read("rest/schedule/schedule.xml")));
}
