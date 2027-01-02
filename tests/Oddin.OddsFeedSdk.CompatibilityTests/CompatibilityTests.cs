using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Xml;
using Xunit;

namespace Oddin.OddsFeedSdk.CompatibilityTests;

public class AnyProxy : DispatchProxy
{
    public Func<MethodInfo, object?[], object?>? Handler { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        Handler!(targetMethod!, args!);
}

public class CompatibilityTests
{
    private const string MatchKey = "hi.-.live.odds_change.5.od:match.198314.-";
    private const string BetStopKey = "hi.-.live.bet_stop.5.od:match.198314.-";
    private const string BetSettlementKey = "hi.-.live.bet_settlement.5.od:match.198314.-";
    private const string BetCancelKey = "hi.-.live.bet_cancel.5.od:match.198314.-";
    private const string RollbackSettlementKey = "hi.-.live.rollback_bet_settlement.5.od:match.198314.-";
    private const string RollbackCancelKey = "hi.-.live.rollback_bet_cancel.5.od:match.198314.-";
    private const string FixtureChangeKey = "hi.-.live.fixture_change.5.od:match.198314.-";

    private static readonly string[] FixtureDirectories =
    [
        "bet_cancel",
        "bet_settlement",
        "bet_stop",
        "fixture_change",
        "odds_change",
        "rollback_bet_cancel",
        "rollback_bet_settlement",
    ];

    // 1.1.39 casts the odds to decimal, which .NET 11 does exactly and .NET 10 with 15 digits. 2.0 rounds itself.
    private static readonly AcceptedDifference[] AcceptedFromNet11 =
    [
        new(
            "own/odds_change_american_odds_just_above_one.Markets[0].OutcomeOdds[0].GetOdds(American)",
            "-4.503599627371131E+17",
            "null",
            "American odds are computed from 15 digits on every runtime"),
        new(
            "own/odds_change_american_odds_just_below_two.Markets[0].OutcomeOdds[0].GetOdds(American)",
            "-100.00000000000003",
            "100",
            "American odds are computed from 15 digits on every runtime"),
    ];

    private static readonly AcceptedDifference[] Accepted =
    [
        .. Environment.Version.Major >= 11 ? AcceptedFromNet11 : [],
        new(
            "odds_change/odds_change_markets_only.xml.Markets[1].OutcomeOdds[0].GetOdds(American)",
            "100",
            "null",
            "without odds the decimal odds are 0 and the American odds null"),
        new(
            "odds_change/odds_change_markets_only.xml.Markets[1].OutcomeOdds[1].GetOdds(American)",
            "100",
            "null",
            "without odds the decimal odds are 0 and the American odds null"),
        new(
            "own/odds_change_american_odds_below_one.Markets[0].OutcomeOdds[0].GetOdds(American)",
            "200",
            "null",
            "American odds are null when the decimal odds are 1 or less"),
        new(
            "own/odds_change_american_odds_large.Markets[0].OutcomeOdds[0].GetOdds(American)",
            "throws OverflowException",
            "Infinity",
            "American odds of a large number do not throw"),
        new(
            "own/odds_change_american_odds_not_finite.Markets[0].OutcomeOdds[0].GetOdds(American)",
            "throws OverflowException",
            "null",
            "American odds of a non-finite number are null"),
        new(
            "own/odds_change_unknown_status:mapping",
            "throws ArgumentException",
            "throws MappingException",
            "an unknown market status is refused while mapping"),
        new(
            "own/odds_change_bad_specifier:mapping",
            "throws FormatException",
            "throws MappingException",
            "a bad specifier is refused while mapping"),
        new(
            "own/odds_change_bad_specifier_two_equals:mapping",
            "throws FormatException",
            "throws MappingException",
            "a bad specifier is refused while mapping"),
        new(
            "own/odds_change_bad_specifier_empty_name:mapping",
            "throws FormatException",
            "throws MappingException",
            "a bad specifier is refused while mapping"),
        new(
            "own/odds_change_bad_specifier_empty_value:mapping",
            "throws FormatException",
            "throws MappingException",
            "a bad specifier is refused while mapping"),
        new(
            "own/odds_change_bad_specifier_duplicate:mapping",
            "throws ArgumentException",
            "throws MappingException",
            "a bad specifier is refused while mapping"),
        new(
            "own/bet_stop_unknown_status:mapping",
            "throws ArgumentException",
            "throws MappingException",
            "an unknown bet stop status is refused while mapping"),
        new(
            "own/bet_settlement_without_outcomes:mapping",
            "throws ArgumentNullException",
            "throws MappingException",
            "a settlement without outcomes is refused while mapping"),
        new(
            "own/bet_settlement_market_without_outcome:mapping",
            "throws ArgumentNullException",
            "throws MappingException",
            "a settlement market without an outcome is refused while mapping"),
        new(
            "own/bet_cancel_without_market:mapping",
            "throws ArgumentNullException",
            "throws MappingException",
            "a bet cancel without a market is refused while mapping"),
        new(
            "own/rollback_bet_cancel_without_market:mapping",
            "throws ArgumentNullException",
            "ok",
            "a rollback without a market is delivered with no markets"),
        new(
            "own/rollback_bet_settlement_without_market:mapping",
            "throws ArgumentNullException",
            "ok",
            "a rollback without a market is delivered with no markets"),
        new(
            "own/bet_settlement_result_missing:mapping",
            "ok",
            "throws MappingException",
            "a missing outcome result is refused while mapping"),
        new(
            "own/bet_settlement_result_unknown:mapping",
            "ok",
            "throws MappingException",
            "an unknown outcome result is refused while mapping"),
        new(
            "own/odds_change_tournament_without_sport:mapping",
            "throws ArgumentNullException",
            "throws MappingException",
            "a tournament without a sport is refused while mapping"),
        new(
            "own/odds_change_unknown_event_type:mapping",
            "throws ArgumentException",
            "throws MappingException",
            "an event type other than match and tournament is refused while mapping"),
        new(
            "own/odds_change_no_event_id:mapping",
            "throws ArgumentException",
            "throws MappingException",
            "a message without an event id is refused while mapping"),
        new(
            "own/odds_change_unreadable_event_id:mapping",
            "throws ArgumentException",
            "throws MappingException",
            "an unreadable event id is refused while mapping"),
    ];

    private static readonly Document[] OwnDocuments =
    [
        new("odds_change_without_odds", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"/>"),
        new("odds_change_american_odds_below_one", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"0.5\"/></market></odds></odds_change>"),
        new("odds_change_american_odds_one", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"1\"/></market></odds></odds_change>"),
        new("odds_change_american_odds_just_above_one", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"1.0000000000000002\"/></market></odds></odds_change>"),
        new("odds_change_american_odds_just_below_two", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"1.9999999999999998\"/></market></odds></odds_change>"),
        new("odds_change_american_odds_large", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"1E+308\"/></market></odds></odds_change>"),
        new("odds_change_american_odds_not_finite", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"NaN\"/></market></odds></odds_change>"),
        new("odds_change_market_without_outcome", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"/></odds></odds_change>"),
        new("odds_change_market_without_status", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\"><outcome id=\"1\" odds=\"2\"/></market></odds></odds_change>"),
        new("odds_change_unknown_status", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"7\"/></odds></odds_change>"),
        new("odds_change_outcome_without_active", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\"/></market></odds></odds_change>"),
        new("odds_change_outcome_active_other", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome id=\"1\" odds=\"2\" active=\"2\"/></market></odds></odds_change>"),
        new("odds_change_favourite_other", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" favourite=\"2\"/></odds></odds_change>"),
        new("odds_change_specifiers_trimmed_sorted", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" specifiers=\" b = 2 | a = 1 \"/></odds></odds_change>"),
        new("odds_change_specifiers_empty", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" specifiers=\"\"/></odds></odds_change>"),
        new("odds_change_bad_specifier", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" specifiers=\"bad\"/></odds></odds_change>"),
        new("odds_change_bad_specifier_two_equals", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" specifiers=\"a=b=c\"/></odds></odds_change>"),
        new("odds_change_specifier_equals_doubled", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" specifiers=\"a==b|=c=d|e=f=\"/></odds></odds_change>"),
        new("odds_change_outcome_without_id", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\"><outcome odds=\"2\"/></market></odds></odds_change>"),
        new("odds_change_bad_specifier_empty_name", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" specifiers=\"=1\"/></odds></odds_change>"),
        new("odds_change_bad_specifier_empty_value", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" specifiers=\"a=\"/></odds></odds_change>"),
        new("odds_change_bad_specifier_duplicate", "odds_change", MatchKey,
            "<odds_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><odds><market id=\"1\" status=\"1\" specifiers=\"a=1|a=2\"/></odds></odds_change>"),
        new("odds_change_tournament", "odds_change", "hi.-.live.odds_change.5.od:tournament.7.-",
            "<odds_change product=\"2\" event_id=\"od:tournament:7\" timestamp=\"1777832981632\"/>"),
        new("odds_change_tournament_without_sport", "odds_change", "hi.-.live.odds_change.-.od:tournament.7.-",
            "<odds_change product=\"2\" event_id=\"od:tournament:7\" timestamp=\"1777832981632\"/>"),
        new("odds_change_unknown_event_type", "odds_change", "hi.-.live.odds_change.5.od:season.7.-",
            "<odds_change product=\"2\" event_id=\"od:season:7\" timestamp=\"1777832981632\"/>"),
        new("odds_change_no_event_id", "odds_change", "hi.-.live.odds_change.5.-.-",
            "<odds_change product=\"2\" timestamp=\"1777832981632\"/>"),
        new("odds_change_unreadable_event_id", "odds_change", "hi.-.live.odds_change.5.od:match.1.-",
            "<odds_change product=\"2\" event_id=\"bad\" timestamp=\"1777832981632\"/>"),
        new("bet_stop_groups_trailing", "bet_stop", BetStopKey,
            "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" groups=\"winner|\" market_status=\"-1\"/>"),
        new("bet_stop_groups_empty_part", "bet_stop", BetStopKey,
            "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" groups=\"a||b\" market_status=\"-1\"/>"),
        new("bet_stop_unknown_status", "bet_stop", BetStopKey,
            "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" market_status=\"7\"/>"),
        new("bet_stop_request_id", "bet_stop", BetStopKey,
            "<bet_stop product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" request_id=\"9\" market_status=\"-1\"/>"),
        new("bet_settlement_empty_outcomes", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><outcomes/></bet_settlement>"),
        new("bet_settlement_without_outcomes", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"/>"),
        new("bet_settlement_market_without_outcome", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><outcomes><market id=\"1\"/></outcomes></bet_settlement>"),
        new("bet_settlement_result_minus_one", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><outcomes><market id=\"1\"><outcome id=\"1\" result=\"-1\"/></market></outcomes></bet_settlement>"),
        new("bet_settlement_result_missing", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><outcomes><market id=\"1\"><outcome id=\"1\"/></market></outcomes></bet_settlement>"),
        new("bet_settlement_result_unknown", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><outcomes><market id=\"1\"><outcome id=\"1\" result=\"5\"/></market></outcomes></bet_settlement>"),
        new("bet_settlement_void_factor_one", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><outcomes><market id=\"1\"><outcome id=\"1\" result=\"1\" void_factor=\"1\"/></market></outcomes></bet_settlement>"),
        new("bet_settlement_void_factor_other", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><outcomes><market id=\"1\"><outcome id=\"1\" result=\"1\" void_factor=\"0.25\"/></market></outcomes></bet_settlement>"),
        new("bet_settlement_request_id", "bet_settlement", BetSettlementKey,
            "<bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" request_id=\"9\"><outcomes/></bet_settlement>"),
        new("bet_cancel_without_market", "bet_cancel", BetCancelKey,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"/>"),
        new("bet_cancel_times_missing", "bet_cancel", BetCancelKey,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><market id=\"1\"/></bet_cancel>"),
        new("bet_cancel_request_id", "bet_cancel", BetCancelKey,
            "<bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" request_id=\"9\"><market id=\"1\"/></bet_cancel>"),
        new("rollback_bet_cancel_without_market", "rollback_bet_cancel", RollbackCancelKey,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"/>"),
        new("rollback_bet_cancel_times_missing", "rollback_bet_cancel", RollbackCancelKey,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"><market id=\"1\"/></rollback_bet_cancel>"),
        new("rollback_bet_cancel_request_id", "rollback_bet_cancel", RollbackCancelKey,
            "<rollback_bet_cancel product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" request_id=\"9\"><market id=\"1\"/></rollback_bet_cancel>"),
        new("rollback_bet_settlement_without_market", "rollback_bet_settlement", RollbackSettlementKey,
            "<rollback_bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"/>"),
        new("rollback_bet_settlement_request_id", "rollback_bet_settlement", RollbackSettlementKey,
            "<rollback_bet_settlement product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" request_id=\"9\"><market id=\"1\"/></rollback_bet_settlement>"),
        new("fixture_change_type_2", "fixture_change", FixtureChangeKey,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" change_type=\"2\"/>"),
        new("fixture_change_type_3", "fixture_change", FixtureChangeKey,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" change_type=\"3\"/>"),
        new("fixture_change_type_4", "fixture_change", FixtureChangeKey,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" change_type=\"4\"/>"),
        new("fixture_change_type_5", "fixture_change", FixtureChangeKey,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" change_type=\"5\"/>"),
        new("fixture_change_type_106", "fixture_change", FixtureChangeKey,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" change_type=\"106\"/>"),
        new("fixture_change_type_missing", "fixture_change", FixtureChangeKey,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\"/>"),
        new("fixture_change_type_unknown", "fixture_change", FixtureChangeKey,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" change_type=\"99\"/>"),
        new("fixture_change_request_id", "fixture_change", FixtureChangeKey,
            "<fixture_change product=\"2\" event_id=\"od:match:198314\" timestamp=\"1777832981632\" request_id=\"9\"/>"),
    ];

    [Fact]
    public void EveryFixtureAndOwnDocumentIsComparedWith1139()
    {
        var baseline = BaselineAssembly.Load();
        var fixtures = FixtureFiles();
        Assert.Equal(17, fixtures.Count);

        var comparison = new Comparison();
        var comparedFixtures = 0;
        foreach (var fixture in fixtures)
        {
            var bytes = File.ReadAllBytes(fixture);
            var xml = Encoding.UTF8.GetString(bytes);
            var messageType = Path.GetFileName(Path.GetDirectoryName(fixture))!;
            var eventId = Regex.Match(xml, "event_id=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEqual("", eventId);
            var parts = eventId.Split(':');
            var routingKey = $"hi.-.live.{messageType}.5.{parts[0]}:{parts[1]}.{parts[2]}.-";
            var route = Routes.Parse(routingKey);
            Assert.Equal("od:sport:5", route.SportId?.ToString());
            Assert.Equal(eventId, route.EventId?.ToString());
            CompareDocument(
                comparison,
                baseline,
                Path.GetFileName(Path.GetDirectoryName(fixture)) + "/" + Path.GetFileName(fixture),
                messageType,
                routingKey,
                xml,
                bytes);
            comparedFixtures++;
        }

        var comparedDocuments = 0;
        foreach (var document in OwnDocuments)
        {
            var bytes = Encoding.UTF8.GetBytes(document.Xml);
            CompareDocument(
                comparison,
                baseline,
                "own/" + document.Name,
                document.MessageType,
                document.RoutingKey,
                document.Xml,
                bytes);
            comparedDocuments++;
        }

        Assert.Equal(17, comparedFixtures);
        Assert.Equal(OwnDocuments.Length, comparedDocuments);
        Assert.True(comparison.PropertyReads > 200, $"properties read: {comparison.PropertyReads}");

        var unmatched = new List<string>();
        var matchedAccepted = new HashSet<int>();
        foreach (var difference in comparison.Differences)
        {
            var index = Array.FindIndex(
                Accepted,
                accepted => accepted.Path == difference.Path
                            && accepted.Baseline == difference.Baseline
                            && accepted.Current == difference.Current);
            if (index < 0)
                unmatched.Add($"{difference.Path}: 1.1.39={difference.Baseline}, 2.0={difference.Current}");
            else
                matchedAccepted.Add(index);
        }

        var stale = Accepted
            .Select((accepted, index) => (accepted, index))
            .Where(pair => !matchedAccepted.Contains(pair.index))
            .Select(pair => $"{pair.accepted.Path}: 1.1.39={pair.accepted.Baseline}, 2.0={pair.accepted.Current}")
            .ToList();

        Assert.True(unmatched.Count == 0, "unmatched differences:\n" + string.Join("\n", unmatched));
        Assert.True(stale.Count == 0, "accepted differences nothing matched:\n" + string.Join("\n", stale));
    }

    private static List<string> FixtureFiles()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "oddsfeedschema", "test", "fixtures", "feed");
        var files = new List<string>();
        foreach (var directory in FixtureDirectories)
        {
            var path = Path.Combine(root, directory);
            files.AddRange(Directory.GetFiles(path, "*.xml").Order(StringComparer.Ordinal));
        }

        return files;
    }

    private static void CompareDocument(
        Comparison comparison,
        BaselineAssembly baseline,
        string name,
        string messageType,
        string routingKey,
        string xml,
        byte[] bytes)
    {
        object? baselineResult = null;
        Exception? baselineError = null;
        try
        {
            baselineResult = baseline.Map(messageType, xml, bytes, routingKey);
        }
        catch (Exception exception)
        {
            baselineError = exception;
        }

        var current = new CurrentDependencies();
        object? currentResult = null;
        Exception? currentError = null;
        try
        {
            currentResult = MapCurrent(messageType, bytes, routingKey, current);
        }
        catch (Exception exception)
        {
            currentError = exception;
        }

        if (baselineError is not null || currentError is not null)
        {
            comparison.Add(
                name + ":mapping",
                baselineError is null ? "ok" : "throws " + baselineError.GetType().Name,
                currentError is null ? "ok" : "throws " + currentError.GetType().Name);
            return;
        }

        comparison.Compare(name + ":event asked for", baseline.AskedFor, current.AskedFor);
        comparison.Compare(name, baselineResult, currentResult);
    }

    private const long CurrentNow = 333;

    // The ids are of two assemblies, so the two sides are compared as text.
    private static string DescribeEvent(object id, object? sport, IEnumerable<CultureInfo> cultures) =>
        $"{id}, sport {sport ?? "none"}, cultures {string.Join(",", cultures.Select(culture => culture.Name))}";

    private static object MapCurrent(
        string messageType,
        byte[] bytes,
        string routingKey,
        CurrentDependencies dependencies)
    {
        var decoded = FeedDecoder.Decode(bytes);
        var route = Routes.Parse(routingKey);
        var cultures = new[] { CultureInfo.GetCultureInfo("en-US") };
        var mapper = new MessageMapper(dependencies, new FixedClock(CurrentNow));
        var times = new MessageTimes(TimestampOf(decoded), 111, 222);
        return messageType switch
        {
            "odds_change" => mapper.MapOddsChange<ISportEvent>((odds_change)decoded, route, bytes, times, cultures),
            "bet_stop" => mapper.MapBetStop<ISportEvent>((bet_stop)decoded, route, bytes, times, cultures),
            "bet_settlement" => mapper.MapBetSettlement<ISportEvent>((bet_settlement)decoded, route, bytes, times, cultures),
            "bet_cancel" => mapper.MapBetCancel<ISportEvent>((bet_cancel)decoded, route, bytes, times, cultures),
            "rollback_bet_settlement" => mapper.MapRollbackBetSettlement<ISportEvent>(
                (rollback_bet_settlement)decoded, route, bytes, times, cultures),
            "rollback_bet_cancel" => mapper.MapRollbackBetCancel<ISportEvent>(
                (rollback_bet_cancel)decoded, route, bytes, times, cultures),
            "fixture_change" => mapper.MapFixtureChange<ISportEvent>((fixture_change)decoded, route, bytes, times, cultures),
            _ => throw new InvalidOperationException("unknown message type " + messageType),
        };
    }

    private static long TimestampOf(object decoded) => decoded switch
    {
        odds_change message => message.timestamp,
        bet_stop message => message.timestamp,
        bet_settlement message => message.timestamp,
        bet_cancel message => message.timestamp,
        rollback_bet_settlement message => message.timestamp,
        rollback_bet_cancel message => message.timestamp,
        fixture_change message => message.timestamp,
        _ => throw new InvalidOperationException("unknown message " + decoded.GetType().Name),
    };

    private sealed class FixedClock : TimeProvider
    {
        private readonly long _now;

        internal FixedClock(long now) => _now = now;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(_now);
    }

    private sealed class CurrentDependencies : IMessageDependencies
    {
        public IProducer Producer(int id) => new CurrentProducer(id);

        internal string? AskedFor { get; private set; }

        public ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures)
        {
            AskedFor = DescribeEvent(id, sport, cultures);
            return id.Type == URN.TypeTournament ? new CurrentTournament(id) : new CurrentEvent(id);
        }

        public IMarketNames Names(
            int marketId,
            IReadOnlyDictionary<string, string> specifiers,
            ISportEvent sportEvent) => NoNames.Instance;

        private sealed class NoNames : IMarketNames
        {
            internal static readonly NoNames Instance = new();

            public ValueTask<string?> MarketAsync(CultureInfo culture, CancellationToken cancellation) =>
                ValueTask.FromResult<string?>(null);

            public ValueTask<string?> OutcomeAsync(string? id, CultureInfo culture, CancellationToken cancellation) =>
                ValueTask.FromResult<string?>(null);
        }
    }

    private sealed class CurrentProducer : IProducer
    {
        internal CurrentProducer(int id) => Id = id;

        public int Id { get; }

        public string Name => "producer";

        public string Description => "description";

        public long LastMessageTimestamp => 11;

        public bool IsAvailable => true;

        public bool IsDisabled => false;

        public bool IsProducerDown => false;

        public string ApiUrl => "http://api";

        public IEnumerable<ProducerScope> ProducerScopes => [];

        public long LastProcessedMessageGenTimestamp => 12;

        public long ProcessingQueDelay => 13;

        public long TimestampForRecovery => 14;

        public int StatefulRecoveryWindowInMinutes => 15;

        public IRecoveryInfo? RecoveryInfo => null;
    }

    private class CurrentEvent : ISportEvent
    {
        internal CurrentEvent(URN id) => Id = id;

        public URN Id { get; }

        [Obsolete("Do not use this field, it will be removed in future.")]
        public URN? RefId => null;

        public Task<string?> GetNameAsync(CultureInfo culture) => Task.FromResult<string?>(null);

        public Task<URN?> GetSportIdAsync() => Task.FromResult<URN?>(null);

        public Task<ISport?> GetSportAsync() => Task.FromResult<ISport?>(null);

        public Task<DateTime?> GetScheduledTimeAsync() => Task.FromResult<DateTime?>(null);

        public Task<DateTime?> GetScheduledEndTimeAsync() => Task.FromResult<DateTime?>(null);
    }

    private sealed class CurrentTournament : CurrentEvent, ITournament
    {
        internal CurrentTournament(URN id)
            : base(id)
        {
        }

        public string? IconPath => null;

        public IEnumerable<ICompetitor>? GetCompetitors() => null;

        public DateTime? GetEndDate() => null;

        public DateTime? GetStartDate() => null;

        public int? RiskTier() => null;
    }

    private sealed record Document(string Name, string MessageType, string RoutingKey, string Xml);

    private sealed record AcceptedDifference(string Path, string Baseline, string Current, string Reason);

    private sealed record Difference(string Path, string Baseline, string Current);

    private sealed class Comparison
    {
        private static readonly (string Display, int Value)[] OddsDisplayTypes =
        [
            ("Decimal", 0),
            ("American", 1),
        ];

        private readonly List<Difference> _differences = [];

        internal IReadOnlyList<Difference> Differences => _differences;

        internal int PropertyReads { get; private set; }

        internal void Add(string path, string baseline, string current) =>
            _differences.Add(new Difference(path, baseline, current));

        internal void Compare(string path, object? baseline, object? current)
        {
            if (baseline is null && current is null)
                return;
            if (baseline is null || current is null)
            {
                Add(path, Describe(baseline), Describe(current));
                return;
            }

            if (baseline is byte[] baselineBytes && current is byte[] currentBytes)
            {
                if (!baselineBytes.SequenceEqual(currentBytes))
                    Add(path, "bytes(" + baselineBytes.Length + ")", "bytes(" + currentBytes.Length + ")");
                return;
            }

            if (IsLeaf(baseline) || IsLeaf(current))
            {
                var left = Leaf(baseline);
                var right = Leaf(current);
                if (!string.Equals(left, right, StringComparison.Ordinal))
                    Add(path, left, right);
                return;
            }

            if (baseline is IEnumerable baselineEnumerable && current is IEnumerable currentEnumerable)
            {
                var left = baselineEnumerable.Cast<object?>().ToList();
                var right = currentEnumerable.Cast<object?>().ToList();
                if (left.Count != right.Count)
                {
                    Add(path + ".Count", left.Count.ToString(CultureInfo.InvariantCulture), right.Count.ToString(CultureInfo.InvariantCulture));
                    return;
                }

                for (var i = 0; i < left.Count; i++)
                    Compare($"{path}[{i}]", left[i], right[i]);
                return;
            }

            var baselineProperties = PublicProperties(baseline.GetType());
            var currentProperties = PublicProperties(current.GetType());
            var partial = path.EndsWith(".Event", StringComparison.Ordinal)
                          || path.EndsWith(".Producer", StringComparison.Ordinal);

            foreach (var (name, property) in baselineProperties.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!currentProperties.TryGetValue(name, out var currentProperty))
                {
                    if (!partial)
                        Add(path + "." + name, "present", "missing");
                    continue;
                }

                PropertyReads++;
                var (baselineValue, baselineError) = Read(property, baseline);
                var (currentValue, currentError) = Read(currentProperty, current);
                if (baselineError is not null || currentError is not null)
                {
                    Add(
                        path + "." + name,
                        baselineError is null ? Describe(baselineValue) : "throws " + baselineError.GetType().Name,
                        currentError is null ? Describe(currentValue) : "throws " + currentError.GetType().Name);
                    continue;
                }

                if (name == "Dispatched")
                {
                    // 1.1.39 reads the clock of the machine, so only its presence can be compared.
                    if (baselineValue is null || currentValue is not CurrentNow)
                        Add(path + "." + name, Describe(baselineValue), Describe(currentValue));
                    continue;
                }

                Compare(path + "." + name, baselineValue, currentValue);
            }

            if (!partial)
            {
                foreach (var name in currentProperties.Keys)
                {
                    if (!baselineProperties.ContainsKey(name))
                        Add(path + "." + name, "missing", "present");
                }
            }

            var baselineHasOdds = baseline.GetType().GetMethod("GetOdds") is not null;
            var currentHasOdds = current.GetType().GetMethod("GetOdds") is not null;
            if (baselineHasOdds != currentHasOdds)
                Add(path + ".GetOdds", baselineHasOdds ? "present" : "missing", currentHasOdds ? "present" : "missing");
            if (baselineHasOdds && currentHasOdds)
            {
                foreach (var (display, value) in OddsDisplayTypes)
                {
                    PropertyReads++;
                    var (baselineOdds, baselineOddsError) = ReadOdds(baseline, value);
                    var (currentOdds, currentOddsError) = ReadOdds(current, value);
                    if (baselineOddsError is not null || currentOddsError is not null)
                    {
                        Add(
                            path + $".GetOdds({display})",
                            baselineOddsError is null ? Describe(baselineOdds) : "throws " + baselineOddsError.GetType().Name,
                            currentOddsError is null ? Describe(currentOdds) : "throws " + currentOddsError.GetType().Name);
                    }
                    else
                    {
                        Compare(path + $".GetOdds({display})", baselineOdds, currentOdds);
                    }
                }
            }
        }

        private static (object? Value, Exception? Error) Read(PropertyInfo property, object target)
        {
            try
            {
                return (property.GetValue(target), null);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                return (null, exception.InnerException);
            }
            catch (Exception exception)
            {
                return (null, exception);
            }
        }

        private static (object? Value, Exception? Error) ReadOdds(object outcome, int display)
        {
            try
            {
                var method = outcome.GetType().GetMethod("GetOdds")!;
                var parameterType = method.GetParameters()[0].ParameterType;
                var argument = Enum.ToObject(parameterType, display);
                return (method.Invoke(outcome, [argument]), null);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                return (null, exception.InnerException);
            }
            catch (Exception exception)
            {
                return (null, exception);
            }
        }

        private static Dictionary<string, PropertyInfo> PublicProperties(Type type)
        {
            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                properties[property.Name] = property;
            foreach (var contract in type.GetInterfaces())
            {
                if (contract.Namespace?.StartsWith("Oddin.OddsFeedSdk", StringComparison.Ordinal) != true)
                    continue;
                foreach (var property in contract.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!properties.ContainsKey(property.Name))
                        properties[property.Name] = property;
                }
            }

            return properties;
        }

        private static bool IsLeaf(object value) =>
            value is string or Enum or bool or byte or sbyte or short or ushort or int or uint or long or ulong
                or float or double or decimal or char or DateTime or DateTimeOffset or TimeSpan
            || value.GetType().IsPrimitive
            || value.GetType().IsEnum;

        private static string Leaf(object value) => value switch
        {
            string text => text,
            Enum enumeration => enumeration.ToString(),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };

        private static string Describe(object? value)
        {
            if (value is null)
                return "null";
            if (value is string text)
                return text;
            if (value is byte[] bytes)
                return "bytes(" + bytes.Length + ")";
            if (value is IEnumerable enumerable)
            {
                var count = 0;
                foreach (var _ in enumerable)
                    count++;
                return "collection(" + count + ")";
            }

            if (IsLeaf(value))
                return Leaf(value);
            return value.GetType().Name;
        }
    }

    internal sealed class BaselineAssembly
    {
        private static readonly Lazy<BaselineAssembly> Instance = new(() => new BaselineAssembly(
            Path.Combine(AppContext.BaseDirectory, "baseline", "Oddin.OddsFeedSdk.dll")));

        private readonly Assembly _assembly;
        private readonly Type _isportEventType;
        private readonly Type _mapperType;
        private readonly MethodInfo _tryDeserialize;
        private readonly object _mapper;
        private readonly ProxyFactory _dynamicProxies = new("Oddin.OddsFeedSdk");

        private BaselineAssembly(string path)
        {
            var context = new BaselineContext(path);
            _assembly = context.LoadFromAssemblyPath(path);
            _isportEventType = _assembly.GetType("Oddin.OddsFeedSdk.API.Entities.Abstractions.ISportEvent")!;
            _mapperType = _assembly.GetType("Oddin.OddsFeedSdk.AMQP.Mapping.FeedMessageMapper")!;
            var deserializerType = _assembly.GetType("Oddin.OddsFeedSdk.AMQP.FeedMessageDeserializer")!;
            _tryDeserialize = deserializerType.GetMethod(
                "TryDeserializeMessage",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

            var producerType = _assembly.GetType("Oddin.OddsFeedSdk.API.Entities.Abstractions.IProducer")!;
            var producerManagerType = _assembly.GetType("Oddin.OddsFeedSdk.Managers.Abstractions.IProducerManager")!;
            var configurationType = _assembly.GetType("Oddin.OddsFeedSdk.Configuration.Abstractions.IFeedConfiguration")!;
            var descriptionFactoryType = _assembly.GetType("Oddin.OddsFeedSdk.API.Abstractions.IMarketDescriptionFactory")!;
            var sportDataBuilderType = _assembly.GetType("Oddin.OddsFeedSdk.API.Abstractions.ISportDataBuilder")!;
            var matchType = _assembly.GetType("Oddin.OddsFeedSdk.API.Entities.Abstractions.IMatch")!;
            var tournamentType = _assembly.GetType("Oddin.OddsFeedSdk.API.Entities.Abstractions.ITournament")!;

            var producerManager = CreateProxy(
                producerManagerType,
                (method, args) => method.Name == "Get" && args.Length == 1 && args[0] is int id
                    ? MakeProducer(producerType, id)
                    : DefaultValue(method.ReturnType),
                dispatch: false);
            var configuration = CreateProxy(
                configurationType,
                (method, _) => method.Name == "get_ExceptionHandlingStrategy"
                    ? Enum.ToObject(method.ReturnType, 1)
                    : DefaultValue(method.ReturnType),
                dispatch: true);
            var descriptionFactory = CreateProxy(
                descriptionFactoryType,
                (method, _) => DefaultValue(method.ReturnType),
                dispatch: false);
            var sportDataBuilder = CreateProxy(
                sportDataBuilderType,
                (method, args) => method.Name switch
                {
                    "BuildMatch" => BuildEvent(matchType, args[0]!, args[2], args[1]!),
                    "BuildTournament" => BuildEvent(tournamentType, args[0]!, args[1], args[2]!),
                    _ => DefaultValue(method.ReturnType),
                },
                dispatch: false);

            _mapper = Activator.CreateInstance(
                _mapperType,
                producerManager,
                configuration,
                descriptionFactory,
                sportDataBuilder)!;
        }

        internal static BaselineAssembly Load() => Instance.Value;

        internal Assembly Assembly => _assembly;

        internal object CreateDispatchProxy(Type contract, Func<MethodInfo, object?[], object?> handler)
            => CreateProxy(contract, handler, dispatch: true);

        /// <summary>What the last mapped message asked the event builder for.</summary>
        internal string? AskedFor { get; private set; }

        internal object Map(string messageType, string xml, byte[] raw, string routingKey)
        {
            AskedFor = null;
            var args = new object?[] { xml, null };
            if (!(bool)_tryDeserialize.Invoke(null, args)!)
                throw new InvalidOperationException("the baseline could not decode the message");
            var message = args[1]!;
            var messageTypeInfo = message.GetType();
            messageTypeInfo.GetProperty("RoutingKey")!.SetValue(message, routingKey);
            messageTypeInfo.GetProperty("SentAt")!.SetValue(message, 111L);
            messageTypeInfo.GetProperty("ReceivedAt")!.SetValue(message, 222L);

            var methodName = messageType switch
            {
                "odds_change" => "MapOddsChange",
                "bet_stop" => "MapBetStop",
                "bet_settlement" => "MapBetSettlement",
                "bet_cancel" => "MapBetCancel",
                "rollback_bet_settlement" => "MapRollbackBetSettlement",
                "rollback_bet_cancel" => "MapRollbackBetCancel",
                "fixture_change" => "MapFixtureChange",
                _ => throw new InvalidOperationException("unknown message type " + messageType),
            };
            var method = _mapperType.GetMethod(methodName)!.MakeGenericMethod(_isportEventType);
            var cultures = Array.CreateInstance(typeof(CultureInfo), 1);
            cultures.SetValue(CultureInfo.GetCultureInfo("en-US"), 0);
            try
            {
                return method.Invoke(_mapper, [message, cultures, raw])!;
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }

        private object CreateProxy(
            Type contract,
            Func<MethodInfo, object?[], object?> handler,
            bool dispatch)
        {
            if (!dispatch)
                return _dynamicProxies.Create(contract, handler);
            var proxy = DispatchProxy.Create(contract, typeof(AnyProxy));
            ((AnyProxy)proxy).Handler = handler;
            return proxy;
        }

        private object BuildEvent(Type contract, object id, object? sport, object cultures)
        {
            AskedFor = DescribeEvent(id, sport, (IEnumerable<CultureInfo>)cultures);
            return MakeEvent(contract, id, dispatch: true);
        }

        private object MakeEvent(Type contract, object id, bool dispatch) =>
            CreateProxy(
                contract,
                (method, _) => method.Name switch
                {
                    "get_Id" => id,
                    "get_RefId" => null,
                    _ => DefaultValue(method.ReturnType),
                },
                dispatch);

        private object MakeProducer(Type contract, int id) =>
            CreateProxy(
                contract,
                (method, _) => method.Name switch
                {
                    "get_Id" => id,
                    "get_Name" => "producer",
                    "get_Description" => "description",
                    "get_LastMessageTimestamp" => 11L,
                    "get_IsAvailable" => true,
                    "get_IsDisabled" => false,
                    "get_IsProducerDown" => false,
                    "get_ApiUrl" => "http://api",
                    "get_ProducerScopes" => Array.CreateInstance(method.ReturnType.GetGenericArguments()[0], 0),
                    "get_LastProcessedMessageGenTimestamp" => 12L,
                    "get_ProcessingQueDelay" => 13L,
                    "get_TimestampForRecovery" => 14L,
                    "get_StatefulRecoveryWindowInMinutes" => 15,
                    "get_RecoveryInfo" => null,
                    _ => DefaultValue(method.ReturnType),
                },
                dispatch: true);

        private static object? DefaultValue(Type type)
        {
            if (type == typeof(void))
                return null;
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }

    private sealed class BaselineContext : AssemblyLoadContext
    {
        private readonly string _baseline;

        internal BaselineContext(string baseline)
            : base("baseline", isCollectible: false) => _baseline = baseline;

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == "Oddin.OddsFeedSdk")
                return LoadFromAssemblyPath(_baseline);
            foreach (var loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }

            var candidate = Path.Combine(AppContext.BaseDirectory, assemblyName.Name + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }

    private sealed class ProxyFactory
    {
        private readonly ModuleBuilder _module;
        private readonly Dictionary<Type, Type> _types = new();
        private readonly Dictionary<Type, MethodInfo[]> _methods = new();
        private int _next;

        internal ProxyFactory(string assemblyName)
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(
                new AssemblyName("BaselineProxies"),
                AssemblyBuilderAccess.Run);
            _module = assembly.DefineDynamicModule("BaselineProxies");
            var attribute = DefineIgnoresAccessChecksTo();
            assembly.SetCustomAttribute(new CustomAttributeBuilder(
                attribute.GetConstructor([typeof(string)])!,
                [assemblyName]));
        }

        internal object Create(Type contract, Func<MethodInfo, object?[], object?> handler)
        {
            if (!_types.TryGetValue(contract, out var type))
            {
                type = Build(contract);
                _types[contract] = type;
            }

            var instance = Activator.CreateInstance(type)!;
            type.GetField("Handler")!.SetValue(instance, handler);
            var methods = _methods[contract];
            for (var i = 0; i < methods.Length; i++)
                type.GetField("M" + i)!.SetValue(null, methods[i]);
            return instance;
        }

        private Type DefineIgnoresAccessChecksTo()
        {
            var builder = _module.DefineType(
                "System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
                typeof(Attribute));
            var name = builder.DefineField("_name", typeof(string), FieldAttributes.Private);
            var constructor = builder.DefineConstructor(
                MethodAttributes.Public,
                CallingConventions.Standard,
                [typeof(string)]);
            var il = constructor.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(
                OpCodes.Call,
                typeof(Attribute).GetConstructor(
                    BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null)!);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, name);
            il.Emit(OpCodes.Ret);
            return builder.CreateType()!;
        }

        private Type Build(Type contract)
        {
            var builder = _module.DefineType("Proxy" + _next++, TypeAttributes.Public | TypeAttributes.Class);
            builder.AddInterfaceImplementation(contract);
            var handlerField = builder.DefineField(
                "Handler",
                typeof(Func<MethodInfo, object?[], object?>),
                FieldAttributes.Public);
            var interfaces = new List<Type> { contract };
            interfaces.AddRange(contract.GetInterfaces());
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var methods = new List<MethodInfo>();
            var index = 0;
            foreach (var contractType in interfaces)
            {
                foreach (var method in contractType.GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (!method.IsAbstract)
                        continue;
                    var key = method.Name + "("
                              + string.Join(",", method.GetParameters().Select(p => p.ParameterType.AssemblyQualifiedName))
                              + ")";
                    if (!seen.Add(key))
                        continue;
                    methods.Add(method);
                    var methodField = builder.DefineField(
                        "M" + index,
                        typeof(MethodInfo),
                        FieldAttributes.Public | FieldAttributes.Static);
                    var attributes = (method.Attributes & MethodAttributes.MemberAccessMask)
                                     | MethodAttributes.Virtual
                                     | MethodAttributes.Final
                                     | MethodAttributes.NewSlot
                                     | MethodAttributes.HideBySig;
                    var parameters = method.GetParameters().Select(p => p.ParameterType).ToArray();
                    var emitted = builder.DefineMethod(method.Name, attributes, method.ReturnType, parameters);
                    var il = emitted.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, handlerField);
                    il.Emit(OpCodes.Ldsfld, methodField);
                    il.Emit(OpCodes.Ldc_I4, parameters.Length);
                    il.Emit(OpCodes.Newarr, typeof(object));
                    for (var i = 0; i < parameters.Length; i++)
                    {
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Ldc_I4, i);
                        switch (i + 1)
                        {
                            case 1: il.Emit(OpCodes.Ldarg_1); break;
                            case 2: il.Emit(OpCodes.Ldarg_2); break;
                            case 3: il.Emit(OpCodes.Ldarg_3); break;
                            default: il.Emit(OpCodes.Ldarg_S, (byte)(i + 1)); break;
                        }

                        if (parameters[i].IsValueType)
                            il.Emit(OpCodes.Box, parameters[i]);
                        il.Emit(OpCodes.Stelem_Ref);
                    }

                    il.Emit(
                        OpCodes.Callvirt,
                        typeof(Func<MethodInfo, object?[], object?>).GetMethod("Invoke")!);
                    if (method.ReturnType == typeof(void))
                    {
                        il.Emit(OpCodes.Pop);
                    }
                    else if (method.ReturnType.IsValueType)
                    {
                        il.Emit(OpCodes.Unbox_Any, method.ReturnType);
                    }
                    else
                    {
                        il.Emit(OpCodes.Castclass, method.ReturnType);
                    }

                    il.Emit(OpCodes.Ret);
                    builder.DefineMethodOverride(emitted, method);
                    index++;
                }
            }

            _methods[contract] = methods.ToArray();
            return builder.CreateType()!;
        }
    }
}
