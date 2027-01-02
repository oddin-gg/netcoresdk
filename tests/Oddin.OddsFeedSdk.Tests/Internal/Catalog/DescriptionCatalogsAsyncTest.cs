using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Catalog;

/// <summary>
/// What the description catalogs do beyond Java's: a whole list loaded again after a day, each
/// fetch's own deadline, the caller's cancellation, an unsupported language, the closed client, a
/// held value served without a wait, and the data types the catalogs are built of.
/// </summary>
public sealed class DescriptionCatalogsAsyncTest : IAsyncLifetime
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PastRefresh = MarketDescriptions.RefreshAge + TimeSpan.FromSeconds(1);

    private const string Dynamic = "od:dynamic_outcomes:770";
    private const string ListEn = "/v1/descriptions/en/markets";
    private const string VariantEn = "/v1/descriptions/en/markets/768/variants/" + Dynamic;
    private const string VoidReasonsPath = "/v1/descriptions/void_reasons";
    private const string StatusesEn = "/v1/descriptions/en/match_status";

    private readonly HarnessClock _time = new(split: false);
    private readonly FeedClock _clock;
    private readonly List<Func<Task>> _queuedRefreshes = [];
    private readonly Lock _refreshLock = new();
    private FakeRestServer _api = null!;
    private RestTransport _transport = null!;
    private ApiClient _client = null!;
    private MarketDescriptions _markets = null!;
    private VoidReasons _voidReasons = null!;
    private MatchStatusDescriptions _statuses = null!;

    public DescriptionCatalogsAsyncTest() => _clock = FeedClock.Following(_time);

    public async ValueTask InitializeAsync()
    {
        _api = await FakeRestServer.StartAsync();
        // The client's own deadline is longer than the catalogs': a fetch ends at the catalog's.
        var settings = RestTestSupport.Settings(_api.ApiHost, Timeout + TimeSpan.FromSeconds(20));
        _transport = RestTestSupport.Transport(settings, _time);
        _client = new ApiClient(
            new ApiReader(_transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        _markets = new MarketDescriptions(_client, Timeout, _clock);
        _voidReasons = new VoidReasons(_client, Timeout, _clock);
        _statuses = new MatchStatusDescriptions(_client, Timeout, _clock);
        _markets.RunRefresh = AddRefresh;
        _voidReasons.RunRefresh = AddRefresh;
        _statuses.RunRefresh = AddRefresh;
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _transport?.Dispose();
        if (_api is not null)
            await _api.DisposeAsync();
    }

    [Fact]
    public async Task AListIsLoadedWholeAgainAfterADayAndAReadNeverSeesAPartOfIt()
    {
        _api.Respond(ListEn, 200, List(Market(1, "Winner"), Market(2, "Total")));
        var first = await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal([1, 2], first.Select(market => market.Id));
        Assert.Equal(["Winner", "Total"], first.Select(market => market.Name));
        Assert.Equal(1, Requests("GET", ListEn));

        _time.Advance(TimeSpan.FromHours(24));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(
            ListEn,
            new Reply(200, List(Market(1, "Match Winner"), Market(3, "Handicap"))).After(release.Task));

        var stale = await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        // the whole old list
        Assert.Equal([1, 2], stale.Select(market => market.Id));
        Assert.Equal(["Winner", "Total"], stale.Select(market => market.Name));

        var refresh = TakeRefresh();
        var running = refresh();
        await _api.AwaitRequestsAsync("GET", ListEn, 2).OrHang("the refresh request");

        var during = await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        // still the whole old list, never a mix or a part
        Assert.Equal([1, 2], during.Select(market => market.Id));
        Assert.Equal(["Winner", "Total"], during.Select(market => market.Name));

        release.TrySetResult();
        await running.OrHang("the refresh");
        var after = await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        // the whole new list: a market removed upstream is gone, a new one is there
        Assert.Equal([1, 3], after.Select(market => market.Id));
        Assert.Equal(["Match Winner", "Handicap"], after.Select(market => market.Name));
        Assert.Equal(2, Requests("GET", ListEn));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("variant")]
    [InlineData("void reasons")]
    [InlineData("match status")]
    public async Task EachFetchEndsAtItsOwnDeadlineAndTheNextReadBacksOff(string fetch)
    {
        var (path, read) = Fetch(fetch);
        _api.Respond(path, new Reply(200, string.Empty).NeverComes());
        var first = read();
        await _api.AwaitRequestsAsync("GET", path, 1).OrHang("the request");
        _time.Advance(Timeout - TimeSpan.FromTicks(1));
        Assert.False(first.IsCompleted);
        _time.Advance(TimeSpan.FromTicks(1));
        await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the timed out read"));
        Assert.Equal(1, Requests("GET", path));

        var refused = await Assert.ThrowsAsync<CommunicationException>(() => read().OrHang("the backed off read"));
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
        Assert.Equal(1, Requests("GET", path));
    }

    [Fact]
    public async Task TheCallersCancellationOfAColdReadThrowsForThatCallerAndTheFetchFillsTheCatalog()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(
            ListEn,
            new Reply(200, Fixtures.Read("rest/markets/market_descriptions.xml")).After(release.Task));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var read = _markets.MarketAsync(1, null, En, cancellation: cancellation.Token).AsTask();
        await _api.AwaitRequestsAsync("GET", ListEn, 1).OrHang("the request");
        await cancellation.CancelAsync();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.OrHang("the cancelled read"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);

        release.TrySetResult();
        var market = await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(market);
        Assert.Equal("Winner", market.Name);
        Assert.True(_markets.Holds(1, null, En));
        Assert.Equal(1, Requests("GET", ListEn));
    }

    [Theory]
    [InlineData("market")]
    [InlineData("variant")]
    [InlineData("listed")]
    [InlineData("listed variant, its list")]
    [InlineData("listed variant, itself after its list")]
    [InlineData("listed variant, itself with the list held")]
    [InlineData("markets")]
    [InlineData("void reasons")]
    [InlineData("void reason")]
    [InlineData("status")]
    public async Task AReadWaitsNoLongerThanTheDeadlineItWasGivenAndTheFetchGoesOn(string read)
    {
        var (path, call, release) = await HeldUp(read);
        var given = TimeSpan.FromSeconds(1);
        var waiting = call(Deadline.In(given, _clock.MonoNanos), TestContext.Current.CancellationToken);
        await _api.AwaitRequestsAsync("GET", path, 1).OrHang("the request");
        _time.Advance(given - TimeSpan.FromTicks(1));
        Assert.False(waiting.IsCompleted);
        _time.Advance(TimeSpan.FromTicks(1));
        await Assert.ThrowsAsync<CommunicationException>(() => waiting.OrHang("the read whose deadline passed"));

        // the fetch has its own, longer deadline: another read is served from it
        var another = call(null, TestContext.Current.CancellationToken);
        release.SetResult();
        await another.OrHang("the other read");
        Assert.Equal(1, Requests("GET", path));
    }

    [Theory]
    [InlineData("market")]
    [InlineData("variant")]
    [InlineData("listed")]
    [InlineData("listed variant, its list")]
    [InlineData("listed variant, itself after its list")]
    [InlineData("listed variant, itself with the list held")]
    [InlineData("markets")]
    [InlineData("void reasons")]
    [InlineData("void reason")]
    [InlineData("status")]
    public async Task AReadThatIsCancelledStopsWaitingAndTheFetchGoesOn(string read)
    {
        var (path, call, release) = await HeldUp(read);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var waiting = call(null, cancellation.Token);
        await _api.AwaitRequestsAsync("GET", path, 1).OrHang("the request");
        Assert.False(waiting.IsCompleted);
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waiting.OrHang("the cancelled read"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);

        var another = call(null, TestContext.Current.CancellationToken);
        release.SetResult();
        await another.OrHang("the other read");
        Assert.Equal(1, Requests("GET", path));
    }

    [Theory]
    [InlineData("market")]
    [InlineData("variant")]
    [InlineData("listed")]
    [InlineData("listed variant")]
    [InlineData("markets")]
    [InlineData("status")]
    public async Task AnUnsupportedLanguageFailsAsACommunicationExceptionWithTheLanguageErrorInsideAndBacksOff(
        string read)
    {
        var unsupported = new CultureInfo("cs");
        var call = Call(read, unsupported);
        var failure = await Assert.ThrowsAsync<CommunicationException>(() => call());
        var inner = Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(inner.Message, failure.Message);
        Assert.Empty(_api.Requests());

        var refused = await Assert.ThrowsAsync<CommunicationException>(() => call());
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_api.Requests());
    }

    [Fact]
    public async Task AfterTheClientIsDisposedAHeldValueIsServedAColdReadThrowsAndNothingIsCountedAsFailed()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken);
        Assert.False(_client.IsClosed);

        _transport.Dispose();
        Assert.True(_client.IsClosed);
        _time.Advance(PastRefresh);

        var held = await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(held);
        Assert.Equal("Winner", held.Name);
        var heldVariant = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(heldVariant);
        Assert.Equal(["Player Two"], heldVariant.Outcomes.Select(outcome => outcome.Name));
        Assert.NotEmpty(await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(
            "Not started",
            await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(0, QueuedRefreshCount);

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => _markets.MarketAsync(1, null, De, cancellation: TestContext.Current.CancellationToken).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => _markets.MarketAsync(768, "od:dynamic_outcomes:9", En, cancellation: TestContext.Current.CancellationToken).AsTask());
        _voidReasons.Clear();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken).AsTask());
        _statuses.Clear();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(0L, _markets.Health()[0].FailedFetches);
        Assert.Equal(0L, _markets.Health()[1].FailedFetches);
        Assert.Equal(0L, _voidReasons.Health().FailedFetches);
        Assert.Equal(0L, _statuses.Health().FailedFetches);
    }

    [Fact]
    public async Task AReadOfAHeldValueCompletesSynchronouslyForEachWayOfReading()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken);

        var market = _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(market.IsCompletedSuccessfully);
        Assert.NotNull(await market);
        var variant = _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(variant.IsCompletedSuccessfully);
        Assert.NotNull(await variant);
        var listed = _markets.ListedAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(listed.IsCompletedSuccessfully);
        Assert.NotNull(await listed);
        var listedVariant = _markets.ListedAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(listedVariant.IsCompletedSuccessfully);
        Assert.NotNull(await listedVariant);
        var markets = _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(markets.IsCompletedSuccessfully);
        Assert.NotEmpty(await markets);
        var all = _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.True(all.IsCompletedSuccessfully);
        Assert.NotEmpty(await all);
        var reason = _voidReasons.ReasonAsync(1, cancellation: TestContext.Current.CancellationToken);
        Assert.True(reason.IsCompletedSuccessfully);
        Assert.NotNull(await reason);
        var status = _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(status.IsCompletedSuccessfully);
        Assert.Equal("Not started", await status);
    }

    [Fact]
    public void LocalizedMarketFromReadsWhatTheApiSent()
    {
        var market = LocalizedMarket.From(
            DecodeMarket(
                "<market id=\"1\" name=\"Winner\"><outcomes>"
                + "<outcome name=\"No Id\"/>"
                + "<outcome id=\"1\" name=\"First\"/>"
                + "<outcome id=\"1\" name=\"Second\"/>"
                + "</outcomes></market>"),
            null);
        Assert.Equal(1, market.Id);
        Assert.Null(market.Variant);
        Assert.Equal("Winner", market.Name);
        // an outcome without an id is left out
        Assert.Equal(["1", "1"], market.Outcomes.Select(outcome => outcome.Id));
        Assert.Equal(["First", "Second"], market.Outcomes.Select(outcome => outcome.Name));
        // of two with one id the first
        var first = market.Outcome("1");
        Assert.NotNull(first);
        Assert.Equal("First", first.Name);
        // no specifiers are null, no groups are none
        Assert.Null(market.Specifiers);
        Assert.Empty(market.Groups);
        Assert.Null(market.IncludesOutcomesOfType);
        Assert.Null(market.OutcomeType);
        Assert.Null(market.Type);

        var bare = LocalizedMarket.From(
            DecodeMarket("<market id=\"2\"><outcomes><outcome id=\"1\"/></outcomes>"
                + "<specifiers><specifier/></specifiers></market>"),
            null);
        // missing names are empty texts
        Assert.Equal("", bare.Name);
        Assert.Equal("", bare.Outcomes[0].Name);
        Assert.NotNull(bare.Specifiers);
        Assert.Equal(new MarketSpecifier("", ""), bare.Specifiers[0]);

        var grouped = LocalizedMarket.From(
            DecodeMarket("<market id=\"3\" name=\"Grouped\" groups=\"a|\" outcome_type=\"referee\"/>"),
            null);
        // groups split as 0.0.x split them
        Assert.Equal(["a", ""], grouped.Groups);
        // an unknown outcome type gives a null Type and keeps the text
        Assert.Equal("referee", grouped.OutcomeType);
        Assert.Null(grouped.Type);

        foreach (var text in new[] { "player", "PLAYER", "Player" })
        {
            var player = LocalizedMarket.From(
                DecodeMarket("<market id=\"4\" name=\"Player\" outcome_type=\"" + text + "\"/>"),
                null);
            Assert.Equal(text, player.OutcomeType);
            Assert.Equal<OutcomeType?>(OutcomeType.Player, player.Type);
        }

        var withVariant = LocalizedMarket.From(DecodeMarket("<market id=\"5\" name=\"M\"/>"), "way:three");
        Assert.Equal("way:three", withVariant.Variant);
        Assert.Equal(MarketKey.Of(5, "way:three"), withVariant.Key);
        var noVariant = LocalizedMarket.From(DecodeMarket("<market id=\"5\" name=\"M\"/>"), "");
        Assert.Null(noVariant.Variant);
    }

    [Fact]
    public void MarketListKeepsTheLaterRowUnderAKeyAtThePlaceOfTheFirstAndAnEmptyVariantIsNone()
    {
        var list = MarketList.Of(
            DecodeMarkets(
                "<market id=\"1\" name=\"First\"/>"
                + "<market id=\"2\" name=\"Other\"/>"
                + "<market id=\"1\" name=\"Second\"/>"));
        Assert.Equal(2, list.Size);
        var later = list.Get(MarketKey.Of(1, null));
        Assert.NotNull(later);
        // the later row under the key
        Assert.Equal("Second", later.Name);
        var other = list.Get(MarketKey.Of(2, null));
        Assert.NotNull(other);
        Assert.Equal("Other", other.Name);
        // at the place of the first
        Assert.Equal([MarketKey.Of(1, null), MarketKey.Of(2, null)], list.ByKey.Keys);
        Assert.Null(list.Get(MarketKey.Of(3, null)));

        Assert.Equal(new MarketKey(1, null), new MarketKey(1, ""));
        Assert.Equal(MarketKey.Of(1, null), MarketKey.Of(1, ""));
        Assert.Null(MarketKey.Of(1, "").Variant);
    }

    [Fact]
    public async Task NoListACallerGetsCanBeChangedThroughACast()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        var markets = await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        AssertImmutable(markets, markets[0]);
        var market = markets[0];
        AssertImmutable(market.Outcomes, new MarketOutcome("x", "x", null));
        Assert.NotNull(market.Specifiers);
        AssertImmutable(market.Specifiers, new MarketSpecifier("x", "x"));
        AssertImmutable(market.Groups, "x");
        var variant = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(variant);
        AssertImmutable(variant.Outcomes, new MarketOutcome("x", "x", null));

        var reasons = await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        AssertImmutable(reasons, new VoidReason(99, "X", "X", null, []));
        AssertImmutable(reasons[0].Params, "x");

        var list = MarketList.Of(DecodeMarkets("<market id=\"1\" name=\"Winner\"/>"));
        var byKey = Assert.IsAssignableFrom<IDictionary<MarketKey, LocalizedMarket>>(list.ByKey);
        Assert.Throws<NotSupportedException>(() => byKey.Add(MarketKey.Of(2, null), market));

        var source = new List<string> { "minutes" };
        var reason = new VoidReason(4, "LATE_START", "Match started late", "Late by {minutes} minutes", source);
        source.Add("other");
        Assert.Equal(["minutes"], reason.Params);
        Assert.Equal(
            new VoidReason(4, "LATE_START", "Match started late", "Late by {minutes} minutes", ["minutes"]),
            reason);
        Assert.NotEqual(
            new VoidReason(4, "LATE_START", "Match started late", "Late by {minutes} minutes", ["other"]),
            reason);
    }

    [Fact]
    public async Task HoldsAndHoldsListedSayWhatIsHeldForEachKindOfMarket()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        _api.Respond(
            "/v1/descriptions/de/markets/768/variants/" + Dynamic,
            200,
            Variant(Dynamic, "Spieler Zwei"));
        _api.Respond(
            "/v1/descriptions/en/markets/768/variants/od:dynamic_outcomes:1",
            200,
            Variant("od:dynamic_outcomes:1", "Player One"));

        Assert.False(_markets.Holds(1, null, En));
        Assert.False(_markets.Holds(768, Dynamic, En));
        Assert.False(_markets.HoldsListed(1, null, En));
        Assert.False(_markets.HoldsListed(768, Dynamic, En));

        await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(_markets.Holds(1, null, En));
        Assert.True(_markets.HoldsListed(1, null, En));
        Assert.False(_markets.Holds(768, Dynamic, En));
        Assert.True(_markets.HoldsListed(768, Dynamic, En));
        Assert.False(_markets.HoldsListed(768, "od:dynamic_outcomes:1", En));

        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(_markets.Holds(768, Dynamic, En));
        Assert.True(_markets.HoldsListed(768, Dynamic, En));

        await _markets.MarketAsync(768, Dynamic, De, cancellation: TestContext.Current.CancellationToken);
        Assert.True(_markets.Holds(768, Dynamic, De));
        Assert.True(_markets.HoldsListed(768, Dynamic, De));
        Assert.False(_markets.HoldsListed(1, null, De));

        await _markets.MarketAsync(
            768,
            "od:dynamic_outcomes:1",
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.True(_markets.Holds(768, "od:dynamic_outcomes:1", En));
        Assert.True(_markets.HoldsListed(768, "od:dynamic_outcomes:1", En));

        Assert.False(_statuses.Holds(En));
        await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken);
        Assert.True(_statuses.Holds(En));
        Assert.False(_statuses.Holds(De));
        _statuses.Clear();
        Assert.False(_statuses.Holds(En));
    }

    [Fact]
    public async Task ListedTakesAHeldVariantBeforeTheListRowAndTheListRowBeforeTheVariantEndpoint()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        _api.Respond(
            "/v1/descriptions/en/markets/768/variants/od:dynamic_outcomes:1",
            200,
            Variant("od:dynamic_outcomes:1", "Player Three"));

        await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        var row = await _markets.ListedAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(row);
        Assert.Equal(["Player One"], row.Outcomes.Select(outcome => outcome.Name));
        Assert.Equal(0, Requests("GET", VariantEn));

        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        var own = await _markets.ListedAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(own);
        Assert.Equal(["Player Two"], own.Outcomes.Select(outcome => outcome.Name));

        var fetched = await _markets.ListedAsync(
            768,
            "od:dynamic_outcomes:1",
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(fetched);
        Assert.Equal(["Player Three"], fetched.Outcomes.Select(outcome => outcome.Name));
        Assert.Equal(
            1,
            Requests("GET", "/v1/descriptions/en/markets/768/variants/od:dynamic_outcomes:1"));

        _api.Respond("/v1/descriptions/de/markets", 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(
            "/v1/descriptions/de/markets/768/variants/od:dynamic_outcomes:1",
            200,
            Variant("od:dynamic_outcomes:1", "Spieler Drei"));
        var fetchedDe = await _markets.ListedAsync(
            768,
            "od:dynamic_outcomes:1",
            De,
            cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(fetchedDe);
        Assert.Equal(["Spieler Drei"], fetchedDe.Outcomes.Select(outcome => outcome.Name));
    }

    [Fact]
    public async Task AVariantAnswerTakesTheFirstMatchingRowAndTheFirstRowWithNoVariant()
    {
        _api.Respond(
            VariantEn,
            200,
            List(
                "<market id=\"768\" name=\"First\" variant=\"" + Dynamic
                + "\"><outcomes><outcome id=\"1\" name=\"First\"/></outcomes></market>",
                "<market id=\"768\" name=\"Second\" variant=\"" + Dynamic
                + "\"><outcomes><outcome id=\"2\" name=\"Second\"/></outcomes></market>"));
        var first = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Equal(["First"], first.Outcomes.Select(outcome => outcome.Name));

        _api.Respond(
            "/v1/descriptions/en/markets/768/variants/od:dynamic_outcomes:2",
            200,
            List(
                "<market id=\"768\" name=\"Plain One\"><outcomes><outcome id=\"1\" name=\"Plain One\"/></outcomes></market>",
                "<market id=\"768\" name=\"Plain Two\"><outcomes><outcome id=\"2\" name=\"Plain Two\"/></outcomes></market>"));
        var plain = await _markets.MarketAsync(
            768,
            "od:dynamic_outcomes:2",
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(plain);
        Assert.Equal(["Plain One"], plain.Outcomes.Select(outcome => outcome.Name));
    }

    [Fact]
    public async Task AnEmptyListReplacesAnEmptyOneForEachCatalog()
    {
        _api.Respond(ListEn, 200, List());
        Assert.Empty(await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken));
        _time.Advance(PastRefresh);
        Assert.Empty(await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken));
        await TakeRefresh()().OrHang("the lists refresh");
        Assert.Empty(await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(0L, _markets.Health()[0].FailedFetches);
        Assert.Equal(2, Requests("GET", ListEn));

        _api.Respond(
            VoidReasonsPath,
            200,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><void_reasons response_code=\"OK\"></void_reasons>");
        Assert.Empty(await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        _time.Advance(VoidReasons.RefreshAge + TimeSpan.FromSeconds(1));
        Assert.Empty(await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        await TakeRefresh()().OrHang("the void reasons refresh");
        Assert.Empty(await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(0L, _voidReasons.Health().FailedFetches);
        Assert.Equal(2, Requests("GET", VoidReasonsPath));

        _api.Respond(
            StatusesEn,
            200,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\"></match_status_descriptions>");
        Assert.Null(await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        _time.Advance(MatchStatusDescriptions.RefreshAge + TimeSpan.FromSeconds(1));
        Assert.Null(await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        await TakeRefresh()().OrHang("the match status refresh");
        Assert.Null(await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(0L, _statuses.Health().FailedFetches);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("void reasons")]
    [InlineData("match status")]
    public async Task AnEmptyAnswerToAReadDoesNotReplaceTheListAPreloadFilledMeanwhile(string fetch)
    {
        var (path, read) = Fetch(fetch);
        var (full, empty, preload, health) = fetch switch
        {
            "list" => (
                List(Market(1, "Winner")),
                List(),
                (Func<Task>)(() => _markets.PreloadAsync(En, TestContext.Current.CancellationToken)),
                (Func<CatalogHealth>)(() => _markets.Health()[0])),
            "void reasons" => (
                Fixtures.Read("rest/void_reasons/void_reasons.xml"),
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><void_reasons response_code=\"OK\"></void_reasons>",
                () => _voidReasons.PreloadAsync(TestContext.Current.CancellationToken),
                () => _voidReasons.Health()),
            _ => (
                Fixtures.Read("rest/match_status/match_status_descriptions.xml"),
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\"></match_status_descriptions>",
                () => _statuses.PreloadAsync(En, TestContext.Current.CancellationToken),
                () => _statuses.Health()),
        };
        var fill = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(path, new Reply(200, full).After(fill.Task), new Reply(200, empty).After(drain.Task));
        // both begin with nothing held, the read after the preload
        var preloading = preload();
        await _api.AwaitRequestsAsync("GET", path, 1).OrHang("the preload's request");
        var reading = read();
        await _api.AwaitRequestsAsync("GET", path, 2).OrHang("the read's request");

        fill.SetResult();
        await preloading.OrHang("the preload");
        drain.SetResult();
        var refused = await Assert.ThrowsAsync<CommunicationException>(() => reading.OrHang("the read"));
        Assert.Contains("an empty list does not replace", refused.Message, StringComparison.Ordinal);

        await read().OrHang("the read of what the preload filled");
        Assert.Equal(1L, health().FailedFetches);
        Assert.Equal(2, Requests("GET", path));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("void reasons")]
    [InlineData("match status")]
    public async Task AnEmptyAnswerToARefreshIsRefusedThoughTheListWasClearedMeanwhile(string fetch)
    {
        var (path, read) = Fetch(fetch);
        var (empty, clear, health) = fetch switch
        {
            "list" => (List(), (Action)_markets.Clear, (Func<CatalogHealth>)(() => _markets.Health()[0])),
            "void reasons" => (
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><void_reasons response_code=\"OK\"></void_reasons>",
                _voidReasons.Clear,
                () => _voidReasons.Health()),
            _ => (
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\"></match_status_descriptions>",
                _statuses.Clear,
                () => _statuses.Health()),
        };
        await read().OrHang("the first read");
        _time.Advance(PastRefresh);
        await read().OrHang("the stale read");
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Respond(path, new Reply(200, empty).After(drain.Task));
        var refreshing = TakeRefresh()();
        await _api.AwaitRequestsAsync("GET", path, 2).OrHang("the refresh request");
        clear();
        drain.SetResult();
        await refreshing.OrHang("the refresh");
        Assert.Equal(1L, health().FailedFetches);
    }

    [Fact]
    public async Task PreloadFetchesWhatIsNotHeldForEachCatalog()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        await _markets.PreloadAsync(En, TestContext.Current.CancellationToken);
        Assert.True(_markets.Holds(1, null, En));
        await _markets.PreloadAsync(En, TestContext.Current.CancellationToken);
        Assert.Equal(1, Requests("GET", ListEn));

        await _voidReasons.PreloadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, Requests("GET", VoidReasonsPath));
        Assert.NotEmpty(await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1, Requests("GET", VoidReasonsPath));

        await _statuses.PreloadAsync(En, TestContext.Current.CancellationToken);
        Assert.Equal(1, Requests("GET", StatusesEn));
        Assert.True(_statuses.Holds(En));
        Assert.Equal(
            "Not started",
            await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1, Requests("GET", StatusesEn));
    }

    [Fact]
    public async Task VoidReasonsFillMissingTextsAndSkipParamsWithoutAName()
    {
        _api.Respond(
            VoidReasonsPath,
            200,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><void_reasons response_code=\"OK\">"
            + "<void_reason id=\"1\"/>"
            + "<void_reason id=\"2\" name=\"LATE\" description=\"Late\"><param/><param name=\"minutes\"/></void_reason>"
            + "</void_reasons>");
        var reasons = await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(2, reasons.Count);
        Assert.Equal("", reasons[0].Name);
        Assert.Equal("", reasons[0].Description);
        Assert.Null(reasons[0].Template);
        Assert.Empty(reasons[0].Params);
        Assert.Equal("LATE", reasons[1].Name);
        Assert.Equal(["minutes"], reasons[1].Params);
    }

    [Fact]
    public async Task VoidReasonsWithOneIdStayInTheOrderTheyWereSent()
    {
        // more than an unstable sort happens to leave in order
        var names = Enumerable.Range(0, 40).Select(i => "R" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
        _api.Respond(
            VoidReasonsPath,
            200,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><void_reasons response_code=\"OK\">"
            + string.Concat(names.Select(name => "<void_reason id=\"1\" name=\"" + name + "\" description=\"\"/>"))
            + "</void_reasons>");
        var reasons = await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(names, reasons.Select(reason => reason.Name));
    }

    [Fact]
    public void MarketKeyTextIsItsIdAndVariant()
    {
        Assert.Equal("1", MarketKey.Of(1, null).ToString());
        Assert.Equal("1", MarketKey.Of(1, "").ToString());
        Assert.Equal("768 " + Dynamic, MarketKey.Of(768, Dynamic).ToString());
    }

    [Fact]
    public async Task AMatchStatusWithoutADescriptionIsLeftOut()
    {
        _api.Respond(
            StatusesEn,
            200,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\">"
            + "<match_status id=\"0\" description=\"Not started\"/></match_status_descriptions>");
        Assert.Equal(
            "Not started",
            await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));

        _api.Respond(
            StatusesEn,
            200,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\">"
            + "<match_status id=\"0\"/></match_status_descriptions>");
        _time.Advance(MatchStatusDescriptions.RefreshAge + TimeSpan.FromSeconds(1));
        Assert.Equal(
            "Not started",
            await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        await TakeRefresh()().OrHang("the match status refresh");
        Assert.Equal(
            "Not started",
            await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1L, _statuses.Health().FailedFetches);
    }

    private static void AssertImmutable<T>(IReadOnlyList<T> list, T item)
    {
        // an array refuses only the first of the two
        var mutable = Assert.IsAssignableFrom<IList<T>>(list);
        Assert.Throws<NotSupportedException>(() => mutable.Add(item));
        Assert.Throws<NotSupportedException>(() => mutable[0] = item);
    }

    private (string Path, Func<Task> Read) Fetch(string fetch) => fetch switch
    {
        "list" => (ListEn, () => _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken).AsTask()),
        "variant" => (VariantEn, () => _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken).AsTask()),
        "void reasons" => (VoidReasonsPath, () => _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken).AsTask()),
        "match status" => (StatusesEn, () => _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken).AsTask()),
        _ => throw new ArgumentOutOfRangeException(nameof(fetch), fetch, null),
    };

    /// <summary>A read that waits for a request, that request's path, and what lets the API answer it.</summary>
    private async Task<(string Path, Func<Deadline?, CancellationToken, Task> Call, TaskCompletionSource Release)> HeldUp(
        string read)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool itself = read.StartsWith("listed variant, itself", StringComparison.Ordinal);
        string path = read switch
        {
            "variant" => VariantEn,
            "void reasons" or "void reason" => VoidReasonsPath,
            "status" => StatusesEn,
            _ => itself ? VariantEn : ListEn,
        };
        string body = path switch
        {
            VariantEn => Variant(Dynamic, "Player Two"),
            VoidReasonsPath => Fixtures.Read("rest/void_reasons/void_reasons.xml"),
            StatusesEn => Fixtures.Read("rest/match_status/match_status_descriptions.xml"),
            _ => List(Market(1, "Winner"), "<market id=\"768\" name=\"Player\" variant=\"" + Dynamic + "\"/>"),
        };
        _api.Respond(path, new Reply(200, body).After(release.Task));
        if (itself)
            _api.Respond(ListEn, 200, List(Market(1, "Winner")));
        if (read == "listed variant, itself with the list held")
            await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        return (path, read switch
        {
            "market" => (within, token) => _markets.MarketAsync(1, null, En, within, token).AsTask(),
            "variant" => (within, token) => _markets.MarketAsync(768, Dynamic, En, within, token).AsTask(),
            "listed" => (within, token) => _markets.ListedAsync(1, null, En, within, token).AsTask(),
            "markets" => (within, token) => _markets.MarketsAsync(En, within, token).AsTask(),
            "void reasons" => (within, token) => _voidReasons.AllAsync(within, token).AsTask(),
            "void reason" => (within, token) => _voidReasons.ReasonAsync(1, within, token).AsTask(),
            "status" => (within, token) => _statuses.DescriptionAsync(0, En, within, token).AsTask(),
            _ => (within, token) => _markets.ListedAsync(768, Dynamic, En, within, token).AsTask(),
        }, release);
    }

    private Func<Task> Call(string read, CultureInfo culture) => read switch
    {
        "market" => () => _markets.MarketAsync(1, null, culture, cancellation: TestContext.Current.CancellationToken).AsTask(),
        "variant" => () => _markets.MarketAsync(768, Dynamic, culture, cancellation: TestContext.Current.CancellationToken).AsTask(),
        "listed" => () => _markets.ListedAsync(1, null, culture, cancellation: TestContext.Current.CancellationToken).AsTask(),
        "listed variant" => () => _markets.ListedAsync(768, Dynamic, culture, cancellation: TestContext.Current.CancellationToken).AsTask(),
        "markets" => () => _markets.MarketsAsync(culture, cancellation: TestContext.Current.CancellationToken).AsTask(),
        "status" => () => _statuses.DescriptionAsync(0, culture, cancellation: TestContext.Current.CancellationToken).AsTask(),
        _ => throw new ArgumentOutOfRangeException(nameof(read), read, null),
    };

    private static market_description DecodeMarket(string xml) => DecodeMarkets(xml)[0];

    private static List<market_description> DecodeMarkets(string markets)
    {
        var body = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><market_descriptions response_code=\"OK\">"
            + markets + "</market_descriptions>";
        return RestDecoder.Decode<market_descriptions>(Encoding.UTF8.GetBytes(body)).market;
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

    private int Requests(string method, string path) =>
        _api.Requests().Count(request =>
            string.Equals(request.Method, method, StringComparison.Ordinal)
            && string.Equals(request.Path, path, StringComparison.Ordinal));

    private static string Market(int id, string name) =>
        "<market id=\"" + id.ToString(CultureInfo.InvariantCulture) + "\" name=\"" + name + "\">"
        + "<outcomes><outcome id=\"1\" name=\"one\"/></outcomes></market>";

    private static string Variant(string variant, string player) =>
        List("<market id=\"768\" name=\"Player to Score\" variant=\"" + variant + "\""
            + " includes_outcomes_of_type=\"od:player\" outcome_type=\"player\">"
            + "<outcomes><outcome id=\"od:player:2\" name=\"" + player + "\"/></outcomes></market>");

    private static string List(params string[] markets) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><market_descriptions response_code=\"OK\">"
        + string.Concat(markets) + "</market_descriptions>";
}
