using Microsoft.CodeAnalysis;
using Oddin.OddsFeedSdk.CompatibilityTests.Api;
using Oddin.OddsFeedSdk.CompatibilityTests.Clients;

namespace Oddin.OddsFeedSdk.CompatibilityTests;

internal static class RealApi
{
    public static readonly string BaselinePath = Path.Combine(AppContext.BaseDirectory, "baseline", "Oddin.OddsFeedSdk.dll");
    public static readonly string CurrentPath = Path.Combine(AppContext.BaseDirectory, "Oddin.OddsFeedSdk.dll");

    public static readonly Lazy<ApiSurface> Baseline = new(() => ApiSurface.Read(BaselinePath));
    public static readonly Lazy<ApiSurface> Current = new(() => ApiSurface.Read(CurrentPath));
    public static readonly Lazy<string> NotYetThere = new(() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Api", "not-yet-there.txt")));
    public static readonly Lazy<string> AcceptedDifferences = new(() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Api", "accepted-differences.txt")));

    public static readonly Lazy<GenerationResult> Generation = new(() =>
        ClientGenerator.Generate(RoslynReferences.LoadAssembly(MetadataReference.CreateFromFile(BaselinePath))));

    public static readonly Lazy<IReadOnlyList<ClientPart>> HandWritten = new(() =>
        ClientGenerator.ReadHandWritten(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Clients", "ReadmeClient.cs"))));

    public static readonly Lazy<IReadOnlyList<ClientPart>> AllParts = new(() =>
        Generation.Value.Parts.Concat(HandWritten.Value).ToList());

    public static readonly Lazy<ClientCompilation> BaselineCompilation = new(() =>
        ClientHarness.Compile(AllParts.Value, BaselinePath));

    public static readonly Lazy<IReadOnlyList<PartAnalysis>> Analyses = new(() =>
        ClientHarness.Analyze(Baseline.Value, Current.Value, AllParts.Value, NotYetThere.Value, AcceptedDifferences.Value, BaselineCompilation.Value));
}
