using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Descriptions;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

#pragma warning disable VSTHRD103 // The synchronous getters are what these tests test.

namespace Oddin.OddsFeedSdk.Tests.Internal.Descriptions;

/// <summary>
/// The synchronous getters that load, on a thread of their own with a context that never runs anything
/// and on an exclusive scheduler, their asynchronous twins, the caller's cancellation, and the closed
/// client.
/// </summary>
public sealed class SynchronousGettersTest : IAsyncLifetime
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const string ListEn = "/v1/descriptions/en/markets";

    private readonly HarnessClock _time = new(split: false);
    private readonly FeedClock _clock;
    private FakeRestServer _api = null!;
    private RestTransport _transport = null!;
    private ApiClient _client = null!;
    private MarketDescriptions _markets = null!;
    private VoidReasons _voidReasons = null!;
    private MatchStatusDescriptions _statuses = null!;
    private DescriptionManager _throwing = null!;
    private DescriptionManager _catching = null!;

    public SynchronousGettersTest() => _clock = FeedClock.Following(_time);

    public async ValueTask InitializeAsync()
    {
        _api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(_api.ApiHost, Timeout);
        _transport = RestTestSupport.Transport(settings, _time);
        _client = new ApiClient(
            new ApiReader(_transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        _markets = new MarketDescriptions(_client, Timeout, _clock);
        _voidReasons = new VoidReasons(_client, Timeout, _clock);
        _statuses = new MatchStatusDescriptions(_client, Timeout, _clock);
        _throwing = new DescriptionManager(
            _markets, _voidReasons, En, ExceptionHandlingStrategy.THROW, NullLogger.Instance);
        _catching = new DescriptionManager(
            _markets, _voidReasons, En, ExceptionHandlingStrategy.CATCH, NullLogger.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _transport?.Dispose();
        if (_api is not null)
            await _api.DisposeAsync();
    }

    [Theory]
    [InlineData("list")]
    [InlineData("list default")]
    [InlineData("by id")]
    [InlineData("void reasons")]
    public async Task ManagerMembersEndWithTheirValueOnAnIsolatedThreadAndScheduler(string member)
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var manager = Manager(strategy);
            switch (member)
            {
                case "list":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => manager.GetMarketDescriptions(En).Select(m => m.Id).ToArray(),
                        ids => Assert.Equal([1, 768], ids),
                        "GetMarketDescriptions");
                    break;
                case "list default":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => manager.GetMarketDescriptions().Select(m => m.Id).ToArray(),
                        ids => Assert.Equal([1, 768], ids),
                        "GetMarketDescriptions()");
                    break;
                case "by id":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => manager.GetMarketDescriptionByIdAndVariant(1, null)?.Id,
                        id => Assert.Equal(1, id),
                        "GetMarketDescriptionByIdAndVariant");
                    break;
                case "void reasons":
                    await RunIsolated(
                        () => _voidReasons.Clear(),
                        () => manager.GetMarketVoidReasons()!.Select(r => r.Id).ToArray(),
                        ids => Assert.Equal([1, 4], ids),
                        "GetMarketVoidReasons");
                    break;
            }
        }
    }

    [Theory]
    [InlineData("name")]
    [InlineData("outcomes")]
    [InlineData("specifiers")]
    [InlineData("groups")]
    public async Task MarketMembersEndWithTheirValueOnAnIsolatedThreadAndScheduler(string member)
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var market = Manager(strategy).GetMarketDescriptionByIdAndVariant(1, null);
            Assert.NotNull(market);
            switch (member)
            {
                case "name":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => market.GetName(En),
                        name => Assert.Equal("Winner", name),
                        "GetName");
                    break;
                case "outcomes":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => market.Outcomes.Select(o => o.Id).ToArray(),
                        ids => Assert.Equal(["1", "2"], ids),
                        "Outcomes");
                    break;
                case "specifiers":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => market.Specifiers?.Select(s => s.Name + ":" + s.Type).ToArray(),
                        specifiers => Assert.Equal(["variant:variable_text"], specifiers!),
                        "Specifiers");
                    break;
                case "groups":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => market.Groups.ToArray(),
                        groups => Assert.Equal(["all", "regular_play"], groups),
                        "Groups");
                    break;
            }
        }
    }

    [Theory]
    [InlineData("name")]
    [InlineData("description")]
    public async Task OutcomeMembersEndWithTheirValueOnAnIsolatedThreadAndScheduler(string member)
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var market = Manager(strategy).GetMarketDescriptionByIdAndVariant(1, null);
            Assert.NotNull(market);
            var outcome = market.Outcomes.First();
            switch (member)
            {
                case "name":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => outcome.GetName(En),
                        name => Assert.Equal("Team Alpha", name),
                        "GetName");
                    break;
                case "description":
                    await RunIsolated(
                        () => _markets.Clear(),
                        () => outcome.GetDescription(En),
                        description => Assert.Equal("the first", description),
                        "GetDescription");
                    break;
            }
        }
    }

    [Fact]
    public async Task StatusViewDescriptionEndsWithItsValueOnAnIsolatedThreadAndScheduler()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var descriptions = StatusDescriptionsFor(strategy);
            var status = await descriptions.DescribeAsync(1, [En], TestContext.Current.CancellationToken);
            Assert.NotNull(status);
            await RunIsolated(
                () => _statuses.Clear(),
                () => status.GetDescription(En),
                description => Assert.Equal("Ended", description),
                "GetDescription");
        }
    }

    [Theory]
    [InlineData("list")]
    [InlineData("by id")]
    [InlineData("void reasons")]
    [InlineData("get languages")]
    public async Task ManagerAsyncTwinsGiveTheSameAsTheirSyncMembers(string member)
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var manager = Manager(strategy);
            var token = TestContext.Current.CancellationToken;
            switch (member)
            {
                case "list":
                    _markets.Clear();
                    var syncList = manager.GetMarketDescriptions(En).Select(m => m.Id).ToArray();
                    _markets.Clear();
                    var asyncList = (await manager.GetMarketDescriptionsAsync(En, token))
                        .Select(m => m.Id).ToArray();
                    Assert.Equal(syncList, asyncList);
                    Assert.Equal([1, 768], asyncList);
                    break;
                case "by id":
                    _markets.Clear();
                    var syncMarket = manager.GetMarketDescriptionByIdAndVariant(1, null);
                    _markets.Clear();
                    var asyncMarket = await manager.GetMarketDescriptionByIdAndVariantAsync(1, null, token);
                    Assert.NotNull(syncMarket);
                    Assert.NotNull(asyncMarket);
                    Assert.Equal(syncMarket.Id, asyncMarket.Id);
                    Assert.Equal(syncMarket.GetName(En), asyncMarket.GetName(En));
                    break;
                case "void reasons":
                    _voidReasons.Clear();
                    var syncReasons = manager.GetMarketVoidReasons()!.Select(r => r.Id).ToArray();
                    _voidReasons.Clear();
                    var asyncReasons = (await manager.GetMarketVoidReasonsAsync(token))!
                        .Select(r => r.Id).ToArray();
                    Assert.Equal(syncReasons, asyncReasons);
                    Assert.Equal([1, 4], asyncReasons);
                    break;
                case "get languages":
                    _markets.Clear();
                    var syncView = manager.GetMarketDescriptionByIdAndVariant(1, null);
                    _markets.Clear();
                    var asyncView = await manager.GetMarketDescriptionAsync(1, null, [En], token);
                    Assert.NotNull(syncView);
                    Assert.NotNull(asyncView);
                    Assert.Equal(syncView.Id, asyncView.Id);
                    Assert.Equal(syncView.GetName(En), asyncView.GetName(En));
                    _markets.Clear();
                    var defaultView = await manager.GetMarketDescriptionAsync(1, null, [], token);
                    Assert.NotNull(defaultView);
                    Assert.Equal("Winner", defaultView.GetName(En));
                    break;
            }
        }
    }

    [Theory]
    [InlineData("name")]
    [InlineData("outcomes")]
    [InlineData("specifiers")]
    [InlineData("groups")]
    public async Task MarketAsyncTwinsGiveTheSameAsTheirSyncMembers(string member)
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var market = Manager(strategy).GetMarketDescriptionByIdAndVariant(1, null);
            Assert.NotNull(market);
            var asyncMarket = Assert.IsAssignableFrom<IAsyncMarketDescription>(market);
            var token = TestContext.Current.CancellationToken;
            switch (member)
            {
                case "name":
                    _markets.Clear();
                    var syncName = market.GetName(En);
                    _markets.Clear();
                    var asyncName = await asyncMarket.GetNameAsync(En, token);
                    Assert.Equal(syncName, asyncName);
                    Assert.Equal("Winner", asyncName);
                    break;
                case "outcomes":
                    _markets.Clear();
                    var syncIds = market.Outcomes.Select(o => o.Id).ToArray();
                    _markets.Clear();
                    var asyncIds = (await asyncMarket.GetOutcomesAsync(token)).Select(o => o.Id).ToArray();
                    Assert.Equal(syncIds, asyncIds);
                    Assert.Equal(["1", "2"], asyncIds);
                    break;
                case "specifiers":
                    _markets.Clear();
                    var syncSpecifiers = market.Specifiers?.Select(s => s.Name + ":" + s.Type).ToArray();
                    _markets.Clear();
                    var asyncSpecifiers = (await asyncMarket.GetSpecifiersAsync(token))?
                        .Select(s => s.Name + ":" + s.Type).ToArray();
                    Assert.Equal(syncSpecifiers, asyncSpecifiers);
                    Assert.Equal(["variant:variable_text"], asyncSpecifiers!);
                    break;
                case "groups":
                    _markets.Clear();
                    var syncGroups = market.Groups.ToArray();
                    _markets.Clear();
                    var asyncGroups = (await asyncMarket.GetGroupsAsync(token)).ToArray();
                    Assert.Equal(syncGroups, asyncGroups);
                    Assert.Equal(["all", "regular_play"], asyncGroups);
                    break;
            }
        }
    }

    [Theory]
    [InlineData("name")]
    [InlineData("description")]
    public async Task OutcomeAsyncTwinsGiveTheSameAsTheirSyncMembers(string member)
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var market = Manager(strategy).GetMarketDescriptionByIdAndVariant(1, null);
            Assert.NotNull(market);
            var outcome = market.Outcomes.First();
            var asyncOutcome = Assert.IsAssignableFrom<IAsyncOutcomeDescription>(outcome);
            var token = TestContext.Current.CancellationToken;
            switch (member)
            {
                case "name":
                    _markets.Clear();
                    var syncName = outcome.GetName(En);
                    _markets.Clear();
                    var asyncName = await asyncOutcome.GetNameAsync(En, token);
                    Assert.Equal(syncName, asyncName);
                    Assert.Equal("Team Alpha", asyncName);
                    break;
                case "description":
                    _markets.Clear();
                    var syncDescription = outcome.GetDescription(En);
                    _markets.Clear();
                    var asyncDescription = await asyncOutcome.GetDescriptionAsync(En, token);
                    Assert.Equal(syncDescription, asyncDescription);
                    Assert.Equal("the first", asyncDescription);
                    break;
            }
        }
    }

    [Fact]
    public async Task StatusAsyncTwinGivesTheSameAsItsSyncMember()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var descriptions = StatusDescriptionsFor(strategy);
            var status = await descriptions.DescribeAsync(1, [En], TestContext.Current.CancellationToken);
            Assert.NotNull(status);
            var asyncStatus = Assert.IsAssignableFrom<IAsyncLocalizedNamedValue>(status);
            var token = TestContext.Current.CancellationToken;
            _statuses.Clear();
            var syncDescription = status.GetDescription(En);
            _statuses.Clear();
            var asyncDescription = await asyncStatus.GetDescriptionAsync(En, token);
            Assert.Equal(syncDescription, asyncDescription);
            Assert.Equal("Ended", asyncDescription);
        }
    }

    [Theory]
    [InlineData("manager list")]
    [InlineData("manager by id")]
    [InlineData("manager void reasons")]
    [InlineData("manager get languages")]
    [InlineData("market name")]
    [InlineData("market outcomes")]
    [InlineData("market specifiers")]
    [InlineData("market groups")]
    [InlineData("outcome name")]
    [InlineData("outcome description")]
    [InlineData("status description")]
    public async Task CancellingATwinThrowsOperationCanceledExceptionUnderEitherStrategy(string member)
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            var token = cancellation.Token;
            var manager = Manager(strategy);
            switch (member)
            {
                case "manager list":
                    _markets.Clear();
                    await AssertCanceled(
                        () => manager.GetMarketDescriptionsAsync(En, token), "GetMarketDescriptionsAsync", token);
                    break;
                case "manager by id":
                    _markets.Clear();
                    await AssertCanceled(
                        () => manager.GetMarketDescriptionByIdAndVariantAsync(1, null, token),
                        "GetMarketDescriptionByIdAndVariantAsync",
                        token);
                    break;
                case "manager void reasons":
                    _voidReasons.Clear();
                    await AssertCanceled(
                        () => manager.GetMarketVoidReasonsAsync(token), "GetMarketVoidReasonsAsync", token);
                    break;
                case "manager get languages":
                    _markets.Clear();
                    await AssertCanceled(
                        () => manager.GetMarketDescriptionAsync(1, null, [En], token).AsTask(),
                        "GetMarketDescriptionAsync",
                        token);
                    break;
                case "market name":
                case "market outcomes":
                case "market specifiers":
                case "market groups":
                    {
                        var market = manager.GetMarketDescriptionByIdAndVariant(1, null);
                        Assert.NotNull(market);
                        var asyncMarket = Assert.IsAssignableFrom<IAsyncMarketDescription>(market);
                        _markets.Clear();
                        await AssertCanceled(
                            member switch
                            {
                                "market name" => () => asyncMarket.GetNameAsync(En, token),
                                "market outcomes" => () => asyncMarket.GetOutcomesAsync(token),
                                "market specifiers" => () => asyncMarket.GetSpecifiersAsync(token),
                                _ => () => asyncMarket.GetGroupsAsync(token),
                            },
                            member,
                            token);
                        break;
                    }
                case "outcome name":
                case "outcome description":
                    {
                        var market = manager.GetMarketDescriptionByIdAndVariant(1, null);
                        Assert.NotNull(market);
                        var outcome = market.Outcomes.First();
                        var asyncOutcome = Assert.IsAssignableFrom<IAsyncOutcomeDescription>(outcome);
                        _markets.Clear();
                        await AssertCanceled(
                            member == "outcome name"
                                ? () => asyncOutcome.GetNameAsync(En, token)
                                : () => asyncOutcome.GetDescriptionAsync(En, token),
                            member,
                            token);
                        break;
                    }
                case "status description":
                    {
                        var descriptions = StatusDescriptionsFor(strategy);
                        var status = await descriptions.DescribeAsync(1, [En], TestContext.Current.CancellationToken);
                        Assert.NotNull(status);
                        var asyncStatus = Assert.IsAssignableFrom<IAsyncLocalizedNamedValue>(status);
                        _statuses.Clear();
                        await AssertCanceled(
                            () => asyncStatus.GetDescriptionAsync(En, token), "GetDescriptionAsync", token);
                        break;
                    }
            }
        }
    }

    [Theory]
    [InlineData("manager list", "THROW")]
    [InlineData("manager list", "CATCH")]
    [InlineData("manager list default", "THROW")]
    [InlineData("manager list default", "CATCH")]
    [InlineData("manager by id", "THROW")]
    [InlineData("manager by id", "CATCH")]
    [InlineData("manager void reasons", "THROW")]
    [InlineData("manager void reasons", "CATCH")]
    [InlineData("manager get languages", "THROW")]
    [InlineData("manager get languages", "CATCH")]
    [InlineData("market name", "THROW")]
    [InlineData("market name", "CATCH")]
    [InlineData("market outcomes", "THROW")]
    [InlineData("market outcomes", "CATCH")]
    [InlineData("market specifiers", "THROW")]
    [InlineData("market specifiers", "CATCH")]
    [InlineData("market groups", "THROW")]
    [InlineData("market groups", "CATCH")]
    [InlineData("outcome name", "THROW")]
    [InlineData("outcome name", "CATCH")]
    [InlineData("outcome description", "THROW")]
    [InlineData("outcome description", "CATCH")]
    [InlineData("status description", "THROW")]
    [InlineData("status description", "CATCH")]
    public async Task AfterTheClientIsDisposedAHeldValueIsServedAndAMemberThatMustLoadThrows(
        string member,
        string strategyName)
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        var strategy = StrategyOf(strategyName);
        var manager = Manager(strategy);
        var token = TestContext.Current.CancellationToken;
        switch (member)
        {
            case "manager list":
                await AssertHeldAndDisposed(
                    () => manager.GetMarketDescriptions(En).Select(m => m.Id).ToArray(),
                    async () => (await manager.GetMarketDescriptionsAsync(En, token)).Select(m => m.Id).ToArray(),
                    () => _markets.Clear(),
                    ids => Assert.Equal([1], ids),
                    "GetMarketDescriptions");
                break;
            case "manager list default":
                await AssertHeldAndDisposed(
                    () => manager.GetMarketDescriptions().Select(m => m.Id).ToArray(),
                    async () => (await manager.GetMarketDescriptionsAsync(null, token)).Select(m => m.Id).ToArray(),
                    () => _markets.Clear(),
                    ids => Assert.Equal([1], ids),
                    "GetMarketDescriptions()");
                break;
            case "manager by id":
                await AssertHeldAndDisposed(
                    () => manager.GetMarketDescriptionByIdAndVariant(1, null)?.Id,
                    async () => (await manager.GetMarketDescriptionByIdAndVariantAsync(1, null, token))?.Id,
                    () => _markets.Clear(),
                    id => Assert.Equal(1, id),
                    "GetMarketDescriptionByIdAndVariant");
                break;
            case "manager void reasons":
                await AssertHeldAndDisposed(
                    () => manager.GetMarketVoidReasons()!.Select(r => r.Id).ToArray(),
                    async () => (await manager.GetMarketVoidReasonsAsync(token))!.Select(r => r.Id).ToArray(),
                    () => _voidReasons.Clear(),
                    ids => Assert.Equal([1, 4], ids),
                    "GetMarketVoidReasons");
                break;
            case "manager get languages":
                await AssertHeldAndDisposed(
                    () => manager.GetMarketDescriptionByIdAndVariant(1, null)?.Id,
                    async () => (await manager.GetMarketDescriptionAsync(1, null, [En], token))?.Id,
                    () => _markets.Clear(),
                    id => Assert.Equal(1, id),
                    "GetMarketDescriptionAsync");
                break;
            case "market name":
            case "market outcomes":
            case "market specifiers":
            case "market groups":
                {
                    var market = manager.GetMarketDescriptionByIdAndVariant(1, null);
                    Assert.NotNull(market);
                    var asyncMarket = Assert.IsAssignableFrom<IAsyncMarketDescription>(market);
                    switch (member)
                    {
                        case "market name":
                            await AssertHeldAndDisposed(
                                () => market.GetName(En),
                                () => asyncMarket.GetNameAsync(En, token),
                                () => _markets.Clear(),
                                name => Assert.Equal("Winner", name),
                                "GetName");
                            break;
                        case "market outcomes":
                            await AssertHeldAndDisposed(
                                () => market.Outcomes.Select(o => o.Id).ToArray(),
                                async () => (await asyncMarket.GetOutcomesAsync(token)).Select(o => o.Id).ToArray(),
                                () => _markets.Clear(),
                                ids => Assert.Equal(["1", "2"], ids),
                                "Outcomes");
                            break;
                        case "market specifiers":
                            await AssertHeldAndDisposed(
                                () => market.Specifiers?.Select(s => s.Name + ":" + s.Type).ToArray(),
                                async () => (await asyncMarket.GetSpecifiersAsync(token))?
                                    .Select(s => s.Name + ":" + s.Type).ToArray(),
                                () => _markets.Clear(),
                                specifiers => Assert.Equal(["variant:variable_text"], specifiers!),
                                "Specifiers");
                            break;
                        default:
                            await AssertHeldAndDisposed(
                                () => market.Groups.ToArray(),
                                async () => (await asyncMarket.GetGroupsAsync(token)).ToArray(),
                                () => _markets.Clear(),
                                groups => Assert.Equal(["all", "regular_play"], groups),
                                "Groups");
                            break;
                    }

                    break;
                }
            case "outcome name":
            case "outcome description":
                {
                    var market = manager.GetMarketDescriptionByIdAndVariant(1, null);
                    Assert.NotNull(market);
                    var outcome = market.Outcomes.First();
                    var asyncOutcome = Assert.IsAssignableFrom<IAsyncOutcomeDescription>(outcome);
                    if (member == "outcome name")
                    {
                        await AssertHeldAndDisposed(
                            () => outcome.GetName(En),
                            () => asyncOutcome.GetNameAsync(En, token),
                            () => _markets.Clear(),
                            name => Assert.Equal("Team Alpha", name),
                            "GetName");
                    }
                    else
                    {
                        await AssertHeldAndDisposed(
                            () => outcome.GetDescription(En),
                            () => asyncOutcome.GetDescriptionAsync(En, token),
                            () => _markets.Clear(),
                            description => Assert.Equal("the first", description),
                            "GetDescription");
                    }

                    break;
                }
            case "status description":
                {
                    var descriptions = StatusDescriptionsFor(strategy);
                    var status = await descriptions.DescribeAsync(1, [En], token);
                    Assert.NotNull(status);
                    var asyncStatus = Assert.IsAssignableFrom<IAsyncLocalizedNamedValue>(status);
                    await AssertHeldAndDisposed(
                        () => status.GetDescription(En),
                        () => asyncStatus.GetDescriptionAsync(En, token),
                        () => _statuses.Clear(),
                        description => Assert.Equal("Ended", description),
                        "GetDescription");
                    break;
                }
        }
    }

    private DescriptionManager Manager(ExceptionHandlingStrategy strategy) =>
        strategy == ExceptionHandlingStrategy.THROW ? _throwing : _catching;

    private StatusDescriptions StatusDescriptionsFor(ExceptionHandlingStrategy strategy) =>
        new(_statuses, new Strategy(strategy, NullLogger.Instance));

    private static ExceptionHandlingStrategy StrategyOf(string name) =>
        string.Equals(name, "THROW", StringComparison.Ordinal)
            ? ExceptionHandlingStrategy.THROW
            : ExceptionHandlingStrategy.CATCH;

    private static async Task RunIsolated<T>(Action reset, Func<T> call, Action<T> assert, string what)
    {
        reset();
        assert(await OnOwnThread(call, what + " on a thread of its own"));
        reset();
        assert(await OnExclusiveScheduler(call, what + " on an exclusive scheduler"));
    }

    private static async Task<T> OnOwnThread<T>(Func<T> call, string what)
    {
        var context = new HangingContext();
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                result.TrySetResult(call());
            }
            catch (Exception failure)
            {
                result.TrySetException(failure);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        })
        {
            IsBackground = true,
            Name = "synchronous getter",
        };
        thread.Start();
        try
        {
            return await result.Task.OrHang(what);
        }
        finally
        {
            Assert.Equal(0, context.Posts);
            Assert.Equal(0, context.Sends);
        }
    }

    private static async Task<T> OnExclusiveScheduler<T>(Func<T> call, string what)
    {
        var pair = new ConcurrentExclusiveSchedulerPair();
        try
        {
            return await Task.Factory.StartNew(
                call,
                CancellationToken.None,
                TaskCreationOptions.None,
                pair.ExclusiveScheduler).OrHang(what);
        }
        finally
        {
            pair.Complete();
        }
    }

    private static async Task AssertCanceled(Func<Task> call, string what, CancellationToken token)
    {
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call().OrHang(what));
        Assert.Equal(token, failure.CancellationToken);
    }

    private async Task AssertHeldAndDisposed<T>(
        Func<T> sync,
        Func<Task<T>> asyncCall,
        Action reset,
        Action<T> assert,
        string what)
    {
        assert(sync());
        assert(await asyncCall().OrHang(what + " async"));
        _transport.Dispose();
        assert(sync());
        assert(await asyncCall().OrHang(what + " async after dispose"));
        reset();
        Assert.Throws<ObjectDisposedException>(() => { _ = sync(); });
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => asyncCall().OrHang(what + " async must load after dispose"));
    }

    private static string Winner(string name, string first, string second) =>
        "<market id=\"1\" name=\"" + name + "\" groups=\"all|regular_play\"><outcomes>"
        + "<outcome id=\"1\" name=\"" + first + "\" description=\"the first\"/>"
        + "<outcome id=\"2\" name=\"" + second + "\"/></outcomes>"
        + "<specifiers><specifier name=\"variant\" type=\"variable_text\"/></specifiers></market>";

    private static string List(params string[] markets) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><market_descriptions response_code=\"OK\">"
        + string.Concat(markets) + "</market_descriptions>";

    private sealed class HangingContext : SynchronizationContext
    {
        private int _posts;
        private int _sends;

        internal int Posts => Volatile.Read(ref _posts);

        internal int Sends => Volatile.Read(ref _sends);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);

        public override void Send(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _sends);
    }
}
