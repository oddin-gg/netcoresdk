using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.AMQP.Enums;

public class EnumValuesTests
{
    public static IEnumerable<object[]> Members()
    {
        yield return [typeof(BetSettlementCertainty), "Unknown", 0];
        yield return [typeof(BetSettlementCertainty), "LiveScouted", 1];
        yield return [typeof(BetSettlementCertainty), "Confirmed", 2];

        yield return [typeof(EventStatus), "NotStarted", 0];
        yield return [typeof(EventStatus), "Live", 1];
        yield return [typeof(EventStatus), "Suspended", 2];
        yield return [typeof(EventStatus), "Ended", 3];
        yield return [typeof(EventStatus), "Finished", 4];
        yield return [typeof(EventStatus), "Cancelled", 5];
        yield return [typeof(EventStatus), "Abandoned", 6];
        yield return [typeof(EventStatus), "Delayed", 7];
        yield return [typeof(EventStatus), "Unknown", 8];
        yield return [typeof(EventStatus), "Postponed", 9];
        yield return [typeof(EventStatus), "Interrupted", 10];

        yield return [typeof(FixtureChangeType), "NEW", 1];
        yield return [typeof(FixtureChangeType), "DATE_TIME", 2];
        yield return [typeof(FixtureChangeType), "CANCELLED", 3];
        yield return [typeof(FixtureChangeType), "FORMAT", 4];
        yield return [typeof(FixtureChangeType), "COVERAGE", 5];
        yield return [typeof(FixtureChangeType), "STREAM_URL", 106];

        yield return [typeof(LiveOddsAvailability), "NOT_AVAILABLE", 0];
        yield return [typeof(LiveOddsAvailability), "AVAILABLE", 1];

        yield return [typeof(MarketStatus), "DEACTIVATED", 0];
        yield return [typeof(MarketStatus), "INACTIVE", 0];
        yield return [typeof(MarketStatus), "ACTIVE", 1];
        yield return [typeof(MarketStatus), "SUSPENDED", -1];
        yield return [typeof(MarketStatus), "HANDED_OVER", -2];
        yield return [typeof(MarketStatus), "SETTLED", -3];
        yield return [typeof(MarketStatus), "CANCELLED", -4];

        yield return [typeof(OddsDisplayType), "Decimal", 0];
        yield return [typeof(OddsDisplayType), "American", 1];

        yield return [typeof(OutcomeResult), "Lost", 0];
        yield return [typeof(OutcomeResult), "Won", 1];
        yield return [typeof(OutcomeResult), "UndecidedYet", 2];

        yield return [typeof(OutcomeType), "Player", 0];
        yield return [typeof(OutcomeType), "Competitor", 1];

        yield return [typeof(VoidFactor), "Half", 0];
        yield return [typeof(VoidFactor), "One", 1];

        yield return [typeof(MessageType), "UNKNOWN", 0];
        yield return [typeof(MessageType), "PRODUCER_DOWN", 1];
        yield return [typeof(MessageType), "SNAPSHOT_COMPLETE", 2];
        yield return [typeof(MessageType), "ALIVE", 3];
        yield return [typeof(MessageType), "FIXTURE_CHANGE", 4];
        yield return [typeof(MessageType), "BET_STOP", 5];
        yield return [typeof(MessageType), "BET_CANCEL", 6];
        yield return [typeof(MessageType), "ROLLBACK_BET_CANCEL", 7];
        yield return [typeof(MessageType), "BET_SETTLEMENT", 8];
        yield return [typeof(MessageType), "ROLLBACK_BET_SETTLEMENT", 9];
        yield return [typeof(MessageType), "ODDS_CHANGE", 10];
    }

    [Theory]
    [MemberData(nameof(Members))]
    public void EachMemberHasItsNumberOfOneOneThirtyNine(Type enumType, string name, int value)
    {
        var member = Enum.Parse(enumType, name);

        Assert.Equal(value, Convert.ToInt32(member, CultureInfo.InvariantCulture));
    }
}
