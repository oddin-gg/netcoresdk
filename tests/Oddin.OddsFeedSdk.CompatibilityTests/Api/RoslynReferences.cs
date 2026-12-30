using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Oddin.OddsFeedSdk.CompatibilityTests.Api;

internal static class RoslynReferences
{
    private static readonly Lazy<List<MetadataReference>> Runtime = new(LoadRuntime);

    public static IReadOnlyList<MetadataReference> RuntimeReferences => Runtime.Value;

    public static CSharpCompilation CreateCompilation(
        string assemblyName,
        IEnumerable<SyntaxTree> trees,
        IEnumerable<MetadataReference> extraReferences)
    {
        var references = new List<MetadataReference>(RuntimeReferences);
        references.AddRange(extraReferences);
        return CSharpCompilation.Create(
            assemblyName,
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    public static IAssemblySymbol LoadAssembly(MetadataReference reference)
    {
        var references = new List<MetadataReference>(RuntimeReferences) { reference };
        var compilation = CSharpCompilation.Create("Load", references: references);
        return compilation.GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol
            ?? throw new InvalidOperationException("The reference is not an assembly: " + reference.Display);
    }

    private static List<MetadataReference> LoadRuntime()
    {
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;
        var list = new List<MetadataReference>();
        foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            // The SDK under test must never come in through the runtime list.
            if (string.Equals(Path.GetFileName(path), "Oddin.OddsFeedSdk.dll", StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(MetadataReference.CreateFromFile(path));
        }
        return list;
    }
}
