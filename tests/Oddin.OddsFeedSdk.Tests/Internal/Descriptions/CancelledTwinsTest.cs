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

#pragma warning disable VSTHRD103 // The synchronous getters are what these tests need to build views.

namespace Oddin.OddsFeedSdk.Tests.Internal.Descriptions;

/// <summary>
/// The caller's cancellation, passed through every asynchronous member.
/// </summary>
public sealed class CancelledTwinsTest : IAsyncLifetime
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

    public CancelledTwinsTest() => _clock = FeedClock.Following(_time);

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
    [InlineData("manager list")]
    [InlineData("manager by id")]
    [InlineData("manager void reasons")]
    [InlineData("manager get languages")]
    [InlineData("manager reload void reasons")]
    [InlineData("market name")]
    [InlineData("market outcomes")]
    [InlineData("market specifiers")]
    [InlineData("market groups")]
    [InlineData("listed market name")]
    [InlineData("outcome name")]
    [InlineData("outcome description")]
    [InlineData("status description")]
    [InlineData("status describe")]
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
                case "manager reload void reasons":
                    _voidReasons.Clear();
                    await AssertCanceled(
                        () => manager.ReloadMarketVoidReasonsAsync(token).AsTask(),
                        "ReloadMarketVoidReasonsAsync",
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
                case "listed market name":
                    {
                        var market = manager.GetMarketDescriptions(En).First();
                        var asyncMarket = Assert.IsAssignableFrom<IAsyncMarketDescription>(market);
                        _markets.Clear();
                        await AssertCanceled(
                            () => asyncMarket.GetNameAsync(En, token), "listed GetNameAsync", token);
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
                case "status describe":
                    {
                        var descriptions = StatusDescriptionsFor(strategy);
                        _statuses.Clear();
                        await AssertCanceled(
                            () => descriptions.DescribeAsync(1, [En], token).AsTask(),
                            "DescribeAsync",
                            token);
                        break;
                    }
            }
        }
    }

    private DescriptionManager Manager(ExceptionHandlingStrategy strategy) =>
        strategy == ExceptionHandlingStrategy.THROW ? _throwing : _catching;

    private StatusDescriptions StatusDescriptionsFor(ExceptionHandlingStrategy strategy) =>
        new(_statuses, new Strategy(strategy, NullLogger.Instance));

    private static async Task AssertCanceled(Func<Task> call, string what, CancellationToken token)
    {
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call().OrHang(what));
        Assert.Equal(token, failure.CancellationToken);
    }

    [Theory]
    [InlineData("by id")]
    [InlineData("name")]
    public async Task CancellingWhileTheReplyIsHeldEndsTheWaitBeforeTheReplyIsReleased(string member)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        try
        {
            foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
            {
                var manager = Manager(strategy);
                IAsyncMarketDescription? asyncMarket = null;
                if (string.Equals(member, "name", StringComparison.Ordinal))
                {
                    _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
                    _markets.Clear();
                    var market = manager.GetMarketDescriptionByIdAndVariant(1, null);
                    Assert.NotNull(market);
                    asyncMarket = Assert.IsAssignableFrom<IAsyncMarketDescription>(market);
                    requests++;
                }

                _api.Respond(
                    ListEn,
                    new Reply(200, List(Winner("Winner", "Team Alpha", "Team Beta"))).After(release.Task));
                _markets.Clear();
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    TestContext.Current.CancellationToken);
                var token = cancellation.Token;
                Task<IMarketDescription?>? byId = null;
                Task<string?>? name = null;
                if (string.Equals(member, "by id", StringComparison.Ordinal))
                    byId = manager.GetMarketDescriptionByIdAndVariantAsync(1, null, token);
                else
                    name = asyncMarket!.GetNameAsync(En, token);
                requests++;
                await _api.AwaitRequestsAsync("GET", ListEn, requests).OrHang("the list request");
                await cancellation.CancelAsync();
                if (string.Equals(member, "by id", StringComparison.Ordinal))
                {
                    var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => byId!.OrHang("the cancelled read"));
                    Assert.Equal(token, failure.CancellationToken);
                }
                else
                {
                    var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => name!.OrHang("the cancelled name"));
                    Assert.Equal(token, failure.CancellationToken);
                }

                Assert.False(release.Task.IsCompleted);
            }
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData("by id")]
    [InlineData("name")]
    public async Task AHeldValueIsGivenAlthoughTheTokenIsAlreadyCancelled(string member)
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            var manager = Manager(strategy);
            _markets.Clear();
            var market = manager.GetMarketDescriptionByIdAndVariant(1, null);
            Assert.NotNull(market);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            var token = cancellation.Token;
            if (string.Equals(member, "by id", StringComparison.Ordinal))
            {
                var held = await manager.GetMarketDescriptionByIdAndVariantAsync(1, null, token);
                Assert.NotNull(held);
                Assert.Equal(1, held.Id);
            }
            else
            {
                var asyncMarket = Assert.IsAssignableFrom<IAsyncMarketDescription>(market);
                Assert.Equal("Winner", await asyncMarket.GetNameAsync(En, token));
            }
        }
    }

    private static string Winner(string name, string first, string second) =>
        "<market id=\"1\" name=\"" + name + "\" groups=\"all|regular_play\"><outcomes>"
        + "<outcome id=\"1\" name=\"" + first + "\" description=\"the first\"/>"
        + "<outcome id=\"2\" name=\"" + second + "\"/></outcomes>"
        + "<specifiers><specifier name=\"variant\" type=\"variable_text\"/></specifiers></market>";

    private static string List(params string[] markets) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><market_descriptions response_code=\"OK\">"
        + string.Concat(markets) + "</market_descriptions>";
}
