using System.Xml.Linq;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Xml;

public class XmlFixturesTests
{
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
    public void AllVendoredFixturesAreThere()
    {
        var fixtures = Path.Combine(XmlFixtures.Vendored(), "test", "fixtures");
        Assert.Equal(43, Directory.GetFiles(fixtures, "*.xml", SearchOption.AllDirectories).Length);
    }
}
