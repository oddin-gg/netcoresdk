using System.Xml.Schema;
using System.Xml.Serialization;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.Internal.Xml;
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

                var lenient = FeedDecoder.Decode(body);
                Assert.True(type.IsInstanceOfType(lenient), name + ": lenient decoded to " + lenient.GetType().Name);
                var differences = new List<string>();
                XmlFixtures.CompareWrittenBack(fixture, lenient, serializer, name, differences);
                Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
                decoded.Add(name);
            }
        }

        Assert.True(decoded.Count > Classes.Count);
    }

    [Fact]
    public void AnAliveCarriesItsProducerTimeAndSubscription()
    {
        var alive = (alive)FeedDecoder.Decode(File.ReadAllBytes(Path.Combine(Fixtures, "alive/alive.xml")));
        Assert.Equal(1, alive.product);
        Assert.Equal(1777832981632L, alive.timestamp);
        Assert.Equal(1, alive.subscribed);
    }

    [Fact]
    public void ASnapshotCompleteCarriesItsRequest()
    {
        var complete = (snapshot_complete)FeedDecoder.Decode(
            File.ReadAllBytes(Path.Combine(Fixtures, "snapshot_complete/snapshot_complete.xml")));
        Assert.Equal(1, complete.product);
        Assert.Equal(712L, complete.request_id);
        Assert.Equal(1777832981632L, complete.timestamp);
    }
}
