using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Messages;

/// <summary>
/// The names of a message's markets and outcomes: the rules of the Java SDK's MessageFactoryTest and
/// the catalog, profiles and match they are read from.
/// </summary>
public class MarketNamesTest
{
    private const string ListEn = "/v1/descriptions/en/markets";
    private const string ListDe = "/v1/descriptions/de/markets";
    private const string VariantEn = "/v1/descriptions/en/markets/768/variants/od:dynamic_outcomes:770";
    private const string OddsChangeFixture = "feed/odds_change/odds_change_markets_only.xml";
    private static readonly string?[] HomeAndDraw = [null, "draw"];

    [Fact]
    public async Task AMarketsNameIsItsDescriptionsWithItsSpecifiersFilledIn()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/><outcome id="3" name="draw"/></outcomes></market>
            <market id="2" name="{team} to win map {mapnr}" groups="all"/>
            <market id="3" name="{player} to score" groups="all|player_props"/>
            <market id="4" name="{player} to score" groups="all"/>
            """));
        world.Profiles.Competitor("od:competitor:47215", "Team Beta");
        var change = world.OddsChange(OddsChangeXml("""
            <market id="1" status="1"><outcome id="1" odds="2"/><outcome id="2" odds="2"/><outcome id="3" odds="2"/></market>
            <market id="2" specifiers="team=away|mapnr=2" status="1"/>
            <market id="3" specifiers="player=od:player:9001" status="1"/>
            <market id="4" specifiers="player=od:player:9001" status="1"/>
            <market id="2" specifiers="team=nobody|mapnr=1" status="1"/>
            """));
        var markets = change.Markets!.ToList();
        Assert.Equal(
            [
                "Winner",
                "Team Beta to win map 2",
                "Player One to score",
                "od:player:9001 to score",
                "nobody to win map 1",
            ],
            markets.Select(market => market.GetName(MarketNamesWorld.En)));
        Assert.Equal(
            ["Team Alpha", "Team Beta", "draw"],
            markets[0].OutcomeOdds!.Select(outcome => outcome.GetName(MarketNamesWorld.En)));
        Assert.Equal("Winner", markets[0].GetName(MarketNamesWorld.En));
    }

    [Fact]
    public async Task ASpecifiersValueIsNotFilledInAgain()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="2" name="{team} to win map {mapnr}, {team} again, {unknown} as it is" groups="all"/>
            <market id="7" name="{a}" groups="all"/>
            """));
        // each link names the next twice: filled in again, link after link, the name would double at each
        var chain = new StringBuilder("team={s0}{s0}");
        for (var i = 0; i < 40; i++)
            chain.Append("|s").Append(i).Append("={s").Append(i + 1).Append("}{s").Append(i + 1).Append('}');
        var change = world.OddsChange(OddsChangeXml(
            $"<market id=\"2\" specifiers=\"{chain}|mapnr=2\" status=\"1\"/>"));
        Assert.Equal(
            "{s0}{s0} to win map 2, {s0}{s0} again, {unknown} as it is",
            change.Markets!.Single().GetName(MarketNamesWorld.En));
        // the keys sort in the order of expansion: filling in one key after another would expand them all
        var sorted = world.OddsChange(OddsChangeXml(
            "<market id=\"7\" specifiers=\"a={b}{b}|b={c}{c}|c=final\" status=\"1\"/>"));
        Assert.Equal("{b}{b}", sorted.Markets!.Single().GetName(MarketNamesWorld.En));
    }

    /// <summary>What a replacement reads as a group or an escape is text in a name, as 0.0.x's plain replace kept it.</summary>
    [Fact]
    public async Task AFilledInValueIsTakenAsItIsDollarsAndBackslashesIncluded()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        const string odd = "$1 ${x} \\";
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="2" name="{team} to win map {mapnr}" groups="all"/>
            <market id="3" name="{player} to score" groups="all|player_props"/>
            """));
        world.Profiles.Competitor("od:competitor:47215", "Team " + odd);
        world.Profiles.Player("od:player:9002", "Player " + odd);
        var change = world.OddsChange(OddsChangeXml(
            $"<market id=\"2\" specifiers=\"team=away|mapnr={odd}\" status=\"1\"/>"
            + $"<market id=\"2\" specifiers=\"team={odd}|mapnr=1\" status=\"1\"/>"
            + "<market id=\"3\" specifiers=\"player=od:player:9002\" status=\"1\"/>"));
        Assert.Equal(
            [
                "Team $1 ${x} \\ to win map $1 ${x} \\",
                "$1 ${x} \\ to win map 1",
                "Player $1 ${x} \\ to score",
            ],
            change.Markets!.Select(market => market.GetName(MarketNamesWorld.En)));
    }

    /// <summary>0.0.x's player cache answered a failed load with no player, so the market kept the id.</summary>
    [Fact]
    public async Task APlayerPropsMarketNamesAPlayerThatCannotBeReadByItsIdUnderEitherStrategy()
    {
        foreach (var strategy in new[] { ExceptionHandlingStrategy.THROW, ExceptionHandlingStrategy.CATCH })
        {
            await using var world = await MarketNamesWorld.StartAsync(strategy);
            world.Api.Respond(ListEn, 200, Markets("""
                <market id="3" name="{player} to score" groups="all|player_props"/>
                """));
            world.Profiles.Competitor("od:competitor:47215", "Team Beta");
            // players no competitor profile lists: one the API fails, one it answers with no profile
            world.Profiles.PlayerThrows("od:player:9002", new CommunicationException("down", null, null));
            world.Profiles.Player("od:player:9003", null);
            world.Profiles.Player("od:player:9001", "Player One");
            var change = world.OddsChange(OddsChangeXml("""
                <market id="3" specifiers="player=od:player:9002" status="1"/>
                <market id="3" specifiers="player=od:player:9003" status="1"/>
                <market id="3" specifiers="player=od:player:9001" status="1"/>
                """));
            Assert.Equal(
                ["od:player:9002 to score", "od:player:9003 to score", "Player One to score"],
                change.Markets!.Select(market => market.GetName(MarketNamesWorld.En)));
        }
    }

    [Fact]
    public async Task APlayerPropsSpecifierOfAnotherUrnTypeStaysAndAsksNoProfile()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="3" name="{player} to score" groups="all|player_props"/>
            """));
        world.Profiles.Competitor("od:competitor:47214", "Team Alpha");
        var market = world.OddsChange(OddsChangeXml(
            "<market id=\"3\" specifiers=\"player=od:competitor:47214\" status=\"1\"/>")).Markets!.Single();
        Assert.Equal("od:competitor:47214 to score", market.GetName(MarketNamesWorld.En));
        Assert.Empty(world.Profiles.Calls);
    }

    [Fact]
    public async Task APlayerIdWithAControlCharacterIsQuotedInTheLogWhenItsReadFails()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="3" name="{player} to score" groups="all|player_props"/>
            """));
        const string playerId = "od\n:player:9001";
        world.Profiles.PlayerThrows(playerId, new CommunicationException("down", null, null));
        var market = world.OddsChange(OddsChangeXml(
            "<market id=\"3\" specifiers=\"player=od&#10;:player:9001\" status=\"1\"/>")).Markets!.Single();
        Assert.Equal(playerId + " to score", market.GetName(MarketNamesWorld.En));
        var line = Assert.Single(world.Logs);
        Assert.DoesNotContain(line.Text, c => char.IsControl(c));
        Assert.Contains("od?:player:9001", line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongPlayerIdWhoseReadFailsIsCutInTheLogAndKeptWholeInTheName()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="3" name="{player} to score" groups="all|player_props"/>
            """));
        var playerId = new string('p', 150) + ":player:9001";
        world.Profiles.PlayerThrows(playerId, new CommunicationException("down", null, null));
        var market = world.OddsChange(OddsChangeXml(
            "<market id=\"3\" specifiers=\"player=" + playerId + "\" status=\"1\"/>")).Markets!.Single();
        Assert.Equal(playerId + " to score", market.GetName(MarketNamesWorld.En));
        var line = Assert.Single(world.Logs);
        Assert.Contains(Quoted.Short(playerId), line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(playerId, line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(line.Text, c => char.IsControl(c));
    }

    [Fact]
    public async Task AnOutcomeTheDescriptionDoesNotListIsThePlayerOrCompetitorOfAMarketOfThem()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(VariantEn, 200, Markets("""
            <market id="768" name="Player to Score" variant="od:dynamic_outcomes:770" includes_outcomes_of_type="od:player" outcome_type="player"><outcomes><outcome id="od:player:1" name="Listed Player"/></outcomes></market>
            """));
        var change = world.OddsChange(OddsChangeXml("""
            <market id="768" specifiers="variant=od:dynamic_outcomes:770" status="1">
            <outcome id="od:player:1" odds="2"/><outcome id="od:player:9001" odds="3"/></market>
            """));
        Assert.Equal(
            ["Listed Player", "Player One"],
            change.Markets!.Single().OutcomeOdds!.Select(outcome => outcome.GetName(MarketNamesWorld.En)));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AnUnlistedOutcomeWhoseProfileFailsOrHasNoNameIsNotFoundAsTheStrategySays(
        ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="5" name="Player" outcome_type="player"/>
            <market id="6" name="Competitor" outcome_type="competitor"/>
            """));
        var failure = new CommunicationException("down", null, null);
        world.Profiles.PlayerThrows("od:player:9002", failure);
        world.Profiles.Player("od:player:9003", null);
        world.Profiles.CompetitorThrows("od:competitor:99998", failure);
        world.Profiles.Competitor("od:competitor:99997", null);
        var markets = world.OddsChange(OddsChangeXml("""
            <market id="5" status="1"><outcome id="od:player:9002" odds="2"/><outcome id="od:player:9003" odds="2"/></market>
            <market id="6" status="1"><outcome id="od:competitor:99998" odds="2"/><outcome id="od:competitor:99997" odds="2"/></market>
            """)).Markets!.ToList();
        var outcomes = markets.SelectMany(market => market.OutcomeOdds!).ToList();
        Assert.Equal(4, outcomes.Count);
        foreach (var outcome in outcomes)
        {
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                var thrown = Assert.Throws<ItemNotFoundException>(() => outcome.GetName(MarketNamesWorld.En));
                if (outcome.Id is "od:player:9002" or "od:competitor:99998")
                    Assert.Same(failure, thrown.InnerException);
                else
                    Assert.Null(thrown.InnerException);
            }
            else
            {
                Assert.Null(outcome.GetName(MarketNamesWorld.En));
            }
        }
    }

    /// <summary>Go's #65 asked for it: the description of such a market lists none, as the API sends it.</summary>
    [Theory]
    [InlineData("<outcomes/>")]
    [InlineData("")]
    public async Task ADynamicOutcomeMarketOfPlayersThatListsNoOutcomesIsServedAndItsOutcomesAreNamedAsThePlayers(
        string outcomesBlock)
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var described = "<market id=\"768\" name=\"Player to Score\" variant=\"od:dynamic_outcomes:770\" "
            + "includes_outcomes_of_type=\"od:player\" outcome_type=\"player\">" + outcomesBlock + "</market>";
        world.Api.Respond(VariantEn, 200, Markets(described));
        var description = await world.Catalog
            .MarketAsync(
                768,
                "od:dynamic_outcomes:770",
                MarketNamesWorld.En,
                cancellation: TestContext.Current.CancellationToken)
            .AsTask()
            .OrHang("the description");
        Assert.NotNull(description);
        Assert.Empty(description.Outcomes);
        Assert.Equal("player", description.OutcomeType);
        var change = world.OddsChange(OddsChangeXml("""
            <market id="768" specifiers="variant=od:dynamic_outcomes:770" status="1">
            <outcome id="od:player:9001" odds="3"/></market>
            """));
        var market = change.Markets!.Single();
        Assert.Equal("Player to Score", market.GetName(MarketNamesWorld.En));
        Assert.Equal(
            ["Player One"],
            market.OutcomeOdds!.Select(outcome => outcome.GetName(MarketNamesWorld.En)));
    }

    [Fact]
    public async Task AMarketTheCatalogDoesNotHaveHasNoNameAsTheStrategySays()
    {
        await using (var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW))
        {
            var change = world.OddsChange(OddsChangeXml("<market id=\"999\" status=\"1\"><outcome id=\"1\"/></market>"));
            var market = change.Markets!.Single();
            var marketFailure = Assert.Throws<ItemNotFoundException>(() => market.GetName(MarketNamesWorld.En));
            Assert.Contains("market name", marketFailure.Message, StringComparison.Ordinal);
            Assert.Equal("999", marketFailure.Id);
            var outcomeFailure = Assert.Throws<ItemNotFoundException>(
                () => market.OutcomeOdds!.Single().GetName(MarketNamesWorld.En));
            Assert.Contains("outcome name", outcomeFailure.Message, StringComparison.Ordinal);
            Assert.Equal("1", outcomeFailure.Id);
        }

        await using (var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.CATCH))
        {
            var change = world.OddsChange(OddsChangeXml("<market id=\"999\" status=\"1\"><outcome id=\"1\"/></market>"));
            var market = change.Markets!.Single();
            Assert.Null(market.GetName(MarketNamesWorld.En));
            Assert.Null(market.OutcomeOdds!.Single().GetName(MarketNamesWorld.En));
        }

        await using (var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.CATCH))
        {
            var change = world.OddsChange(OddsChangeXml("<market id=\"999\" status=\"1\"><outcome id=\"1\"/></market>"));
            var market = change.Markets!.Single();
            world.Api.StartOutage(500);
            var name = GetNameAsync(market, MarketNamesWorld.En, TestContext.Current.CancellationToken);
            var firstPause = await world.TransportClock.WaitForTimerAsync(1).OrHang("the first pause");
            world.TransportClock.Advance(firstPause);
            var secondPause = await world.TransportClock.WaitForTimerAsync(2).OrHang("the second pause");
            world.TransportClock.Advance(secondPause);
            Assert.Null(await name.OrHang("the name during the outage"));
        }
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AnOutcomeIdOfAnUnknownMarketIsQuotedInTheMessageAndTheLog(
        ExceptionHandlingStrategy strategy)
    {
        var withLineFeed = "line\nfeed";
        var longId = new string('x', 5000);
        var xml = "<market id=\"999\" status=\"1\">"
            + "<outcome id=\"line&#10;feed\" odds=\"2\"/>"
            + "<outcome id=\"" + longId + "\" odds=\"2\"/>"
            + "</market>";

        await using (var world = await MarketNamesWorld.StartAsync(strategy))
        {
            world.Api.Respond(ListEn, 404, Fixtures.Read("rest/error/not_found.xml"));
            var outcomes = world.OddsChange(OddsChangeXml(xml)).Markets!.Single().OutcomeOdds!.ToList();
            Assert.Equal(2, outcomes.Count);
            foreach (var (outcome, raw) in outcomes.Zip([withLineFeed, longId]))
            {
                if (strategy == ExceptionHandlingStrategy.THROW)
                {
                    var failure = Assert.Throws<ItemNotFoundException>(() => outcome.GetName(MarketNamesWorld.En));
                    Assert.Equal(raw, failure.Id);
                    Assert.DoesNotContain('\n', failure.Message);
                    Assert.True(failure.Message.Length < 500, failure.Message);
                    Assert.Contains(Quoted.Short(raw), failure.Message, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Null(outcome.GetName(MarketNamesWorld.En));
                    var line = Assert.Single(
                        world.Logs,
                        recorded => recorded.Text.Contains(Quoted.Short(raw), StringComparison.Ordinal));
                    Assert.DoesNotContain('\n', line.Text);
                    Assert.True(line.Text.Length < 500, line.Text);
                    var failure = Assert.IsType<ItemNotFoundException>(line.Exception);
                    Assert.Equal(raw, failure.Id);
                }
            }
        }

        if (strategy == ExceptionHandlingStrategy.THROW)
        {
            await using var world = await MarketNamesWorld.StartAsync(strategy);
            world.Api.Respond(ListEn, 200, Markets("""
                <market id="1" name="Winner" groups="all"/>
                """));
            var outcomes = world.OddsChange(OddsChangeXml(xml)).Markets!.Single().OutcomeOdds!.ToList();
            foreach (var (outcome, raw) in outcomes.Zip([withLineFeed, longId]))
            {
                var failure = Assert.Throws<ItemNotFoundException>(() => outcome.GetName(MarketNamesWorld.En));
                Assert.Equal(raw, failure.Id);
                Assert.DoesNotContain('\n', failure.Message);
                Assert.True(failure.Message.Length < 500, failure.Message);
                Assert.Contains(Quoted.Short(raw), failure.Message, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AClosedClientThrowsObjectDisposedForANameItMustLoadAndStillGivesAHeldOne(
        ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="one"/></outcomes></market>
            """));
        var market = world.OddsChange(OddsChangeXml(
            "<market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\"/></market>")).Markets!.Single();
        var outcome = market.OutcomeOdds!.Single();
        Assert.Equal("Winner", market.GetName(MarketNamesWorld.En));
        world.Close();
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("Winner", market.GetName(MarketNamesWorld.En));
        Assert.Equal("Winner", await GetNameAsync(market, MarketNamesWorld.En, token).OrHang("the held market name"));
        Assert.Equal("one", outcome.GetName(MarketNamesWorld.En));
        Assert.Equal("one", await GetNameAsync(outcome, MarketNamesWorld.En, token).OrHang("the held outcome name"));
        Assert.Throws<ObjectDisposedException>(() => market.GetName(MarketNamesWorld.De));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => GetNameAsync(market, MarketNamesWorld.De, token).OrHang("the unheld market name"));
        Assert.Throws<ObjectDisposedException>(() => outcome.GetName(MarketNamesWorld.De));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => GetNameAsync(outcome, MarketNamesWorld.De, token).OrHang("the unheld outcome name"));
    }

    [Fact]
    public async Task ACatalogThatCannotBeFetchedIsANameNotFoundUnderThrow()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var change = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"/>"));
        var market = change.Markets!.Single();
        world.Api.StartOutage(500);
        var call = GetNameAsync(market, MarketNamesWorld.En, TestContext.Current.CancellationToken);
        var firstPause = await world.TransportClock.WaitForTimerAsync(1).OrHang("the first pause");
        world.TransportClock.Advance(firstPause);
        var secondPause = await world.TransportClock.WaitForTimerAsync(2).OrHang("the second pause");
        world.TransportClock.Advance(secondPause);
        var failure = await Assert.ThrowsAsync<ItemNotFoundException>(
            () => call.OrHang("the name during the outage"));
        Assert.Contains("market name", failure.Message, StringComparison.Ordinal);
        Assert.IsType<CommunicationException>(failure.InnerException);
    }

    [Fact]
    public async Task AMessagesNamesReadTheCatalogOncePerMarketAndLocale()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var change = world.OddsChange(Fixtures.Read(OddsChangeFixture));
        var winner = change.Markets!.First();
        Assert.Equal("Winner", winner.GetName(MarketNamesWorld.En));
        var requests = world.Api.Requests().Count;
        foreach (var outcome in winner.OutcomeOdds!)
            Assert.NotNull(outcome.GetName(MarketNamesWorld.En));
        Assert.Equal("Winner", winner.GetName(MarketNamesWorld.En));
        Assert.Equal(requests, world.Api.Requests().Count);
        Assert.Equal(1.5, winner.OutcomeOdds!.First().GetOdds(OddsDisplayType.Decimal));
    }

    [Fact]
    public async Task AMessagesNamesReadTheCatalogAsItWasWhenFirstAskedFor()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var change = world.OddsChange(Fixtures.Read(OddsChangeFixture));
        var winner = change.Markets!.First();
        Assert.Equal("Winner", winner.GetName(MarketNamesWorld.En));
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Match Winner" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/></outcomes></market>
            """));
        world.Catalog.Clear();
        Assert.Equal("Winner", winner.GetName(MarketNamesWorld.En));
        var later = world.OddsChange(Fixtures.Read(OddsChangeFixture));
        Assert.Equal("Match Winner", later.Markets!.First().GetName(MarketNamesWorld.En));
    }

    [Fact]
    public async Task TheOutcomesReadTheDescriptionTheMessageHolds()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="one"/><outcome id="2" name="two"/></outcomes></market>
            """));
        const string xml = "<market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\"/><outcome id=\"2\" odds=\"2\"/></market>";
        var first = world.OddsChange(OddsChangeXml(xml)).Markets!.Single();
        Assert.Equal("Winner", first.GetName(MarketNamesWorld.En));
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="new one"/><outcome id="2" name="new two"/></outcomes></market>
            """));
        world.Catalog.Clear();
        Assert.Equal(
            ["one", "two"],
            first.OutcomeOdds!.Select(outcome => outcome.GetName(MarketNamesWorld.En)));
        var second = world.OddsChange(OddsChangeXml(xml)).Markets!.Single();
        Assert.Equal(
            ["new one", "new two"],
            second.OutcomeOdds!.Select(outcome => outcome.GetName(MarketNamesWorld.En)));
    }

    [Fact]
    public async Task AnOutcomeAsTheFirstReaderHoldsTheDescriptionForTheMarketsNameAfterIt()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="one"/></outcomes></market>
            """));
        const string xml = "<market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\"/></market>";
        var first = world.OddsChange(OddsChangeXml(xml)).Markets!.Single();
        Assert.Equal("one", first.OutcomeOdds!.Single().GetName(MarketNamesWorld.En));
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Match Winner" groups="all"><outcomes><outcome id="1" name="new one"/></outcomes></market>
            """));
        world.Catalog.Clear();
        Assert.Equal("Winner", first.GetName(MarketNamesWorld.En));
        Assert.Equal("one", first.OutcomeOdds!.Single().GetName(MarketNamesWorld.En));
        var second = world.OddsChange(OddsChangeXml(xml)).Markets!.Single();
        Assert.Equal("Match Winner", second.GetName(MarketNamesWorld.En));
        Assert.Equal("new one", second.OutcomeOdds!.Single().GetName(MarketNamesWorld.En));
    }

    [Fact]
    public async Task AnOutcomeNamedHomeOfAnEventWithoutCompetitorsIsNullUnderThrowAsIn0x()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/><outcome id="3" name="draw"/></outcomes></market>
            """));
        var xml = OddsChangeXml(
                "<market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\"/><outcome id=\"3\" odds=\"2\"/></market>")
            .Replace("od:match:198314", "od:tournament:1042", StringComparison.Ordinal);
        var change = world.OddsChange(xml, "hi.-.live.odds_change.5.od:tournament.1042.-");
        Assert.Equal(
            HomeAndDraw,
            change.Markets!.First().OutcomeOdds!.Select(outcome => outcome.GetName(MarketNamesWorld.En)));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW, true)]
    [InlineData(ExceptionHandlingStrategy.THROW, false)]
    [InlineData(ExceptionHandlingStrategy.CATCH, true)]
    [InlineData(ExceptionHandlingStrategy.CATCH, false)]
    public async Task AMissingOrUnnamedCompetitorKeepsHomeAndAwayInTheMarketNameAndLeavesTheOutcomeUnnamed(
        ExceptionHandlingStrategy strategy,
        bool competitorMissing)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/></outcomes></market>
            <market id="2" name="{team} to win" groups="all"/>
            """));
        if (!competitorMissing)
        {
            world.Profiles.Competitor("od:competitor:47214", null);
            world.Profiles.Competitor("od:competitor:47215", null);
        }
        var markets = world.OddsChange(OddsChangeXml("""
            <market id="2" specifiers="team=home" status="1"/>
            <market id="2" specifiers="team=away" status="1"/>
            <market id="1" status="1"><outcome id="1" odds="2"/><outcome id="2" odds="2"/></market>
            """)).Markets!.ToList();
        if (competitorMissing)
            world.LastMatch!.NoCompetitors = true;
        Assert.Equal(
            ["home to win", "away to win"],
            markets.Take(2).Select(market => market.GetName(MarketNamesWorld.En)));
        Assert.Equal(
            [null, null],
            markets[2].OutcomeOdds!.Select(outcome => outcome.GetName(MarketNamesWorld.En)));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task ACompetitorNameThatFailsWrapsTheMarketNameAndLeavesTheOutcomeFailureAsItIs(
        ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/></outcomes></market>
            <market id="2" name="{team} to win" groups="all"/>
            """));
        var failure = new CommunicationException("down", null, null);
        world.Profiles.CompetitorThrows("od:competitor:47214", failure);
        world.Profiles.CompetitorThrows("od:competitor:47215", failure);
        var markets = world.OddsChange(OddsChangeXml("""
            <market id="2" specifiers="team=home" status="1"/>
            <market id="2" specifiers="team=away" status="1"/>
            <market id="1" status="1"><outcome id="1" odds="2"/><outcome id="2" odds="2"/></market>
            """)).Markets!.ToList();
        foreach (var market in markets.Take(2))
        {
            if (strategy == ExceptionHandlingStrategy.THROW)
            {
                var thrown = Assert.Throws<ItemNotFoundException>(() => market.GetName(MarketNamesWorld.En));
                Assert.Same(failure, thrown.InnerException);
            }
            else
            {
                Assert.Null(market.GetName(MarketNamesWorld.En));
            }
        }

        var token = TestContext.Current.CancellationToken;
        foreach (var outcome in markets[2].OutcomeOdds!)
        {
            Assert.Same(failure, Assert.Throws<CommunicationException>(() => outcome.GetName(MarketNamesWorld.En)));
            Assert.Same(
                failure,
                await Assert.ThrowsAsync<CommunicationException>(
                    () => GetNameAsync(outcome, MarketNamesWorld.En, token).OrHang("the outcome name")));
        }
    }

    [Fact]
    public async Task TwoFirstReadersHeldAtTheCatalogRequestWithAListThatChangesBetweenThemGetTheSameDescription()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            ListEn,
            new Reply(200, Markets("<market id=\"1\" name=\"Winner\" groups=\"all\"/>")).After(release.Task),
            new Reply(200, Markets("<market id=\"1\" name=\"Match Winner\" groups=\"all\"/>")));
        var change = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"/>"));
        var market = change.Markets!.Single();
        try
        {
            var first = GetNameAsync(market, MarketNamesWorld.En, TestContext.Current.CancellationToken);
            await world.Api.AwaitRequestAsync("GET", ListEn).OrHang("the first catalog request");
            world.Catalog.Clear();
            var second = GetNameAsync(market, MarketNamesWorld.En, TestContext.Current.CancellationToken);
            var secondName = await second.OrHang("the second reader");
            Assert.Equal("Match Winner", secondName);
            Assert.False(first.IsCompleted);
            release.TrySetResult();
            var firstName = await first.OrHang("the first reader");
            Assert.Equal(secondName, firstName);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AFailedFirstReadIsNotKept(ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(
            ListEn,
            new Reply(404, Fixtures.Read("rest/error/not_found.xml")),
            new Reply(200, Markets("<market id=\"1\" name=\"Winner\" groups=\"all\"/>")));
        var change = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"/>"));
        var market = change.Markets!.Single();
        if (strategy == ExceptionHandlingStrategy.THROW)
            Assert.Throws<ItemNotFoundException>(() => market.GetName(MarketNamesWorld.En));
        else
            Assert.Null(market.GetName(MarketNamesWorld.En));
        world.Time.Advance(Catalog<MarketKey, LocalizedMarket>.FirstBackoff + TimeSpan.FromMilliseconds(1));
        Assert.Equal("Winner", market.GetName(MarketNamesWorld.En));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task ACancelledFirstReadIsNotKept(ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("<market id=\"1\" name=\"Winner\" groups=\"all\"/>"));
        var change = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"/>"));
        var market = change.Markets!.Single();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => GetNameAsync(market, MarketNamesWorld.En, cancellation.Token).OrHang("the cancelled read"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(
            "Winner",
            await GetNameAsync(market, MarketNamesWorld.En, TestContext.Current.CancellationToken)
                .OrHang("the next read"));
    }

    [Fact]
    public async Task AnotherCultureIsReadOnItsOwnWhileTheFirstOneStillWaits()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            ListEn,
            new Reply(200, Markets("<market id=\"1\" name=\"Winner\" groups=\"all\"/>")).After(release.Task));
        world.Api.Respond(ListDe, 200, Markets("<market id=\"1\" name=\"Sieger\" groups=\"all\"/>"));
        var change = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"/>"));
        var market = change.Markets!.Single();
        try
        {
            var english = GetNameAsync(market, MarketNamesWorld.En, TestContext.Current.CancellationToken);
            await world.Api.AwaitRequestAsync("GET", ListEn).OrHang("the English catalog request");
            var german = await GetNameAsync(market, MarketNamesWorld.De, TestContext.Current.CancellationToken)
                .OrHang("the German name");
            Assert.Equal("Sieger", german);
            Assert.False(english.IsCompleted);
            release.TrySetResult();
            Assert.Equal("Winner", await english.OrHang("the English name"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task APlayerPropsMarketPassesObjectDisposedAndCancellationAndKeepsTheIdForAnythingElse(
        ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="3" name="{player} to score" groups="all|player_props"/>
            """));
        var change = world.OddsChange(OddsChangeXml(
            "<market id=\"3\" specifiers=\"player=od:player:9001\" status=\"1\"/>"));
        var market = change.Markets!.Single();
        var token = TestContext.Current.CancellationToken;

        var disposed = new ObjectDisposedException("player");
        world.Profiles.PlayerThrows("od:player:9001", disposed);
        Assert.Same(disposed, Assert.Throws<ObjectDisposedException>(() => market.GetName(MarketNamesWorld.En)));
        Assert.Same(
            disposed,
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => GetNameAsync(market, MarketNamesWorld.En, token).OrHang("the disposed player name")));

        var cancelled = new OperationCanceledException("cancelled");
        world.Profiles.PlayerThrows("od:player:9001", cancelled);
        Assert.Same(cancelled, Assert.Throws<OperationCanceledException>(() => market.GetName(MarketNamesWorld.En)));
        Assert.Same(
            cancelled,
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => GetNameAsync(market, MarketNamesWorld.En, token).OrHang("the cancelled player name")));

        world.Profiles.PlayerThrows("od:player:9001", new CommunicationException("down", null, null));
        Assert.Equal("od:player:9001 to score", market.GetName(MarketNamesWorld.En));
        Assert.Equal(
            "od:player:9001 to score",
            await GetNameAsync(market, MarketNamesWorld.En, token).OrHang("the failed player name"));

        world.Profiles.PlayerThrows("od:player:9001", new InvalidOperationException("boom"));
        Assert.Equal("od:player:9001 to score", market.GetName(MarketNamesWorld.En));
        Assert.Equal(
            "od:player:9001 to score",
            await GetNameAsync(market, MarketNamesWorld.En, token).OrHang("the other failed player name"));
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task ANullCultureThrowsFromTheCallUnderEitherStrategy(ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="one"/></outcomes></market>
            """));
        var change = world.OddsChange(OddsChangeXml(
            "<market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\"/></market>"));
        var market = change.Markets!.Single();
        var outcome = market.OutcomeOdds!.Single();
        Assert.Throws<ArgumentNullException>(() => market.GetName(null!));
        Assert.Throws<ArgumentNullException>(() => outcome.GetName(null!));
        Assert.Throws<ArgumentNullException>(() =>
        {
            _ = Assert.IsAssignableFrom<IAsyncMarket>(market)
                .GetNameAsync(null!, TestContext.Current.CancellationToken);
        });
        Assert.Throws<ArgumentNullException>(() =>
        {
            _ = Assert.IsAssignableFrom<IAsyncOutcome>(outcome)
                .GetNameAsync(null!, TestContext.Current.CancellationToken);
        });
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task AnOutcomeWithoutAnIdHasNoName(ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(
            ListEn,
            200,
            Markets(
                "<market id=\"1\" name=\"Winner\" groups=\"all\"><outcomes>"
                + "<outcome id=\"1\" name=\"one\"/></outcomes></market>"));
        var change = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"><outcome odds=\"2\"/></market>"));
        var outcome = change.Markets!.Single().OutcomeOdds!.Single();
        Assert.Null(outcome.Id);
        Assert.Null(outcome.GetName(MarketNamesWorld.En));
        Assert.Null(
            await GetNameAsync(outcome, MarketNamesWorld.En, TestContext.Current.CancellationToken)
                .OrHang("the async name"));
        Assert.Empty(world.Profiles.Calls);
    }

    [Fact]
    public async Task TheTokenOfGetNameAsyncReachesTheCatalog()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(
            ListEn,
            new Reply(200, Markets("<market id=\"1\" name=\"Winner\" groups=\"all\"/>")).After(release.Task));
        var change = world.OddsChange(OddsChangeXml("<market id=\"1\" status=\"1\"/>"));
        var market = change.Markets!.Single();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var token = cancellation.Token;
        try
        {
            var call = GetNameAsync(market, MarketNamesWorld.En, token);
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
    public async Task TheTokenOfGetNameAsyncReachesTheProfilesAndTheMatch()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="{team} to win" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/></outcomes></market>
            <market id="3" name="{player} to score" groups="all|player_props"/>
            <market id="5" name="Competitor to win" outcome_type="competitor"/>
            """));
        world.Profiles.Competitor("od:competitor:99999", "Other Team");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var token = cancellation.Token;
        var change = world.OddsChange(OddsChangeXml("""
            <market id="1" specifiers="team=away" status="1"><outcome id="1" odds="2"/></market>
            <market id="3" specifiers="player=od:player:9001" status="1"/>
            <market id="5" status="1"><outcome id="od:competitor:99999" odds="2"/></market>
            """));
        var markets = change.Markets!.ToList();
        var match = world.LastMatch;
        Assert.NotNull(match);

        Assert.Equal(
            "Team Beta to win",
            await GetNameAsync(markets[0], MarketNamesWorld.En, token).OrHang("the match specifier name"));
        Assert.Equal(token, Assert.Single(match.AwayCalls));
        var awayCall = Assert.Single(match.Away.Calls);
        Assert.Equal(MarketNamesWorld.En, awayCall.Culture);
        Assert.Equal(token, awayCall.Token);

        Assert.Equal(
            "Team Alpha",
            await GetNameAsync(markets[0].OutcomeOdds!.Single(), MarketNamesWorld.En, token)
                .OrHang("the home outcome name"));
        Assert.Equal(token, Assert.Single(match.HomeCalls));
        var homeCall = Assert.Single(match.Home.Calls);
        Assert.Equal(MarketNamesWorld.En, homeCall.Culture);
        Assert.Equal(token, homeCall.Token);

        Assert.Equal(
            "Player One to score",
            await GetNameAsync(markets[1], MarketNamesWorld.En, token).OrHang("the player name"));
        var playerCall = Assert.Single(
            world.Profiles.Calls,
            call => call.Kind == "player" && call.Id.ToString() == "od:player:9001");
        Assert.Equal(MarketNamesWorld.En, playerCall.Culture);
        Assert.Equal(token, playerCall.Token);

        Assert.Equal(
            "Other Team",
            await GetNameAsync(markets[2].OutcomeOdds!.Single(), MarketNamesWorld.En, token)
                .OrHang("the competitor outcome name"));
        var competitorCall = Assert.Single(
            world.Profiles.Calls,
            call => call.Kind == "competitor" && call.Id.ToString() == "od:competitor:99999");
        Assert.Equal(MarketNamesWorld.En, competitorCall.Culture);
        Assert.Equal(token, competitorCall.Token);
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task EachAsyncTwinGivesTheSameAsGetName(ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/><outcome id="3" name="draw"/></outcomes></market>
            <market id="3" name="{player} to score" groups="all|player_props"/>
            """));
        const string marketsXml = """
            <market id="1" status="1"><outcome id="1" odds="2"/><outcome id="2" odds="2"/><outcome id="3" odds="2"/></market>
            <market id="3" specifiers="player=od:player:9001" status="1"/>
            """;
        var token = TestContext.Current.CancellationToken;
        var sync = world.OddsChange(OddsChangeXml(marketsXml)).Markets!.ToList();
        var async = world.OddsChange(OddsChangeXml(marketsXml)).Markets!.ToList();
        Assert.Equal(sync.Count, async.Count);
        for (var i = 0; i < sync.Count; i++)
        {
            var syncMarket = sync[i];
            var asyncMarket = Assert.IsAssignableFrom<IAsyncMarket>(async[i]);
            Assert.Equal(
                syncMarket.GetName(MarketNamesWorld.En),
                await asyncMarket.GetNameAsync(MarketNamesWorld.En, token).OrHang("the async market name"));
            var syncOutcomes = (syncMarket.OutcomeOdds ?? []).ToList();
            var asyncOutcomes = (async[i].OutcomeOdds ?? []).ToList();
            Assert.Equal(syncOutcomes.Count, asyncOutcomes.Count);
            for (var j = 0; j < syncOutcomes.Count; j++)
            {
                var asyncOutcome = Assert.IsAssignableFrom<IAsyncOutcome>(asyncOutcomes[j]);
                Assert.Equal(
                    syncOutcomes[j].GetName(MarketNamesWorld.En),
                    await asyncOutcome.GetNameAsync(MarketNamesWorld.En, token).OrHang("the async outcome name"));
            }
        }

        var missingSync = world.OddsChange(OddsChangeXml("<market id=\"999\" status=\"1\"><outcome id=\"1\"/></market>"))
            .Markets!.Single();
        var missingAsync = Assert.IsAssignableFrom<IAsyncMarket>(
            world.OddsChange(OddsChangeXml("<market id=\"999\" status=\"1\"><outcome id=\"1\"/></market>"))
                .Markets!.Single());
        if (strategy == ExceptionHandlingStrategy.THROW)
        {
            Assert.Throws<ItemNotFoundException>(() => missingSync.GetName(MarketNamesWorld.En));
            await Assert.ThrowsAsync<ItemNotFoundException>(
                () => missingAsync.GetNameAsync(MarketNamesWorld.En, token).OrHang("the missing market name"));
        }
        else
        {
            Assert.Null(missingSync.GetName(MarketNamesWorld.En));
            Assert.Null(
                await missingAsync.GetNameAsync(MarketNamesWorld.En, token).OrHang("the missing market name"));
        }
    }

    [Theory]
    [InlineData(ExceptionHandlingStrategy.THROW)]
    [InlineData(ExceptionHandlingStrategy.CATCH)]
    public async Task GetNameEndsUnderASynchronizationContextThatRunsNothing(ExceptionHandlingStrategy strategy)
    {
        await using var world = await MarketNamesWorld.StartAsync(strategy);
        world.Api.Respond(ListEn, 200, Markets("""
            <market id="1" name="Winner" groups="all"><outcomes><outcome id="1" name="home"/><outcome id="2" name="away"/></outcomes></market>
            """));
        const string marketXml = "<market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\"/></market>";
        var market = world.OddsChange(OddsChangeXml(marketXml)).Markets!.Single();
        // of a message of its own, so that its name has the description to load as well
        var outcome = world.OddsChange(OddsChangeXml(marketXml)).Markets!.Single().OutcomeOdds!.Single();

        Assert.Equal("Winner", await OnOwnThread(() => market.GetName(MarketNamesWorld.En), "the market name"));
        world.Catalog.Clear();
        Assert.Equal("Team Alpha", await OnOwnThread(() => outcome.GetName(MarketNamesWorld.En), "the outcome name"));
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

    private static string Markets(string markets) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><market_descriptions response_code=\"OK\">"
        + markets + "</market_descriptions>";

    private static string OddsChangeXml(string markets) =>
        "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds>"
        + markets + "</odds></odds_change>";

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

/// <summary>A message makes the names of every market it carries, and most clients never read one.</summary>
public class MarketNamesAllocationTest
{
    private object? _sink;

    [Fact]
    public async Task AMarketsNamesMakeNoMapUntilANameIsRead()
    {
        await using var world = await MarketNamesWorld.StartAsync(ExceptionHandlingStrategy.THROW);
        var naming = world.Naming;
        var match = new FakeMatch(new URN("od:match:198314"), world.Profiles);
        var names = PerCall(500, 3, () => Volatile.Write(ref _sink, new MarketNames(naming, 1, Specifiers.Empty, match)));
        var map = PerCall(500, 3, () => Volatile.Write(ref _sink, new ConcurrentDictionary<string, string>()));
        Assert.True(
            names < map,
            $"bytes allocated by a market's names {names}, against a map's {map}");
    }

    private static long PerCall(int calls, int rounds, Action call)
    {
        for (var i = 0; i < calls; i++)
            call();
        long fewest = long.MaxValue;
        for (var round = 0; round < rounds; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < calls; i++)
                call();
            var after = GC.GetAllocatedBytesForCurrentThread();
            fewest = Math.Min(fewest, (after - before) / calls);
        }

        return fewest;
    }
}

internal sealed class MarketNamesWorld : IAsyncDisposable
{
    internal static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    internal static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeRestServer _api;
    private readonly RestTransport _transport;
    private readonly MarketDescriptions _catalog;
    private readonly FakeProfileNames _profiles = new();
    private readonly RecordingLoggerFactory _logs = new();
    private readonly MarketNaming _naming;
    private readonly MessageMapper _mapper;
    private readonly HarnessClock _time;
    private readonly TimerCountingClock _transportClock;
    private FakeMatch? _lastMatch;

    private MarketNamesWorld(
        FakeRestServer api,
        RestTransport transport,
        MarketDescriptions catalog,
        HarnessClock time,
        TimerCountingClock transportClock,
        ExceptionHandlingStrategy strategy)
    {
        _api = api;
        _transport = transport;
        _catalog = catalog;
        _time = time;
        _transportClock = transportClock;
        _naming = new MarketNaming(
            catalog,
            _profiles,
            new Strategy(strategy, _logs.CreateLogger("strategy")),
            _logs.CreateLogger("names"));
        _mapper = new MessageMapper(new WorldDependencies(this), new MapperClock(1));
    }

    internal static async Task<MarketNamesWorld> StartAsync(ExceptionHandlingStrategy strategy)
    {
        var time = new HarnessClock(split: false);
        var transportClock = new TimerCountingClock(Start);
        var clock = FeedClock.Following(time);
        var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost, Timeout);
        var transport = RestTestSupport.Transport(settings, transportClock);
        var client = new ApiClient(
            new ApiReader(transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        var catalog = new MarketDescriptions(client, Timeout, clock);
        return new MarketNamesWorld(api, transport, catalog, time, transportClock, strategy);
    }

    internal FakeRestServer Api => _api;

    internal MarketDescriptions Catalog => _catalog;

    internal FakeProfileNames Profiles => _profiles;

    internal IReadOnlyList<RecordedLine> Logs => _logs.Lines;

    internal MarketNaming Naming => _naming;

    internal HarnessClock Time => _time;

    internal TimerCountingClock TransportClock => _transportClock;

    internal FakeMatch? LastMatch => _lastMatch;

    internal IOddsChange<ISportEvent> OddsChange(string xml, string? route = null)
    {
        var bytes = Encoding.UTF8.GetBytes(xml);
        var decoded = (odds_change)FeedDecoder.Decode(bytes);
        var key = route ?? FeedMessages.RoutingKey(xml);
        return _mapper.MapOddsChange<ISportEvent>(decoded, Routes.Parse(key), bytes, new MessageTimes(1, 1, 1), []);
    }

    internal void Close() => _transport.Dispose();

    public async ValueTask DisposeAsync()
    {
        _transport.Dispose();
        await _api.DisposeAsync();
    }

    private FakeMatch NewMatch(URN id)
    {
        _lastMatch = new FakeMatch(id, _profiles);
        return _lastMatch;
    }

    private sealed class WorldDependencies(MarketNamesWorld world) : IMessageDependencies
    {
        public IProducer Producer(int id) => new FakeProducer(id);

        public ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures) =>
            id.Type == URN.TypeTournament ? new FakeTournament(id) : world.NewMatch(id);

        public IMarketNames Names(int marketId, IReadOnlyDictionary<string, string> specifiers, ISportEvent sportEvent) =>
            world.Naming.Of(marketId, specifiers, sportEvent);
    }
}

internal sealed class FakeProfileNames : IProfileNames
{
    private readonly Dictionary<string, Func<CultureInfo, CancellationToken, ValueTask<string?>>> _players =
        new(StringComparer.Ordinal)
        {
            ["od:player:9001"] = (_, _) => new ValueTask<string?>("Player One"),
        };

    private readonly Dictionary<string, Func<CultureInfo, CancellationToken, ValueTask<string?>>> _competitors =
        new(StringComparer.Ordinal)
        {
            ["od:competitor:47214"] = (_, _) => new ValueTask<string?>("Team Alpha"),
            ["od:competitor:47215"] = (_, _) => new ValueTask<string?>("Team Beta"),
        };

    internal ConcurrentQueue<(string Kind, URN Id, CultureInfo Culture, CancellationToken Token)> Calls { get; } = new();

    internal void Player(string id, string? name) =>
        _players[id] = (_, _) => new ValueTask<string?>(name);

    internal void PlayerThrows(string id, Exception failure) =>
        _players[id] = (_, _) => throw failure;

    internal void Competitor(string id, string? name) =>
        _competitors[id] = (_, _) => new ValueTask<string?>(name);

    internal void CompetitorThrows(string id, Exception failure) =>
        _competitors[id] = (_, _) => throw failure;

    public ValueTask<string?> PlayerAsync(URN id, CultureInfo culture, CancellationToken cancellation)
    {
        Calls.Enqueue(("player", id, culture, cancellation));
        return _players.TryGetValue(id.ToString(), out var handler)
            ? handler(culture, cancellation)
            : new ValueTask<string?>((string?)null);
    }

    public ValueTask<string?> CompetitorAsync(URN id, CultureInfo culture, CancellationToken cancellation)
    {
        Calls.Enqueue(("competitor", id, culture, cancellation));
        return _competitors.TryGetValue(id.ToString(), out var handler)
            ? handler(culture, cancellation)
            : new ValueTask<string?>((string?)null);
    }
}

internal sealed class FakeMatch : IMatch, IAsyncMatch
{
    private readonly FakeTeamCompetitor _home;
    private readonly FakeTeamCompetitor _away;

    internal FakeMatch(URN id, FakeProfileNames profiles)
    {
        Id = id;
        _home = new FakeTeamCompetitor(new URN("od:competitor:47214"), profiles, "home");
        _away = new FakeTeamCompetitor(new URN("od:competitor:47215"), profiles, "away");
    }

    internal FakeTeamCompetitor Home => _home;

    internal FakeTeamCompetitor Away => _away;

    internal bool NoCompetitors { get; set; }

    internal ConcurrentQueue<CancellationToken> HomeCalls { get; } = new();

    internal ConcurrentQueue<CancellationToken> AwayCalls { get; } = new();

    public URN Id { get; }

    [Obsolete("Do not use this field, it will be removed in future.")]
    public URN? RefId => null;

    public URN? SportId => null;

    public LiveOddsAvailability? LiveOddsAvailability => null;

    public IMatchStatus Status => null!;

    public IEnumerable<ITeamCompetitor> Competitors => [_home, _away];

    public ITeamCompetitor? HomeCompetitor => _home;

    public ITeamCompetitor? AwayCompetitor => _away;

    public ITournament? Tournament => null;

    public IFixture Fixture => null!;

    public SportFormat? SportFormat => null;

    public IDictionary<string, string>? ExtraInfo => null;

    public Task<string?> GetNameAsync(CultureInfo culture) => Task.FromResult<string?>(null);

    public Task<URN?> GetSportIdAsync() => Task.FromResult<URN?>(null);

    public Task<ISport?> GetSportAsync() => Task.FromResult<ISport?>(null);

    public Task<DateTime?> GetScheduledTimeAsync() => Task.FromResult<DateTime?>(null);

    public Task<DateTime?> GetScheduledEndTimeAsync() => Task.FromResult<DateTime?>(null);

    public Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<URN?> GetSportIdAsync(CancellationToken cancellationToken = default) => Task.FromResult<URN?>(null);

    public Task<ISport?> GetSportAsync(CancellationToken cancellationToken = default) => Task.FromResult<ISport?>(null);

    public Task<DateTime?> GetScheduledTimeAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<DateTime?>(null);

    public Task<DateTime?> GetScheduledEndTimeAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<DateTime?>(null);

    public Task<LiveOddsAvailability?> GetLiveOddsAvailabilityAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<LiveOddsAvailability?>(null);

    public Task<IEnumerable<ITeamCompetitor>> GetCompetitorsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IEnumerable<ITeamCompetitor>>([_home, _away]);

    public Task<ITeamCompetitor?> GetHomeCompetitorAsync(CancellationToken cancellationToken = default)
    {
        HomeCalls.Enqueue(cancellationToken);
        return Task.FromResult<ITeamCompetitor?>(NoCompetitors ? null : _home);
    }

    public Task<ITeamCompetitor?> GetAwayCompetitorAsync(CancellationToken cancellationToken = default)
    {
        AwayCalls.Enqueue(cancellationToken);
        return Task.FromResult<ITeamCompetitor?>(NoCompetitors ? null : _away);
    }

    public Task<ITournament?> GetTournamentAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<ITournament?>(null);

    public Task<SportFormat?> GetSportFormatAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<SportFormat?>(null);

    public Task<IDictionary<string, string>?> GetExtraInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IDictionary<string, string>?>(null);
}

#pragma warning disable CS0618 // The test implements the obsolete members of 1.1.39.
internal sealed class FakeTeamCompetitor : ITeamCompetitor, IAsyncCompetitor
{
    private static readonly IReadOnlyDictionary<CultureInfo, string> NoNames =
        new Dictionary<CultureInfo, string>();

    private readonly FakeProfileNames _profiles;

    internal FakeTeamCompetitor(URN id, FakeProfileNames profiles, string qualifier)
    {
        Id = id;
        _profiles = profiles;
        Qualifier = qualifier;
    }

    internal ConcurrentQueue<(CultureInfo Culture, CancellationToken Token)> Calls { get; } = new();

    public URN Id { get; }

    public URN? RefId => null;

    public IReadOnlyDictionary<CultureInfo, string> Names => NoNames;

    public IReadOnlyDictionary<CultureInfo, string> Countries => NoNames;

    public IReadOnlyDictionary<CultureInfo, string> Abbreviations => NoNames;

    public bool? IsVirtual => null;

    public string? CountryCode => null;

    public string? Underage => null;

    public string? IconPath => null;

    public string? Qualifier { get; }

    public string? GetName(CultureInfo culture) => null;

    public string? GetCountry(CultureInfo culture) => null;

    public string? GetAbbreviation(CultureInfo culture) => null;

    public Task<ISport?> GetSportAsync() => Task.FromResult<ISport?>(null);

    public IEnumerable<ISport>? GetSports() => null;

    public IEnumerable<IPlayer> GetPlayers() => [];

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetNamesAsync(
        CancellationToken cancellationToken = default) => Task.FromResult(NoNames);

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetCountriesAsync(
        CancellationToken cancellationToken = default) => Task.FromResult(NoNames);

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetAbbreviationsAsync(
        CancellationToken cancellationToken = default) => Task.FromResult(NoNames);

    public Task<bool?> GetIsVirtualAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<bool?>(null);

    public Task<string?> GetCountryCodeAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<string?> GetUnderageAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<string?> GetIconPathAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue((culture, cancellationToken));
        return _profiles.CompetitorAsync(Id, culture, cancellationToken).AsTask();
    }

    public Task<string?> GetCountryAsync(CultureInfo culture, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<string?> GetAbbreviationAsync(CultureInfo culture, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<IEnumerable<ISport>?> GetSportsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IEnumerable<ISport>?>(null);

    public Task<IEnumerable<IPlayer>> GetPlayersAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IEnumerable<IPlayer>>([]);
}
#pragma warning restore CS0618
