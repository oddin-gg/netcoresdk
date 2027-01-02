using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.MatchFields;
using FeedStatus = Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The match and fixture caches over the real REST client, against the fake API.</summary>
public class MatchCachesTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly URN Match = new("od:match:198314");
    private const string SummaryEn = "/v1/sports/en/sport_events/od:match:198314/summary";
    private const string SummaryDe = "/v1/sports/de/sport_events/od:match:198314/summary";
    private const string FixtureEn = "/v1/sports/en/sport_events/od:match:198314/fixture";
    private static readonly string Summary = Fixtures.Read("rest/match_summary/match_summary.xml");
    private static readonly string WithoutWinner = Summary.Replace(
        " winner_id=\"od:competitor:47214\"",
        string.Empty,
        StringComparison.Ordinal);
    private static readonly string WithoutCompetitors = Summary.Remove(
        Summary.IndexOf("<competitors>", StringComparison.Ordinal),
        Summary.IndexOf("</competitors>", StringComparison.Ordinal) + "</competitors>".Length
        - Summary.IndexOf("<competitors>", StringComparison.Ordinal));
    private static readonly string Fixture = Fixtures.Read("rest/fixtures_fixture/fixtures_fixture.xml");

    /// <summary>The API's refusal: not a 500 as in Java, which would be sent again after a pause on the test's clock.</summary>
    private static readonly Reply Refused = new(404, "<error/>");

    [Fact]
    public async Task AMatchIsLoadedOncePerLocaleWithItsSharedFieldsWrittenByEach()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(
            SummaryDe,
            200,
            Summary.Replace("Team Alpha vs Team Beta", "Mannschaft Alpha gegen Beta", StringComparison.Ordinal));

        Entry english = await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match in en");
        Assert.Equal("Team Alpha vs Team Beta", english.Get(Name, En));
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match in en again");
        Assert.Single(world.Requests("GET", SummaryEn)); // fresh: not loaded again

        Entry both = await caches.MatchAsync(Match, De, cancellation: token).AsTask().OrHang("the match in de");
        Assert.Single(world.Requests("GET", SummaryDe));
        Assert.Equal("Mannschaft Alpha gegen Beta", both.Get(Name, De));
        Assert.Equal("Team Alpha vs Team Beta", both.Get(Name, En));
        Assert.Equal(new URN("od:tournament:1042"), both.Get(TournamentId, null));

        world.Time.Advance(MatchCaches.Age + TimeSpan.FromMinutes(1));
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match in en after its age");
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count); // out of date: loaded again
    }

    [Fact]
    public async Task ReadersAtOnceShareOneLoad()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(SummaryEn, new Reply(200, Summary).After(release.Task));
        var readers = new List<Task<Entry>>();
        for (int i = 0; i < 10; i++)
        {
            readers.Add(Task.Run(() => caches.MatchAsync(Match, En, cancellation: token).AsTask()));
        }

        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the summary request");
        release.TrySetResult();
        foreach (Task<Entry> reader in readers)
        {
            Assert.Equal("Team Alpha vs Team Beta", (await reader.OrHang("a reader")).Get(Name, En));
        }

        Assert.Single(world.Requests("GET", SummaryEn));
    }

    [Fact]
    public async Task TheMatchesAndFixturesHeldAreWhatTheirOptionsSetAndTheLiveStateFollowsTheMatches()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        Assert.Equal(new long[] { 10_000, 10_000, 10_000 }, caches.Bounds); // 0.0.x's defaults
        Assert.Equal(new long[] { 11, 22, 11 }, Sized(world, 11, 22).Bounds);
    }

    [Fact]
    public async Task AMatchAndAFixtureStillReadWhenTheirCachesAreSetToHoldNone()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(FixtureEn, 200, Fixture);
        var none = Sized(world, 0, 0);
        Assert.Equal(
            "Team Alpha vs Team Beta", // what the read loaded stays for it to take
            (await none.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match")).Get(Name, En));
        Assert.Equal(
            new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc),
            (await none.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture")).Get(StartTime, null));
        Assert.Equal(new long[] { 1, 1, 1 }, none.Bounds); // one each
    }

    [Fact]
    public async Task AFixtureChangeInvalidatesTheMatchAndItsFixture()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(
            SummaryEn,
            new Reply(200, Summary),
            new Reply(
                200,
                Summary.Replace("Team Alpha vs Team Beta", "Team Alpha vs Team Gamma", StringComparison.Ordinal)));
        world.Api.Respond(FixtureEn, 200, Fixture);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");

        caches.MatchFixtureChange(Match);
        Assert.Equal(
            "Team Alpha vs Team Gamma",
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match after the change"))
                .Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture after the change");
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
    }

    [Fact]
    public async Task TheFeedOwnsTheLiveStatusFromKickOffUntilItGoesQuiet()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(
            SummaryEn,
            new Reply(200, Summary.Replace("status=\"closed\" scoreboard", "status=\"not_started\" scoreboard", StringComparison.Ordinal)),
            new Reply(200, Summary));
        Assert.Equal(
            EventStatus.NotStarted, // loaded before kick-off
            StatusOf(await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")));

        var kickOff = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
        caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, kickOff);
        world.Time.Advance(TimeSpan.FromMinutes(19));
        Assert.Equal(
            EventStatus.Live, // the feed's, still fresh
            StatusOf(await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")));
        Assert.Single(world.Requests("GET", SummaryEn));

        world.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(
            EventStatus.Finished, // quiet for the match status age: the summary is loaded again, and taken
            StatusOf(await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
    }

    [Fact]
    public async Task AStepOfTheWallClockLeavesTheFeedInChargeOfALiveStatus()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        var split = new SplitClock();
        FeedClock clock = FeedClock.Of(split);
        MatchCaches onSplit = OnClock(world, clock);
        world.Api.Respond(
            SummaryEn,
            new Reply(200, Summary.Replace("status=\"closed\" scoreboard", "status=\"not_started\" scoreboard", StringComparison.Ordinal)),
            new Reply(200, Summary));
        Assert.Equal(
            EventStatus.NotStarted,
            StatusOf(await onSplit.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")));
        var kickOff = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
        onSplit.OddsChange(Match, 1, 1_000, 0, clock.MonoMillis(), true, kickOff);

        split.AdvanceMono(TimeSpan.FromMinutes(1));
        split.StepWall(TimeSpan.FromMinutes(30));
        Assert.Equal(
            EventStatus.Live, // the feed wrote a minute ago by the monotonic clock, half an hour by the wall clock
            StatusOf(await onSplit.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")));
        Assert.Single(world.Requests("GET", SummaryEn));
    }

    [Fact]
    public async Task AFeedQuietByTheMonotonicClockHandsTheLiveStatusBackToTheSummaryWhateverTheWallClockSays()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        var split = new SplitClock();
        FeedClock clock = FeedClock.Of(split);
        MatchCaches onSplit = OnClock(world, clock);
        world.Api.Respond(
            SummaryEn,
            new Reply(200, Summary.Replace("status=\"closed\" scoreboard", "status=\"not_started\" scoreboard", StringComparison.Ordinal)),
            new Reply(200, Summary));
        await onSplit.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state");
        var kickOff = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
        onSplit.OddsChange(Match, 1, 1_000, 0, clock.MonoMillis(), true, kickOff);

        split.AdvanceMono(TimeSpan.FromMinutes(21));
        split.StepWall(TimeSpan.FromMinutes(-30));
        Assert.Equal(
            EventStatus.Finished, // quiet for 21 minutes by the monotonic clock: the summary is loaded again, and taken
            StatusOf(await onSplit.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
    }

    [Fact]
    public async Task AMatchSummaryIsFreshForItsAgeOnTheMonotonicClockWhateverTheWallClockSays()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        var split = new SplitClock();
        MatchCaches onSplit = OnClock(world, FeedClock.Of(split));
        world.Api.Respond(SummaryEn, 200, Summary);
        await onSplit.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");

        split.StepWall(MatchCaches.Age + TimeSpan.FromHours(1));
        await onSplit.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match after the wall step");
        Assert.Single(world.Requests("GET", SummaryEn)); // not old by the monotonic clock

        split.AdvanceMono(MatchCaches.Age + TimeSpan.FromMinutes(1));
        split.StepWall(-(MatchCaches.Age + TimeSpan.FromHours(1)));
        await onSplit.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match after twelve hours");
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count); // twelve hours have passed
    }

    [Fact]
    public async Task ASummaryLoadedWhileTheFeedIsLiveLeavesTheLiveStatusAlone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        var live = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
        caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, live);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        Assert.Single(world.Requests("GET", SummaryEn));
        Assert.Equal(
            EventStatus.Live,
            StatusOf(await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")));
        Assert.Equal(
            "Team Alpha vs Team Beta", // the summary's own fields are written
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match again")).Get(Name, En));
        Assert.Equal(
            new URN("od:competitor:47214"), // and its winner, which the feed has not sent, fills
            caches.CachedLive(Match)!.Get(WinnerId));
    }

    [Fact]
    public async Task TheFeedsWinnerIsTakenAtOnceAndTheSummaryRetractsItOnceTheFeedIsQuiet()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, WithoutWinner);
        world.Api.Respond(SummaryDe, 200, WithoutWinner);
        Assert.Null((await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state"))!.Get(WinnerId)); // before the match ends

        var closed = new FeedStatus
        {
            status = (int)EventStatus.Finished,
            statusSpecified = true,
            winner_id = "od:competitor:47214",
        };
        caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, closed);
        Assert.Equal(
            new URN("od:competitor:47214"), // the feed's, at once
            caches.CachedLive(Match)!.Get(WinnerId));
        var later = new FeedStatus { status = (int)EventStatus.Finished, statusSpecified = true };
        caches.OddsChange(Match, 1, 2_000, 0, world.Clock.MonoMillis(), true, later);
        await caches.MatchAsync(Match, De, cancellation: token).AsTask().OrHang("the match in de");
        Assert.Equal(
            new URN("od:competitor:47214"), // kept by a message without one, and by a summary without one while the feed is live
            caches.CachedLive(Match)!.Get(WinnerId));
        Assert.Single(world.Requests("GET", SummaryEn));

        world.Time.Advance(TimeSpan.FromMilliseconds(LiveState<URN>.StatusAgeMillis) + TimeSpan.FromMinutes(1));
        Assert.Null((await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state"))!.Get(WinnerId)); // the feed quiet: the summary says there is none
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
    }

    [Fact]
    public async Task ASummaryFetchedBeforeAFixtureChangeFillsNoWinner()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(SummaryEn, new Reply(200, Summary).After(release.Task), Refused);
        var live = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
        caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, live);
        var reading = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the summary request");
        caches.MatchFixtureChange(Match);
        release.TrySetResult();
        await Assert.ThrowsAsync<CommunicationException>(() => reading.OrHang("the summary read")); // asked again after the change, and the API failed
        Assert.True(world.Requests("GET", SummaryEn).Count >= 2);
        Assert.Null(caches.CachedLive(Match)!.Get(WinnerId)); // the summary from before the change has a winner, and fills none
        Assert.Equal(EventStatus.Live, StatusOf(caches.CachedLive(Match))); // the feed's, untouched
    }

    [Fact]
    public async Task ASummaryFetchedBeforeANewerOneInAnotherLocaleFillsNoWinner()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(SummaryDe, new Reply(200, Summary).After(release.Task));
        world.Api.Respond(SummaryEn, 200, WithoutWinner);
        var live = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
        caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, live);
        var older = caches.MatchAsync(Match, De, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryDe).OrHang("the German summary request");
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the English summary");
        release.TrySetResult();
        await older.OrHang("the German summary");
        Assert.Null(caches.CachedLive(Match)!.Get(WinnerId)); // the German summary was fetched before the newer English one, which has no winner
    }

    [Fact]
    public async Task AFixtureIsLoadedInTheDefaultLocaleAndOnlyFillsTheMatch()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(FixtureEn, 200, Fixture);
        world.Api.Respond(
            SummaryEn,
            200,
            Summary.Replace(
                "scheduled=\"2026-08-26T18:00:00\" status",
                "scheduled=\"2026-08-26T19:00:00\" status",
                StringComparison.Ordinal));
        Entry fixture = await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");
        Assert.Equal(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), fixture.Get(StartTime, null));
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture again");
        Assert.Single(world.Requests("GET", FixtureEn));

        Entry filled = await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        Assert.Single(world.Requests("GET", SummaryEn)); // a fill marks no locale loaded
        Assert.Equal(new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc), filled.Get(Scheduled, null)); // the summary's, over the fixture's fill
    }

    [Fact]
    public async Task AScheduleFetchedBeforeAFixtureChangeFillsNothingOfThatMatch()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var schedule = RestDecoder.Decode<Oddin.OddsFeedSdk.API.Models.scheduleEndpoint>(
            Encoding.UTF8.GetBytes(Fixtures.Read("rest/schedule/schedule.xml")));
        var other = new URN("od:match:198315");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IReadOnlyList<URN>> before = caches.ScheduleAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.OrHang("the schedule release").ConfigureAwait(false);
                return schedule;
            },
            En,
            token);
        await started.Task.OrHang("the schedule fetch starting");
        caches.MatchFixtureChange(Match);
        release.TrySetResult();
        _ = await before.OrHang("the schedule fetched before the change");
        Assert.Null(caches.CachedMatch(Match)); // changed since the schedule was fetched
        Assert.Equal(
            "Team Gamma vs Team Delta", // the other match listed
            caches.CachedMatch(other)!.Get(Name, En));

        // at once: an invalidation from before the fetch started is not news to it
        await caches.ScheduleAsync(_ => Task.FromResult(schedule), En, token)
            .OrHang("the schedule fetched after the change");
        Assert.Equal(
            "Team Alpha vs Team Beta", // a schedule fetched after the change fills it
            caches.CachedMatch(Match)!.Get(Name, En));
        Assert.Empty(world.Requests()); // a fill loads nothing
    }

    [Fact]
    public async Task ASummaryFetchedBeforeAFixtureChangeWritesNeitherTheMatchNorItsLiveState()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(SummaryEn, new Reply(200, Summary).After(release.Task), Refused);
        var reading = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the summary request");
        caches.MatchFixtureChange(Match);
        release.TrySetResult();
        await Assert.ThrowsAsync<CommunicationException>(() => reading.OrHang("the summary read")); // asked again after the change, and the API failed
        Assert.True(world.Requests("GET", SummaryEn).Count >= 2);
        Entry? match = caches.CachedMatch(Match);
        Assert.True(match is null || match.Get(Name, En) is null); // the tombstone only
        Assert.Null(caches.CachedLive(Match)); // nor its live status
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOldSummaryOrFixtureFillsNoProfilesWhenTheMatchIsInvalidated(bool summary)
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        string path = summary ? SummaryEn : FixtureEn;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(path, new Reply(200, summary ? Summary : Fixture).After(release.Task), Refused);
        var reading = summary
            ? caches.MatchAsync(Match, En, cancellation: token).AsTask()
            : caches.FixtureAsync(Match, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", path).OrHang("the held request");
        caches.MatchFixtureChange(Match);
        release.TrySetResult();
        await Assert.ThrowsAsync<CommunicationException>(() => reading.OrHang("the held read"));

        Assert.Null(world.Profiles.CachedCompetitor(new URN("od:competitor:47214")));
        Assert.Null(world.Profiles.CachedCompetitor(new URN("od:competitor:47215")));
        Assert.Null(world.Profiles.CachedTournament(new URN("od:tournament:1042")));
        Assert.Null(world.Profiles.CachedSport(new URN("od:sport:23")));
        Assert.Null(world.Profiles.CachedSport(new URN("od:sport:1")));
    }

    [Fact]
    public async Task AReadAfterAFixtureChangeLoadsTheChangedMatchThoughALoadFromBeforeWasUnderWay()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            SummaryEn,
            new Reply(200, Summary).After(release.Task),
            new Reply(
                200,
                Summary.Replace("Team Alpha vs Team Beta", "Team Alpha vs Team Gamma", StringComparison.Ordinal)));
        var before = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the summary request");
        caches.MatchFixtureChange(Match);
        Assert.Equal(
            "Team Alpha vs Team Gamma",
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the read after the change"))
                .Get(Name, En));
        release.TrySetResult();
        Assert.Equal(
            "Team Alpha vs Team Gamma",
            (await before.OrHang("the earlier read")).Get(Name, En));
        Assert.Equal(1, caches.DiscardedFetches); // the match from before
    }

    [Fact]
    public async Task ALiveStateWhoseReloadAFixtureChangeRefusedIsLoadedOnceMore()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(SummaryEn, new Reply(200, Summary).After(release.Task), new Reply(200, Summary));
        var reading = caches.LiveAsync(Match, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the summary request");
        caches.MatchFixtureChange(Match);
        release.TrySetResult();
        LiveState<URN>.LiveValues? live = await reading.OrHang("the live state");
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count); // the reload from before the change, then the second
        Assert.Equal(1, caches.DiscardedFetches); // the summary from before
        Assert.NotNull(live); // the second load's live state
        Assert.NotNull(live.Get(WinnerId));
        Assert.Equal(live.Get(WinnerId), caches.CachedLive(Match)!.Get(WinnerId)); // what it wrote
    }

    [Fact]
    public async Task AFixtureFetchedBeforeAFixtureChangeWritesNothing()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(FixtureEn, new Reply(200, Fixture).After(release.Task), Refused);
        var reading = caches.FixtureAsync(Match, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", FixtureEn).OrHang("the fixture request");
        caches.MatchFixtureChange(Match);
        release.TrySetResult();
        await Assert.ThrowsAsync<CommunicationException>(() => reading.OrHang("the fixture read"));
        Entry? fixture = caches.CachedFixture(Match);
        Assert.True(fixture is null || fixture.Get(StartTime, null) is null);
        Entry? match = caches.CachedMatch(Match);
        Assert.True(match is null || match.Get(Name, En) is null); // nor its fill of the match
        Assert.Equal(2, caches.DiscardedFetches); // the fixture and its fill of the match
    }

    [Fact]
    public async Task ASummaryFetchedBeforeAClearFillsNoProfilesAndWritesNothing()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        // the repeat after the clear fails, so that only what the first summary wrote could be there
        world.Api.Respond(
            SummaryEn,
            new Reply(200, Summary).StallingMidBody(),
            Refused);
        var reading = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        try
        {
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the summary request");
            caches.Clear();
            world.Profiles.Clear();
        }
        finally
        {
            world.Api.ReleaseStalls();
        }

        await Assert.ThrowsAsync<CommunicationException>(() => reading.OrHang("the summary read")); // asked again after the clear, and the API failed
        Assert.Null(world.Profiles.CachedCompetitor(new URN("od:competitor:47214")));
        Assert.Null(world.Profiles.CachedCompetitor(new URN("od:competitor:47215")));
        Assert.Null(world.Profiles.CachedTournament(new URN("od:tournament:1042")));
        Assert.Null(world.Profiles.CachedSport(new URN("od:sport:23")));
        Entry? match = caches.CachedMatch(Match);
        Assert.True(match is null || match.Get(Name, En) is null); // the tombstone only
        Assert.Null(caches.CachedLive(Match)); // no live state
        Assert.Equal(1, caches.DiscardedFetches); // the match from before
        Assert.Equal(4, world.Profiles.DiscardedFetches); // both competitors, the tournament and its sport
        // a side-load queued by the summary would be sent a moment after the read failed
        world.SideLoads.Close();
        await world.SideLoads.Ended.OrHang("the side-loads");
        Assert.DoesNotContain(
            world.Requests(),
            request => request.Path == "/v1/sports/en/competitors/od:competitor:47214/profile"
                       || request.Path == "/v1/sports/en/competitors/od:competitor:47215/profile"); // no competitor of the summary is side-loaded for it

        // the same summary from a fetch that started after the clear does write and fill
        world.Api.Respond(SummaryEn, 200, Summary);
        Assert.Equal(
            "Team Alpha vs Team Beta",
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match after the clear"))
                .Get(Name, En));
        Assert.Equal(
            "Team Alpha",
            world.Profiles.CachedCompetitor(new URN("od:competitor:47214"))!
                .Get(ProfileFields.CompetitorName, En));
        Assert.Equal(
            "Test Tournament",
            world.Profiles.CachedTournament(new URN("od:tournament:1042"))!
                .Get(ProfileFields.TournamentName, En));
    }

    [Fact]
    public async Task AReadAfterAClearLoadsAMatchAgainThoughALoadFromBeforeWasUnderWay()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(
            SummaryEn,
            new Reply(200, Summary).StallingMidBody(),
            new Reply(
                200,
                Summary.Replace("Team Alpha vs Team Beta", "Team Alpha vs Team Gamma", StringComparison.Ordinal)));
        var before = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        try
        {
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the summary request");
            caches.Clear();
        }
        finally
        {
            world.Api.ReleaseStalls();
        }

        Assert.Equal(
            "Team Alpha vs Team Gamma", // the reader that was under way
            (await before.OrHang("the earlier read")).Get(Name, En));
        Assert.Equal(
            "Team Alpha vs Team Gamma", // a read after the clear
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the read after the clear"))
                .Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count); // the load, and its repeat
        Assert.Equal(1, caches.DiscardedFetches); // the match from before
    }

    [Fact]
    public async Task AReadAfterAClearLoadsAFixtureAgainThoughALoadFromBeforeWasUnderWay()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(
            FixtureEn,
            new Reply(200, Fixture).StallingMidBody(),
            new Reply(
                200,
                Fixture.Replace(
                    "start_time_tbd=\"false\" start_time=\"2026-08-26T18:00:00\"",
                    "start_time_tbd=\"false\" start_time=\"2026-08-26T19:00:00\"",
                    StringComparison.Ordinal)));
        var before = caches.FixtureAsync(Match, cancellation: token).AsTask();
        try
        {
            await world.Api.AwaitRequestAsync("GET", FixtureEn).OrHang("the fixture request");
            caches.Clear();
        }
        finally
        {
            world.Api.ReleaseStalls();
        }

        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc), // the reader that was under way
            (await before.OrHang("the earlier read")).Get(StartTime, null));
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc), // a read after the clear
            (await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the read after the clear"))
                .Get(StartTime, null));
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count); // the load, and its repeat
        Assert.Equal(2, caches.DiscardedFetches); // the fixture and its fill of the match
    }

    [Fact]
    public async Task ASummaryWithoutAStatusKeepsTheWinnerAndIsNotAskedAgainForTheLiveState()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        int index = Summary.IndexOf("    <sport_event_status", StringComparison.Ordinal);
        string withoutStatus = Summary[..index] + "</match_summary>\n";
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(SummaryDe, 200, withoutStatus);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match in en");
        Assert.NotNull(caches.CachedLive(Match)!.Get(WinnerId));
        // the newer summary, in another locale, has no status at all
        Entry match = await caches.MatchAsync(Match, De, cancellation: token).AsTask().OrHang("the match in de");
        Assert.Equal("Team Alpha vs Team Beta", match.Get(Name, De));
        Assert.NotNull(caches.CachedLive(Match)!.Get(WinnerId)); // no status: nothing said of the winner

        var other = new URN("od:match:198316");
        const string otherSummary = "/v1/sports/en/sport_events/od:match:198316/summary";
        world.Api.Respond(
            otherSummary,
            200,
            withoutStatus.Replace("od:match:198314", "od:match:198316", StringComparison.Ordinal));
        LiveState<URN>.LiveValues? live = await caches.LiveAsync(other, cancellation: token).AsTask()
            .OrHang("the live state of the other match");
        await caches.LiveAsync(other, cancellation: token).AsTask().OrHang("the live state of the other match again");
        Assert.Single(world.Requests("GET", otherSummary)); // REST was asked, and answered: not again
        Assert.NotNull(live);
        Assert.Null(live.Get(Status));
    }

    [Fact]
    public async Task ASummaryWithAStatusAndNoSportEventLeavesNoLiveStateAndNoMatch()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        int start = Summary.IndexOf("    <sport_event ", StringComparison.Ordinal);
        int end = Summary.IndexOf("    </sport_event>", StringComparison.Ordinal) + "    </sport_event>".Length;
        string withoutEvent = Summary[..start] + Summary[end..];
        world.Api.Respond(SummaryEn, 200, withoutEvent);

        Assert.Null(await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state"));
        Assert.Null(caches.CachedLive(Match));
        Assert.Null(caches.CachedMatch(Match));
    }

    [Fact]
    public async Task AFixtureAnswerWithoutAFixtureReadsAsNotFoundAndWritesNothing()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(FixtureEn, 200, "<fixtures_fixture generated_at=\"2026-08-26T12:00:00\"/>");

        Entry fixture = await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");
        Assert.Same(Entry.None, fixture);
        Assert.Null(caches.CachedFixture(Match));
        Assert.Null(caches.CachedMatch(Match));
        Assert.Null(world.Profiles.CachedCompetitor(new URN("od:competitor:47214")));
        Assert.Null(world.Profiles.CachedTournament(new URN("od:tournament:1042")));
        Assert.Null(world.Profiles.CachedSport(new URN("od:sport:1")));
    }

    [Fact]
    public async Task AFixtureLoadedAfterTheSummaryLeavesItsFieldsAlone()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(
            SummaryEn,
            200,
            Summary.Replace(
                "scheduled=\"2026-08-26T18:00:00\" status",
                "scheduled=\"2026-08-26T19:00:00\" status",
                StringComparison.Ordinal));
        world.Api.Respond(FixtureEn, 200, Fixture);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        Assert.Equal(
            new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc),
            (await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture")).Get(StartTime, null));
        Entry match = await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match again");
        Assert.Equal(
            new DateTime(2026, 8, 26, 19, 0, 0, DateTimeKind.Utc),
            match.Get(Scheduled, null)); // the summary's; the fixture only fills
        Assert.Equal("esports", match.Get(ExtraInfo, null)!["sport_format"]); // what the summary had not, the fixture filled
        Assert.Single(world.Requests("GET", SummaryEn));
    }

    [Fact]
    public async Task ClearDropsMatchesAndFixturesButNotTheLiveState()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(FixtureEn, 200, Fixture);
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        var live = new FeedStatus { status = (int)EventStatus.Live, statusSpecified = true };
        caches.OddsChange(Match, 1, 1_000, 0, world.Clock.MonoMillis(), true, live);
        caches.Clear();
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match after the clear");
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture after the clear");
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
        Assert.Equal(
            EventStatus.Live,
            StatusOf(await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")));
    }

    [Fact]
    public async Task AnInvalidationBetweenAReadsCheckAndItsReadDoesNotLeaveItEmpty()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(FixtureEn, 200, Fixture);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        world.Time.OnNextInstant(() => caches.MatchFixtureChange(Match), skip: 1);
        Assert.Equal(
            "Team Alpha vs Team Beta", // the match as it was when the read looked
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match")).Get(Name, En));

        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");
        world.Time.OnNextInstant(() => caches.Clear(), skip: 1);
        Assert.Single(
            (await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture")).Get(TvChannels, null)!);
    }

    [Fact]
    public async Task ALoadThatWroteSinceAReadLookedIsNotRepeated()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(FixtureEn, 200, Fixture);
        // the read has looked and found nothing; a load of the key then runs to its end, as the eager preload's does
        world.Time.OnNextInstant(
            () => { Wait(caches.MatchAsync(Match, En, cancellation: token).AsTask()); },
            skip: 1);
        Assert.Equal(
            "Team Alpha vs Team Beta", // the match the load wrote
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match")).Get(Name, En));
        Assert.Single(world.Requests("GET", SummaryEn)); // one load, not two

        world.Time.OnNextInstant(
            () => { Wait(caches.FixtureAsync(Match, cancellation: token).AsTask()); },
            skip: 1);
        Assert.Single(
            (await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture")).Get(TvChannels, null)!);
        Assert.Single(world.Requests("GET", FixtureEn));
    }

    [Fact]
    public async Task ALiveStateLoadedSinceAReadLookedIsNotLoadedAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        Assert.NotNull(await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state"));
        // the state is old now: the read finds it so, and a load of the summary runs to its end before it asks. The
        // first reading of the time is the state's own, inside its lock, so the hook waits for the second
        world.Time.Advance(TimeSpan.FromMilliseconds(LiveState<URN>.StatusAgeMillis) + TimeSpan.FromMinutes(1));
        world.Time.OnNextInstant(
            () => { Wait(caches.LiveAsync(Match, cancellation: token).AsTask()); },
            skip: 1);
        Assert.NotNull(await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state")); // the state the other load wrote
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count); // one load for each time it was old
    }

    [Fact]
    public async Task AnInvalidationAfterTheLoadThatWroteSinceAReadLookedStillLoadsAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(FixtureEn, 200, Fixture);
        // the load wrote and was invalidated by a fixture change before the read asks: nothing fresh is left
        world.Time.OnNextInstant(
            () =>
            {
                Wait(caches.MatchAsync(Match, En, cancellation: token).AsTask());
                caches.MatchFixtureChange(Match);
            },
            skip: 1);
        Assert.Equal(
            "Team Alpha vs Team Beta", // loaded again, not the tombstone
            (await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match")).Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);

        world.Time.OnNextInstant(
            () =>
            {
                Wait(caches.FixtureAsync(Match, cancellation: token).AsTask());
                caches.Clear();
            },
            skip: 1);
        Assert.Single(
            (await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture")).Get(TvChannels, null)!);
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
    }

    [Fact]
    public async Task ASummaryFillsTheProfilesAndSideLoadsItsCompetitorsInItsLocale()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        const string home = "/v1/sports/en/competitors/od:competitor:47214/profile";
        const string away = "/v1/sports/en/competitors/od:competitor:47215/profile";
        world.Api.Respond(home, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        world.Api.Respond(
            away,
            200,
            Fixtures.Read("rest/competitor/competitor_profile.xml")
                .Replace("od:competitor:47214", "od:competitor:47215", StringComparison.Ordinal)
                .Replace("Team Alpha", "Team Beta", StringComparison.Ordinal));
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");

        Entry tournament = world.Profiles.CachedTournament(new URN("od:tournament:1042"))!;
        Assert.Equal("Test Tournament", tournament.Get(ProfileFields.TournamentName, En));
        Assert.False(tournament.IsAuthoritative(ProfileFields.TournamentName, En)); // the summary only fills
        Assert.Equal(
            "PenaltyArena",
            world.Profiles.CachedSport(new URN("od:sport:23"))!.Get(ProfileFields.SportName, En));

        await world.Api.AwaitRequestAsync("GET", home).OrHang("the home competitor profile request");
        await world.Api.AwaitRequestAsync("GET", away).OrHang("the away competitor profile request");
        Entry awayEntry = await world.Profiles.CompetitorAsync(new URN("od:competitor:47215"), En, cancellation: token)
            .AsTask()
            .OrHang("the away competitor");
        Assert.Equal("Team Beta", awayEntry.Get(ProfileFields.CompetitorName, En));
        Assert.Single(world.Requests("GET", away)); // warm: not loaded again
    }

    [Fact]
    public async Task ASummaryInGermanSideLoadsItsCompetitorsInGerman()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        const string homeDe = "/v1/sports/de/competitors/od:competitor:47214/profile";
        const string awayDe = "/v1/sports/de/competitors/od:competitor:47215/profile";
        const string homeEn = "/v1/sports/en/competitors/od:competitor:47214/profile";
        const string awayEn = "/v1/sports/en/competitors/od:competitor:47215/profile";
        world.Api.Respond(
            SummaryDe,
            200,
            Summary.Replace("Team Alpha vs Team Beta", "Mannschaft Alpha gegen Beta", StringComparison.Ordinal));
        world.Api.Respond(homeDe, 200, Fixtures.Read("rest/competitor/competitor_profile.xml"));
        world.Api.Respond(
            awayDe,
            200,
            Fixtures.Read("rest/competitor/competitor_profile.xml")
                .Replace("od:competitor:47214", "od:competitor:47215", StringComparison.Ordinal)
                .Replace("Team Alpha", "Team Beta", StringComparison.Ordinal));
        await caches.MatchAsync(Match, De, cancellation: token).AsTask().OrHang("the match in de");

        await world.Api.AwaitRequestAsync("GET", homeDe).OrHang("the home competitor profile request in de");
        await world.Api.AwaitRequestAsync("GET", awayDe).OrHang("the away competitor profile request in de");
        Assert.Empty(world.Requests("GET", homeEn));
        Assert.Empty(world.Requests("GET", awayEn));

        Entry home = await world.Profiles.CompetitorAsync(new URN("od:competitor:47214"), De, cancellation: token)
            .AsTask()
            .OrHang("the home competitor in de");
        Assert.Equal("Team Alpha", home.Get(ProfileFields.CompetitorName, De));
        Entry away = await world.Profiles.CompetitorAsync(new URN("od:competitor:47215"), De, cancellation: token)
            .AsTask()
            .OrHang("the away competitor in de");
        Assert.Equal("Team Beta", away.Get(ProfileFields.CompetitorName, De));
        Assert.Single(world.Requests("GET", homeDe));
        Assert.Single(world.Requests("GET", awayDe));
        Assert.Empty(world.Requests("GET", homeEn));
        Assert.Empty(world.Requests("GET", awayEn));
    }

    [Fact]
    public async Task AFixtureFillsTheProfilesAndSideLoadsNothing()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(FixtureEn, 200, Fixture);
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");
        Entry competitor = world.Profiles.CachedCompetitor(new URN("od:competitor:47214"))!;
        Assert.Equal("Team Alpha", competitor.Get(ProfileFields.CompetitorName, En));
        Assert.Equal(new[] { FixtureEn }, world.Requests().Select(request => request.Path));
    }

    [Fact]
    public async Task ClearingOneMatchDropsItAndItsFixture()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(FixtureEn, 200, Fixture);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");
        caches.Clear(Match);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match after the clear");
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture after the clear");
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
    }

    [Fact]
    public async Task AFreshReadOfMatchFixtureAndLiveCompletesSynchronouslyAndSendsNoRequest()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(FixtureEn, 200, Fixture);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");
        await caches.LiveAsync(Match, cancellation: token).AsTask().OrHang("the live state");
        int requests = world.Requests("GET", SummaryEn).Count + world.Requests("GET", FixtureEn).Count;

        ValueTask<Entry> match = caches.MatchAsync(Match, En, cancellation: token);
        Assert.True(match.IsCompletedSuccessfully);
        Assert.Equal("Team Alpha vs Team Beta", (await match.AsTask().OrHang("the fresh match read")).Get(Name, En));

        ValueTask<Entry> fixture = caches.FixtureAsync(Match, cancellation: token);
        Assert.True(fixture.IsCompletedSuccessfully);
        Assert.Equal(
            new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc),
            (await fixture.AsTask().OrHang("the fresh fixture read")).Get(StartTime, null));

        ValueTask<LiveState<URN>.LiveValues?> live = caches.LiveAsync(Match, cancellation: token);
        Assert.True(live.IsCompletedSuccessfully);
        Assert.NotNull(await live.AsTask().OrHang("the fresh live read"));

        Assert.Equal(requests, world.Requests("GET", SummaryEn).Count + world.Requests("GET", FixtureEn).Count);
    }

    [Fact]
    public async Task AScheduleLeavesOutAnIdThatIsNotAUrnAndKeepsTheOrderAndRepeats()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var schedule = RestDecoder.Decode<Oddin.OddsFeedSdk.API.Models.scheduleEndpoint>(
            Encoding.UTF8.GetBytes(Fixtures.Read("rest/schedule/schedule.xml")));
        schedule.sport_event[0].id = "not a urn";
        schedule.sport_event.Add(schedule.sport_event[1]);

        IReadOnlyList<URN> ids = await caches.ScheduleAsync(_ => Task.FromResult(schedule), En, token)
            .OrHang("the schedule");
        Assert.Equal(new[] { new URN("od:match:198315"), new URN("od:match:198315") }, ids);
        Assert.Null(caches.CachedMatch(Match));
        Assert.Equal("Team Gamma vs Team Delta", caches.CachedMatch(new URN("od:match:198315"))!.Get(Name, En));
    }

    [Fact]
    public async Task APreloadRefusedByAFullQueueCanBeQueuedAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        var sideLoads = new SideLoads(1, 1, EntityWorld.Timeout, world.Clock);
        try
        {
            var caches = WithSideLoads(world, sideLoads);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(sideLoads.Offer(async (_, cancellation) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(cancellation).OrHang("the held side-load release").ConfigureAwait(false);
            }));
            await started.Task.OrHang("the held side-load");
            var secondRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(sideLoads.Offer((_, _) =>
            {
                secondRan.TrySetResult();
                return Task.CompletedTask;
            }));

            caches.Preload(Match, new[] { En });
            Assert.Equal(0, caches.Preloading);

            release.TrySetResult();
            await secondRan.Task.OrHang("the queued side-load");

            // the queue is free again: the same preload is queued and loads the match, which has no
            // competitors to side-load, so the sentinel finds the one place free
            world.Api.Respond(SummaryEn, 200, WithoutCompetitors);
            caches.Preload(Match, new[] { En });
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the preloaded summary request");
            var sentinel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(sideLoads.Offer((_, _) =>
            {
                sentinel.TrySetResult();
                return Task.CompletedTask;
            }));
            await sentinel.Task.OrHang("the sentinel after the preload");
            Assert.Equal(0, caches.Preloading);
            Assert.Equal("Team Alpha vs Team Beta", caches.CachedMatch(Match)!.Get(Name, En));
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }
    }

    [Fact]
    public async Task APreloadWhoseLoadFailsCanBeQueuedAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var token = TestContext.Current.CancellationToken;
        var sideLoads = new SideLoads(10, 1, EntityWorld.Timeout, world.Clock);
        try
        {
            var caches = WithSideLoads(world, sideLoads);
            world.Api.Respond(SummaryEn, new Reply(404, "<response/>"), new Reply(200, Summary));
            caches.Preload(Match, new[] { En });
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the failing preload request");
            var afterFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(sideLoads.Offer((_, _) =>
            {
                afterFailure.TrySetResult();
                return Task.CompletedTask;
            }));
            await afterFailure.Task.OrHang("the sentinel after the failed preload");
            Assert.Equal(0, caches.Preloading);
            Assert.Equal(1, sideLoads.Failed);

            // the same preload is queued again and loads the match
            caches.Preload(Match, new[] { En });
            await world.Api.AwaitRequestsAsync("GET", SummaryEn, 2).OrHang("the second preload request");
            var afterSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(sideLoads.Offer((_, _) =>
            {
                afterSecond.TrySetResult();
                return Task.CompletedTask;
            }));
            await afterSecond.Task.OrHang("the sentinel after the second preload");
            Assert.Equal(0, caches.Preloading);
            Assert.Equal("Team Alpha vs Team Beta", caches.CachedMatch(Match)!.Get(Name, En));
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }
    }

    [Fact]
    public async Task ReadersOfALoadThatFailsShareItsFailureAndTheNextReadLoadsAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(SummaryEn, new Reply(404, "<response/>").After(release.Task), new Reply(200, Summary));
        var first = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the summary request");
        var second = caches.MatchAsync(Match, En, cancellation: token).AsTask();
        release.TrySetResult();
        await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first reader"));
        await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second reader"));
        Assert.Single(world.Requests("GET", SummaryEn));
        Assert.Null(caches.CachedMatch(Match));
        Entry entry = await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the next reader");
        Assert.Equal("Team Alpha vs Team Beta", entry.Get(Name, En));
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);

        var fixtureRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(FixtureEn, new Reply(404, "<response/>").After(fixtureRelease.Task), new Reply(200, Fixture));
        var firstFixture = caches.FixtureAsync(Match, cancellation: token).AsTask();
        await world.Api.AwaitRequestAsync("GET", FixtureEn).OrHang("the fixture request");
        var secondFixture = caches.FixtureAsync(Match, cancellation: token).AsTask();
        fixtureRelease.TrySetResult();
        await Assert.ThrowsAsync<CommunicationException>(() => firstFixture.OrHang("the first fixture reader"));
        await Assert.ThrowsAsync<CommunicationException>(() => secondFixture.OrHang("the second fixture reader"));
        Assert.Single(world.Requests("GET", FixtureEn));
        Assert.Null(caches.CachedFixture(Match));
        Entry fixture = await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the next fixture reader");
        Assert.Equal(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), fixture.Get(StartTime, null));
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
    }

    [Fact]
    public async Task AMatchAndAFixtureAreFreshForTwelveHours()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var token = TestContext.Current.CancellationToken;
        world.Api.Respond(SummaryEn, 200, Summary);
        world.Api.Respond(FixtureEn, 200, Fixture);
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match");
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture");
        world.Time.Advance(TimeSpan.FromHours(11) + TimeSpan.FromMinutes(59));
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match at 11:59");
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture at 11:59");
        Assert.Single(world.Requests("GET", SummaryEn));
        Assert.Single(world.Requests("GET", FixtureEn));
        world.Time.Advance(TimeSpan.FromMinutes(2));
        await caches.MatchAsync(Match, En, cancellation: token).AsTask().OrHang("the match at 12:01");
        await caches.FixtureAsync(Match, cancellation: token).AsTask().OrHang("the fixture at 12:01");
        Assert.Equal(2, world.Requests("GET", SummaryEn).Count);
        Assert.Equal(2, world.Requests("GET", FixtureEn).Count);
    }

    private static MatchCaches Sized(EntityWorld world, long matches, long fixtures)
    {
        return new MatchCaches(
            world.Client,
            world.Profiles,
            world.SideLoads,
            CacheSizes.From(new FeedOptions
            {
                MaxMatchCacheSize = matches,
                MaxFixtureCacheSize = fixtures,
                MaxCompetitorCacheSize = 33,
                MaxPlayerCacheSize = 44,
            }),
            En,
            EntityWorld.Timeout,
            world.Clock,
            NullLoggerFactory.Instance);
    }

    private static MatchCaches OnClock(EntityWorld world, FeedClock clock)
    {
        return new MatchCaches(
            world.Client,
            world.Profiles,
            world.SideLoads,
            CacheSizes.Defaults,
            En,
            EntityWorld.Timeout,
            clock,
            NullLoggerFactory.Instance);
    }

    private static MatchCaches WithSideLoads(EntityWorld world, SideLoads sideLoads)
    {
        return new MatchCaches(
            world.Client,
            world.Profiles,
            sideLoads,
            CacheSizes.Defaults,
            En,
            EntityWorld.Timeout,
            world.Clock,
            NullLoggerFactory.Instance);
    }

    private static T Wait<T>(Task<T> task)
    {
#pragma warning disable VSTHRD002 // Synchronously waiting for the load the hook starts, as the hook is a synchronous clock read.
        return task.OrHang("the load the hook runs").GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    private static EventStatus StatusOf(LiveState<URN>.LiveValues? values)
    {
        Assert.NotNull(values);
        EventStatus? status = values.Get(Status);
        Assert.NotNull(status);
        return status.Value;
    }
}
