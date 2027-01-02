using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The fixtures, ids and small helpers the entity view tests share.</summary>
internal static class EntityTestData
{
    internal static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    internal static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    internal static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr");
    internal static readonly URN Competitor = new("od:competitor:47214");
    internal static readonly URN Player = new("od:player:9001");
    internal static readonly URN Tournament = new("od:tournament:1042");
    internal static readonly URN Lol = new("od:sport:1");
    internal static readonly URN Cs2 = new("od:sport:2");
    internal static readonly string Profile = Fixtures.Read("rest/competitor/competitor_profile.xml");
    internal const string ProfileEn = "/v1/sports/en/competitors/od:competitor:47214/profile";
    internal const string ProfileDe = "/v1/sports/de/competitors/od:competitor:47214/profile";
    internal const string PlayerEn = "/v1/sports/en/players/od:player:9001/profile";
    internal const string PlayerDe = "/v1/sports/de/players/od:player:9001/profile";
    internal const string PlayerFr = "/v1/sports/fr/players/od:player:9001/profile";
    internal const string TournamentEn = "/v1/sports/en/tournaments/od:tournament:1042/info";
    internal const string TournamentDe = "/v1/sports/de/tournaments/od:tournament:1042/info";
    internal const string SportsEn = "/v1/sports/en/sports";
    internal const string SportsDe = "/v1/sports/de/sports";
    internal const string Cs2TournamentsEn = "/v1/sports/en/sports/od:sport:2/tournaments";
    internal const string Cs2TournamentsDe = "/v1/sports/de/sports/od:sport:2/tournaments";

    internal static string German(string profile) => profile
        .Replace("Team Alpha", "Mannschaft Alpha", StringComparison.Ordinal)
        .Replace("Czechia", "Tschechien", StringComparison.Ordinal);

    internal static string WithLength(string info) => info.Replace(
        "<sport id=\"od:sport:1\"",
        "<tournament_length start_date=\"2026-08-16\" end_date=\"2026-09-05\"/>\n        <sport id=\"od:sport:1\"",
        StringComparison.Ordinal);

    internal static string TournamentListing(int count)
    {
        var competitors = new StringBuilder();
        for (var i = 1; i <= count; i++)
        {
            competitors.Append(
                CultureInfo.InvariantCulture,
                $"<competitor id=\"od:competitor:{i}\" name=\"Team {i}\" abbreviation=\"T{i}\" underage=\"0\"/>");
        }

        return Fixtures.Read("rest/tournament_info/tournament_info.xml").Replace(
            "</tournament>",
            $"<competitors>{competitors}</competitors></tournament>",
            StringComparison.Ordinal);
    }

    internal static string CompetitorProfileUrl(int id) => $"/v1/sports/en/competitors/od:competitor:{id}/profile";

    internal static DateTime Utc(int year, int month, int day, int hour, int minute, int second) =>
        new(year, month, day, hour, minute, second, DateTimeKind.Utc);

    internal static void AssertMap<T>(IEnumerable<(CultureInfo Locale, T Value)> expected, IReadOnlyDictionary<CultureInfo, T> actual)
    {
        Assert.Equal(
            expected.Select(entry => new KeyValuePair<CultureInfo, T>(entry.Locale, entry.Value)),
            actual);
    }

    internal static void AssertMap<T>(IReadOnlyDictionary<CultureInfo, T> expected, IReadOnlyDictionary<CultureInfo, T> actual)
    {
        Assert.Equal(expected.ToArray(), actual.ToArray());
    }
}
