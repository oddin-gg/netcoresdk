using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Oddin.OddsFeedSdk.AMQP;
using Oddin.OddsFeedSdk.API;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Managers;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.API;

public class HeroesTests
{
    private const string Sample =
        "<heroes response_code=\"OK\">" +
        "<hero id=\"1\" name=\"Anti-Mage\" key=\"antimage\" icon_path=\"https://cdn.example/heroes/antimage.png\"/>" +
        "<hero id=\"14\" name=\"Pudge\" key=\"pudge\"/>" +
        "</heroes>";

    private static HeroesModel Parse(string xml)
    {
        Assert.True(XmlHelper.TryDeserialize<HeroesModel>(xml, out var model));
        return model;
    }

    private static HeroesModel Model(params (uint id, string name, string key, string icon)[] heroes) =>
        new()
        {
            heroes = heroes
                .Select(h => new hero { id = h.id, name = h.name, key = h.key, icon_path = h.icon })
                .ToArray()
        };

    // ---- parsing ----

    [Fact]
    public void ParsesAHeroWithAnIcon()
    {
        var model = Parse(Sample);

        Assert.Equal(2, model.heroes.Length);
        var antimage = model.heroes[0];
        Assert.Equal(1u, antimage.id);
        Assert.Equal("Anti-Mage", antimage.name);
        Assert.Equal("antimage", antimage.key);
        Assert.Equal("https://cdn.example/heroes/antimage.png", antimage.icon_path);
    }

    [Fact]
    public void ParsesAHeroWithoutAnIconAsNull()
    {
        var pudge = Parse(Sample).heroes[1];

        Assert.Equal(14u, pudge.id);
        Assert.Equal("Pudge", pudge.name);
        Assert.Equal("pudge", pudge.key);
        Assert.Null(pudge.icon_path);
    }

    [Fact]
    public void ParsesTheResponseCodeWhenGivenAndAcceptsItsAbsence()
    {
        Assert.True(Parse(Sample).response_codeSpecified);
        Assert.False(Parse("<heroes><hero id=\"1\" name=\"A\" key=\"a\"/></heroes>").response_codeSpecified);
    }

    // ---- the call ----

    [Fact]
    public async Task ApiClientRequestsTheGlobalHeroesRoute()
    {
        using var server = StubServer.Start(Sample);
        using var restClient = new RestClient(new StubConfiguration(server.Authority));
        IHeroesApiClient client = new ApiClient(new ApiModelMapper(), new StubConfiguration(server.Authority), restClient);

        var model = await client.GetHeroesAsync();

        Assert.Equal("/v1/descriptions/heroes", server.LastPath);
        Assert.Equal("GET", server.LastMethod);
        Assert.Equal(2, model.heroes.Length);
    }

    // ---- the cache ----

    [Fact]
    public void LoadsOnceAndServesTheCachedListWithinTheHour()
    {
        var api = new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null)));
        var clock = new Clock();
        var cache = new HeroesCache(api, clock.Now);

        Assert.Single(cache.GetHeroes());
        clock.Advance(HeroesCache.RefreshInterval - TimeSpan.FromSeconds(1));
        Assert.Single(cache.GetHeroes());
        Assert.NotNull(cache.GetHeroByKey("antimage"));

        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public void TheIntervalsAreOneHourAndOneMinute()
    {
        Assert.Equal(TimeSpan.FromHours(1), HeroesCache.RefreshInterval);
        Assert.Equal(TimeSpan.FromMinutes(1), HeroesCache.RetryInterval);
    }

    [Fact]
    public void TheDefaultClockIsTheCurrentUtcTime()
    {
        var cache = new HeroesCache(new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null))));
        var field = typeof(HeroesCache).GetField("_utcNow", BindingFlags.Instance | BindingFlags.NonPublic);
        var clock = (Func<DateTime>)field.GetValue(cache);

        var before = DateTime.UtcNow;
        var read = clock();
        var after = DateTime.UtcNow;

        Assert.Equal(DateTimeKind.Utc, read.Kind);
        Assert.InRange(read, before, after);
        Assert.NotEqual(clock(), new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void TheListIsAReadOnlyViewNotTheInternalList()
    {
        var cache = new HeroesCache(new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null))), new Clock().Now);

        var heroes = cache.GetHeroes();

        Assert.IsNotType<List<IHero>>(heroes);
        var list = Assert.IsAssignableFrom<IList<IHero>>(heroes);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list.Add(null));
        Assert.Throws<NotSupportedException>(() => list.Clear());
        Assert.Single(cache.GetHeroes());
        Assert.NotNull(cache.GetHeroByKey("antimage"));
    }

    [Fact]
    public void TheEmptyListBeforeAnySuccessIsReadOnlyToo()
    {
        var cache = new HeroesCache(new FakeHeroesApi(null) { Throw = true }, new Clock().Now);

        var list = Assert.IsAssignableFrom<IList<IHero>>(cache.GetHeroes());

        Assert.True(list.IsReadOnly);
    }

    [Fact]
    public void TheRetryHoldOffCountsFromTheFailureNotFromTheStartOfTheRequest()
    {
        var clock = new Clock();
        var api = new FakeHeroesApi(null) { Throw = true, OnCall = () => clock.Advance(TimeSpan.FromSeconds(30)) };
        var cache = new HeroesCache(api, clock.Now);
        Assert.Empty(cache.GetHeroes());
        Assert.Equal(1, api.Calls);

        // 30 s of request plus 59 s: a minute counted from the start would be over, from the failure it is not
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Empty(cache.GetHeroes());
        Assert.Equal(1, api.Calls);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(cache.GetHeroes());
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public void AFailedRefreshWithAHeldListHoldsOffTheNextAttemptAndKeepsServingTheList()
    {
        var api = new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null)));
        var clock = new Clock();
        var cache = new HeroesCache(api, clock.Now);
        Assert.Single(cache.GetHeroes());
        api.Throw = true;
        clock.Advance(HeroesCache.RefreshInterval);

        for (var i = 0; i < 5; i++)
        {
            Assert.Single(cache.GetHeroes());
            Assert.NotNull(cache.GetHeroByKey("antimage"));
        }
        Assert.Equal(2, api.Calls);

        clock.Advance(HeroesCache.RetryInterval);
        Assert.Single(cache.GetHeroes());
        Assert.Equal(3, api.Calls);
    }

    [Fact]
    public void ConcurrentFirstCallsOfGetHeroesMakeOneApiCall()
    {
        var api = new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null))) { Delay = TimeSpan.FromMilliseconds(300) };
        var cache = new HeroesCache(api, new Clock().Now);

        var counts = RunOnDedicatedThreads(8, () => cache.GetHeroes().Count);

        Assert.All(counts, c => Assert.Equal(1, c));
        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public void ConcurrentFirstCallsOfGetHeroByKeyMakeOneApiCall()
    {
        var api = new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null))) { Delay = TimeSpan.FromMilliseconds(300) };
        var cache = new HeroesCache(api, new Clock().Now);

        var found = RunOnDedicatedThreads(8, () => cache.GetHeroByKey("antimage") is null ? 0 : 1);

        Assert.All(found, f => Assert.Equal(1, f));
        Assert.Equal(1, api.Calls);
    }

    // Dedicated threads, not pool tasks: the cache blocks a thread while it holds the lock.
    private static int[] RunOnDedicatedThreads(int count, Func<int> work)
    {
        var results = new int[count];
        using var start = new ManualResetEventSlim(false);
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
        {
            start.Wait();
            results[i] = work();
        })).ToList();
        threads.ForEach(t => t.Start());
        start.Set();
        foreach (var thread in threads)
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        return results;
    }

    [Fact]
    public void RefreshesAfterTheHour()
    {
        var api = new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null)));
        var clock = new Clock();
        var cache = new HeroesCache(api, clock.Now);
        Assert.Single(cache.GetHeroes());

        api.Next = Model((1, "Anti-Mage", "antimage", null), (14, "Pudge", "pudge", null));
        clock.Advance(HeroesCache.RefreshInterval);

        Assert.Equal(2, cache.GetHeroes().Count);
        Assert.Equal(2, api.Calls);
        Assert.Equal("Pudge", cache.GetHeroByKey("pudge").Name);
    }

    [Fact]
    public void ARefreshReplacesTheKeysToo()
    {
        var api = new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null)));
        var clock = new Clock();
        var cache = new HeroesCache(api, clock.Now);
        Assert.NotNull(cache.GetHeroByKey("antimage"));

        api.Next = Model((14, "Pudge", "pudge", null));
        clock.Advance(HeroesCache.RefreshInterval);

        Assert.Null(cache.GetHeroByKey("antimage"));
        Assert.NotNull(cache.GetHeroByKey("pudge"));
    }

    [Fact]
    public void KeepsTheOldListWhenTheRefreshFails()
    {
        var api = new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null)));
        var clock = new Clock();
        var cache = new HeroesCache(api, clock.Now);
        Assert.Single(cache.GetHeroes());

        api.Next = null;
        api.Throw = true;
        clock.Advance(HeroesCache.RefreshInterval);

        Assert.Single(cache.GetHeroes());
        Assert.NotNull(cache.GetHeroByKey("antimage"));
        Assert.Equal(2, api.Calls);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("nullheroes")]
    public void KeepsTheOldListWhenTheRefreshIsEmpty(string kind)
    {
        var api = new FakeHeroesApi(Model((1, "Anti-Mage", "antimage", null)));
        var clock = new Clock();
        var cache = new HeroesCache(api, clock.Now);
        Assert.Single(cache.GetHeroes());

        api.Next = kind switch
        {
            "null" => null,
            "empty" => new HeroesModel { heroes = Array.Empty<hero>() },
            _ => new HeroesModel { heroes = null }
        };
        clock.Advance(HeroesCache.RefreshInterval);

        Assert.Single(cache.GetHeroes());
        Assert.NotNull(cache.GetHeroByKey("antimage"));
    }

    [Fact]
    public void AnAnswerWithANonOkResponseCodeIsNoList()
    {
        var model = Model((1, "Anti-Mage", "antimage", null));
        model.response_code = ResponseCode.FORBIDDEN;
        model.response_codeSpecified = true;
        var cache = new HeroesCache(new FakeHeroesApi(model), new Clock().Now);

        Assert.Empty(cache.GetHeroes());
        Assert.Null(cache.GetHeroByKey("antimage"));
    }

    [Fact]
    public void AFailedFirstLoadGivesAnEmptyListAndNullAndNeverThrows()
    {
        var api = new FakeHeroesApi(null) { Throw = true };
        var cache = new HeroesCache(api, new Clock().Now);

        Assert.Empty(cache.GetHeroes());
        Assert.Null(cache.GetHeroByKey("pudge"));
    }

    [Fact]
    public void RetriesAFailedLoadAfterTheRetryIntervalNotOnEveryCall()
    {
        var api = new FakeHeroesApi(null) { Throw = true };
        var clock = new Clock();
        var cache = new HeroesCache(api, clock.Now);
        Assert.Empty(cache.GetHeroes());
        Assert.Empty(cache.GetHeroes());
        Assert.Equal(1, api.Calls);

        clock.Advance(HeroesCache.RetryInterval - TimeSpan.FromSeconds(1));
        Assert.Empty(cache.GetHeroes());
        Assert.Equal(1, api.Calls);

        api.Throw = false;
        api.Next = Model((14, "Pudge", "pudge", null));
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Single(cache.GetHeroes());
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public void LooksAHeroUpByItsKeyAndKeepsAllFields()
    {
        var api = new FakeHeroesApi(Model(
            (1, "Anti-Mage", "antimage", "https://cdn.example/a.png"),
            (14, "Pudge", "pudge", null)));
        var cache = new HeroesCache(api, new Clock().Now);

        var antimage = cache.GetHeroByKey("antimage");
        Assert.Equal(1, antimage.Id);
        Assert.Equal("Anti-Mage", antimage.Name);
        Assert.Equal("antimage", antimage.Key);
        Assert.Equal("https://cdn.example/a.png", antimage.IconPath);
        Assert.Null(cache.GetHeroByKey("pudge").IconPath);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData("PUDGE")]
    [InlineData(null)]
    public void AnUnknownKeyGivesNull(string key)
    {
        var cache = new HeroesCache(new FakeHeroesApi(Model((14, "Pudge", "pudge", null))), new Clock().Now);

        Assert.Null(cache.GetHeroByKey(key));
    }

    [Fact]
    public void NullKeyDoesNotCallTheApi()
    {
        var api = new FakeHeroesApi(Model((14, "Pudge", "pudge", null)));
        var cache = new HeroesCache(api, new Clock().Now);

        Assert.Null(cache.GetHeroByKey(null));
        Assert.Equal(0, api.Calls);
    }

    [Fact]
    public void ADuplicateOrMissingKeyDoesNotBreakTheLookup()
    {
        var api = new FakeHeroesApi(Model(
            (1, "First", "dup", null),
            (2, "Second", "dup", null),
            (3, "NoKey", null, null),
            (4, "EmptyKey", "", null),
            (14, "Pudge", "pudge", null)));
        var cache = new HeroesCache(api, new Clock().Now);

        Assert.Equal(5, cache.GetHeroes().Count);
        Assert.Equal("First", cache.GetHeroByKey("dup").Name);
        Assert.Null(cache.GetHeroByKey(""));
        Assert.NotNull(cache.GetHeroByKey("pudge"));
    }

    [Fact]
    public void ANullElementInTheResponseIsSkipped()
    {
        var model = new HeroesModel { heroes = new[] { null, new hero { id = 14, name = "Pudge", key = "pudge" } } };
        var cache = new HeroesCache(new FakeHeroesApi(model), new Clock().Now);

        Assert.Single(cache.GetHeroes());
    }

    // ---- the public accessor ----

    [Fact]
    public void TheManagerServesTheCache()
    {
        var api = new FakeHeroesApi(Parse(Sample));
        IHeroManager manager = new HeroManager(new HeroesCache(api, new Clock().Now));

        Assert.Equal(new[] { "antimage", "pudge" }, manager.GetHeroes().Select(h => h.Key).ToArray());
        Assert.Equal("Pudge", manager.GetHeroByKey("pudge").Name);
        Assert.Null(manager.GetHeroByKey("nobody"));
    }

    [Fact]
    public void TheManagerNeverThrowsWhenTheApiIsDown()
    {
        IHeroManager manager = new HeroManager(new HeroesCache(new FakeHeroesApi(null) { Throw = true }, new Clock().Now));

        Assert.Empty(manager.GetHeroes());
        Assert.Null(manager.GetHeroByKey("pudge"));
    }

    [Fact]
    public void TheFeedExposesTheHeroManagerAndIOddsFeedIsUnchanged()
    {
        Assert.Contains(typeof(Feed).GetProperties(), p => p.Name == nameof(Feed.HeroManager)
            && p.PropertyType == typeof(IHeroManager));
        Assert.DoesNotContain(
            typeof(Oddin.OddsFeedSdk.Abstractions.IOddsFeed).GetProperties(),
            p => p.PropertyType == typeof(IHeroManager));
        Assert.DoesNotContain(
            typeof(IApiClient).GetMethods(),
            m => m.Name == nameof(IHeroesApiClient.GetHeroesAsync));
    }

    // The Feed constructor re-initialises the process-wide SDK logger, which other tests read in parallel,
    // so the feed is built without its constructor: the real service registrations are used as they are.
    [Fact]
    public void TheFeedServesHeroesFromTheApi()
    {
        using var server = StubServer.Start(Sample);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var feed = (Feed)RuntimeHelpers.GetUninitializedObject(typeof(Feed));
        typeof(Feed).GetField("_config", flags).SetValue(feed, new StubConfiguration(server.Authority));
        var services = typeof(Feed).GetMethod("BuildServices", flags)
            .Invoke(feed, new object[] { new ExchangeNameProvider() });
        typeof(Feed).GetField("Services", flags).SetValue(feed, services);

        Assert.Equal("Pudge", feed.HeroManager.GetHeroByKey("pudge").Name);
        Assert.Equal(2, feed.HeroManager.GetHeroes().Count);
        Assert.Same(feed.HeroManager, feed.HeroManager);
        Assert.Equal("/v1/descriptions/heroes", server.LastPath);
    }

    // ---- helpers ----

    private sealed class Clock
    {
        private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public DateTime Now() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeHeroesApi : IHeroesApiClient
    {
        public FakeHeroesApi(HeroesModel next) => Next = next;

        public HeroesModel Next { get; set; }
        public bool Throw { get; set; }
        public TimeSpan Delay { get; set; }
        public Action OnCall { get; set; }
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<HeroesModel> GetHeroesAsync()
        {
            Interlocked.Increment(ref _calls);
            if (Delay > TimeSpan.Zero)
                Thread.Sleep(Delay);
            OnCall?.Invoke();
            if (Throw)
                throw new InvalidOperationException("api down");
            return Task.FromResult(Next);
        }
    }

    private sealed class StubServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly string _payload;

        private StubServer(HttpListener listener, string authority, string payload)
        {
            _listener = listener;
            _payload = payload;
            Authority = authority;
        }

        public string Authority { get; }
        public string LastPath { get; private set; }
        public string LastMethod { get; private set; }

        public static StubServer Start(string payload)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            var server = new StubServer(listener, $"localhost:{port}", payload);
            Task.Run(server.Serve);
            return server;
        }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }

                LastPath = context.Request.Url.AbsolutePath;
                LastMethod = context.Request.HttpMethod;
                var body = Encoding.UTF8.GetBytes(
                    LastPath.EndsWith("/producers") ? "<producers><producer id=\"1\" name=\"prematch\" description=\"d\" api_url=\"u\" active=\"true\" scope=\"prematch\"/></producers>" : _payload);
                context.Response.ContentType = "application/xml";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }

    private sealed class StubConfiguration : IFeedConfiguration
    {
        public StubConfiguration(string apiHost) => ApiHost = apiHost;

        public string AccessToken => "token";
        public System.Globalization.CultureInfo DefaultLocale => new("en");
        public int MaxInactivitySeconds => 20;
        public int MaxRecoveryExecutionMinutes => 15;
        public int? NodeId => null;
        public ExceptionHandlingStrategy ExceptionHandlingStrategy => ExceptionHandlingStrategy.CATCH;
        public string Host => "localhost";
        public int Port => 5672;
        public bool UseSsl => false;
        public string ApiHost { get; }
        public bool UseApiSsl => false;
        public int HttpClientTimeout => 30;
        public int InitialSnapshotTimeInMinutes => 0;
    }
}
