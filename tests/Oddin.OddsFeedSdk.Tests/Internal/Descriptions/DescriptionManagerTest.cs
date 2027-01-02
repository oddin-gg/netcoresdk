using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Descriptions;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

#pragma warning disable VSTHRD103 // The synchronous getters are what these tests test.

namespace Oddin.OddsFeedSdk.Tests.Internal.Descriptions;

/// <summary>
/// The market description manager and the descriptions it gives, over the real catalogs and REST
/// client, against the fake API. One manager throws and one catches, over the same catalogs.
/// </summary>
public sealed class DescriptionManagerTest : IAsyncLifetime
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const string Dynamic = "od:dynamic_outcomes:770";
    private const string ListEn = "/v1/descriptions/en/markets";
    private const string ListDe = "/v1/descriptions/de/markets";
    private const string VariantEn = "/v1/descriptions/en/markets/768/variants/" + Dynamic;
    private const string VoidReasonsPath = "/v1/descriptions/void_reasons";

    private readonly HarnessClock _time = new(split: false);
    private readonly TimerSignalingClock _timers;
    private readonly FeedClock _clock;
    private FakeRestServer _api = null!;
    private RestTransport _transport = null!;
    private ApiClient _client = null!;
    private MarketDescriptions _markets = null!;
    private VoidReasons _voidReasons = null!;
    private DescriptionManager _throwing = null!;
    private DescriptionManager _catching = null!;

    public DescriptionManagerTest()
    {
        _timers = new TimerSignalingClock(_time);
        _clock = FeedClock.Following(_time);
    }

    public async ValueTask InitializeAsync()
    {
        _api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(_api.ApiHost, Timeout);
        _transport = RestTestSupport.Transport(settings, _timers);
        _client = new ApiClient(
            new ApiReader(_transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        _markets = new MarketDescriptions(_client, Timeout, _clock);
        _voidReasons = new VoidReasons(_client, Timeout, _clock);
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

    [Fact]
    public void AListedMarketReadsAsTheApiDescribesIt()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        var winner = _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(winner);
        Assert.Equal(1, winner.Id);
        Assert.Null(winner.Variant);
        Assert.Equal("Winner", winner.GetName(En));
        Assert.Equal(
            new (string, string?, string?)[] { ("1", "Team Alpha", "the first"), ("2", "Team Beta", (string?)null) },
            winner.Outcomes.Select(o => (o.Id, o.GetName(En), o.GetDescription(En))).ToArray());
        var specifiers = winner.Specifiers;
        Assert.NotNull(specifiers);
        Assert.Equal(
            new (string, string)[] { ("variant", "variable_text") },
            specifiers!.Select(s => (s.Name, s.Type)).ToArray());
        Assert.Equal(["all", "regular_play"], winner.Groups);
        Assert.Null(winner.IncludesOutcomesOfType);
        Assert.Null(winner.OutcomeType);
        AssertDeprecatedRefIds(winner);
        // one list, however many getters
        Assert.Equal(1, Requests("GET", ListEn));
    }

    [Fact]
    public void AMarketWithoutSpecifiersOrGroupsReadsAsIn0x()
    {
        _api.Respond(ListEn, 200, List("<market id=\"2\" name=\"Total\"><outcomes/></market>"));
        var total = _throwing.GetMarketDescriptionByIdAndVariant(2, null);
        Assert.NotNull(total);
        Assert.Null(total.Specifiers);
        Assert.Empty(total.Groups);
        Assert.Empty(total.Outcomes);
    }

    [Fact]
    public void ADynamicVariantReadsItsOwnDescription()
    {
        _api.Respond(VariantEn, 200, List(Player(Dynamic, "Player Two")));
        var market = _throwing.GetMarketDescriptionByIdAndVariant(768, Dynamic);
        Assert.NotNull(market);
        Assert.Equal(Dynamic, market.Variant);
        Assert.Equal("od:player", market.IncludesOutcomesOfType);
        Assert.Equal(OutcomeType.Player, market.OutcomeType);
        Assert.Equal(["Player Two"], market.Outcomes.Select(o => o.GetName(En)));
        Assert.Equal(0, Requests("GET", ListEn));
    }

    [Fact]
    public void TheListingIsEveryMarketOfTheLocaleInANewListEachTime()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        var all = _throwing.GetMarketDescriptions();
        Assert.Equal(
            new (int, string?, string?)[] { (1, null, "Winner"), (768, Dynamic, "Player to Score") },
            all.Select(d => (d.Id, d.Variant, d.GetName(En))).ToArray());
        Assert.IsAssignableFrom<ICollection<IMarketDescription>>(all).Clear();
        var again = _throwing.GetMarketDescriptions(En);
        Assert.Equal(2, again.Count());
        Assert.Equal(1, Requests("GET", ListEn));
    }

    [Fact]
    public void AListedDynamicRowReadsTheListAndAsksNoVariantEndpoint()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(
            ListDe,
            200,
            List("<market id=\"768\" name=\"Torschütze\" variant=\"" + Dynamic + "\">"
                + "<outcomes><outcome id=\"od:player:9001\" name=\"Spieler Eins\"/></outcomes></market>"));
        _api.Respond(VariantEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        _api.Respond(
            "/v1/descriptions/de/markets/768/variants/" + Dynamic,
            404,
            Fixtures.Read("rest/error/not_found.xml"));
        foreach (var manager in new[] { _throwing, _catching })
        {
            var player = manager.GetMarketDescriptions(En).ElementAt(1);
            Assert.Equal(Dynamic, player.Variant);
            Assert.Equal("Player to Score", player.GetName(En));
            Assert.Equal("Torschütze", player.GetName(De));
            Assert.Equal(
                new (string?, string?)[] { ("Player One", "Spieler Eins") },
                player.Outcomes.Select(o => (o.GetName(En), o.GetName(De))).ToArray());
            Assert.Equal(["variant"], player.Specifiers!.Select(s => s.Name));
            Assert.Equal(OutcomeType.Player, player.OutcomeType);
        }

        // no variant's endpoint
        Assert.DoesNotContain(
            _api.Requests(),
            request => request.Path.Contains("/variants/", StringComparison.Ordinal));
        // got by id, it is still the variant's own
        Assert.Null(_throwing.GetMarketDescriptionByIdAndVariant(768, Dynamic));
    }

    [Fact]
    public void AListedVariantTheListHasNoRowForIsReadFromItsOwnEndpoint()
    {
        const string nine = "od:dynamic_outcomes:9";
        const string nineEn = "/v1/descriptions/en/markets/768/variants/" + nine;
        const string nineDe = "/v1/descriptions/de/markets/768/variants/" + nine;
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(nineEn, 200, List(Player(nine, "Player Nine")));
        _api.Respond(nineDe, 200, List(Player(nine, "Spieler Neun")));
        Assert.NotNull(_throwing.GetMarketDescriptionByIdAndVariant(768, nine));
        var listed = _throwing.GetMarketDescriptions(En)
            .First(market => string.Equals(market.Variant, nine, StringComparison.Ordinal));

        // in another locale too
        Assert.Equal(
            new (string?, string?)[] { ("Player Nine", "Spieler Neun") },
            listed.Outcomes.Select(o => (o.GetName(En), o.GetName(De))).ToArray());
        _throwing.DeleteVariantMarketDescriptionFromCache(768, nine);
        // after a clear
        Assert.Equal("Player to Score", listed.GetName(En));
        Assert.Equal(2, Requests("GET", nineEn));
        Assert.Equal(1, Requests("GET", nineDe));
        // a variant the list lacks fetches no list
        Assert.Equal(1, Requests("GET", ListEn));
    }

    [Fact]
    public void AVariantFetchedOnItsOwnOverridesTheListRowItIsListedWith()
    {
        _api.Respond(ListEn, 200, Fixtures.Read("rest/markets/market_descriptions.xml"));
        _api.Respond(VariantEn, 200, List(Player(Dynamic, "Player Two")));
        var listedBefore = _throwing.GetMarketDescriptions(En).ElementAt(1);
        Assert.Equal(["Player One"], listedBefore.Outcomes.Select(o => o.GetName(En)));

        Assert.NotNull(_throwing.GetMarketDescriptionByIdAndVariant(768, Dynamic));
        var listedAfter = _throwing.GetMarketDescriptions(En).ElementAt(1);
        Assert.Equal(["Player Two"], listedAfter.Outcomes.Select(o => o.GetName(En)));
        // read now, so the variant held now
        Assert.Equal(["Player Two"], listedBefore.Outcomes.Select(o => o.GetName(En)));
        Assert.Equal(1, Requests("GET", VariantEn));
    }

    [Fact]
    public async Task ADescriptionInSeveralLocalesThatAllHaveItFollowsTheFirst()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(
            ListDe,
            200,
            List("<market id=\"1\" name=\"Sieger\" groups=\"alle\"><outcomes>"
                + "<outcome id=\"2\" name=\"Mannschaft Beta\"/><outcome id=\"1\" name=\"Team Alpha\"/>"
                + "</outcomes></market>"));
        foreach (var read in new[] { "cold", "warm" })
        {
            var winner = await _throwing.GetMarketDescriptionAsync(
                1, null, [En, De], TestContext.Current.CancellationToken);
            Assert.NotNull(winner);
            Assert.Equal(["all", "regular_play"], winner.Groups);
            Assert.Equal(["1", "2"], winner.Outcomes.Select(o => o.Id));
            Assert.NotNull(winner.Specifiers);
            Assert.Single(winner.Specifiers!);
        }

        Assert.Equal(1, Requests("GET", ListDe));
    }

    [Fact]
    public void AMarketTheCatalogDoesNotHaveIsNullUnderEitherStrategy()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(VariantEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        Assert.Null(_throwing.GetMarketDescriptionByIdAndVariant(99, null));
        Assert.Null(_catching.GetMarketDescriptionByIdAndVariant(99, null));
        // a variant the API does not know
        Assert.Null(_throwing.GetMarketDescriptionByIdAndVariant(768, Dynamic));
        Assert.Null(_catching.GetMarketDescriptionByIdAndVariant(768, Dynamic));
    }

    [Fact]
    public async Task AFailedFetchAnswersAs0xDid()
    {
        _api.Respond(ListEn, 400, Fixtures.Read("rest/error/not_found.xml"));
        _api.Respond(VoidReasonsPath, 400, Fixtures.Read("rest/error/not_found.xml"));
        foreach (var manager in new[] { _throwing, _catching })
        {
            // a market description: null under either strategy
            Assert.Null(manager.GetMarketDescriptionByIdAndVariant(1, null));
            // the market descriptions: none under either strategy
            var descriptions = manager.GetMarketDescriptions(En);
            Assert.NotNull(descriptions);
            Assert.Empty(descriptions);
            var defaultDescriptions = manager.GetMarketDescriptions();
            Assert.NotNull(defaultDescriptions);
            Assert.Empty(defaultDescriptions);
        }

        // the void reasons: the API's own exception, as 0.0.x threw it
        Assert.Throws<CommunicationException>(() => _throwing.GetMarketVoidReasons());
        await Assert.ThrowsAsync<CommunicationException>(
            () => _throwing.ReloadMarketVoidReasonsAsync(TestContext.Current.CancellationToken).AsTask());
        Assert.Null(_catching.GetMarketVoidReasons());
        Assert.Null(await _catching.ReloadMarketVoidReasonsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ADescriptionThatCannotBeLoadedAgainIsNotFoundUnderThrowWithTheApisFailureAsItsCause()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        var thrown = _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(thrown);
        var caught = _catching.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(caught);
        _api.Respond(ListEn, 500, "");
        _throwing.DeleteVariantMarketDescriptionFromCache(1, null!);
        var failure = await Assert.ThrowsAsync<ItemNotFoundException>(
            () => RunWithRetriesAsync(() => thrown.GetName(En), "the read"));
        Assert.IsType<CommunicationException>(failure.InnerException);
        Assert.Throws<ItemNotFoundException>(() => { _ = thrown.Outcomes; });
        Assert.Null(caught.GetName(En));
        Assert.Empty(caught.Groups);
    }

    [Fact]
    public void EveryListADescriptionGivesIsANewOneTheCallerCanChange()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        var market = _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(market);
        Assert.IsAssignableFrom<ICollection<ISpecifier>>(market.Specifiers).Clear();
        Assert.IsAssignableFrom<ICollection<string>>(market.Groups).Clear();
        Assert.IsAssignableFrom<ICollection<IOutcomeDescription>>(market.Outcomes).Clear();
        Assert.NotEmpty(market.Specifiers!);
        Assert.NotEmpty(market.Groups);
        Assert.NotEmpty(market.Outcomes);
        var reasons = _throwing.GetMarketVoidReasons();
        Assert.NotNull(reasons);
        var late = reasons.ElementAt(1);
        Assert.IsAssignableFrom<ICollection<string>>(late.Params).Add("another");
        Assert.Equal(["minutes"], late.Params);
    }

    [Fact]
    public void ADescriptionGoneFromTheCatalogIsNotFoundUnderThrowAndEmptyUnderCatch()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        var thrown = _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(thrown);
        var caught = _catching.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(caught);

        _api.Respond(ListEn, 200, List("<market id=\"2\" name=\"Total\"><outcomes/></market>"));
        _throwing.DeleteVariantMarketDescriptionFromCache(1, null!);
        var notFound = Assert.Throws<ItemNotFoundException>(() => { _ = thrown.GetName(En); });
        Assert.Contains("market description 1 not found in [en]", notFound.Message, StringComparison.Ordinal);
        Assert.Throws<ItemNotFoundException>(() => { _ = thrown.Outcomes; });
        Assert.Throws<ItemNotFoundException>(() => { _ = thrown.Specifiers; });
        Assert.Throws<ItemNotFoundException>(() => { _ = thrown.Groups; });
        Assert.Null(caught.GetName(En));
        Assert.Empty(caught.Outcomes);
        Assert.Null(caught.Specifiers);
        Assert.Empty(caught.Groups);
        // as it was got
        Assert.Equal(1, thrown.Id);
        // fetching nothing
        Assert.Equal(0, thrown.RefId);
    }

    [Fact]
    public void ANameIsLookedUpInTheLocaleItIsAskedIn()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(ListDe, 200, List(Winner("Sieger", "Team Alpha", "Mannschaft Beta")));
        var winner = _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(winner);
        var outcomes = winner.Outcomes.ToList();
        // not before a name is asked in it
        Assert.Equal(0, Requests("GET", ListDe));

        Assert.Equal("Sieger", winner.GetName(De));
        Assert.Equal(["Team Alpha", "Mannschaft Beta"], outcomes.Select(o => o.GetName(De)));
        Assert.Equal(1, Requests("GET", ListDe));
    }

    [Fact]
    public void AnOutcomeNotDescribedInALocaleHasNoNameThere()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(
            ListDe,
            200,
            List("<market id=\"1\" name=\"Sieger\"><outcomes><outcome id=\"2\" name=\"Beta\"/></outcomes></market>"));
        var outcomes = _throwing.GetMarketDescriptionByIdAndVariant(1, null)!.Outcomes.ToList();
        Assert.Equal(new string?[] { null, "Beta" }, outcomes.Select(o => o.GetName(De)));
        Assert.Equal(new string?[] { null, null }, outcomes.Select(o => o.GetDescription(De)));
    }

    [Fact]
    public void AMarketMissingFromTheListOfALocaleIsNotFoundThereUnderThrow()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(ListDe, 200, List("<market id=\"2\" name=\"Summe\"><outcomes/></market>"));
        var thrown = _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(thrown);
        var caught = _catching.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(caught);
        Assert.Throws<ItemNotFoundException>(() => { _ = thrown.GetName(De); });
        Assert.Null(caught.GetName(De));
        // an outcome's name is null, as in 0.0.x
        Assert.Equal(new string?[] { null, null }, thrown.Outcomes.Select(o => o.GetName(De)));
    }

    [Fact]
    public void AnOutcomeNameThatCannotBeFetchedIsNullUnderEitherStrategy()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(ListDe, 400, Fixtures.Read("rest/error/not_found.xml"));
        var thrown = _throwing.GetMarketDescriptionByIdAndVariant(1, null)!.Outcomes.First();
        var caught = _catching.GetMarketDescriptionByIdAndVariant(1, null)!.Outcomes.First();
        // under THROW too: 0.0.x read it from what it held, and never threw
        Assert.Null(thrown.GetName(De));
        Assert.Null(thrown.GetDescription(De));
        Assert.Null(caught.GetName(De));
        Assert.Null(caught.GetDescription(De));
        Assert.Equal("Team Alpha", caught.GetName(En));
    }

    [Fact]
    public async Task ADescriptionInSeveralLocalesLoadsThemInParallel()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _api.Respond(
                ListEn,
                new Reply(200, List(Winner("Winner", "Team Alpha", "Team Beta"))).After(release.Task));
            _api.Respond(
                ListDe,
                new Reply(200, List(Winner("Sieger", "Team Alpha", "Mannschaft Beta"))).After(release.Task));
            var call = Task.Run(() => _throwing.GetMarketDescriptionAsync(
                1, null, [En, De], TestContext.Current.CancellationToken).AsTask());
            await WaitFor(_api.AwaitRequestsAsync("GET", ListEn, 1), call, "the English list request");
            await WaitFor(_api.AwaitRequestsAsync("GET", ListDe, 1), call, "the German list request");
            // both lists at once
            Assert.Equal(2, _api.MostInFlight);
            release.TrySetResult();
            var winner = await call.OrHang("the read");
            Assert.NotNull(winner);
            Assert.Equal("Winner", winner.GetName(En));
            Assert.Equal("Sieger", winner.GetName(De));
            Assert.Equal(1, Requests("GET", ListEn));
            // loaded with the description
            Assert.Equal(1, Requests("GET", ListDe));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ADescriptionInSeveralLocalesIsTheFirstLocaleThatHasIt()
    {
        _api.Respond(ListEn, 200, List("<market id=\"2\" name=\"Total\"><outcomes/></market>"));
        _api.Respond(ListDe, 200, List(Winner("Sieger", "Team Alpha", "Mannschaft Beta")));
        var winner = await _throwing.GetMarketDescriptionAsync(
            1, null, [En, De], TestContext.Current.CancellationToken);
        Assert.NotNull(winner);
        Assert.Equal(["Team Alpha", "Mannschaft Beta"], winner.Outcomes.Select(o => o.GetName(De)));
        Assert.Equal(["all", "regular_play"], winner.Groups);
        Assert.Null(await _throwing.GetMarketDescriptionAsync(
            3, null, [En, De], TestContext.Current.CancellationToken));
        // no locale is the default one
        var total = await _throwing.GetMarketDescriptionAsync(
            2, null, [], TestContext.Current.CancellationToken);
        Assert.NotNull(total);
        Assert.Equal("Total", total.GetName(En));
    }

    [Fact]
    public async Task ALocaleThatFailsMakesTheDescriptionInSeveralNullUnderEitherStrategy()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(ListDe, 400, Fixtures.Read("rest/error/not_found.xml"));
        Assert.Null(await _throwing.GetMarketDescriptionAsync(
            1, null, [En, De], TestContext.Current.CancellationToken));
        // never a description from part of the locales
        Assert.Null(await _catching.GetMarketDescriptionAsync(
            1, null, [En, De], TestContext.Current.CancellationToken));
        Assert.NotNull(await _catching.GetMarketDescriptionAsync(
            1, null, [En], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ClearingAMarketFetchesItAgain()
    {
        _api.Respond(VariantEn, 200, List(Player(Dynamic, "Player Two")));
        _throwing.GetMarketDescriptionByIdAndVariant(768, Dynamic);
        _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        _throwing.DeleteVariantMarketDescriptionFromCache(768, Dynamic);
        _throwing.GetMarketDescriptionByIdAndVariant(768, Dynamic);
        _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.Equal(2, Requests("GET", VariantEn));
        // the variant alone
        Assert.Equal(1, Requests("GET", ListEn));

        _throwing.DeleteVariantMarketDescriptionFromCache(1, null!);
        _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.Equal(2, Requests("GET", ListEn));
    }

    [Fact]
    public void TheVoidReasonsReadAsTheApiDescribesThemInANewListEachTime()
    {
        var reasons = _throwing.GetMarketVoidReasons();
        Assert.NotNull(reasons);
        var list = reasons.ToList();
        Assert.Equal(2, list.Count);
        Assert.Equal(1, list[0].Id);
        Assert.Equal("NOT_PLAYED", list[0].Name);
        Assert.Equal("Match not played", list[0].Description);
        Assert.Null(list[0].Template);
        Assert.Empty(list[0].Params);
        Assert.Equal(4, list[1].Id);
        Assert.Equal("LATE_START", list[1].Name);
        Assert.Equal("Match started late", list[1].Description);
        Assert.Equal("Late by {minutes} minutes", list[1].Template);
        Assert.Equal(["minutes"], list[1].Params);
        Assert.IsAssignableFrom<ICollection<IMarketVoidReason>>(reasons).Clear();
        var again = _throwing.GetMarketVoidReasons();
        Assert.NotNull(again);
        Assert.Equal(2, again.Count());
        Assert.Equal(1, Requests("GET", VoidReasonsPath));
    }

    [Fact]
    public async Task ClearingTheVoidReasonsFetchesThemAgainAndAReloadFetchesThemNow()
    {
        _throwing.GetMarketVoidReasons();
        _throwing.ClearMarketVoidReasons();
        _throwing.GetMarketVoidReasons();
        Assert.Equal(2, Requests("GET", VoidReasonsPath));

        _api.Respond(
            VoidReasonsPath,
            200,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><void_reasons response_code=\"OK\">"
            + "<void_reason id=\"7\" name=\"OTHER\" description=\"Other\"/></void_reasons>");
        var reloaded = await _throwing.ReloadMarketVoidReasonsAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded);
        Assert.Equal([7], reloaded.Select(reason => reason.Id));
        var after = _throwing.GetMarketVoidReasons();
        Assert.NotNull(after);
        Assert.Equal([7], after.Select(reason => reason.Id));
        Assert.Equal(3, Requests("GET", VoidReasonsPath));
    }

    [Fact]
    public void AListAnsweredWithACodeThatIsNotOkFailsTheColdReadUnderEitherStrategy()
    {
        _api.Respond(
            VoidReasonsPath,
            200,
            "<void_reasons response_code=\"SERVICE_UNAVAILABLE\"><void_reason id=\"1\" name=\"NOT_PLAYED\"/></void_reasons>");
        Assert.Throws<CommunicationException>(() => _throwing.GetMarketVoidReasons());
        Assert.Null(_catching.GetMarketVoidReasons());
    }

    [Theory]
    [InlineData("listed", "gone")]
    [InlineData("variant", "gone")]
    [InlineData("listed", "api failed")]
    [InlineData("variant", "api failed")]
    public async Task ADescriptionNotFoundNamesItsMarketAndIdAndTheVariant(string kind, string how)
    {
        bool variant = string.Equals(kind, "variant", StringComparison.Ordinal);
        _api.Respond(VariantEn, 200, List(Player(Dynamic, "Player Two")));
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        var thrown = variant
            ? _throwing.GetMarketDescriptionByIdAndVariant(768, Dynamic)
            : _throwing.GetMarketDescriptionByIdAndVariant(1, null);
        Assert.NotNull(thrown);
        if (string.Equals(how, "gone", StringComparison.Ordinal))
        {
            if (variant)
                _api.Respond(VariantEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            else
                _api.Respond(ListEn, 200, List("<market id=\"2\" name=\"Total\"><outcomes/></market>"));
        }
        else
        {
            if (variant)
                _api.Respond(VariantEn, 500, "");
            else
                _api.Respond(ListEn, 500, "");
        }

        if (variant)
            _throwing.DeleteVariantMarketDescriptionFromCache(768, Dynamic);
        else
            _throwing.DeleteVariantMarketDescriptionFromCache(1, null!);

        ItemNotFoundException failure;
        if (string.Equals(how, "gone", StringComparison.Ordinal))
        {
            failure = Assert.Throws<ItemNotFoundException>(() => { _ = thrown.GetName(En); });
            Assert.Null(failure.InnerException);
        }
        else
        {
            failure = await Assert.ThrowsAsync<ItemNotFoundException>(
                () => RunWithRetriesAsync(() => thrown.GetName(En), "the read"));
            Assert.IsType<CommunicationException>(failure.InnerException);
        }

        if (variant)
        {
            Assert.Equal("768", failure.Id);
            Assert.Contains(
                "description of the variant " + Dynamic + " of market 768",
                failure.Message,
                StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("1", failure.Id);
            Assert.Contains("market description 1", failure.Message, StringComparison.Ordinal);
        }

        if (string.Equals(how, "gone", StringComparison.Ordinal))
            Assert.Contains("not found in [en]", failure.Message, StringComparison.Ordinal);
        else
            Assert.Contains("could not be loaded", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("THROW", "cancelled")]
    [InlineData("CATCH", "cancelled")]
    [InlineData("THROW", "closed")]
    [InlineData("CATCH", "closed")]
    public async Task ACancellationOrAClosedClientWinsOverTheFirstLanguagesApiFailure(
        string strategyName,
        string kind)
    {
        var releaseEn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _api.Respond(ListEn, new Reply(400, Fixtures.Read("rest/error/not_found.xml")).After(releaseEn.Task));
            _api.Respond(ListDe, new Reply(200, List(Winner("Sieger", "Team Alpha", "Team Beta"))).After(releaseDe.Task));
            var manager = string.Equals(strategyName, "THROW", StringComparison.Ordinal) ? _throwing : _catching;
            var direct = _markets.MarketAsync(1, null, En, cancellation: TestContext.Current.CancellationToken).AsTask();
            await _api.AwaitRequestsAsync("GET", ListEn, 1).OrHang("the English request");
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var call = manager.GetMarketDescriptionAsync(1, null, [En, De], cancellation.Token).AsTask();
            await _api.AwaitRequestsAsync("GET", ListDe, 1).OrHang("the German request");
            releaseEn.TrySetResult();
            await Assert.ThrowsAsync<CommunicationException>(() => direct.OrHang("the English read"));
            if (string.Equals(kind, "cancelled", StringComparison.Ordinal))
            {
                await cancellation.CancelAsync();
                var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => call.OrHang("the cancelled read"));
                Assert.Equal(cancellation.Token, failure.CancellationToken);
            }
            else
            {
                _transport.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => call.OrHang("the closed read"));
            }
        }
        finally
        {
            releaseEn.TrySetResult();
            releaseDe.TrySetResult();
        }
    }

    [Fact]
    public async Task AManagerWithGermanAsItsDefaultCultureReadsOnlyTheGermanList()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(ListDe, 200, List(GermanWinner()));
        var german = new DescriptionManager(
            _markets, _voidReasons, De, ExceptionHandlingStrategy.THROW, NullLogger.Instance);

        var listed = german.GetMarketDescriptions();
        Assert.Equal([2], listed.Select(d => d.Id).ToArray());
        Assert.Equal("Sieger", listed.Single().GetName(De));
        Assert.Equal(["alle", "regulaer"], listed.Single().Groups);

        var listedAsync = await german.GetMarketDescriptionsAsync(
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([2], listedAsync.Select(d => d.Id).ToArray());
        Assert.Equal("Sieger", listedAsync.Single().GetName(De));
        Assert.Equal(["alle", "regulaer"], listedAsync.Single().Groups);

        var byId = german.GetMarketDescriptionByIdAndVariant(2, null);
        Assert.NotNull(byId);
        Assert.Equal(2, byId.Id);
        Assert.Equal("Sieger", byId.GetName(De));
        Assert.Equal(["alle", "regulaer"], byId.Groups);

        var byLanguages = await german.GetMarketDescriptionAsync(
            2, null, [], TestContext.Current.CancellationToken);
        Assert.NotNull(byLanguages);
        Assert.Equal(2, byLanguages.Id);
        Assert.Equal("Sieger", byLanguages.GetName(De));
        Assert.Equal(["alle", "regulaer"], byLanguages.Groups);

        Assert.Equal(1, Requests("GET", ListDe));
        Assert.Equal(0, Requests("GET", ListEn));
    }

    [Fact]
    public async Task AListingInGermanFromAnEnglishManagerGivesTheGermanIdsAndGroups()
    {
        _api.Respond(ListEn, 200, List(Winner("Winner", "Team Alpha", "Team Beta")));
        _api.Respond(ListDe, 200, List(GermanWinner()));

        var german = _throwing.GetMarketDescriptions(De);
        Assert.Equal([2], german.Select(d => d.Id).ToArray());
        Assert.Equal(["alle", "regulaer"], german.Single().Groups);
        var germanAsync = await _throwing.GetMarketDescriptionsAsync(De, TestContext.Current.CancellationToken);
        Assert.Equal([2], germanAsync.Select(d => d.Id).ToArray());
        Assert.Equal(["alle", "regulaer"], germanAsync.Single().Groups);
        Assert.Equal(1, Requests("GET", ListDe));
        Assert.Equal(0, Requests("GET", ListEn));

        var english = _throwing.GetMarketDescriptions();
        Assert.Equal([1], english.Select(d => d.Id).ToArray());
        Assert.Equal(["all", "regular_play"], english.Single().Groups);
        var englishAsync = await _throwing.GetMarketDescriptionsAsync(
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([1], englishAsync.Select(d => d.Id).ToArray());
        Assert.Equal(["all", "regular_play"], englishAsync.Single().Groups);
        Assert.Equal(1, Requests("GET", ListEn));
    }

    [Fact]
    public async Task TheCallersListCanChangeWhileTheDescriptionLoads()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _api.Respond(
                ListEn,
                new Reply(200, List(Winner("Winner", "Team Alpha", "Team Beta"))).After(release.Task));
            _api.Respond(ListDe, 200, List("<market id=\"1\" name=\"Sieger\" groups=\"alle\"><outcomes/></market>"));
            CultureInfo[] languages = [En];
            var call = _throwing.GetMarketDescriptionAsync(
                1, null, languages, TestContext.Current.CancellationToken).AsTask();
            await WaitFor(_api.AwaitRequestsAsync("GET", ListEn, 1), call, "the English list request");
            languages[0] = De;
            release.TrySetResult();
            var winner = await call.OrHang("the read");
            Assert.NotNull(winner);
            Assert.Equal(["all", "regular_play"], winner.Groups);
            Assert.Equal("Winner", winner.GetName(En));
            Assert.Equal(0, Requests("GET", ListDe));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW, "500")]
    [InlineData(ExceptionHandlingStrategy.CATCH, "500")]
    [InlineData(ExceptionHandlingStrategy.THROW, "backoff")]
    [InlineData(ExceptionHandlingStrategy.CATCH, "backoff")]
    [InlineData(ExceptionHandlingStrategy.THROW, "deadline")]
    [InlineData(ExceptionHandlingStrategy.CATCH, "deadline")]
    [InlineData(ExceptionHandlingStrategy.THROW, "undescribed")]
    [InlineData(ExceptionHandlingStrategy.CATCH, "undescribed")]
    public async Task AControlCharacterInAVariantLeavesNoExceptionOrLogWithOne(
        ExceptionHandlingStrategy strategy,
        string scenario)
    {
        const string variant = "od:dynamic_outcomes:770\nx";
        const string variantXml = "od:dynamic_outcomes:770&#10;x";
        const string encodedVariant = "od:dynamic_outcomes:770%0Ax";
        var logs = new RecordingLoggerFactory();
        var manager = new DescriptionManager(
            _markets, _voidReasons, En, strategy, logs.CreateLogger("descriptions"));
        _api.RespondWith(request => MatchesVariant(request)
            ? new Reply(200, List(Player(variantXml, "Player Two")))
            : null);
        var view = manager.GetMarketDescriptionByIdAndVariant(768, variant);
        Assert.NotNull(view);
        Assert.Equal(variant, view!.Variant);

        if (string.Equals(scenario, "undescribed", StringComparison.Ordinal))
        {
            _api.RespondWith(request => MatchesVariant(request)
                ? new Reply(200, List("<market id=\"7\" name=\"Other\"><outcomes/></market>"))
                : null);
        }
        else if (string.Equals(scenario, "deadline", StringComparison.Ordinal))
        {
            _api.RespondWith(request => MatchesVariant(request)
                ? new Reply(200, string.Empty).NeverComes()
                : null);
        }
        else
        {
            _api.RespondWith(request => MatchesVariant(request) ? new Reply(500, "") : null);
        }

        manager.DeleteVariantMarketDescriptionFromCache(768, variant);

        Exception? thrown = await ReadAfterDeleteAsync(view, strategy, scenario, logs, variant);

        // the manager's own read, which logs under either strategy
        Assert.Null(manager.GetMarketDescriptionByIdAndVariant(768, variant));

        var requests = _api.Requests();
        Assert.NotEmpty(requests);
        Assert.All(requests, request =>
        {
            Assert.Contains(encodedVariant, request.RawTarget, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(request.RawTarget, c => char.IsControl(c));
        });

        var failure = thrown is not null
            ? Assert.IsType<ItemNotFoundException>(thrown)
            : logs.Lines.Select(line => line.Exception).OfType<ItemNotFoundException>().FirstOrDefault();
        Assert.NotNull(failure);
        Assert.Equal("768", failure!.Id);
        Assert.Contains(
            "description of the variant " + Quoted.Short(variant) + " of market 768",
            failure.Message,
            StringComparison.Ordinal);
        AssertCleanChain(failure);

        Assert.NotEmpty(logs.Lines);
        foreach (RecordedLine line in logs.Lines)
        {
            Assert.DoesNotContain(line.Text, c => char.IsControl(c));
            if (line.Exception is not null)
                AssertCleanChain(line.Exception);
        }

        static bool MatchesVariant(Oddin.OddsFeedSdk.TestFakes.RecordedRequest request) =>
            request.RawTarget.Contains("od:dynamic_outcomes:770%0Ax", StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AVariantInTheDescriptionTextIsQuotedAndCutWhileTheKeyStaysRaw(bool longVariant)
    {
        string variant = longVariant ? "od:dynamic_outcomes:" + new string('v', 150) : Dynamic;
        string path = "/v1/descriptions/en/markets/768/variants/" + variant;
        _api.Respond(path, 200, List(Player(variant, "Player Two")));
        var view = _throwing.GetMarketDescriptionByIdAndVariant(768, variant);
        Assert.NotNull(view);
        Assert.Equal(variant, view!.Variant);
        Assert.Equal("market description 768 " + variant + " in [en]", view.ToString());

        _api.Respond(path, 200, List("<market id=\"7\" name=\"Other\"><outcomes/></market>"));
        _throwing.DeleteVariantMarketDescriptionFromCache(768, variant);
        var failure = Assert.Throws<ItemNotFoundException>(() => { _ = view.GetName(En); });

        Assert.StartsWith(
            "description of the variant " + Quoted.Short(variant) + " of market 768 could not be loaded: ",
            failure.Message,
            StringComparison.Ordinal);
        Assert.Contains("does not describe market 768", failure.Message, StringComparison.Ordinal);
        if (longVariant)
            Assert.DoesNotContain(variant, failure.Message, StringComparison.Ordinal);
    }

    private async Task<Exception?> ReadAfterDeleteAsync(
        IMarketDescription view,
        ExceptionHandlingStrategy strategy,
        string scenario,
        RecordingLoggerFactory logs,
        string variant)
    {
        if (string.Equals(scenario, "500", StringComparison.Ordinal))
        {
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                return await Assert.ThrowsAsync<ItemNotFoundException>(
                    () => RunWithRetriesAsync(() => view.GetName(En), "the read"));
            }

            Assert.Null(await RunWithRetriesAsync(() => view.GetName(En), "the read"));
            return null;
        }

        if (string.Equals(scenario, "backoff", StringComparison.Ordinal))
        {
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                await Assert.ThrowsAsync<ItemNotFoundException>(
                    () => RunWithRetriesAsync(() => view.GetName(En), "the first read"));
                Exception second = Assert.Throws<ItemNotFoundException>(() => { _ = view.GetName(En); });
                AssertChainHas(second, "not fetched again before", Quoted.Short(variant));
                return second;
            }

            Assert.Null(await RunWithRetriesAsync(() => view.GetName(En), "the first read"));
            int loggedBefore = logs.Lines.Count;
            Assert.Null(view.GetName(En));
            ItemNotFoundException? logged = LoggedFailure(logs, loggedBefore);
            Assert.NotNull(logged);
            AssertChainHas(logged!, "not fetched again before", Quoted.Short(variant));
            return null;
        }

        if (string.Equals(scenario, "deadline", StringComparison.Ordinal))
        {
            (Exception? thrown, ItemNotFoundException? logged) =
                await ReadAtDeadlineAsync(view, strategy, logs, variant);
            Exception? read = thrown ?? logged;
            Assert.NotNull(read);
            AssertChainHas(read!, "not loaded within", Quoted.Short(variant));
            return thrown;
        }

        if (strategy == ExceptionHandlingStrategy.THROW)
            return Assert.Throws<ItemNotFoundException>(() => { _ = view.GetName(En); });
        Assert.Null(view.GetName(En));
        return null;
    }

    private async Task<(Exception? Thrown, ItemNotFoundException? Logged)> ReadAtDeadlineAsync(
        IMarketDescription view,
        ExceptionHandlingStrategy strategy,
        RecordingLoggerFactory logs,
        string variant)
    {
        string path = "/v1/descriptions/en/markets/768/variants/" + variant;
        int requests = Requests("GET", path);
        int loggedBefore = logs.Lines.Count;
        Task<string?> read = Task.Run(() => view.GetName(En));
        await _api.AwaitRequestsAsync("GET", path, requests + 1).OrHang("the variant request");
        _time.Advance(Timeout - TimeSpan.FromTicks(1));
        Assert.False(read.IsCompleted);
        _time.Advance(TimeSpan.FromTicks(1));
        if (strategy == ExceptionHandlingStrategy.THROW)
            return (await Assert.ThrowsAsync<ItemNotFoundException>(() => read.OrHang("the read")), null);
        Assert.Null(await read.OrHang("the read"));
        return (null, LoggedFailure(logs, loggedBefore));
    }

    private static ItemNotFoundException? LoggedFailure(RecordingLoggerFactory logs, int from) =>
        logs.Lines.Skip(from).Select(line => line.Exception).OfType<ItemNotFoundException>().FirstOrDefault();

    private static void AssertCleanChain(Exception exception)
    {
        foreach (Exception next in Chain(exception))
            Assert.DoesNotContain(next.Message, c => char.IsControl(c));
    }

    private static void AssertChainHas(Exception exception, string first, string second)
    {
        foreach (Exception each in Chain(exception))
        {
            if (each.Message.Contains(first, StringComparison.Ordinal)
                && each.Message.Contains(second, StringComparison.Ordinal))
                return;
        }

        Assert.Fail("no exception in the chain has \"" + first + "\" and \"" + second + "\"");
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<Exception>();
        queue.Enqueue(exception);
        while (queue.Count > 0)
        {
            Exception next = queue.Dequeue();
            if (!seen.Add(next))
                continue;
            yield return next;
            if (next.InnerException is { } inner)
                queue.Enqueue(inner);
            if (next is AggregateException aggregate)
            {
                foreach (Exception each in aggregate.InnerExceptions)
                    queue.Enqueue(each);
            }
        }
    }

    private int Requests(string method, string path) =>
        _api.Requests().Count(request =>
            string.Equals(request.Method, method, StringComparison.Ordinal)
            && string.Equals(request.Path, path, StringComparison.Ordinal));

    private async Task<T> RunWithRetriesAsync<T>(Func<T> call, string what)
    {
        var before = _timers.Count;
        var running = Task.Run(call);
        for (var index = before + 1; index <= before + 2; index++)
        {
            var timer = _timers.WaitForTimerAsync(index);
            await WaitFor(timer, running, what);
            _time.Advance(await timer.OrHang(what));
        }

        return await running.OrHang(what);
    }

    /// <summary>
    /// Waits for <paramref name="signal"/> while <paramref name="call"/> runs; a call that ends first
    /// fails the test with its failure rather than waiting for a signal that cannot come.
    /// </summary>
    private static async Task WaitFor(Task signal, Task call, string what)
    {
        var first = await Task.WhenAny(signal, call).OrHang(what);
        if (first == call)
        {
            await call;
            Assert.Fail("the call ended before " + what);
        }

        await signal.OrHang(what);
    }

#pragma warning disable CS0618 // The deprecated getter on purpose.
    private static void AssertDeprecatedRefIds(IMarketDescription market)
    {
        // 0, as 0.0.x read the absent attribute
        Assert.Equal(0, market.RefId);
        foreach (var outcome in market.Outcomes)
            Assert.Null(outcome.RefId);
    }
#pragma warning restore CS0618

    private static string Winner(string name, string first, string second) =>
        "<market id=\"1\" name=\"" + name + "\" groups=\"all|regular_play\"><outcomes>"
        + "<outcome id=\"1\" name=\"" + first + "\" description=\"the first\"/>"
        + "<outcome id=\"2\" name=\"" + second + "\"/></outcomes>"
        + "<specifiers><specifier name=\"variant\" type=\"variable_text\"/></specifiers></market>";

    private static string GermanWinner() =>
        "<market id=\"2\" name=\"Sieger\" groups=\"alle|regulaer\"><outcomes>"
        + "<outcome id=\"1\" name=\"Mannschaft Eins\"/></outcomes></market>";

    private static string Player(string variant, string player) =>
        "<market id=\"768\" name=\"Player to Score\" variant=\"" + variant + "\""
        + " includes_outcomes_of_type=\"od:player\" outcome_type=\"player\">"
        + "<outcomes><outcome id=\"od:player:2\" name=\"" + player + "\"/></outcomes></market>";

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

        internal int Count
        {
            get
            {
                lock (_lock)
                    return _dueTimes.Count;
            }
        }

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
