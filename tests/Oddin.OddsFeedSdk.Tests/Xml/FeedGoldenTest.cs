using System.Xml.Schema;
using System.Xml.Serialization;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Xml;

public class FeedGoldenTest
{
    private static readonly Dictionary<string, Type> Classes = new(StringComparer.Ordinal)
    {
        ["alive"] = typeof(alive),
        ["bet_cancel"] = typeof(bet_cancel),
        ["bet_settlement"] = typeof(bet_settlement),
        ["bet_stop"] = typeof(bet_stop),
        ["fixture_change"] = typeof(fixture_change),
        ["odds_change"] = typeof(odds_change),
        ["rollback_bet_cancel"] = typeof(rollback_bet_cancel),
        ["rollback_bet_settlement"] = typeof(rollback_bet_settlement),
        ["snapshot_complete"] = typeof(snapshot_complete),
    };

    private static readonly Lazy<XmlSchemaSet> Schema = new(() =>
        XmlFixtures.Schema(Path.Combine(XmlFixtures.Vendored(), "schema", "feed")));

    private static string Fixtures => Path.Combine(XmlFixtures.Vendored(), "test", "fixtures", "feed");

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
        Assert.Equal(19, compared);
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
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
}
