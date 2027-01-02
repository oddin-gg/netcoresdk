using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Catalog;

/// <summary>
/// The market descriptions over the real REST client, against the fake API: the lists and the
/// variants fetched on their own, each refreshed on its own age. Background refreshes wait in a
/// queue until the test runs them.
/// </summary>
public sealed class MarketDescriptionsTest : IAsyncLifetime
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly TimeSpan PastRefresh = MarketDescriptions.RefreshAge + TimeSpan.FromSeconds(1);

    private const string Dynamic = "od:dynamic_outcomes:770";
    private const string ListEn = "/v1/descriptions/en/markets";
    private const string VariantEn = "/v1/descriptions/en/markets/768/variants/" + Dynamic;
    private const string VariantDe = "/v1/descriptions/de/markets/768/variants/" + Dynamic;

    private readonly HarnessClock _time = new(split: false);
    private readonly TimerSignalingClock _timers;
    private readonly FeedClock _clock;
    private readonly List<Func<Task>> _queuedRefreshes = [];
    private readonly Lock _refreshLock = new();
    private FakeRestServer _api = null!;
    private RestTransport _transport = null!;
    private ApiClient _client = null!;
    private MarketDescriptions _markets = null!;

    public MarketDescriptionsTest()
    {
        _timers = new TimerSignalingClock(_time);
        _clock = FeedClock.Following(_time);
    }

    public async ValueTask InitializeAsync()
    {
        _api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(_api.ApiHost, TimeSpan.FromSeconds(10));
        _transport = RestTestSupport.Transport(settings, _timers);
        _client = new ApiClient(
            new ApiReader(_transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        _markets = new MarketDescriptions(_client, TimeSpan.FromSeconds(10), _clock);
        _markets.RunRefresh = AddRefresh;
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _transport?.Dispose();
        if (_api is not null)
            await _api.DisposeAsync();
    }

    [Fact]
    public async Task ALocaleListIsFetchedOnceAndDescribesItsMarkets()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        var winner = await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(winner);
        Assert.Equal(1, winner.Id);
        Assert.Null(winner.Variant);
        Assert.Equal("Winner", winner.Name);
        Assert.Equal(
            [new MarketOutcome("1", "Team Alpha", null), new MarketOutcome("2", "Team Beta", null)],
            winner.Outcomes);
        Assert.Equal([new MarketSpecifier("variant", "variable_text")], winner.Specifiers);
        Assert.Equal(["all", "regular_play"], winner.Groups);
        Assert.Null(winner.IncludesOutcomesOfType);
        Assert.Null(winner.Type);

        var emptyVariant = await _markets.MarketAsync(1, "", En, cancellation: TestContext.Current.CancellationToken);
        // an empty variant is none
        Assert.Equal(winner, emptyVariant);
        Assert.Null(await _markets.MarketAsync(2, null, En, cancellation: TestContext.Current.CancellationToken));
        var markets = await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(
            [MarketKey.Of(1, null), MarketKey.Of(768, Dynamic)],
            markets.Select(market => market.Key));
        Assert.Equal(1, Requests("GET", ListEn));
        Assert.Equal(0, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task AFixedVariantIsTheListsOwnRow()
    {
        _api.Respond(
            ListEn,
            200,
            List(
                Market(5, "Handicap"),
                "<market id=\"5\" name=\"Handicap, three way\" variant=\"way:three\">"
                + "<outcomes><outcome id=\"1\" name=\"home\"/></outcomes></market>"));
        var threeWay = await _markets.MarketAsync(5, "way:three", En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(threeWay);
        Assert.Equal("Handicap, three way", threeWay.Name);
        Assert.Equal("way:three", threeWay.Variant);
        Assert.Equal(MarketKey.Of(5, "way:three"), threeWay.Key);
        var plain = await _markets.MarketAsync(5, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(plain);
        Assert.Equal("Handicap", plain.Name);
        Assert.Null(await _markets.MarketAsync(5, "way:two", En, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1, Requests("GET", ListEn));
        // not fetched on its own
        Assert.DoesNotContain(
            _api.Requests(),
            request => request.Path.Contains("/variants/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADynamicVariantIsFetchedOnItsOwnInEachLocale()
    {
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        var market = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(market);
        Assert.Equal(Dynamic, market.Variant);
        Assert.Equal(["Player Two"], market.Outcomes.Select(outcome => outcome.Name));
        Assert.Equal("od:player", market.IncludesOutcomesOfType);
        Assert.Equal(OutcomeType.Player, market.Type);
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, Requests("GET", VariantEn));
        // the list does not describe it
        Assert.Equal(0, Requests("GET", ListEn));

        _api.Respond(VariantDe, 200, Variant(Dynamic, "Spieler Zwei"));
        var german = await _markets.MarketAsync(768, Dynamic, De, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(german);
        Assert.Equal(["Spieler Zwei"], german.Outcomes.Select(outcome => outcome.Name));
        Assert.Equal(1, Requests("GET", VariantDe));
    }

    [Fact]
    public async Task OfTheRowsOfTheVariantsMarketTheOneWithTheVariantAskedForIsTaken()
    {
        var other = "<market id=\"768\" name=\"Player to Score\" variant=\"od:dynamic_outcomes:1\">"
            + "<outcomes><outcome id=\"od:player:1\" name=\"Other Player\"/></outcomes></market>";
        var plain = "<market id=\"768\" name=\"Player to Score\">"
            + "<outcomes><outcome id=\"od:player:3\" name=\"No Variant\"/></outcomes></market>";
        var asked = "<market id=\"768\" name=\"Player to Score\" variant=\"" + Dynamic + "\">"
            + "<outcomes><outcome id=\"od:player:2\" name=\"Player Two\"/></outcomes></market>";
        _api.Respond(VariantEn, 200, List(other, asked, plain));
        var english = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(english);
        Assert.Equal(["Player Two"], english.Outcomes.Select(outcome => outcome.Name));
        _api.Respond(VariantDe, 200, List(asked, other));
        var german = await _markets.MarketAsync(768, Dynamic, De, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(german);
        Assert.Equal(["Player Two"], german.Outcomes.Select(outcome => outcome.Name));
        _api.Respond("/v1/descriptions/en/markets/768/variants/od:dynamic_outcomes:9", 200, List(other, plain));
        var nineEnglish = await _markets.MarketAsync(
            768,
            "od:dynamic_outcomes:9",
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(nineEnglish);
        // none has it: the row with no variant, not the row of another
        Assert.Equal(["No Variant"], nineEnglish.Outcomes.Select(outcome => outcome.Name));
        _api.Respond(
            "/v1/descriptions/de/markets/768/variants/od:dynamic_outcomes:9",
            200,
            List(plain, asked.Replace(Dynamic, "od:dynamic_outcomes:9", StringComparison.Ordinal)));
        var nineGerman = await _markets.MarketAsync(
            768,
            "od:dynamic_outcomes:9",
            De,
            cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(nineGerman);
        // the variant's own row, though one with no variant comes first
        Assert.Equal(["Player Two"], nineGerman.Outcomes.Select(outcome => outcome.Name));
        var empty = "<market id=\"768\" name=\"Player to Score\" variant=\"\">"
            + "<outcomes><outcome id=\"od:player:4\" name=\"Empty Variant\"/></outcomes></market>";
        _api.Respond("/v1/descriptions/en/markets/768/variants/od:dynamic_outcomes:11", 200, List(other, empty));
        var eleven = await _markets.MarketAsync(
            768,
            "od:dynamic_outcomes:11",
            En,
            cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(eleven);
        // an empty variant is none
        Assert.Equal(["Empty Variant"], eleven.Outcomes.Select(outcome => outcome.Name));
    }

    [Fact]
    public async Task AVariantAnswerWithOnlyRowsOfOtherVariantsFailsTheReadAndBacksOff()
    {
        _api.Respond(
            VariantEn,
            200,
            List("<market id=\"768\" name=\"Player to Score\" variant=\"od:dynamic_outcomes:1\">"
                + "<outcomes><outcome id=\"od:player:1\" name=\"Other Player\"/></outcomes></market>"));
        var first = await Assert.ThrowsAsync<CommunicationException>(
            () => _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("does not describe market 768", first.Message, StringComparison.Ordinal);
        var second = await Assert.ThrowsAsync<CommunicationException>(
            () => _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("not fetched again before", second.Message, StringComparison.Ordinal);
        // backing off
        Assert.Equal(1, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task AVariantAnswerWithoutItsMarketFailsTheReadAlsoWhileItBacksOff()
    {
        _api.Respond(VariantEn, 200, List("<market id=\"7\" name=\"Other\"><outcomes/></market>"));
        var first = await Assert.ThrowsAsync<CommunicationException>(
            () => _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("does not describe market 768", first.Message, StringComparison.Ordinal);
        var second = await Assert.ThrowsAsync<CommunicationException>(
            () => _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("not fetched again before", second.Message, StringComparison.Ordinal);
        // backing off
        Assert.Equal(1, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task AVariantIsKeptUnderTheVariantItWasAskedForWhateverTheAnswerSays()
    {
        _api.Respond(
            VariantEn,
            200,
            List(
                "<market id=\"7\" name=\"Other\"><outcomes/></market>",
                "<market id=\"768\" name=\"Player to Score\"><outcomes/></market>"));
        var market = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(market);
        Assert.Equal(768, market.Id);
        Assert.Equal(Dynamic, market.Variant);
        Assert.Equal(MarketKey.Of(768, Dynamic), market.Key);
    }

    [Fact]
    public async Task AVariantTheApiDoesNotKnowIsNullAndIsNotAskedForAgainAtOnce()
    {
        _api.Respond(VariantEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        Assert.Null(await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken));
        Assert.Null(await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken));
        // backing off
        Assert.Equal(1, Requests("GET", VariantEn));
        _time.Advance(Catalog<MarketKey, LocalizedMarket>.FirstBackoff + TimeSpan.FromMilliseconds(1));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        Assert.NotNull(await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AVariantThatFailsOtherwiseFailsTheReadAlsoWhileItBacksOff()
    {
        _api.Respond(VariantEn, 500, "");
        var call = _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken).AsTask();
        var firstPause = await _timers.WaitForTimerAsync(1).OrHang("the first pause");
        _time.Advance(firstPause);
        var secondPause = await _timers.WaitForTimerAsync(2).OrHang("the second pause");
        _time.Advance(secondPause);
        await Assert.ThrowsAsync<CommunicationException>(() => call.OrHang("the read"));
        var asked = Requests("GET", VariantEn);
        var refused = await Assert.ThrowsAsync<CommunicationException>(
            () => _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("not fetched again before", refused.Message, StringComparison.Ordinal);
        // backing off
        Assert.Equal(asked, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task AListRefreshReplacesTheListedMarketsAndLeavesTheVariantsAlone()
    {
        _api.Respond(ListEn, 200, List(Market(1, "Winner"), Market(2, "Total")));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(30));
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);

        _api.Respond(ListEn, 200, List(Market(1, "Match Winner")));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Three"));
        _time.Advance(TimeSpan.FromMinutes(31));
        var stale = await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(stale);
        // served stale
        Assert.Equal("Winner", stale.Name);
        await RunRefreshes();
        var refreshed = await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(refreshed);
        Assert.Equal("Match Winner", refreshed.Name);
        // removed upstream
        Assert.Null(await _markets.MarketAsync(2, null, En, cancellation: TestContext.Current.CancellationToken));
        var variant = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(variant);
        // the variant is younger than its refresh age
        Assert.Equal(["Player Two"], variant.Outcomes.Select(outcome => outcome.Name));
        Assert.Equal(1, Requests("GET", VariantEn));
        Assert.Equal(2, Requests("GET", ListEn));
    }

    [Fact]
    public async Task AVariantRefreshesOnItsOwnAge()
    {
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(30));
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);

        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Three"));
        _time.Advance(TimeSpan.FromMinutes(31));
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        var stale = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(stale);
        // served stale
        Assert.Equal(["Player Two"], stale.Outcomes.Select(outcome => outcome.Name));
        // the variant's refresh, not the list's
        Assert.Equal(1, QueuedRefreshCount);
        await RunRefreshes();
        var refreshed = await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(refreshed);
        Assert.Equal(["Player Three"], refreshed.Outcomes.Select(outcome => outcome.Name));
        Assert.Equal(1, Requests("GET", ListEn));
    }

    [Fact]
    public async Task AHeldVariantReadAsListedRefreshesWhenOldAndCountsTheStaleRead()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Three"));
        _time.Advance(PastRefresh);

        var stale = await _markets.ListedAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(stale);
        // served stale, at once
        Assert.Equal(["Player Two"], stale.Outcomes.Select(outcome => outcome.Name));
        // the variant's refresh
        Assert.Equal(1, QueuedRefreshCount);
        Assert.Equal(1L, _markets.Health()[1].ServedStale);
        await RunRefreshes();
        var refreshed = await _markets.ListedAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(refreshed);
        Assert.Equal(["Player Three"], refreshed.Outcomes.Select(outcome => outcome.Name));
        Assert.Equal(2, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task AMarketNewUpstreamShowsUpBeforeTheNextRefresh()
    {
        _api.Respond(ListEn, 200, List(Market(1, "Winner")));
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        _api.Respond(ListEn, 200, List(Market(1, "Winner"), Market(3, "Handicap")));
        _time.Advance(TimeSpan.FromMinutes(2));
        var handicap = await _markets.MarketAsync(3, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(handicap);
        Assert.Equal("Handicap", handicap.Name);
        Assert.Null(await _markets.MarketAsync(99, null, En, cancellation: TestContext.Current.CancellationToken));
        // the list just came
        Assert.Equal(2, Requests("GET", ListEn));
    }

    [Fact]
    public async Task AnEmptyListDoesNotReplaceOneWithMarketsInIt()
    {
        _api.Respond(ListEn, 200, List(Market(1, "Winner")));
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions_empty.xml"));
        _time.Advance(PastRefresh);
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        await RunRefreshes();
        var held = await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(held);
        Assert.Equal("Winner", held.Name);
        var lists = _markets.Health()[0];
        Assert.Equal("market descriptions", lists.Name);
        Assert.Equal(1L, lists.FailedFetches);
        Assert.Equal(2L, lists.ServedStale);

        _api.Respond(
            "/v1/descriptions/de/markets",
            200,
            Fixtures.Read("rest/markets/market_descriptions_empty.xml"));
        // an empty list replaces nothing
        Assert.Empty(await _markets.MarketsAsync(De, cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheListingHasTheVariantsFetchedInItsLocale()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        _api.Respond(
            "/v1/descriptions/de/markets/768/variants/od:dynamic_outcomes:1",
            200,
            Variant("od:dynamic_outcomes:1", "Spieler"));
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(
            768,
            "od:dynamic_outcomes:1",
            De,
            cancellation: TestContext.Current.CancellationToken);

        var listed = await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(
            [MarketKey.Of(1, null), MarketKey.Of(768, Dynamic)],
            listed.Select(market => market.Key));
        // its own, not the list's
        Assert.Equal(["Player Two"], listed[1].Outcomes.Select(outcome => outcome.Name));
    }

    [Fact]
    public async Task ClearingAVariantDropsItInEveryLocaleAndClearingAListedMarketDropsTheLists()
    {
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        _api.Respond(VariantDe, 200, Variant(Dynamic, "Spieler Zwei"));
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(768, Dynamic, De, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);

        _markets.Clear(768, Dynamic);
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(768, Dynamic, De, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(2, Requests("GET", VariantEn));
        Assert.Equal(2, Requests("GET", VariantDe));
        Assert.Equal(1, Requests("GET", ListEn));

        _markets.Clear(1, null);
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(2, Requests("GET", ListEn));
        Assert.Equal(2, Requests("GET", VariantEn));

        _markets.Clear();
        await _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(3, Requests("GET", ListEn));
        Assert.Equal(3, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task AListedVariantMissingFromTheListDoesNotFetchTheListAgainBeforeItsRefreshAge()
    {
        _api.Respond(ListEn, 200, List(Market(1, "Winner")));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, Requests("GET", ListEn));

        _time.Advance(Catalog<MarketKey, LocalizedMarket>.MissInterval + TimeSpan.FromSeconds(1));
        var market = await _markets.ListedAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(market);
        Assert.Equal(["Player Two"], market.Outcomes.Select(outcome => outcome.Name));
        // the list is younger than its refresh age: the miss does not fetch it again
        Assert.Equal(1, Requests("GET", ListEn));
        Assert.Equal(1, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task ClearingAVariantLeavesAnotherVariantOfTheSameMarketHeld()
    {
        const string other = "od:dynamic_outcomes:771";
        const string otherEn = "/v1/descriptions/en/markets/768/variants/" + other;
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        _api.Respond(otherEn, 200, Variant(other, "Player One"));
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(768, other, En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, Requests("GET", otherEn));

        _markets.Clear(768, Dynamic);
        var kept = await _markets.MarketAsync(768, other, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(kept);
        Assert.Equal(["Player One"], kept.Outcomes.Select(outcome => outcome.Name));
        // the other variant is still held: its endpoint is not asked again
        Assert.Equal(1, Requests("GET", otherEn));
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(2, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task TheListingHasAFetchedVariantTheListHasNoRowForAfterTheListsMarkets()
    {
        _api.Respond(ListEn, 200, List(Market(1, "Winner")));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));
        await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        await _markets.MarketAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);

        var listed = await _markets.MarketsAsync(En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(
            [MarketKey.Of(1, null), MarketKey.Of(768, Dynamic)],
            listed.Select(market => market.Key));
        Assert.Equal(["Player Two"], listed[1].Outcomes.Select(outcome => outcome.Name));
    }

    [Fact]
    public async Task AColdListedVariantReadsTheListsRowWithoutAskingTheVariantsEndpoint()
    {
        _api.Respond(
            ListEn,
            200,
            List("<market id=\"768\" name=\"Player to Score\" variant=\"" + Dynamic + "\">"
                + "<outcomes><outcome id=\"od:player:1\" name=\"Player One\"/></outcomes></market>"));
        _api.Respond(VariantEn, 200, Variant(Dynamic, "Player Two"));

        var market = await _markets.ListedAsync(768, Dynamic, En, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(market);
        // the list's row, not the variant's own endpoint
        Assert.Equal(["Player One"], market.Outcomes.Select(outcome => outcome.Name));
        Assert.Equal(1, Requests("GET", ListEn));
        Assert.Equal(0, Requests("GET", VariantEn));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AVariantAnswerThatDoesNotDescribeTheMarketQuotesAndCutsTheKey(bool longVariant)
    {
        string variant = longVariant ? "od:dynamic_outcomes:" + new string('v', 150) : Dynamic;
        string path = "/v1/descriptions/en/markets/768/variants/" + variant;
        _api.Respond(path, 200, List("<market id=\"7\" name=\"Other\"><outcomes/></market>"));

        var failure = await Assert.ThrowsAsync<CommunicationException>(
            () => _markets.MarketAsync(768, variant, En, cancellation: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(
            "market descriptions: the answer for " + Quoted.Short("768 " + variant + " in en")
                + " does not describe market 768 with that variant or none",
            failure.Message);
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

    /// <summary>A view of the harness clock that signals each timer it is asked for, in order.</summary>
    private sealed class TimerSignalingClock : TimeProvider
    {
        private readonly HarnessClock _clock;
        private readonly Lock _lock = new();
        private readonly List<TimeSpan> _dueTimes = [];
        private readonly List<(int Index, TaskCompletionSource<TimeSpan> Signal)> _waiters = [];

        internal TimerSignalingClock(HarnessClock clock) => _clock = clock;

        public override long TimestampFrequency => _clock.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        public override long GetTimestamp() => _clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            lock (_lock)
            {
                _dueTimes.Add(dueTime);
                var index = _dueTimes.Count - 1;
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Index <= index)
                    {
                        _waiters[i].Signal.TrySetResult(_dueTimes[_waiters[i].Index]);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            return timer;
        }

        internal Task<TimeSpan> WaitForTimerAsync(int index)
        {
            lock (_lock)
            {
                if (_dueTimes.Count > index)
                    return Task.FromResult(_dueTimes[index]);
                var signal = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((index, signal));
                return signal.Task;
            }
        }
    }
}
