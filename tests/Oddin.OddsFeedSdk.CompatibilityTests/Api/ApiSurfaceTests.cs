using Xunit;

namespace Oddin.OddsFeedSdk.CompatibilityTests.Api;

public class ApiSurfaceTests
{
    [Fact]
    public void BaselineKeepsExplicitNullableAnnotations()
    {
        var baseline = RealApi.Baseline.Value;
        Assert.Contains(baseline.Lines, l => l.Contains("IMarketCancel property", StringComparison.Ordinal) && l.Contains("System.String? VoidReasonParams get", StringComparison.Ordinal));
        Assert.Contains(baseline.Lines, l => l.Contains("GetMarketDescriptionByIdAndVariant", StringComparison.Ordinal) && l.Contains("System.String? variant", StringComparison.Ordinal));
    }

    [Fact]
    public void SurfaceKeepsValuesModifiersAndTupleNames()
    {
        var surface = TestLibraries.Surface(
            "using System;\nnamespace N;\npublic enum E : byte { A = 3 }\npublic class C { public const int K = 7; public int Opt(int a = 2) => a; [Obsolete(\"x\", true)] public void O() { } public (int a, int b) Tup() => default; }");
        Assert.Contains("type enum N.E : System.Byte", surface.Lines);
        Assert.Contains("N.E enum-member A = 3", surface.Lines);
        Assert.Contains("N.C field const System.Int32 K = 7", surface.Lines);
        Assert.Contains(surface.Lines, l => l.Contains("Opt(System.Int32 a = 2)", StringComparison.Ordinal));
        Assert.Contains(surface.Lines, l => l.Contains("O() [Obsolete(error)]", StringComparison.Ordinal));
        Assert.Contains(surface.Lines, l => l.Contains("(System.Int32 a, System.Int32 b) Tup()", StringComparison.Ordinal));
    }

    [Fact]
    public void SurfaceKeepsInterfaceDefaultAndHiddenAbstractMembers()
    {
        var surface = TestLibraries.Surface(
            "namespace N;\npublic interface I { int A { get; } int B => 1; internal void Lock(); }");
        Assert.Contains(surface.Lines, l => l.Contains("I property virtual System.Int32 B get", StringComparison.Ordinal));
        Assert.Contains(surface.Lines, l => l.Contains("I method internal abstract System.Void Lock()", StringComparison.Ordinal));
    }

    [Fact]
    public void FrameworkSupertypesAreNotListed()
    {
        var surface = TestLibraries.Surface(
            "using System;\nnamespace N;\npublic enum E { A }\npublic class MyException : Exception { }\n" +
            "public interface IBase { }\npublic interface IDerived : IBase { }\npublic class Impl : IDerived { }\n" +
            "public interface IOwn { }\npublic class BaseImpl : IOwn { }\npublic class DerivedImpl : BaseImpl { }\n" +
            "public struct S : IBase { }");
        Assert.DoesNotContain(surface.Lines, l => l.StartsWith("N.E : ", StringComparison.Ordinal));
        Assert.Contains("N.MyException : System.Exception", surface.Lines);
        Assert.DoesNotContain(surface.Lines, l => l.Contains("ISerializable", StringComparison.Ordinal));
        Assert.Contains("N.Impl : N.IDerived", surface.Lines);
        Assert.Contains("N.Impl : N.IBase", surface.Lines);
        Assert.Contains("N.DerivedImpl : N.BaseImpl", surface.Lines);
        Assert.Contains("N.DerivedImpl : N.IOwn", surface.Lines);
        Assert.Contains("N.S : N.IBase", surface.Lines);
        Assert.DoesNotContain(surface.Lines, l => l.StartsWith("N.S : System.", StringComparison.Ordinal));
    }

    [Fact]
    public void RefPropertiesAndIndexersShowRef()
    {
        var surface = TestLibraries.Surface(
            "namespace N;\npublic class C { private int _x; public ref int R => ref _x; public ref readonly int RO => ref _x; public ref int this[int i] => ref _x; }");
        Assert.Contains("N.C property ref System.Int32 R get", surface.Lines);
        Assert.Contains("N.C property ref readonly System.Int32 RO get", surface.Lines);
        Assert.Contains("N.C indexer ref System.Int32 this[System.Int32 i] get", surface.Lines);
    }

    [Fact]
    public void QuestionMarkInLiteralIsEscaped()
    {
        var surface = TestLibraries.Surface(
            "namespace N;\npublic class C { public const string S = \"match?\"; public void M(char c = '?', string s = \"a?\") { } }");
        Assert.Contains("N.C field const System.String S = \"match\\u003F\"", surface.Lines);
        Assert.Contains(surface.Lines, l => l.Contains("M(System.Char c = '\\u003F', System.String s = \"a\\u003F\")", StringComparison.Ordinal));
        Assert.DoesNotContain(surface.Lines, l => l.Contains("match?", StringComparison.Ordinal));
    }

    [Fact]
    public void SealedOverrideIsPrintedOnlyWhenTypeIsDerivable()
    {
        var surface = TestLibraries.Surface(
            "using System;\nnamespace N;\npublic class B { public virtual int M() => 1; public virtual event EventHandler E; }\n" +
            "public class C : B { public sealed override int M() => 1; public sealed override event EventHandler E { add { } remove { } } }\n" +
            "public class D : B { internal D() { } public sealed override int M() => 1; }");
        Assert.Contains(surface.Lines, l => l.Contains("N.C method sealed System.Int32 M()", StringComparison.Ordinal));
        Assert.Contains(surface.Lines, l => l.Contains("N.C event sealed System.EventHandler E", StringComparison.Ordinal));
        Assert.Contains(surface.Lines, l => l.Contains("N.D method System.Int32 M()", StringComparison.Ordinal));
        Assert.DoesNotContain(surface.Lines, l => l.Contains("N.D method sealed", StringComparison.Ordinal));
    }
}
