using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using System.Xml.Serialization;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Xml;

public class XmlFixturesTests
{
    [XmlRoot("unknown")]
    public class UnknownRoot
    {
    }

    private static List<string> Compare(string expected, string actual)
    {
        var differences = new List<string>();
        XmlFixtures.Compare(XElement.Parse(expected), XElement.Parse(actual), "fixture", differences);
        return differences;
    }

    [Fact]
    public void ALostAttributeIsReported()
    {
        Assert.Contains(Compare("<a x=\"1\"/>", "<a/>"), difference => difference.Contains("@x: lost", StringComparison.Ordinal));
    }

    [Fact]
    public void ALostElementIsReported()
    {
        Assert.Contains(Compare("<a><b/></a>", "<a/>"), difference => difference.Contains("child elements came back as", StringComparison.Ordinal));
    }

    [Fact]
    public void TwoChildrenSwappedAreReported()
    {
        Assert.Contains(Compare("<a><b/><c/></a>", "<a><c/><b/></a>"), difference => difference.Contains("written back as <c>", StringComparison.Ordinal));
    }

    [Fact]
    public void AChangedValueIsReported()
    {
        Assert.Contains(Compare("<a x=\"1\"/>", "<a x=\"2\"/>"), difference => difference.Contains("came back as 2", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAddedElementIsReported()
    {
        Assert.Contains(Compare("<a/>", "<a><b/></a>"), difference => difference.Contains("child elements came back as", StringComparison.Ordinal));
    }

    [Fact]
    public void NumbersCompareAsNumbers()
    {
        Assert.Empty(Compare("<a x=\"0.50\"/>", "<a x=\"0.5\"/>"));
    }

    [Fact]
    public void AnAppearedAttributeIsReported()
    {
        Assert.Contains(Compare("<a/>", "<a x=\"1\"/>"), difference => difference.Contains("@x: appeared", StringComparison.Ordinal));
    }

    [Fact]
    public void AChangedTextIsReported()
    {
        Assert.Contains(Compare("<a>one</a>", "<a>two</a>"), difference => difference.Contains("text one came back as two", StringComparison.Ordinal));
    }

    [Fact]
    public void AnInvalidDocumentIsReported()
    {
        var schema = XmlFixtures.Schema(Path.Combine(XmlFixtures.Vendored(), "schema", "feed"));
        var errors = new List<string>();
        using var document = new MemoryStream(Encoding.UTF8.GetBytes("<odds_change product=\"1\" timestamp=\"1\"/>"));
        XmlFixtures.Deserialize(document, new XmlSerializer(typeof(odds_change)), schema, new List<string>(), errors);

        Assert.Contains(errors, error => error.Contains("event_id", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUndeclaredRootIsReported()
    {
        var schema = XmlFixtures.Schema(Path.Combine(XmlFixtures.Vendored(), "schema", "feed"));
        var errors = new List<string>();
        using var document = new MemoryStream(Encoding.UTF8.GetBytes("<unknown/>"));
        XmlFixtures.Deserialize(document, new XmlSerializer(typeof(UnknownRoot)), schema, new List<string>(), errors);

        Assert.Contains(errors, error => error.Contains("unknown", StringComparison.Ordinal));
    }

    [Fact]
    public void AValidationWarningIsReported()
    {
        using var lax = XmlReader.Create(new StringReader(
            "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">" +
            "<xs:element name=\"unknown\"><xs:complexType><xs:sequence>" +
            "<xs:any processContents=\"lax\"/>" +
            "</xs:sequence></xs:complexType></xs:element></xs:schema>"));
        var schema = new XmlSchemaSet();
        schema.Add(null, lax);
        var errors = new List<string>();
        using var document = new MemoryStream(Encoding.UTF8.GetBytes("<unknown><extra/></unknown>"));
        XmlFixtures.Deserialize(document, new XmlSerializer(typeof(UnknownRoot)), schema, new List<string>(), errors);

        Assert.Contains(errors, error => error.Contains("extra", StringComparison.Ordinal));
    }

    [Fact]
    public void AllVendoredFixturesAreThere()
    {
        var fixtures = Path.Combine(XmlFixtures.Vendored(), "test", "fixtures");
        Assert.Equal(43, Directory.GetFiles(fixtures, "*.xml", SearchOption.AllDirectories).Length);
    }
}
