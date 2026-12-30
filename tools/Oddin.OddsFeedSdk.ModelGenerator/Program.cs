using System.CodeDom;
using System.Xml;
using System.Xml.Schema;
using XmlSchemaClassGenerator;

namespace Oddin.OddsFeedSdk.ModelGenerator;

internal static class Program
{
    private static readonly (string Directory, string Namespace)[] Namespaces =
    [
        ("feed", "Oddin.OddsFeedSdk.AMQP.Messages"),
        ("rest", "Oddin.OddsFeedSdk.API.Models"),
    ];

    public static void Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("usage: Oddin.OddsFeedSdk.ModelGenerator <schema directory> <output directory>");
            Environment.ExitCode = 2;
            return;
        }

        var outputDirectory = args[1];
        Directory.CreateDirectory(outputDirectory);
        foreach (var (directory, ns) in Namespaces)
            Generate(Path.Combine(args[0], directory), outputDirectory, ns);
    }

    private static void Generate(string schemaDirectory, string outputDirectory, string ns)
    {
        var generator = new Generator();
        var configuration = generator.Configuration;
        configuration.NamingScheme = NamingScheme.Direct;
        configuration.OutputFolder = outputDirectory;
        configuration.DataAnnotationMode = DataAnnotationMode.None;
        // Wrapper elements stay classes, so an empty <odds/> is not lost.
        configuration.UseArrayItemAttribute = false;
        configuration.CollectionType = typeof(List<>);
        configuration.CollectionSettersMode = CollectionSettersMode.Public;
        // An unknown enumeration value must not fail the message.
        configuration.EnumAsString = true;
        configuration.GenerateSerializableAttribute = false;
        configuration.GenerateDesignerCategoryAttribute = false;
        configuration.NamespaceProvider = new NamespaceProvider { GenerateNamespace = _ => ns };
        // XmlSerializer does not check required, so every string and class member is nullable.
        configuration.MemberVisitor = (member, property) =>
        {
            if (member is CodeMemberField { Type: var type } field
                && !property.IsCollection
                && (type.BaseType == "System.String" || !type.BaseType.StartsWith("System.", StringComparison.Ordinal)))
            {
                var baseType = type.BaseType == "System.String" ? "string" : type.BaseType;
                field.Type = new CodeTypeReference(baseType + (type.ArrayRank == 1 ? "[]?" : "?"));
            }
        };
        configuration.CommentLanguages.Clear();
        configuration.CommentLanguages.Add("en");

        var files = Directory.GetFiles(schemaDirectory, "*.xsd", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var schemaSet = new XmlSchemaSet { XmlResolver = new XmlUrlResolver() };
        foreach (var schemaFile in files)
        {
            using var reader = XmlReader.Create(schemaFile);
            schemaSet.Add(null, reader);
        }
        schemaSet.Compile();
        foreach (XmlSchema schema in schemaSet.Schemas())
        {
            foreach (var type in schema.SchemaTypes.Values.OfType<XmlSchemaComplexType>())
                MakeRequiredEnumAttributesOptional(type);
            foreach (var element in schema.Elements.Values.OfType<XmlSchemaElement>())
                if (element.SchemaType is XmlSchemaComplexType type)
                    MakeRequiredEnumAttributesOptional(type);
        }
        foreach (XmlSchema schema in schemaSet.Schemas())
            schemaSet.Reprocess(schema);
        schemaSet.Compile();
        generator.Generate(schemaSet);

        var file = Path.Combine(outputDirectory, ns + ".cs");
        var text = File.ReadAllText(file);
        var namespaceIndex = text.IndexOf("namespace ", StringComparison.Ordinal);
        // CS8981 is only about the schema's lowercase type names in this generated file.
        File.WriteAllText(file, text.Insert(namespaceIndex, "#nullable enable\n#pragma warning disable CS8981\n"));
    }

    // A required enum attribute becomes optional in memory, so it gets ...Specified.
    private static void MakeRequiredEnumAttributesOptional(XmlSchemaComplexType type)
    {
        var extension = (type.ContentModel as XmlSchemaComplexContent)?.Content as XmlSchemaComplexContentExtension;
        foreach (var attribute in type.Attributes.OfType<XmlSchemaAttribute>()
                     .Concat(extension?.Attributes.OfType<XmlSchemaAttribute>() ?? []))
        {
            if (attribute.Use == XmlSchemaUse.Required
                && attribute.AttributeSchemaType is { Content: XmlSchemaSimpleTypeRestriction restriction }
                && restriction.Facets.OfType<XmlSchemaEnumerationFacet>().Any())
            {
                attribute.Use = XmlSchemaUse.Optional;
            }
        }
        VisitParticle(type.Particle);
        VisitParticle(extension?.Particle);
    }

    private static void VisitParticle(XmlSchemaObject? particle)
    {
        if (particle is XmlSchemaGroupBase group)
            foreach (var item in group.Items)
                VisitParticle(item);
        if (particle is XmlSchemaElement { SchemaType: XmlSchemaComplexType type })
            MakeRequiredEnumAttributesOptional(type);
    }
}
