using System.Reflection;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.API.Entities;

/// <summary>
/// The lookups of REST and feed values: what they answer, the same as in the Java SDK.
/// </summary>
public class EnumLookupTest
{
    private static readonly (string Name, string ApiName, int ApiId)[] EventStatuses =
    [
        ("NotStarted", "not_started", 0),
        ("Live", "live", 1),
        ("Suspended", "suspended", 2),
        ("Ended", "ended", 3),
        ("Finished", "closed", 4),
        ("Cancelled", "cancelled", 5),
        ("Abandoned", "abandoned", 6),
        ("Delayed", "delayed", 7),
        ("Unknown", "unknown", 8),
        ("Postponed", "postponed", 9),
        ("Interrupted", "interrupted", 10),
    ];

    [Fact]
    public void EventStatusesKeepTheirRestNamesAndIds()
    {
        Assert.Equal(
            EventStatuses.Select(status => (status.Name, status.ApiId)),
            Enum.GetValues<EventStatus>().Select(status => (status.ToString(), (int)status)));
        foreach (var (name, apiName, apiId) in EventStatuses)
        {
            var status = Enum.Parse<EventStatus>(name);
            Assert.Equal(apiId, (int)status);
            Assert.Equal(status, EnumLookup.EventStatusOfApi(apiName));
        }
    }

    [Fact]
    public void AnEventStatusIsFoundByItsRestNameAndAnythingElseIsUnknown()
    {
        foreach (var (name, apiName, _) in EventStatuses)
        {
            var status = Enum.Parse<EventStatus>(name);
            Assert.Equal(status, EnumLookup.EventStatusOfApi(apiName));
        }

        // the constant is Finished, the REST name is closed
        Assert.Equal(EventStatus.Unknown, EnumLookup.EventStatusOfApi("finished"));
        Assert.Equal(EventStatus.Unknown, EnumLookup.EventStatusOfApi("LIVE"));
        Assert.Equal(EventStatus.Unknown, EnumLookup.EventStatusOfApi(null));
    }

    // The Java SDK 0.0.56 and older mapped only five feed statuses and reported a cancelled match as Unknown.
    // The feed numbers are not the API ids: the feed's 9 is abandoned, the enum's 6.
    [Fact]
    public void EveryFeedStatusNumberIsItsOwnEventStatus()
    {
        var expected = new (int Number, EventStatus Status)[]
        {
            (0, EventStatus.NotStarted),
            (1, EventStatus.Live),
            (2, EventStatus.Suspended),
            (3, EventStatus.Ended),
            (4, EventStatus.Finished),
            (5, EventStatus.Cancelled),
            (6, EventStatus.Delayed),
            (7, EventStatus.Interrupted),
            (8, EventStatus.Postponed),
            (9, EventStatus.Abandoned),
        };
        foreach (var (number, status) in expected)
            Assert.Equal(status, EnumLookup.EventStatusOfFeed(number));

        // every feed number 0 to 9 is above, and anything else stays Unknown
        Assert.Equal(10, expected.Length);
        Assert.Equal(EventStatus.Unknown, EnumLookup.EventStatusOfFeed(10));
        Assert.Equal(EventStatus.Unknown, EnumLookup.EventStatusOfFeed(-1));
    }

    [Fact]
    public void LiveOddsAreAvailableUnlessTheApiSaysOtherwise()
    {
        Assert.Equal(LiveOddsAvailability.NOT_AVAILABLE, EnumLookup.LiveOddsAvailabilityOfApi("not_available"));
        Assert.Equal(LiveOddsAvailability.AVAILABLE, EnumLookup.LiveOddsAvailabilityOfApi("available"));
        Assert.Equal(LiveOddsAvailability.AVAILABLE, EnumLookup.LiveOddsAvailabilityOfApi("anything"));
        Assert.Equal(LiveOddsAvailability.AVAILABLE, EnumLookup.LiveOddsAvailabilityOfApi(null));
    }

    [Fact]
    public void AnUnderageStatusIsFoundByItsNumberAndAnythingElseIsUnknown()
    {
        Assert.Equal(
            new (string Name, int Value)[] { ("Unknown", -1), ("No", 0), ("Yes", 1) },
            typeof(UnderageStatus)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(field => (field.Name, (int)field.GetRawConstantValue()!)));
        foreach (var status in Enum.GetValues<UnderageStatus>())
            Assert.Equal(status, EnumLookup.UnderageOf((int)status));
        Assert.Equal(UnderageStatus.Unknown, EnumLookup.UnderageOf(null));
        Assert.Equal(UnderageStatus.Unknown, EnumLookup.UnderageOf(2));
        Assert.Equal(UnderageStatus.Unknown, EnumLookup.UnderageOf(-2));
    }
}
