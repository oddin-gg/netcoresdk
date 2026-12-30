using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using System.Xml.Serialization;

namespace Oddin.OddsFeedSdk.Tests.Xml;

internal static class XmlFixtures
{
    public static string Vendored() => Path.Combine(AppContext.BaseDirectory, "oddsfeedschema");

    public static IReadOnlyList<string> XmlFiles(string directory) =>
        Directory.GetFiles(directory, "*.xml")
            .Order(StringComparer.Ordinal)
            .ToList();

    public static XmlSchemaSet Schema(string directory)
    {
        var schemaSet = new XmlSchemaSet { XmlResolver = new XmlUrlResolver() };
        foreach (var file in Directory.GetFiles(directory, "*.xsd").Order(StringComparer.Ordinal))
        {
            using var reader = XmlReader.Create(file);
            schemaSet.Add(null, reader);
        }
        schemaSet.Compile();
        return schemaSet;
    }

    public static object Deserialize(
        string fixture,
        XmlSerializer serializer,
        XmlSchemaSet schema,
        List<string> unknown,
        List<string> validationErrors)
    {
        using var stream = File.OpenRead(fixture);
        return Deserialize(stream, serializer, schema, unknown, validationErrors);
    }

    public static object Deserialize(
        Stream fixture,
        XmlSerializer serializer,
        XmlSchemaSet schema,
        List<string> unknown,
        List<string> validationErrors)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            ValidationType = ValidationType.Schema,
            Schemas = schema,
        };
        settings.ValidationFlags |= XmlSchemaValidationFlags.ReportValidationWarnings;
        settings.ValidationEventHandler += (_, e) => validationErrors.Add(e.Message);
        var events = new XmlDeserializationEvents
        {
            OnUnknownNode = (_, e) => unknown.Add($"node {e.NodeType} {e.Name} at line {e.LineNumber}"),
            OnUnknownAttribute = (_, e) => unknown.Add($"attribute {e.Attr.Name} at line {e.LineNumber}"),
            OnUnknownElement = (_, e) => unknown.Add($"element {e.Element.Name} at line {e.LineNumber}"),
        };
        using var reader = XmlReader.Create(fixture, settings);
        return serializer.Deserialize(reader, events)!;
    }

    public static void CompareWrittenBack(
        string fixture,
        object decoded,
        XmlSerializer serializer,
        string where,
        List<string> differences)
    {
        var expected = Load(fixture);
        var written = new XDocument();
        using (var writer = written.CreateWriter())
            serializer.Serialize(writer, decoded);
        if (written.Root is null)
        {
            differences.Add(where + ": nothing was written back");
            return;
        }
        Compare(expected, written.Root, where, differences);
    }

    internal static void Compare(XElement expected, XElement actual, string where, List<string> differences)
    {
        var path = where + " <" + expected.Name.LocalName + ">";
        if (!string.Equals(expected.Name.LocalName, actual.Name.LocalName, StringComparison.Ordinal))
        {
            differences.Add(path + ": written back as <" + actual.Name.LocalName + ">");
            return;
        }

        var want = Attributes(expected);
        var got = Attributes(actual);
        foreach (var (name, value) in want)
        {
            if (!got.TryGetValue(name, out var actualValue))
                differences.Add(path + " @" + name + ": lost");
            else if (!SameValue(value, actualValue))
                differences.Add(path + " @" + name + ": " + value + " came back as " + actualValue);
        }
        foreach (var name in got.Keys.Where(name => !want.ContainsKey(name)))
            differences.Add(path + " @" + name + ": appeared");

        var wantChildren = expected.Elements().ToList();
        var gotChildren = actual.Elements().ToList();
        if (wantChildren.Count != gotChildren.Count)
        {
            differences.Add(path + ": " + wantChildren.Count + " child elements came back as " + gotChildren.Count);
            return;
        }
        if (wantChildren.Count == 0 && !string.Equals(Text(expected), Text(actual), StringComparison.Ordinal))
            differences.Add(path + ": text " + Text(expected) + " came back as " + Text(actual));
        for (var i = 0; i < wantChildren.Count; i++)
            Compare(wantChildren[i], gotChildren[i], path, differences);
    }

    internal static bool SameValue(string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.Ordinal))
            return true;
        return decimal.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var expectedNumber)
            && decimal.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var actualNumber)
            && expectedNumber == actualNumber;
    }

    private static XElement Load(string fixture)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(fixture, settings);
        return XDocument.Load(reader).Root!;
    }

    private static Dictionary<string, string> Attributes(XElement element)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
                continue;
            attributes[attribute.Name.LocalName] = attribute.Value;
        }
        return attributes;
    }

    private static string Text(XElement element) => element.Value.Trim();
}
