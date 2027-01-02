using System.Globalization;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>
/// The eager preload: a match waits or loads once per language, and of its failures it tells the
/// first and every thousandth, and nothing of the feed's own close.
/// </summary>
public class MatchCachesPreloadTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly URN Match = new("od:match:198314");
    private const string SummaryEn = "/v1/sports/en/sport_events/od:match:198314/summary";
    private const string SummaryDe = "/v1/sports/de/sport_events/od:match:198314/summary";

    [Fact]
    public async Task TheFirstFailedPreloadAndEveryThousandthIsLogged()
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        var sideLoads = new SideLoads(10, 1, EntityWorld.Timeout, world.Clock);
        try
        {
            var caches = Caches(world, sideLoads, loggers);
            world.Api.Respond(SummaryEn, 404, "<response/>");
            await PreloadAsync(caches, sideLoads);
            RecordedLine first = Assert.Single(loggers.Lines);
            Assert.Equal(LogLevel.Warning, first.Level);
            Assert.StartsWith(
                "The eager preload could not load match od:match:198314 in en, 1 so far: "
                + "Oddin.OddsFeedSdk.Exceptions.CommunicationException: ",
                first.Text,
                StringComparison.Ordinal);

            await PreloadAsync(caches, sideLoads);
            Assert.Single(loggers.Lines); // the second says nothing new

            caches.PreloadsFailedSoFar(999);
            await PreloadAsync(caches, sideLoads);
            Assert.Equal(2, loggers.Lines.Count);
            Assert.Contains(", 1000 so far: ", loggers.Lines[1].Text, StringComparison.Ordinal);

            await PreloadAsync(caches, sideLoads);
            Assert.Equal(2, loggers.Lines.Count);
            Assert.Equal(4, sideLoads.Failed); // each is counted
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }
    }

    [Fact]
    public async Task AMatchQueuedOrUnderWayInALanguageIsNotQueuedAgain()
    {
        await using var world = await EntityWorld.StartAsync();
        var caches = world.Matches;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string summary = Fixtures.Read("rest/match_summary/match_summary.xml");
        world.Api.Respond(SummaryEn, new Reply(200, summary).After(release.Task));
        world.Api.Respond(SummaryDe, new Reply(200, summary).After(release.Task));
        caches.Preload(Match, [En]);
        await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the preload's request");
        caches.Preload(Match, [En, De]);
        Assert.Equal(2, caches.Preloading); // the match in each language, once
        await world.Api.AwaitRequestAsync("GET", SummaryDe).OrHang("the request in the second language");
        release.TrySetResult();
        Assert.NotNull(await caches.MatchAsync(Match, En, cancellation: TestContext.Current.CancellationToken)
            .AsTask()
            .OrHang("the match"));
        Assert.Single(world.Requests("GET", SummaryEn));
        Assert.Single(world.Requests("GET", SummaryDe));
    }

    [Fact]
    public async Task APreloadTheApiNeverAnswersIsLoggedAndCountedAtItsDeadline()
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        // shorter than the request's own time limit, so that the side-load's token ends the wait
        TimeSpan deadline = EntityWorld.Timeout / 2;
        var sideLoads = new SideLoads(10, 1, deadline, world.Clock);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var caches = Caches(world, sideLoads, loggers);
            world.Api.Respond(SummaryEn, new Reply(404, "<response/>").After(never.Task));
            caches.Preload(Match, [En]);
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the preload's request");
            world.Time.Advance(deadline);
            await AwaitIdleAsync(sideLoads);
            Assert.Equal(0, caches.Preloading);
            Assert.Single(loggers.Lines);
            Assert.Equal(1, sideLoads.Failed);
        }
        finally
        {
            never.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }
    }

    [Fact]
    public async Task AFailedPreloadIsOneLineWhateverTheFeedAndTheApiWrote()
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        var sideLoads = new SideLoads(10, 1, EntityWorld.Timeout, world.Clock);
        try
        {
            var caches = Caches(world, sideLoads, loggers);
            string message = "first\nsecond" + new string('x', 1_000);
            world.Api.RespondWith(_ => new Reply(
                404, "<response response_code=\"NOT_FOUND\"><message>" + message + "</message></response>"));
            caches.Preload(new URN("o\nd:match:198314"), [En]);
            await AwaitIdleAsync(sideLoads);

            string line = Assert.Single(loggers.Lines).Text;
            const string Before = "The eager preload could not load match o?d:match:198314 in en, 1 so far: ";
            Assert.StartsWith(Before, line, StringComparison.Ordinal);
            Assert.Contains("first?second", line, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', line);
            Assert.Equal(Before.Length + 512, line.Length);
        }
        finally
        {
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }
    }

    [Fact]
    public Task APreloadTheClosingClientCutsShortIsNeitherLoggedNorCounted() => CutShortAsync(clientFirst: true);

    [Fact]
    public Task APreloadTheClosingSideLoadsCutShortIsNeitherLoggedNorCounted() => CutShortAsync(clientFirst: false);

    private static async Task CutShortAsync(bool clientFirst)
    {
        await using var world = await EntityWorld.StartAsync();
        using var loggers = new RecordingLoggerFactory();
        var sideLoads = new SideLoads(10, 1, EntityWorld.Timeout, world.Clock);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var caches = Caches(world, sideLoads, loggers);
            world.Api.Respond(SummaryEn, new Reply(404, "<response/>").After(never.Task));
            caches.Preload(Match, [En]);
            await world.Api.AwaitRequestAsync("GET", SummaryEn).OrHang("the preload's request");
            Assert.Equal(1, caches.Preloading);
            if (clientFirst)
            {
                world.CloseClient();
                await AwaitIdleAsync(sideLoads);
            }
            else
            {
                // the worker leaves at once, though the API never answers and the client is still open
                sideLoads.Close();
                await sideLoads.Ended.OrHang("the side-loads");
            }

            Assert.Equal(0, caches.Preloading);
            Assert.Empty(loggers.Lines);
            Assert.Equal(0, sideLoads.Failed);
        }
        finally
        {
            never.TrySetResult();
            sideLoads.Close();
            await sideLoads.Ended.OrHang("the side-loads");
        }
    }

    private static async Task PreloadAsync(MatchCaches caches, SideLoads sideLoads)
    {
        caches.Preload(Match, [En]);
        await AwaitIdleAsync(sideLoads);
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

    private static MatchCaches Caches(EntityWorld world, SideLoads sideLoads, ILoggerFactory loggers) =>
        new(world.Client, world.Profiles, sideLoads, CacheSizes.Defaults, En, EntityWorld.Timeout, world.Clock, loggers);
}
