using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Catalog;

/// <summary>
/// The Dota 2 heroes over the real REST client, against the fake API. Background refreshes wait in a
/// queue until the test runs them.
/// </summary>
public sealed class HeroesTest : IAsyncLifetime
{
    private const string HeroesPath = "/v1/descriptions/heroes";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly HarnessClock _time = new(split: false);
    private readonly FeedClock _clock;
    private readonly List<Func<Task>> _queuedRefreshes = [];
    private readonly Lock _refreshLock = new();
    private FakeRestServer _api = null!;
    private RestTransport _transport = null!;
    private ApiClient _client = null!;
    private Heroes _heroes = null!;

    public HeroesTest() => _clock = FeedClock.Following(_time);

    public async ValueTask InitializeAsync()
    {
        _api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(_api.ApiHost, Timeout);
        _transport = RestTestSupport.Transport(settings, _time);
        _client = new ApiClient(
            new ApiReader(_transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        _heroes = new Heroes(_client, Timeout, _clock);
        _heroes.RunRefresh = AddRefresh;
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _transport?.Dispose();
        if (_api is not null)
            await _api.DisposeAsync();
    }

    [Fact]
    public async Task TheHeroesAreListedByIdAsTheFixtureHasThem()
    {
        Assert.Equal(
            [
                new ListedHero(
                    1,
                    "Anti-Mage",
                    "npc_dota_hero_antimage",
                    "https://cdn.example.com/heroes/antimage.png"),
                new ListedHero(2, "Axe", "npc_dota_hero_axe", "https://cdn.example.com/heroes/axe.png"),
                new ListedHero(3, "Unknown Hero", "npc_dota_hero_unknown", null),
            ],
            await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1, Requests("GET", HeroesPath)); // one list, in no locale
    }

    [Fact]
    public async Task AHeroIsFoundByItsKeyAndAnUnknownKeyIsNull()
    {
        _api.Respond(
            HeroesPath,
            200,
            HeroesXml(Hero(7, "Pudge", "pudge", null), Hero(2, "Axe", "axe", "https://x/axe.png")));
        var all = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal([2L, 7L], all.Select(hero => hero.Id));
        var pudge = await _heroes.HeroAsync("pudge", cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(pudge);
        Assert.Equal(7L, pudge.Id);
        Assert.Equal("Pudge", pudge.Name);
        Assert.Equal("pudge", pudge.Key);
        Assert.Null(pudge.IconPath); // none for a hero without one
        var axe = await _heroes.HeroAsync("axe", cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(axe);
        Assert.Equal("https://x/axe.png", axe.IconPath);
        Assert.Null(await _heroes.HeroAsync("nobody", cancellation: TestContext.Current.CancellationToken));
        Assert.Null(await _heroes.HeroAsync("Pudge", cancellation: TestContext.Current.CancellationToken)); // keys are matched as they are
    }

    [Fact]
    public async Task TheHeroesRefreshAfterTheirAgeAndAreServedStaleWhileItRuns()
    {
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Old", "old", null)));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "New", "new", null)));
        _time.Advance(Heroes.RefreshAge - TimeSpan.FromSeconds(1));
        var young = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal("Old", young[0].Name);
        Assert.Equal(0, QueuedRefreshCount); // younger than the refresh age: no refresh
        _time.Advance(TimeSpan.FromSeconds(2));
        var stale = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal("Old", stale[0].Name); // served stale
        await RunRefreshes();
        var refreshed = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal("New", refreshed[0].Name);
        Assert.Equal(2, Requests("GET", HeroesPath));
        Assert.Equal("heroes", _heroes.Health().Name);
        Assert.Equal(1L, _heroes.Health().ServedStale);
    }

    [Fact]
    public async Task TheHeroesAreServedForAsLongAsTheyCannotBeFetched()
    {
        _api.Respond(
            HeroesPath,
            200,
            HeroesXml(
                Hero(1, "Anti-Mage", "antimage", null),
                Hero(2, "Axe", "axe", null),
                Hero(3, "Pudge", "pudge", null)));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _api.Respond(HeroesPath, 404, Fixtures.Read("rest/error/not_found.xml"));
        _time.Advance(TimeSpan.FromDays(30));
        Assert.Equal(3, (await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken)).Count); // stale, not gone
        await RunRefreshes();
        Assert.Equal(3, (await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken)).Count);
        Assert.NotNull(await _heroes.HeroAsync("axe", cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1L, _heroes.Health().Failing);
    }

    [Fact]
    public async Task AnEmptyListDoesNotReplaceOneWithHeroesInIt()
    {
        _api.Respond(HeroesPath, 200, HeroesXml());
        Assert.Empty(await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken)); // an empty list replaces nothing
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null)));
        _time.Advance(Heroes.RefreshAge + TimeSpan.FromSeconds(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        await RunRefreshes();
        Assert.NotNull(await _heroes.HeroAsync("axe", cancellation: TestContext.Current.CancellationToken));
        _api.Respond(HeroesPath, 200, HeroesXml());
        _time.Advance(Heroes.RefreshAge + TimeSpan.FromSeconds(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        await RunRefreshes();
        var all = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(["axe"], all.Select(hero => hero.Key));
        Assert.Equal(1L, _heroes.Health().FailedFetches);
    }

    [Fact]
    public async Task TheRefreshAgeIsOneHourAndTheEdgeOfTheWindowIsExact()
    {
        Assert.Equal(TimeSpan.FromHours(1), Heroes.RefreshAge);
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromHours(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(0, QueuedRefreshCount); // exactly one hour old: still served as it is
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, QueuedRefreshCount); // one millisecond past the hour: a refresh
    }

    [Fact]
    public async Task AFailedRefreshBacksTheNextOneOffFromTheFailureAndKeepsServingTheList()
    {
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null)));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _api.Respond(HeroesPath, 404, Fixtures.Read("rest/error/not_found.xml"));
        _time.Advance(Heroes.RefreshAge + TimeSpan.FromSeconds(1));
        Assert.Single(await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken)); // a list of one hero is served
        await RunRefreshes();
        var fetched = Requests("GET", HeroesPath);
        for (var i = 0; i < 5; i++)
        {
            Assert.Single(await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken));
            var axe = await _heroes.HeroAsync("axe", cancellation: TestContext.Current.CancellationToken);
            Assert.NotNull(axe);
            Assert.Equal("axe", axe.Key);
        }

        Assert.Equal(0, QueuedRefreshCount); // backing off: no refresh starts
        Assert.Equal(fetched, Requests("GET", HeroesPath));
        _time.Advance(TimeSpan.FromSeconds(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, QueuedRefreshCount); // the backoff ended: a refresh
    }

    [Fact]
    public async Task ConcurrentFirstReadsShareOneFetch()
    {
        const int readers = 8;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = new List<Task<IReadOnlyList<IHero>>>();
        for (var i = 0; i < readers; i++)
        {
            results.Add(Task.Run(async () =>
            {
                await start.Task;
                return await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
            }));
        }

        start.SetResult();
        foreach (var result in results)
            Assert.Equal(3, (await result.OrHang("a reader")).Count);
        Assert.Equal(1, Requests("GET", HeroesPath)); // one fetch for 8 readers
    }

    [Fact]
    public async Task TheListIsNotChangeableByAReader()
    {
        var list = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        var mutable = Assert.IsAssignableFrom<ICollection<IHero>>(list);
        Assert.Throws<NotSupportedException>(() => mutable.Clear());
        var indexed = Assert.IsAssignableFrom<IList<IHero>>(list);
        Assert.Throws<NotSupportedException>(() => indexed[0] = new ListedHero(99, "Replacement", "replacement", null));
        var again = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(3, again.Count);
        Assert.Equal("Anti-Mage", again[0].Name);
    }

    [Fact]
    public async Task TheFirstReadFailsWhenNothingIsHeldAndTheListCannotBeFetched()
    {
        _api.Respond(HeroesPath, 404, Fixtures.Read("rest/error/not_found.xml"));
        await Assert.ThrowsAsync<CommunicationException>(
            () => _heroes.HeroAsync("axe", cancellation: TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task AKeyTheListDoesNotHaveFetchesNothingAndAHeroNewUpstreamShowsUpWithTheRefresh()
    {
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null)));
        Assert.NotNull(await _heroes.HeroAsync("axe", cancellation: TestContext.Current.CancellationToken));
        _api.Respond(
            HeroesPath,
            200,
            HeroesXml(Hero(1, "Axe", "axe", null), Hero(2, "Pudge", "pudge", null)));
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(await _heroes.HeroAsync("pudge", cancellation: TestContext.Current.CancellationToken)); // the API serves the list held for an hour: a miss does not ask it again
        _time.Advance(Heroes.RefreshAge - TimeSpan.FromMinutes(5));
        Assert.Null(await _heroes.HeroAsync("pudge", cancellation: TestContext.Current.CancellationToken)); // exactly an hour old: still the list held
        Assert.Equal(1, Requests("GET", HeroesPath));
        Assert.Equal(0, QueuedRefreshCount);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await _heroes.HeroAsync("pudge", cancellation: TestContext.Current.CancellationToken)); // served stale while the refresh runs
        await RunRefreshes();
        var pudge = await _heroes.HeroAsync("pudge", cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(pudge);
        Assert.Equal(2L, pudge.Id);
        Assert.Equal(2, Requests("GET", HeroesPath));
    }

    [Fact]
    public async Task AnEmptyListOverAnEmptyListIsNoFailureAndAHeroListedLaterReplacesIt()
    {
        _api.Respond(HeroesPath, 200, HeroesXml());
        Assert.Empty(await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken));
        _time.Advance(Heroes.RefreshAge + TimeSpan.FromSeconds(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        await RunRefreshes();
        Assert.Equal(0L, _heroes.Health().FailedFetches); // an empty list replaces an empty one: no failure
        Assert.Equal(0L, _heroes.Health().Failing);
        Assert.Equal(2, Requests("GET", HeroesPath));
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null)));
        _time.Advance(Heroes.RefreshAge + TimeSpan.FromSeconds(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        await RunRefreshes();
        var all = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(["axe"], all.Select(hero => hero.Key));
    }

    [Fact]
    public async Task ARefreshOfOnlyHeroesWithoutAKeyDoesNotReplaceTheListAndCountsAsFailed()
    {
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null)));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _api.Respond(
            HeroesPath,
            200,
            HeroesXml("<hero id=\"2\" name=\"No key\"/>", "<hero id=\"3\" name=\"Empty key\" key=\"\"/>"));
        _time.Advance(Heroes.RefreshAge + TimeSpan.FromSeconds(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        await RunRefreshes();
        var all = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(["axe"], all.Select(hero => hero.Key));
        Assert.Equal(1L, _heroes.Health().FailedFetches);
    }

    [Fact]
    public async Task AnEmptyAnswerToARefreshIsRefusedThoughTheListWasClearedMeanwhile()
    {
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null)));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _time.Advance(Heroes.RefreshAge + TimeSpan.FromSeconds(1));
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(HeroesPath, new Reply(200, HeroesXml()).After(drain.Task));
        var refreshing = TakeRefresh()();
        await _api.AwaitRequestsAsync("GET", HeroesPath, 2).OrHang("the refresh request");
        _heroes.Clear();
        drain.SetResult();
        await refreshing.OrHang("the refresh");
        Assert.Equal(1L, _heroes.Health().FailedFetches);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("hero")]
    public async Task AReadWaitsNoLongerThanTheDeadlineItWasGivenAndTheFetchGoesOn(string read)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(
            HeroesPath,
            new Reply(200, HeroesXml(Hero(1, "Axe", "axe", null))).After(release.Task));
        var given = TimeSpan.FromSeconds(1);
        Task waiting = read == "all"
            ? _heroes.AllAsync(Deadline.In(given, _clock.MonoNanos), TestContext.Current.CancellationToken).AsTask()
            : _heroes.HeroAsync("axe", Deadline.In(given, _clock.MonoNanos), TestContext.Current.CancellationToken).AsTask();
        await _api.AwaitRequestsAsync("GET", HeroesPath, 1).OrHang("the request");
        _time.Advance(given - TimeSpan.FromTicks(1));
        Assert.False(waiting.IsCompleted);
        _time.Advance(TimeSpan.FromTicks(1));
        await Assert.ThrowsAsync<CommunicationException>(() => waiting.OrHang("the read whose deadline passed"));

        // the fetch has its own, longer deadline: another read is served from it
        if (read == "all")
        {
            var another = _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken).AsTask();
            release.SetResult();
            Assert.Equal(["axe"], (await another.OrHang("the other read")).Select(hero => hero.Key));
        }
        else
        {
            var another = _heroes.HeroAsync("axe", cancellation: TestContext.Current.CancellationToken).AsTask();
            release.SetResult();
            var axe = await another.OrHang("the other read");
            Assert.NotNull(axe);
            Assert.Equal("axe", axe.Key);
        }

        Assert.Equal(1, Requests("GET", HeroesPath));
    }

    [Fact]
    public async Task AHeroWithoutAKeyCannotBeNamedAndIsLeftOutAndOneWithoutANameHasAnEmptyOne()
    {
        _api.Respond(
            HeroesPath,
            200,
            HeroesXml(
                "<hero id=\"5\" name=\"No key\"/>",
                "<hero id=\"6\" key=\"nameless\"/>",
                Hero(1, "Axe", "axe", null)));
        var all = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(["axe", "nameless"], all.Select(hero => hero.Key));
        var nameless = await _heroes.HeroAsync("nameless", cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(nameless);
        Assert.Equal("", nameless.Name);
    }

    [Fact]
    public async Task AHeldListIsReadSynchronously()
    {
        await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        var all = _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.True(all.IsCompletedSuccessfully);
        Assert.Equal(3, (await all).Count);
        var hero = _heroes.HeroAsync("npc_dota_hero_axe", cancellation: TestContext.Current.CancellationToken);
        Assert.True(hero.IsCompletedSuccessfully);
        var axe = await hero;
        Assert.NotNull(axe);
        Assert.Equal(2L, axe.Id);
        var missing = _heroes.HeroAsync("nobody", cancellation: TestContext.Current.CancellationToken);
        Assert.True(missing.IsCompletedSuccessfully);
        Assert.Null(await missing);
        Assert.Equal(1, Requests("GET", HeroesPath));
    }

    [Fact]
    public async Task AnEmptyAnswerToAReadDoesNotReplaceTheListAPreloadFilledMeanwhile()
    {
        var fill = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(
            HeroesPath,
            new Reply(200, Fixtures.Read("rest/heroes/heroes.xml")).After(fill.Task),
            new Reply(200, HeroesXml()).After(drain.Task));
        // both begin with nothing held, the read after the preload
        var preloading = _heroes.PreloadAsync(TestContext.Current.CancellationToken);
        await _api.AwaitRequestsAsync("GET", HeroesPath, 1).OrHang("the preload's request");
        var reading = _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken).AsTask();
        await _api.AwaitRequestsAsync("GET", HeroesPath, 2).OrHang("the read's request");

        fill.SetResult();
        await preloading.OrHang("the preload");
        drain.SetResult();
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => reading.OrHang("the read"));
        Assert.Equal("heroes: an empty list does not replace one of 3", refused.Message);

        var all = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(3, all.Count);
        Assert.Equal(1L, _heroes.Health().FailedFetches);
        Assert.Equal(2, Requests("GET", HeroesPath));
    }

    [Fact]
    public async Task TwoHeroesWithOneKeyTheFirstInIdOrderCounts()
    {
        _api.Respond(
            HeroesPath,
            200,
            HeroesXml(Hero(5, "Second", "same", null), Hero(2, "First", "same", null)));
        var all = await _heroes.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal([2L, 5L], all.Select(hero => hero.Id));
        var hero = await _heroes.HeroAsync("same", cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(hero);
        Assert.Equal(2L, hero.Id);
        Assert.Equal("First", hero.Name);
    }

    private void AddRefresh(Func<Task> refresh)
    {
        lock (_refreshLock)
            _queuedRefreshes.Add(refresh);
    }

    private int QueuedRefreshCount
    {
        get
        {
            lock (_refreshLock)
                return _queuedRefreshes.Count;
        }
    }

    private Func<Task> TakeRefresh()
    {
        lock (_refreshLock)
        {
            var refresh = _queuedRefreshes[0];
            _queuedRefreshes.RemoveAt(0);
            return refresh;
        }
    }

    private async Task RunRefreshes()
    {
        List<Func<Task>> queued;
        lock (_refreshLock)
        {
            queued = [.. _queuedRefreshes];
            _queuedRefreshes.Clear();
        }

        foreach (var refresh in queued)
            await refresh().OrHang("a queued refresh");
    }

    private int Requests(string method, string path) =>
        _api.Requests().Count(request =>
            string.Equals(request.Method, method, StringComparison.Ordinal)
            && string.Equals(request.Path, path, StringComparison.Ordinal));

    private static string Hero(int id, string name, string key, string? iconPath) =>
        "<hero id=\"" + id + "\" name=\"" + name + "\" key=\"" + key + "\""
        + (iconPath is null ? "" : " icon_path=\"" + iconPath + "\"") + "/>";

    private static string HeroesXml(params string[] heroes) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><heroes response_code=\"OK\">" + string.Concat(heroes)
        + "</heroes>";
}
