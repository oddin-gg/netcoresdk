using Microsoft.CodeAnalysis;
using Oddin.OddsFeedSdk.CompatibilityTests.Api;
using Oddin.OddsFeedSdk.CompatibilityTests.Clients;
using Xunit;

namespace Oddin.OddsFeedSdk.CompatibilityTests;

public class CompatibilityClientTests
{
    private static readonly string[] ExpectedSkippedInterfaces =
    [
        "Oddin.OddsFeedSdk.Managers.Abstractions.IProducerManager",
    ];

    [Fact]
    public void RealPartsCompileAgainst1139AndImplementingClassesAreEnough()
    {
        var compilation = RealApi.BaselineCompilation.Value;
        Assert.True(compilation.Errors.Count == 0, string.Join(Environment.NewLine, compilation.Errors));
        var generation = RealApi.Generation.Value;
        var implementing = generation.Parts.Count(p => p.Kind == PartKind.Implementing);
        Assert.True(implementing >= 69, $"expected at least 69 implementing classes, got {implementing}");
        Assert.Equal(90, generation.Parts.Count(p => p.Kind == PartKind.Derived));
        Assert.Equal(88, generation.Parts.Count(p => p.Kind == PartKind.ConstructorCall));
        Assert.Equal(ExpectedSkippedInterfaces, generation.SkippedInterfaces);
        Assert.DoesNotContain(generation.Parts, p => p.Name.Contains("IProducerManager", StringComparison.Ordinal));
    }

    [Fact]
    public void ControlRunWith1139ItselfRunsEveryPart()
    {
        var baseline = RealApi.Baseline.Value;
        var parts = RealApi.AllParts.Value;
        var compilation = RealApi.BaselineCompilation.Value;
        Assert.True(compilation.Errors.Count == 0, string.Join(Environment.NewLine, compilation.Errors));
        var analyses = ClientHarness.Analyze(baseline, baseline, parts, "# empty\n", "# empty\n", compilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(compilation, analyses, RealApi.BaselinePath, allowMissingForeignDependencies: true);
        Assert.Equal(
            [
                "ReadmeConfiguration: System.Configuration.ConfigurationManager",
                "ReadmeSubscribe: System.Configuration.ConfigurationManager",
            ],
            outcome.Run.AcceptedMissingDependencies);
        Assert.Empty(outcome.CompileFailures);
        Assert.True(outcome.Run.Failures.Count == 0, string.Join(Environment.NewLine, outcome.Run.Failures));
        Assert.Equal(analyses.Select(a => a.Part.Name), outcome.Run.RanParts);
    }

    [Fact]
    public void RealActivePartsCompileAndRunAgainst20()
    {
        var analyses = RealApi.Analyses.Value;
        var active = analyses.Where(a => a.Status == PartStatus.Active).ToList();
        Assert.DoesNotContain(analyses, a => a.Status == PartStatus.AcceptedChange);
        var outcome = ClientHarness.Verify(RealApi.BaselineCompilation.Value, active, RealApi.CurrentPath, allowMissingForeignDependencies: false);
        Assert.Empty(outcome.CompileFailures);
        Assert.True(outcome.Run.Failures.Count == 0, string.Join(Environment.NewLine, outcome.Run.Failures));
        Assert.Equal(active.Select(a => a.Part.Name), outcome.Run.RanParts);
    }

    [Fact]
    public void PartWaitsBecomesActiveAndIsLeftOut()
    {
        const string oldSource = "namespace N; public interface IFoo { int A { get; } }";
        const string newMissing = "namespace N; public interface IFoo { }";
        const string newPresent = "namespace N; public interface IFoo { int A { get; } }";

        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var newMissingCompilation = TestLibraries.Compile(newMissing, "Lib");
        var newPresentCompilation = TestLibraries.Compile(newPresent, "Lib");
        var oldSurface = TestLibraries.Surface(oldCompilation);
        var newMissingSurface = TestLibraries.Surface(newMissingCompilation);
        var newPresentSurface = TestLibraries.Surface(newPresentCompilation);
        var generation = ClientGenerator.Generate(RoslynReferences.LoadAssembly(oldCompilation.ToMetadataReference()));
        var baselineCompilation = ClientHarness.Compile(generation.Parts, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);

        var line = oldSurface.Lines.Single(l => l.Contains("IFoo property", StringComparison.Ordinal));

        var waiting = ClientHarness.Analyze(oldSurface, newMissingSurface, generation.Parts, $"#\n{line}\n", "#\n", baselineCompilation);
        Assert.Contains(waiting, a => a.Part.Kind == PartKind.Implementing && a.Status == PartStatus.Waiting);
        Assert.DoesNotContain(waiting, a => a.Status == PartStatus.Active);

        var active = ClientHarness.Analyze(oldSurface, newPresentSurface, generation.Parts, "#\n", "#\n", baselineCompilation);
        Assert.All(active, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(baselineCompilation, active, TestLibraries.Emit(newPresentCompilation), allowMissingForeignDependencies: false);
        Assert.Empty(outcome.CompileFailures);
        Assert.Empty(outcome.Run.Failures);

        var leftOut = ClientHarness.Analyze(oldSurface, newMissingSurface, generation.Parts, "#\n", $"#\nremoved | {line} | reason\n", baselineCompilation);
        var implementing = leftOut.Single(a => a.Part.Kind == PartKind.Implementing);
        Assert.Equal(PartStatus.LeftOut, implementing.Status);

        var handWritten = ClientGenerator.ReadHandWritten(
            "public static class UseIt { public static void Run() { N.IFoo f = null; int a = f.A; } }");
        var handCompilation = ClientHarness.Compile(handWritten, oldCompilation.ToMetadataReference());
        Assert.Empty(handCompilation.Errors);
        var handAnalysis = ClientHarness.Analyze(oldSurface, newMissingSurface, handWritten, "#\n", $"#\nremoved | {line} | reason\n", handCompilation);
        Assert.Equal(PartStatus.AcceptedChange, handAnalysis.Single().Status);
    }

    [Fact]
    public void ChangedEntryLeavesGeneratedPartOutAndFailsHandWrittenPart()
    {
        const string oldSource = "namespace N; public interface IFoo { int A { get; } }";
        const string newSource = "namespace N; public interface IFoo { long A { get; } }";
        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var newCompilation = TestLibraries.Compile(newSource, "Lib");
        var oldSurface = TestLibraries.Surface(oldCompilation);
        var newSurface = TestLibraries.Surface(newCompilation);
        var generation = ClientGenerator.Generate(RoslynReferences.LoadAssembly(oldCompilation.ToMetadataReference()));
        var baselineCompilation = ClientHarness.Compile(generation.Parts, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var oldLine = oldSurface.Lines.Single(l => l.Contains("IFoo property", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("IFoo property", StringComparison.Ordinal));
        var accepted = $"#\nchanged | {oldLine} | {newLine} | type changed\n";
        var analyses = ClientHarness.Analyze(oldSurface, newSurface, generation.Parts, "#\n", accepted, baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.LeftOut, a.Status));

        var handWritten = ClientGenerator.ReadHandWritten(
            "public static class UseIt { public static void Run() { N.IFoo f = null; int a = f.A; } }");
        var handCompilation = ClientHarness.Compile(handWritten, oldCompilation.ToMetadataReference());
        Assert.Empty(handCompilation.Errors);
        var handAnalysis = ClientHarness.Analyze(oldSurface, newSurface, handWritten, "#\n", accepted, handCompilation);
        Assert.Equal(PartStatus.AcceptedChange, handAnalysis.Single().Status);
    }

    [Fact]
    public void MemberRemovedBehindTheProgramsBackFails()
    {
        const string oldSource = "namespace N; public interface IFoo { int A { get; } } public class Foo : IFoo { public int A => 1; }";
        const string newSource = "namespace N; public interface IFoo { } public class Foo : IFoo { public int A => 1; }";

        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var newCompilation = TestLibraries.Compile(newSource, "Lib");
        var oldSurface = TestLibraries.Surface(oldCompilation);
        var newSurface = TestLibraries.Surface(newCompilation);
        var handWritten = ClientGenerator.ReadHandWritten(
            "public static class UseIt { public static void Run() { N.IFoo f = new N.Foo(); int a = f.A; } }");
        var baselineCompilation = ClientHarness.Compile(handWritten, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = ClientHarness.Analyze(oldSurface, newSurface, handWritten, "#\n", "#\n", baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(newCompilation), allowMissingForeignDependencies: false);
        Assert.NotEmpty(outcome.Run.Failures);
    }

    [Fact]
    public void NewAbstractInterfaceMemberFails()
    {
        const string oldSource = "namespace N; public interface IFoo { int A { get; } }";
        const string newSource = "namespace N; public interface IFoo { int A { get; } int B { get; } }";

        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var newCompilation = TestLibraries.Compile(newSource, "Lib");
        var oldSurface = TestLibraries.Surface(oldCompilation);
        var newSurface = TestLibraries.Surface(newCompilation);
        var generation = ClientGenerator.Generate(RoslynReferences.LoadAssembly(oldCompilation.ToMetadataReference()));
        var baselineCompilation = ClientHarness.Compile(generation.Parts, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = ClientHarness.Analyze(oldSurface, newSurface, generation.Parts, "#\n", "#\n", baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(newCompilation), allowMissingForeignDependencies: false);
        Assert.NotEmpty(outcome.CompileFailures);
        Assert.NotEmpty(outcome.Run.Failures);
        Assert.Contains(outcome.Run.Failures, f => f.Contains("Impl_", StringComparison.Ordinal));
    }

    [Fact]
    public void DerivedPartRunsAndFailsWhenTheBaseBreaks()
    {
        const string oldSource =
            "namespace N; public interface I { int P { get; } void M(int a); void M<T>(int a); } " +
            "public abstract class A : I { protected A() { } public abstract int X { get; } public abstract void N(); public abstract int P { get; } public void M(int a) { } public abstract void M<T>(int a); } " +
            "public abstract class B { protected B() { } public abstract void O(int a); public abstract void O<T>(int a); }";
        const string sealedSource =
            "namespace N; public interface I { int P { get; } void M(int a); void M<T>(int a); } " +
            "public sealed class A : I { protected A() { } public int X => 1; public void N() { } public int P => 1; public void M(int a) { } public void M<T>(int a) { } } " +
            "public abstract class B { protected B() { } public abstract void O(int a); public abstract void O<T>(int a); }";
        const string noProtectedCtorSource =
            "namespace N; public interface I { int P { get; } void M(int a); void M<T>(int a); } " +
            "public abstract class A : I { internal A() { } public abstract int X { get; } public abstract void N(); public abstract int P { get; } public void M(int a) { } public abstract void M<T>(int a); } " +
            "public abstract class B { protected B() { } public abstract void O(int a); public abstract void O<T>(int a); }";
        const string addedAbstractSource =
            "namespace N; public interface I { int P { get; } void M(int a); void M<T>(int a); } " +
            "public abstract class A : I { protected A() { } public abstract int X { get; } public abstract void N(); public abstract int P { get; } public abstract void Added(); public void M(int a) { } public abstract void M<T>(int a); } " +
            "public abstract class B { protected B() { } public abstract void O(int a); public abstract void O<T>(int a); }";

        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var oldSurface = TestLibraries.Surface(oldCompilation);
        var generation = ClientGenerator.Generate(RoslynReferences.LoadAssembly(oldCompilation.ToMetadataReference()));
        Assert.Contains(generation.Parts, p => p.Name == "Derived_N_A");
        Assert.Contains(generation.Parts, p => p.Name == "Derived_N_B");
        var baselineCompilation = ClientHarness.Compile(generation.Parts, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = ClientHarness.Analyze(oldSurface, oldSurface, generation.Parts, "#\n", "#\n", baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var clean = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(oldCompilation), allowMissingForeignDependencies: false);
        Assert.Empty(clean.CompileFailures);
        Assert.Empty(clean.Run.Failures);

        var sealedOutcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(TestLibraries.Compile(sealedSource, "Lib")), allowMissingForeignDependencies: false);
        Assert.Contains(sealedOutcome.Run.Failures, f => f.Contains("Derived_N_A", StringComparison.Ordinal));

        var noCtorOutcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(TestLibraries.Compile(noProtectedCtorSource, "Lib")), allowMissingForeignDependencies: false);
        Assert.Contains(noCtorOutcome.Run.Failures, f => f.Contains("Derived_N_A", StringComparison.Ordinal));

        var addedAbstractOutcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(TestLibraries.Compile(addedAbstractSource, "Lib")), allowMissingForeignDependencies: false);
        Assert.Contains(addedAbstractOutcome.Run.Failures, f => f.Contains("Derived_N_A", StringComparison.Ordinal));
    }

    [Fact]
    public void GenericParameterUsesItsConstraintTypeWhenNoImplementationExists()
    {
        const string source = "namespace N; public interface ISportEvent { internal void Lock(); } public interface IEventMessage<T> where T : ISportEvent { }";
        var compilation = TestLibraries.Compile(source, "Lib");
        var surface = TestLibraries.Surface(compilation);
        var generation = ClientGenerator.Generate(RoslynReferences.LoadAssembly(compilation.ToMetadataReference()));
        var baselineCompilation = ClientHarness.Compile(generation.Parts, compilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = ClientHarness.Analyze(surface, surface, generation.Parts, "#\n", "#\n", baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(compilation), allowMissingForeignDependencies: false);
        Assert.Empty(outcome.CompileFailures);
        Assert.Empty(outcome.Run.Failures);
    }

    [Fact]
    public void FileLoadExceptionFailsAGeneratedPart()
    {
        const string source =
            "namespace N; public sealed class C { public C() { throw new System.IO.FileLoadException(\"load\"); } } " +
            "public sealed class D { public D() { throw new System.InvalidOperationException(\"outer\", new System.IO.FileLoadException(\"inner\")); } }";
        var compilation = TestLibraries.Compile(source, "Lib");
        var surface = TestLibraries.Surface(compilation);
        var generation = ClientGenerator.Generate(RoslynReferences.LoadAssembly(compilation.ToMetadataReference()));
        var baselineCompilation = ClientHarness.Compile(generation.Parts, compilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = ClientHarness.Analyze(surface, surface, generation.Parts, "#\n", "#\n", baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(compilation), allowMissingForeignDependencies: false);
        Assert.Empty(outcome.CompileFailures);
        Assert.Contains(outcome.Run.Failures, f => f.Contains("Ctor_N_C", StringComparison.Ordinal) && f.Contains("FileLoadException", StringComparison.Ordinal));
        Assert.Contains(outcome.Run.Failures, f => f.Contains("Ctor_N_D", StringComparison.Ordinal) && f.Contains("FileLoadException", StringComparison.Ordinal));
    }

    [Fact]
    public void VerifyFailsInRunStepOnlyForBinaryBreakingChange()
    {
        const string oldSource = "namespace N; public class C { public int M(int a) => a; }";
        const string newSource = "namespace N; public class C { public int M(int a, int b = 0) => a + b; }";
        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var newCompilation = TestLibraries.Compile(newSource, "Lib");
        var handWritten = ClientGenerator.ReadHandWritten(
            "public static class UseIt { public static void Run() { int x = new N.C().M(1); } }");
        var baselineCompilation = ClientHarness.Compile(handWritten, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = new[] { new PartAnalysis(handWritten.Single(), [], PartStatus.Active) };
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(newCompilation), allowMissingForeignDependencies: false);
        Assert.Empty(outcome.CompileFailures);
        Assert.NotEmpty(outcome.Run.Failures);
    }

    [Fact]
    public void VerifyFailsInCompileStepOnlyForSourceBreakingChange()
    {
        const string oldSource = "namespace N; public class C { public int M(int first) => first; }";
        const string newSource = "namespace N; public class C { public int M(int second) => second; }";
        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var newCompilation = TestLibraries.Compile(newSource, "Lib");
        var handWritten = ClientGenerator.ReadHandWritten(
            "public static class UseIt { public static void Run() { int x = new N.C().M(first: 1); } }");
        var baselineCompilation = ClientHarness.Compile(handWritten, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = new[] { new PartAnalysis(handWritten.Single(), [], PartStatus.Active) };
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(newCompilation), allowMissingForeignDependencies: false);
        Assert.NotEmpty(outcome.CompileFailures);
        Assert.Empty(outcome.Run.Failures);
    }

    [Fact]
    public void ConstructorCallPartRunsEveryConstructorAfterAnException()
    {
        const string oldSource =
            "namespace N; public sealed class C { public C(int a) { throw new System.ArgumentException(\"bad\"); } public C(string b) { throw new System.MissingMethodException(\"gone\"); } }";
        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var oldSurface = TestLibraries.Surface(oldCompilation);
        var generation = ClientGenerator.Generate(RoslynReferences.LoadAssembly(oldCompilation.ToMetadataReference()));
        var baselineCompilation = ClientHarness.Compile(generation.Parts, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = ClientHarness.Analyze(oldSurface, oldSurface, generation.Parts, "#\n", "#\n", baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(oldCompilation), allowMissingForeignDependencies: false);
        Assert.Empty(outcome.CompileFailures);
        Assert.Contains(outcome.Run.Failures, f => f.Contains("MissingMethodException", StringComparison.Ordinal));
    }

    [Fact]
    public void AccessExceptionOfAGeneratedPartFails()
    {
        const string oldSource = "namespace N; public sealed class C { public C() { } }";
        const string newSource = "namespace N; public sealed class C { private C() { } }";
        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var newCompilation = TestLibraries.Compile(newSource, "Lib");
        var oldSurface = TestLibraries.Surface(oldCompilation);
        var generation = ClientGenerator.Generate(RoslynReferences.LoadAssembly(oldCompilation.ToMetadataReference()));
        var baselineCompilation = ClientHarness.Compile(generation.Parts, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = ClientHarness.Analyze(oldSurface, oldSurface, generation.Parts, "#\n", "#\n", baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(newCompilation), allowMissingForeignDependencies: false);
        Assert.NotEmpty(outcome.Run.Failures);
    }

    [Fact]
    public void UncalledHandlerWithMissingMemberFails()
    {
        const string oldSource = "namespace N; public interface IFoo { int A { get; } }";
        const string newSource = "namespace N; public interface IFoo { }";
        var oldCompilation = TestLibraries.Compile(oldSource, "Lib");
        var newCompilation = TestLibraries.Compile(newSource, "Lib");
        var oldSurface = TestLibraries.Surface(oldCompilation);
        var newSurface = TestLibraries.Surface(newCompilation);
        var handWritten = ClientGenerator.ReadHandWritten(
            "public static class UseIt { public static void Run() { } private static void Handler(N.IFoo f) { int a = f.A; } }");
        var baselineCompilation = ClientHarness.Compile(handWritten, oldCompilation.ToMetadataReference());
        Assert.Empty(baselineCompilation.Errors);
        var analyses = ClientHarness.Analyze(oldSurface, newSurface, handWritten, "#\n", "#\n", baselineCompilation);
        Assert.All(analyses, a => Assert.Equal(PartStatus.Active, a.Status));
        var outcome = ClientHarness.Verify(baselineCompilation, analyses, TestLibraries.Emit(newCompilation), allowMissingForeignDependencies: false);
        Assert.NotEmpty(outcome.Run.Failures);
    }
}
