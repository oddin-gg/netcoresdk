using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Cache;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>The edges of the write rule: the age to the nanosecond, a field cleared before it ever had a value, and the order of fetches.</summary>
public class EntryTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly Field<string> Name = Field<string>.Localized("name");
    private static readonly Field<string> Icon = Field<string>.Shared("icon path");
    private static readonly Endpoint Profile = new("profile", [Name, Icon], [Name, Icon]);
    private static readonly Endpoint Schedule = new("schedule", [], []);

    [Fact]
    public void AnEndpointIsFreshUpToItsAgeAndNotANanosecondLonger()
    {
        var age = TimeSpan.FromSeconds(1);
        var entry = Entry.Empty(1).Authoritative(Write.From(Profile, En).Put(Name, "One"), 5, 1);

        Assert.True(entry.IsFresh(Profile, En, 1_000_000_005, age));
        Assert.False(entry.IsFresh(Profile, En, 1_000_000_006, age));
    }

    [Fact]
    public void AFieldTheFirstResponseLeavesOutIsMarkedThoughItNeverHadAValue()
    {
        var entry = Entry.Empty(1).Authoritative(Write.From(Profile, En).Put(Name, "One"), 0, 1);
        Assert.True(entry.IsAuthoritative(Icon, null));

        var filled = entry.Fill(Write.From(Schedule, En).Put(Icon, "stale.png"), 1);
        Assert.Null(filled.Get(Icon, null));
    }

    [Fact]
    public void OneFetchMayWriteASharedFieldTwiceAndTheLastWriteStays()
    {
        var entry = Entry.Empty(1)
            .Authoritative(Write.From(Profile, En).Put(Icon, "first.png"), 0, 7)
            .Authoritative(Write.From(Profile, En).Put(Icon, "second.png"), 0, 7);

        Assert.Equal("second.png", entry.Get(Icon, null));
    }

    [Fact]
    public void AnOlderFetchThatAnswersLaterDoesNotMoveTheNewestOneBack()
    {
        var entry = Entry.Empty(1)
            .Authoritative(Write.From(Profile, En).Put(Icon, "new.png"), 0, 2)
            .Authoritative(Write.From(Profile, De).Put(Icon, "old.png"), 0, 1);

        Assert.Equal(2, entry.SharedFrom(Profile));
        Assert.Equal("new.png", entry.Get(Icon, null));
    }
}
