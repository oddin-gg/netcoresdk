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

    [Fact]
    public void OverridesOfExternalMembersPrintOverride()
    {
        var surface = TestLibraries.Surface(
            "namespace N;\npublic class C { public override string ToString() => \"\"; }\n" +
            "public struct S { public override string ToString() => \"\"; }\n" +
            "public class D { internal D() { } public override string ToString() => \"\"; }\n" +
            "public class E { public sealed override string ToString() => \"\"; }\n" +
            "public class F { internal F() { } public sealed override string ToString() => \"\"; }");
        Assert.Contains("N.C method override System.String ToString()", surface.Lines);
        Assert.Contains("N.S method override System.String ToString()", surface.Lines);
        Assert.Contains("N.D method override System.String ToString()", surface.Lines);
        Assert.Contains("N.E method sealed override System.String ToString()", surface.Lines);
        Assert.Contains("N.F method override System.String ToString()", surface.Lines);
    }

    [Fact]
    public void OverridesOfAssemblyMembersPrintVirtualOnlyOnDerivableTypes()
    {
        var surface = TestLibraries.Surface(
            "using System;\nnamespace N;\npublic class B { public virtual int M() => 1; public virtual int P => 1; public virtual event EventHandler E; }\n" +
            "public class C : B { public override int M() => 2; public override int P => 2; public override event EventHandler E { add { } remove { } } }\n" +
            "public sealed class D : B { public override int M() => 2; public override int P => 2; public override event EventHandler E { add { } remove { } } }\n" +
            "public class G : B { internal G() { } public override int M() => 2; public override int P => 2; public override event EventHandler E { add { } remove { } } }\n" +
            "public class H : B { public sealed override int M() => 2; public sealed override int P => 2; public sealed override event EventHandler E { add { } remove { } } }");
        Assert.Contains("N.C method virtual System.Int32 M()", surface.Lines);
        Assert.Contains("N.C property virtual System.Int32 P get", surface.Lines);
        Assert.Contains("N.C event virtual System.EventHandler E", surface.Lines);
        Assert.Contains("N.D method System.Int32 M()", surface.Lines);
        Assert.Contains("N.G method System.Int32 M()", surface.Lines);
        Assert.Contains("N.H method sealed System.Int32 M()", surface.Lines);
    }

    [Fact]
    public void MethodIdentityCarriesArityAndConversionIdentityItsReturnType()
    {
        var surface = TestLibraries.Surface(
            "namespace N;\npublic interface I { void M(int a); void M<T>(int a); }\n" +
            "public class C { public static implicit operator int(C c) => 0; public static implicit operator long(C c) => 0; }");
        var methods = surface.AllLineDescriptors.Where(d => d.Kind == LineKind.Method).Select(d => d.Identity).ToList();
        Assert.Equal(2, methods.Distinct(StringComparer.Ordinal).Count());
        var operators = surface.AllLineDescriptors.Where(d => d.Kind == LineKind.Operator).Select(d => d.Identity).ToList();
        Assert.Equal(2, operators.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void FieldsPrintVolatileAndRequired()
    {
        var surface = TestLibraries.Surface(
            "namespace N;\npublic class C { public volatile int V; public required int R { get; set; } public required int RF; }");
        Assert.Contains("N.C field volatile System.Int32 V", surface.Lines);
        Assert.Contains(surface.Lines, l => l.Contains("N.C property required System.Int32 R get", StringComparison.Ordinal));
        Assert.Contains("N.C field required System.Int32 RF", surface.Lines);
    }

    [Fact]
    public void AbstractOverrideStaysAbstract()
    {
        var surface = TestLibraries.Surface(
            "namespace N;\npublic abstract class B { public abstract int M(); } public abstract class C : B { public abstract override int M(); }");
        Assert.Contains("N.C method abstract System.Int32 M()", surface.Lines);
    }
}
