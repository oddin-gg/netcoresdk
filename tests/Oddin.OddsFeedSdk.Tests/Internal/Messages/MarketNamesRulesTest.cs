using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Messages;

/// <summary>The rules of the names of a market and its outcomes that the mutation check needs to see.</summary>
public class MarketNamesRulesTest
{
    private const string ListEn = "/v1/descriptions/en/markets";
    private const string VariantEn = "/v1/descriptions/en/markets/768/variants/od:dynamic_outcomes:770";
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");

    [Fact]
    public async Task TheFirstDescriptionStoredWinsForTwoConcurrentReaders()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            ListEn,
            new Reply(200, Markets("<market id=\"1\" name=\"Winner\" groups=\"all\"/>")).After(release.Task),
            new Reply(200, Markets("<market id=\"1\" name=\"Match Winner\" groups=\"all\"/>")));
        var market = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"/>")).Markets!.Single();
        try
        {
            var first = GetNameAsync(market, En, TestContext.Current.CancellationToken);
            await world.Api.AwaitRequestAsync("GET", ListEn).OrHang("the first catalog request");
            world.Catalog.Clear();
            var second = GetNameAsync(market, En, TestContext.Current.CancellationToken);
            Assert.Equal("Match Winner", await second.OrHang("the second reader"));
            Assert.False(first.IsCompleted);
            release.TrySetResult();
            Assert.Equal("Match Winner", await first.OrHang("the first reader"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ANullDescriptionIsKept()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.CATCH);
        var market = world.OddsChange(OddsChangeXml("<market id=\"999\" status=\"1\"/>")).Markets!.Single();
        Assert.Null(market.GetName(En));
        var requests = world.Api.Requests().Count;
        world.Catalog.Clear();
        Assert.Null(market.GetName(En));
        Assert.Equal(requests, world.Api.Requests().Count);
    }

    [Fact]
    public async Task EachSpecifierValueIsWorkedOutOncePerCall()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="2" name="{team} and {team}" groups="all"/>
            <market id="3" name="{player} and {player}" groups="all|player_props"/>
            """));
        var markets = world.OddsChange(OddsChangeXml("""
            <market id="2" specifiers="team=away" status="1"/>
            <market id="3" specifiers="player=od:player:9001" status="1"/>
            """)).Markets!.ToList();
        Assert.Equal("Team Beta and Team Beta", markets[0].GetName(En));
        var match = world.LastMatch!;
        Assert.Single(match.AwayCalls);
        Assert.Single(match.Away.Calls);
        Assert.Equal("Player One and Player One", markets[1].GetName(En));
        Assert.Single(world.Profiles.Calls, call => call.Kind == "player");
    }

    [Fact]
    public async Task AnUnknownSpecifierStaysAsItIs()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="2" name="{known} {unknown} {known}" groups="all"/>
            """));
        var market = world.OddsChange(OddsChangeXml(
            "<market id=\"2\" specifiers=\"known=value\" status=\"1\"/>")).Markets!.Single();
        Assert.Equal("value {unknown} value", market.GetName(En));
    }

    [Fact]
    public async Task AnOutcomeWithoutAnIdHasNoNameAndReadsNoProfile()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="one"/></outcomes></market>
            """));
        var outcome = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"><outcome odds=\"2\"/></market>"))
            .Markets!.Single().OutcomeOdds!.Single();
        Assert.Null(outcome.Id);
        Assert.Null(outcome.GetName(En));
        Assert.Empty(world.Profiles.Calls);
    }

    [Fact]
    public async Task HomeAndAwayAreTheCompetitorsInSpecifiersAndAsOutcomeNames()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/></outcomes></market>
            <market id="2" name="{team} vs {other}" groups="all"/>
            """));
        world.Profiles.Competitor("od:competitor:47214", "Team Alpha");
        world.Profiles.Competitor("od:competitor:47215", "Team Beta");
        var markets = world.OddsChange(OddsChangeXml("""
            <market id="1" status="1"><outcome id="1" odds="2"/><outcome id="2" odds="2"/></market>
            <market id="2" specifiers="team=home|other=away" status="1"/>
            """)).Markets!.ToList();
        Assert.Equal(
            ["Team Alpha", "Team Beta"],
            markets[0].OutcomeOdds!.Select(outcome => outcome.GetName(En)));
        Assert.Equal("Team Alpha vs Team Beta", markets[1].GetName(En));
    }

    [Fact]
    public async Task ACompetitorSpecifierWithoutACompetitorKeepsHomeAndAway()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="2" name="{team} vs {other}" groups="all"/>
            """));
        var xml = OddsChangeXml(
                "<market id=\"2\" specifiers=\"team=home|other=away\" status=\"1\"/>")
            .Replace("od:match:198314", "od:tournament:1042", StringComparison.Ordinal);
        var market = world.OddsChange(xml, "hi.-.live.odds_change.5.od:tournament.1042.-").Markets!.Single();
        Assert.Equal("home vs away", market.GetName(En));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task APlayerPropsMarketPassesOnlyDisposedAndCancellation(ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="3" name="{player} to score" groups="all|player_props"/>
            """));
        var market = world.OddsChange(OddsChangeXml(
            "<market id=\"3\" specifiers=\"player=od:player:9001\" status=\"1\"/>")).Markets!.Single();

        var disposed = new ObjectDisposedException("player");
        world.Profiles.PlayerThrows("od:player:9001", disposed);
        Assert.Same(disposed, Assert.Throws<ObjectDisposedException>(() => market.GetName(En)));

        var cancelled = new OperationCanceledException("cancelled");
        world.Profiles.PlayerThrows("od:player:9001", cancelled);
        Assert.Same(cancelled, Assert.Throws<OperationCanceledException>(() => market.GetName(En)));

        world.Profiles.PlayerThrows("od:player:9001", new CommunicationException("down", null, null));
        Assert.Equal("od:player:9001 to score", market.GetName(En));

        world.Profiles.PlayerThrows("od:player:9001", new InvalidOperationException("boom"));
        Assert.Equal("od:player:9001 to score", market.GetName(En));
    }

    [Fact]
    public async Task AnOutcomeOfAPlayerMarketIsThePlayerAndOfACompetitorMarketTheCompetitor()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="5" name="Player" outcome_type="player"/>
            <market id="6" name="Competitor" outcome_type="competitor"/>
            """));
        world.Profiles.Player("od:player:9001", "Player One");
        world.Profiles.Competitor("od:competitor:99999", "Other Team");
        var markets = world.OddsChange(OddsChangeXml("""
            <market id="5" status="1"><outcome id="od:player:9001" odds="2"/></market>
            <market id="6" status="1"><outcome id="od:competitor:99999" odds="2"/></market>
            """)).Markets!.ToList();
        Assert.Equal("Player One", markets[0].OutcomeOdds!.Single().GetName(En));
        Assert.Equal("Other Team", markets[1].OutcomeOdds!.Single().GetName(En));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AnOutcomeIdThatIsNotAUrnFailsInsideTheRead(ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="5" name="Player" outcome_type="player"/>
            """));
        var outcome = world.OddsChange(OddsChangeXml(
            "<market id=\"5\" status=\"1\"><outcome id=\"not-a-urn\" odds=\"2\"/></market>"))
            .Markets!.Single().OutcomeOdds!.Single();
        if (strategy == ExceptionHandlingStrategy.THROW)
            Assert.Throws<ArgumentException>(() => outcome.GetName(En));
        else
            Assert.Null(outcome.GetName(En));
    }

    [Fact]
    public async Task TheTokenReachesTheProfilesAndTheMatch()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="{team} to win" groups="all"><outcomes><outcome id="1" name="home"/></outcomes></market>
            <market id="3" name="{player} to score" groups="all|player_props"/>
            """));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var token = cancellation.Token;
        var markets = world.OddsChange(OddsChangeXml("""
            <market id="1" specifiers="team=away" status="1"><outcome id="1" odds="2"/></market>
            <market id="3" specifiers="player=od:player:9001" status="1"/>
            """)).Markets!.ToList();
        var match = world.LastMatch!;

        Assert.Equal("Team Beta to win", await GetNameAsync(markets[0], En, token).OrHang("the market name"));
        Assert.Equal(token, Assert.Single(match.AwayCalls));
        Assert.Equal(token, Assert.Single(match.Away.Calls).Token);

        Assert.Equal(
            "Team Alpha",
            await GetNameAsync(markets[0].OutcomeOdds!.Single(), En, token).OrHang("the outcome name"));
        Assert.Equal(token, Assert.Single(match.HomeCalls));

        Assert.Equal("Player One to score", await GetNameAsync(markets[1], En, token).OrHang("the player name"));
        var playerCall = Assert.Single(world.Profiles.Calls, call => call.Kind == "player");
        Assert.Equal(token, playerCall.Token);
    }

    [Fact]
    public async Task TheTokenReachesTheCatalog()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            ListEn,
            new Reply(200, Markets("<market id=\"1\" name=\"Winner\" groups=\"all\"/>")).After(release.Task));
        var market = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"/>")).Markets!.Single();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var token = cancellation.Token;
        try
        {
            var call = GetNameAsync(market, En, token);
            await world.Api.AwaitRequestAsync("GET", ListEn).OrHang("the catalog request");
            await cancellation.CancelAsync();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => call.OrHang("the cancelled name"));
            Assert.Equal(token, failure.CancellationToken);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AVariantIsReadFromTheVariantEndpoint()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(VariantEn, 200, Markets("""
            <market id="768" name="Player to Score" variant="od:dynamic_outcomes:770" outcome_type="player"><outcomes><outcome id="od:player:1" name="Listed Player"/></outcomes></market>
            """));
        var market = world.OddsChange(OddsChangeXml("""
            <market id="768" specifiers="variant=od:dynamic_outcomes:770" status="1">
            <outcome id="od:player:1" odds="2"/><outcome id="od:player:9001" odds="3"/></market>
            """)).Markets!.Single();
        Assert.Equal("Player to Score", market.GetName(En));
        Assert.Equal(
            ["Listed Player", "Player One"],
            market.OutcomeOdds!.Select(outcome => outcome.GetName(En)));
    }

    private static Task<string?> GetNameAsync(
        IMarket market,
        CultureInfo culture,
        CancellationToken cancellation = default) =>
        Assert.IsAssignableFrom<IAsyncMarket>(market).GetNameAsync(culture, cancellation);

    private static Task<string?> GetNameAsync(
        IOutcome outcome,
        CultureInfo culture,
        CancellationToken cancellation = default) =>
        Assert.IsAssignableFrom<IAsyncOutcome>(outcome).GetNameAsync(culture, cancellation);

    private static string Markets(string markets) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><market_descriptions response_code=\"OK\">"
        + markets + "</market_descriptions>";

    private static string OddsChangeXml(string markets) =>
        "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds>"
        + markets + "</odds></odds_change>";
}
