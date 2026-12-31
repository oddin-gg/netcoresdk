using System.Reflection;
using System.Xml.Schema;
using System.Xml.Serialization;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Internal.Xml;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Xml;

public class RestGoldenTest
{
    private static readonly Dictionary<string, Type> Classes = new(StringComparer.Ordinal)
    {
        ["competitor"] = typeof(competitorProfileEndpoint),
        ["error"] = typeof(errorResponse),
        ["fixture_changes"] = typeof(fixtureChangesEndpoint),
        ["fixtures_fixture"] = typeof(fixturesEndpoint),
        ["heroes"] = typeof(heroes),
        ["markets"] = typeof(market_descriptions),
        ["match_status"] = typeof(match_status_descriptions),
        ["match_summary"] = typeof(matchSummaryEndpoint),
        ["player"] = typeof(playerProfileEndpoint),
        ["producers"] = typeof(producers),
        ["replay_content"] = typeof(replayEndpoint),
        ["replay_status"] = typeof(replayStatusEndpoint),
        ["schedule"] = typeof(scheduleEndpoint),
        ["sport_tournaments"] = typeof(sportTournaments),
        ["sports"] = typeof(sportsEndpoint),
        ["tournament_info"] = typeof(tournamentInfo),
        ["tournament_schedule"] = typeof(tournamentSchedule),
        ["tournaments"] = typeof(datetournaments),
        ["void_reasons"] = typeof(void_reasons),
        ["whoami"] = typeof(bookmakerDetail),
    };

    private static readonly Lazy<XmlSchemaSet> Schema = new(() =>
        XmlFixtures.Schema(Path.Combine(XmlFixtures.Vendored(), "schema", "rest")));

    private static string Fixtures => Path.Combine(XmlFixtures.Vendored(), "test", "fixtures", "rest");

    [Fact]
    public void EveryFixtureDecodesToWhatItSays()
    {
        var differences = new List<string>();
        var compared = 0;
        foreach (var (directory, type) in Classes)
        {
            var files = XmlFixtures.XmlFiles(Path.Combine(Fixtures, directory));
            Assert.NotEmpty(files);
            var serializer = new XmlSerializer(type);
            foreach (var fixture in files)
            {
                compared++;
                var name = directory + "/" + Path.GetFileName(fixture);
                try
                {
                    var unknown = new List<string>();
                    var invalid = new List<string>();
                    var decoded = XmlFixtures.Deserialize(fixture, serializer, Schema.Value, unknown, invalid);
                    differences.AddRange(unknown.Select(message => name + ": unknown " + message));
                    differences.AddRange(invalid.Select(message => name + ": invalid " + message));
                    XmlFixtures.CompareWrittenBack(fixture, decoded, serializer, name, differences);
                }
                catch (Exception exception)
                {
                    differences.Add(name + ": " + exception.GetType().Name + " " + exception.Message);
                }
            }
        }
        Assert.Equal(24, compared);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    [Fact]
    public void EveryFixtureDecodesStrictlyToItsClass()
    {
        var decoded = new List<string>();
        foreach (var (directory, type) in Classes)
        {
            var files = XmlFixtures.XmlFiles(Path.Combine(Fixtures, directory));
            Assert.NotEmpty(files);
            var serializer = new XmlSerializer(type);
            foreach (var fixture in files)
            {
                var name = directory + "/" + Path.GetFileName(fixture);
                var body = File.ReadAllBytes(fixture);
                var unknown = new List<string>();
                var invalid = new List<string>();
                using (var stream = new MemoryStream(body))
                {
                    var strict = XmlFixtures.Deserialize(stream, serializer, Schema.Value, unknown, invalid);
                    Assert.True(unknown.Count == 0, name + ": unknown " + string.Join("; ", unknown));
                    Assert.True(invalid.Count == 0, name + ": invalid " + string.Join("; ", invalid));
                    Assert.True(type.IsInstanceOfType(strict), name + ": strict decoded to " + strict?.GetType().Name);
                }

                var lenient = Decode(type, body);
                Assert.True(type.IsInstanceOfType(lenient), name + ": lenient decoded to " + lenient?.GetType().Name);
                decoded.Add(name);
            }
        }

        Assert.True(decoded.Count > Classes.Count);
    }

    [Fact]
    public void EveryFixtureDirectoryIsCovered()
    {
        var directories = Directory.GetDirectories(Fixtures)
            .Select(directory => Path.GetFileName(directory)!)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(Classes.Keys.Order(StringComparer.Ordinal), directories);
    }

    private static object Decode(Type type, byte[] body)
    {
        var method = typeof(RestDecoder).GetMethod(
            nameof(RestDecoder.Decode),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        return method.MakeGenericMethod(type).Invoke(null, [body])!;
    }
}
