using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Oddin.OddsFeedSdk.CompatibilityTests.Api;

namespace Oddin.OddsFeedSdk.CompatibilityTests;

internal static class TestLibraries
{
    public static CSharpCompilation Compile(string source, string assemblyName = "Lib")
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest));
        var compilation = RoslynReferences.CreateCompilation(assemblyName, [tree], []);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Test library does not compile: " + string.Join("; ", errors.Select(e => e.ToString())));
        return compilation;
    }

    public static ApiSurface Surface(string source) => Surface(Compile(source));

    public static ApiSurface Surface(CSharpCompilation compilation) => ApiSurface.Read(compilation.ToMetadataReference());

    public static byte[] Emit(CSharpCompilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        if (!result.Success)
            throw new InvalidOperationException("Test library does not emit: " + string.Join("; ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return stream.ToArray();
    }
}
