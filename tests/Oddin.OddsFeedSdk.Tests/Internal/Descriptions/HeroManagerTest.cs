using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Descriptions;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

#pragma warning disable VSTHRD103 // The synchronous members are under test.

namespace Oddin.OddsFeedSdk.Tests.Internal.Descriptions;

/// <summary>
/// The hero manager over the real heroes catalog and REST client, against the fake API: the
/// synchronous members never throw, and the async twins throw only the caller's own cancellation.
/// </summary>
public sealed class HeroManagerTest : IAsyncLifetime
{
    private const string HeroesPath = "/v1/descriptions/heroes";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly HarnessClock _time = new(split: false);
    private readonly FeedClock _clock;
    private readonly RecordingLoggerFactory _logs = new();
    private FakeRestServer _api = null!;
    private RestTransport _transport = null!;
    private ApiClient _client = null!;
    private Heroes _heroes = null!;
    private HeroManager _manager = null!;

    public HeroManagerTest() => _clock = FeedClock.Following(_time);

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
        _manager = new HeroManager(_heroes, _logs.CreateLogger("heroes"));
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _transport?.Dispose();
        if (_api is not null)
            await _api.DisposeAsync();
    }

    [Fact]
    public async Task TheHeroesReadAsTheApiDescribesThemInAListNobodyCanChange()
    {
        // as a client calls it, on the public interface
        var all = ((IHeroManager)_manager).GetHeroes();
        Assert.Equal(
            [
                (1L, "Anti-Mage", "npc_dota_hero_antimage", "https://cdn.example.com/heroes/antimage.png"),
                (2L, "Axe", "npc_dota_hero_axe", "https://cdn.example.com/heroes/axe.png"),
                (3L, "Unknown Hero", "npc_dota_hero_unknown", (string?)null),
            ],
            all.Select(hero => (hero.Id, hero.Name, hero.Key, hero.IconPath)));
        // Java hands out a copy the caller may change; here it is one list that nobody can change
        var mutable = Assert.IsAssignableFrom<ICollection<IHero>>(all);
        Assert.Throws<NotSupportedException>(() => mutable.Clear());
        var indexed = Assert.IsAssignableFrom<IList<IHero>>(all);
        Assert.Throws<NotSupportedException>(() => indexed[0] = new ListedHero(99, "Replacement", "replacement", null));
        var again = _manager.GetHeroes();
        Assert.Equal(3, again.Count);
        Assert.Equal("Anti-Mage", again.First().Name);
        var async = await ((IAsyncHeroManager)_manager).GetHeroesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(
            [
                (1L, "Anti-Mage", "npc_dota_hero_antimage", "https://cdn.example.com/heroes/antimage.png"),
                (2L, "Axe", "npc_dota_hero_axe", "https://cdn.example.com/heroes/axe.png"),
                (3L, "Unknown Hero", "npc_dota_hero_unknown", (string?)null),
            ],
            async.Select(hero => (hero.Id, hero.Name, hero.Key, hero.IconPath)));
        Assert.Equal(3, async.Count);
        Assert.Equal(1, Requests("GET", HeroesPath));
    }

    [Fact]
    public async Task AHeroIsFoundByItsKeyAndAnUnknownKeyIsNull()
    {
        // the key the API sends is the short one, the value a market specifier carries (hero=axe)
        _api.Respond(
            HeroesPath,
            200,
            "<heroes response_code=\"OK\"><hero id=\"1\" name=\"Anti-Mage\" key=\"antimage\"/>"
            + "<hero id=\"2\" name=\"Axe\" key=\"axe\" icon_path=\"https://x/axe.png\"/></heroes>");
        var axe = _manager.GetHeroByKey("axe");
        Assert.NotNull(axe);
        Assert.Equal(2L, axe.Id);
        Assert.Equal("Axe", axe.Name);
        Assert.Null(_manager.GetHeroByKey("nobody"));
        Assert.Null(_manager.GetHeroByKey(""));
        var axeAsync = await _manager.GetHeroByKeyAsync("axe", TestContext.Current.CancellationToken);
        Assert.NotNull(axeAsync);
        Assert.Equal(2L, axeAsync.Id);
        Assert.Equal("Axe", axeAsync.Name);
        Assert.Null(await _manager.GetHeroByKeyAsync("nobody", TestContext.Current.CancellationToken));
        Assert.Null(await _manager.GetHeroByKeyAsync("", TestContext.Current.CancellationToken));
        Assert.Equal(1, Requests("GET", HeroesPath)); // one list, held
    }

    [Fact]
    public async Task AHeroWithAnEmptyKeyIsLeftOutAndCannotBeFoundByAnEmptyKey()
    {
        _api.Respond(
            HeroesPath,
            200,
            HeroesXml("<hero id=\"5\" key=\"\"/>", Hero(1, "Axe", "axe", null)));
        Assert.Equal(["axe"], _manager.GetHeroes().Select(hero => hero.Key));
        Assert.Null(_manager.GetHeroByKey(""));
        Assert.Equal(
            ["axe"],
            (await _manager.GetHeroesAsync(TestContext.Current.CancellationToken)).Select(hero => hero.Key));
        Assert.Null(await _manager.GetHeroByKeyAsync("", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheHeroesAreEmptyAndNullWhenTheListCannotBeFetched()
    {
        _api.Respond(HeroesPath, 400, Fixtures.Read("rest/error/not_found.xml"));
        Assert.Empty(_manager.GetHeroes());
        Assert.Null(_manager.GetHeroByKey("axe"));
        Assert.Empty(await _manager.GetHeroesAsync(TestContext.Current.CancellationToken));
        Assert.Null(await _manager.GetHeroByKeyAsync("axe", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AFailedHeroesReadLogsOnce()
    {
        _api.Respond(HeroesPath, 400, Fixtures.Read("rest/error/not_found.xml"));
        Assert.Empty(await _manager.GetHeroesAsync(TestContext.Current.CancellationToken));
        var line = Assert.Single(_logs.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal("heroes not read, an empty list returned", line.Text);
        Assert.IsType<CommunicationException>(line.Exception);
    }

    [Fact]
    public async Task AFailedHeroByKeyReadLogsOnce()
    {
        _api.Respond(HeroesPath, 400, Fixtures.Read("rest/error/not_found.xml"));
        var key = new string('k', Quoted.MaxValueLength + 5);
        Assert.Null(await _manager.GetHeroByKeyAsync(key, TestContext.Current.CancellationToken));
        var line = Assert.Single(_logs.Lines);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Equal("hero " + Quoted.Short(key) + " not read, null returned", line.Text);
        Assert.IsType<CommunicationException>(line.Exception);
    }

    [Fact]
    public async Task AGoodReadAndAnUnknownKeyLogNothing()
    {
        Assert.Equal(3, _manager.GetHeroes().Count);
        Assert.NotNull(_manager.GetHeroByKey("npc_dota_hero_axe"));
        Assert.Null(_manager.GetHeroByKey("nobody"));
        Assert.Null(_manager.GetHeroByKey(null!));
        Assert.Equal(3, (await _manager.GetHeroesAsync(TestContext.Current.CancellationToken)).Count);
        Assert.NotNull(await _manager.GetHeroByKeyAsync("npc_dota_hero_axe", TestContext.Current.CancellationToken));
        Assert.Null(await _manager.GetHeroByKeyAsync("nobody", TestContext.Current.CancellationToken));
        Assert.Empty(_logs.Lines);
    }

    /// <summary>A list with a refusing code and a hero is no list, held or not: a cold read fails as a failed fetch does.</summary>
    [Fact]
    public async Task AListAnsweredWithACodeThatIsNotOkGivesEmptyAndNullOnAColdRead()
    {
        _api.Respond(
            HeroesPath,
            200,
            "<heroes response_code=\"SERVICE_UNAVAILABLE\"><hero id=\"1\" name=\"Axe\" key=\"axe\"/></heroes>");
        Assert.Empty(_manager.GetHeroes());
        Assert.Null(_manager.GetHeroByKey("axe"));
        Assert.Empty(await _manager.GetHeroesAsync(TestContext.Current.CancellationToken));
        Assert.Null(await _manager.GetHeroByKeyAsync("axe", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AfterClearHeroesTheNextReadAsksTheApiAgainAndReturnsTheNewList()
    {
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null)));
        Assert.Single(_manager.GetHeroes());
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null), Hero(2, "Pudge", "pudge", null)));
        _manager.ClearHeroes();
        var all = await _manager.GetHeroesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["axe", "pudge"], all.Select(hero => hero.Key));
        Assert.Equal(["axe", "pudge"], _manager.GetHeroes().Select(hero => hero.Key));
        Assert.Equal(2, Requests("GET", HeroesPath));
    }

    [Fact]
    public async Task AfterClearHeroesAFailedFetchGivesEmptyAndNull()
    {
        _api.Respond(HeroesPath, 200, HeroesXml(Hero(1, "Axe", "axe", null)));
        Assert.Single(_manager.GetHeroes());
        _api.Respond(HeroesPath, 404, Fixtures.Read("rest/error/not_found.xml"));
        _manager.ClearHeroes();
        Assert.Empty(_manager.GetHeroes());
        Assert.Null(_manager.GetHeroByKey("axe"));
        Assert.Empty(await _manager.GetHeroesAsync(TestContext.Current.CancellationToken));
        Assert.Null(await _manager.GetHeroByKeyAsync("axe", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ANullKeySendsNoRequest()
    {
        Assert.Null(_manager.GetHeroByKey(null!));
        Assert.Null(await _manager.GetHeroByKeyAsync(null!, TestContext.Current.CancellationToken));
        Assert.Empty(_api.Requests());
    }

    [Fact]
    public async Task ACancelledCallerOfGetHeroesAsyncGetsOperationCanceledExceptionAndTheLoadGoesOn()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(HeroesPath, new Reply(200, Fixtures.Read("rest/heroes/heroes.xml")).After(release.Task));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var read = _manager.GetHeroesAsync(cancellation.Token);
        await _api.AwaitRequestsAsync("GET", HeroesPath, 1).OrHang("the request");
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.OrHang("the cancelled read"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);

        release.TrySetResult();
        var all = await _manager.GetHeroesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, all.Count);
        Assert.Equal(1, Requests("GET", HeroesPath));
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task ACancelledCallerOfGetHeroByKeyAsyncGetsOperationCanceledExceptionAndTheLoadGoesOn()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(HeroesPath, new Reply(200, Fixtures.Read("rest/heroes/heroes.xml")).After(release.Task));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var read = _manager.GetHeroByKeyAsync("npc_dota_hero_axe", cancellation.Token);
        await _api.AwaitRequestsAsync("GET", HeroesPath, 1).OrHang("the request");
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.OrHang("the cancelled read"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);

        release.TrySetResult();
        var axe = await _manager.GetHeroByKeyAsync("npc_dota_hero_axe", TestContext.Current.CancellationToken);
        Assert.NotNull(axe);
        Assert.Equal(2L, axe.Id);
        Assert.Equal(1, Requests("GET", HeroesPath));
        Assert.Empty(_logs.Lines);
    }

    [Fact]
    public async Task AReadAfterTheClientClosedGivesEmptyAndNull()
    {
        _transport.Dispose();
        Assert.True(_client.IsClosed);
        Assert.Empty(_manager.GetHeroes());
        Assert.Null(_manager.GetHeroByKey("axe"));
        Assert.Empty(await _manager.GetHeroesAsync(TestContext.Current.CancellationToken));
        Assert.Null(await _manager.GetHeroByKeyAsync("axe", TestContext.Current.CancellationToken));
        Assert.Equal(0L, _heroes.Health().FailedFetches);
        Assert.Equal(0L, _heroes.Health().Failing);
        Assert.Equal(4, _logs.Lines.Count);
        Assert.All(_logs.Lines, line =>
        {
            Assert.Equal(LogLevel.Debug, line.Level);
            Assert.IsType<ObjectDisposedException>(line.Exception);
        });
    }

    [Fact]
    public async Task ASynchronousColdReadUnderASynchronizationContextThatNeverRunsEnds()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NeverRunsContext());
            try
            {
                Assert.Equal(3, _manager.GetHeroes().Count);
                _manager.ClearHeroes(); // the second getter reads cold too
                Assert.NotNull(_manager.GetHeroByKey("npc_dota_hero_axe"));
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                done.TrySetResult();
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        await done.Task.OrHang("the synchronous cold read on a stuck context");
        thread.Join();
        Assert.Null(failure);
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

    private sealed class NeverRunsContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
        }
    }
}
