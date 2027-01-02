using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Entity;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The fields each endpoint owns and always sends, listed by name.</summary>
public class FieldsTest
{
    [Fact]
    public void EveryMatchEndpointDeclaresTheFieldsItOwnsAndAlwaysSends()
    {
        AssertEndpoint(
            MatchFields.Summary,
            "match summary",
            [
                "name",
                "sport id",
                "scheduled time",
                "scheduled end time",
                "live odds availability",
                "competitors",
                "tournament id",
                "extra info",
            ],
            []);
        AssertEndpoint(MatchFields.FixtureOfMatch, "fixture", [], []);
        AssertEndpoint(MatchFields.Schedule, "schedule", [], []);
        AssertEndpoint(
            MatchFields.Fixture,
            "fixture",
            ["start time", "fixture extra info", "tv channels"],
            []);
    }

    [Fact]
    public void EveryProfileEndpointDeclaresTheFieldsItOwnsAndAlwaysSends()
    {
        AssertEndpoint(
            ProfileFields.CompetitorProfile,
            "competitor profile",
            [
                "competitor name",
                "competitor abbreviation",
                "country",
                "country code",
                "virtual",
                "underage",
                "icon path",
                "players",
                "competitor sports",
            ],
            ["competitor name", "competitor abbreviation", "underage", "players"]);
        AssertEndpoint(ProfileFields.TeamListed, "competitor, as listed", [], []);
        AssertEndpoint(
            ProfileFields.PlayerProfile,
            "player profile",
            ["player name", "full name", "player sport", "player underage"],
            ["player name", "player sport"]);
        AssertEndpoint(ProfileFields.PlayerListed, "player, as listed", [], []);
        AssertEndpoint(
            ProfileFields.TournamentInfo,
            "tournament info",
            [
                "tournament name",
                "tournament abbreviation",
                "tournament sport id",
                "tournament scheduled time",
                "tournament scheduled end time",
                "start date",
                "end date",
                "risk tier",
                "tournament icon path",
                "tournament competitors",
            ],
            ["tournament name", "tournament sport id", "risk tier"]);
        AssertEndpoint(ProfileFields.TournamentListed, "tournament, as listed", [], []);
        AssertEndpoint(
            ProfileFields.SportList,
            "sport list",
            ["sport name", "sport abbreviation", "sport icon path"],
            ["sport name", "sport abbreviation", "sport icon path"]);
        AssertEndpoint(ProfileFields.SportTournamentList, "sport tournaments", ["sport tournaments"], []);
        AssertEndpoint(ProfileFields.SportListed, "sport, as listed", [], []);
    }

    private static void AssertEndpoint(
        Endpoint endpoint,
        string name,
        IEnumerable<string> authoritativeFor,
        IEnumerable<string> alwaysSent)
    {
        Assert.Equal(name, endpoint.Name);
        Assert.Equal(
            authoritativeFor.Order(StringComparer.Ordinal),
            endpoint.AuthoritativeFor.Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            alwaysSent.Order(StringComparer.Ordinal),
            endpoint.AlwaysSent.Select(field => field.Name).Order(StringComparer.Ordinal));
    }
}
