using Xunit;

namespace Oddin.OddsFeedSdk.CompatibilityTests.Api;

public class ApiComparisonTests
{
    private const string EmptyNotYet = "# header\n";
    private const string EmptyAccepted = "# header\n";

    private static string Source(string body) => "using System;\nusing System.Collections.Generic;\nnamespace N;\n" + body;

    private static IReadOnlyList<string> Problems(string oldBody, string newBody, string? notYet = null, string? accepted = null)
    {
        var oldSurface = TestLibraries.Surface(Source(oldBody));
        var newSurface = TestLibraries.Surface(Source(newBody));
        return ApiComparison.Compare(oldSurface, newSurface, notYet ?? EmptyNotYet, accepted ?? EmptyAccepted);
    }

    public static IEnumerable<object[]> PairDifferences()
    {
        yield return [Source("public enum E { A = 0, B = 1 }"), Source("public enum E { A = 0, B = 2 }"), "missing from 2.0"];
        yield return [Source("public enum E2 : byte { A }"), Source("public enum E2 : int { A }"), "missing from 2.0"];
        yield return [Source("public interface IA { int X { get; } }"), Source("public interface IA { int X { get; } int Added { get; } }"), "new member on interface"];
        yield return [Source("public interface IA { int X { get; } }"), Source("public interface IA { int X { get; } int Dim => 1; }"), "new member on interface"];
        yield return [Source("public class Base { public int FromBase => 1; } public class C : Base { }"), Source("public class Base { public int FromBase => 1; } public class C { }"), "missing from 2.0"];
        yield return [Source("public interface IGone { } public class C : IGone { }"), Source("public interface IGone { } public class C { }"), "missing from 2.0"];
        yield return [Source("public class C { public int F; }"), Source("public class C { public int F { get; set; } }"), "missing from 2.0"];
        yield return [Source("public class C { public const int K = 1; }"), Source("public class C { public const int K = 2; }"), "missing from 2.0"];
        yield return [Source("public class C { public virtual int V() => 1; }"), Source("public class C { public int V() => 1; }"), "missing from 2.0"];
        yield return [Source("public class Open { }"), Source("public sealed class Open { }"), "missing from 2.0"];
        yield return [Source("public class G<T> where T : new() { }"), Source("public class G<T> where T : struct { }"), "missing from 2.0"];
        yield return [Source("public class Thr<T> where T : class { }"), Source("public class Thr<T> where T : struct { }"), "missing from 2.0"];
        yield return [Source("public class C { public int Ren(int first) => first; }"), Source("public class C { public int Ren(int second) => second; }"), "missing from 2.0"];
        yield return [Source("public class C { public IEnumerable<string> Ret() => null; }"), Source("public class C { public IReadOnlyList<string> Ret() => []; }"), "missing from 2.0"];
        yield return [Source("public class C { public int P { get; set; } }"), Source("public class C { public int P { get; } }"), "missing from 2.0"];
        yield return [Source("public class C { public int R { get; init; } }"), Source("public class C { public int R { get; set; } }"), "missing from 2.0"];
        yield return [Source("public class C { public event EventHandler Ev; }"), Source("public class C { public event EventHandler<int>? Ev; }"), "missing from 2.0"];
        yield return [Source("public class C { public int NonVirt() => 1; }"), Source("public class C { public static int NonVirt() => 1; }"), "missing from 2.0"];
        yield return [Source("public class C { public void O() { } }"), Source("public class C { [Obsolete(\"x\")] public void O() { } }"), "missing from 2.0"];
        yield return [Source("public class C { public (int a, int b) Tup() => default; }"), Source("public class C { public (int c, int d) Tup() => default; }"), "missing from 2.0"];
        yield return [Source("public struct S { public int Q; }"), Source("public readonly struct S { public int Q => 1; }"), "missing from 2.0"];
        yield return [Source("public delegate void Del(int a);"), Source("public delegate void Del(long a);"), "missing from 2.0"];
        yield return [Source("public static class Ext { public static int Do(this string s) => 1; }"), Source("public static class Ext { public static int Do(string s) => 1; }"), "missing from 2.0"];
        yield return [Source("public class RO { public static readonly int SR = 1; }"), Source("public class RO { public static int SR = 1; }"), "missing from 2.0"];
        yield return [Source("public class C { public int Opt(int a = 1) => a; }"), Source("public class C { public int Opt(int a = 2) => a; }"), "missing from 2.0"];
        yield return [Source("public class C { public C(int a) { } }"), Source("public class C { public C(int a, int b = 0) { } }"), "missing from 2.0"];
        yield return [Source("public class C { public C() { } }"), Source("public class C { public C(int a) { } }"), "missing from 2.0"];
        yield return [Source("public class DefCtor { }"), Source("public class DefCtor { internal DefCtor() { } }"), "missing from 2.0"];
        yield return [Source("public class C { protected int Prot() => 1; }"), Source("public class C { private protected int Prot() => 1; }"), "missing from 2.0"];
        yield return [Source("public interface IA { int P { get; } }"), Source("public interface IA { int P { get; set; } }"), "new member on interface"];
        yield return [Source("public interface IA { int this[int i] { get; } }"), Source("public interface IA { int this[int i] { get; } int this[string s] { get; } }"), "new member on interface"];
        yield return [Source("public abstract class A { public abstract int P { get; } }"), Source("public abstract class A { public abstract int P { get; set; } }"), "new abstract member of class"];
        yield return [Source("public class C { public int this[int i] => 0; }"), Source("public class C { }"), "missing from 2.0"];
        yield return [Source("public class C { public int this[int i] => 0; }"), Source("public class C { public long this[int i] => 0; }"), "changed | "];
        yield return [Source("public interface IA { void M(int a); }"), Source("public interface IA { void M(int a); void M<T>(int a); }"), "new member on interface"];
        yield return [Source("public class C { public int F; }"), Source("public class C { public volatile int F; }"), "missing from 2.0"];
        yield return [Source("public class C { public volatile int F; }"), Source("public class C { public int F; }"), "missing from 2.0"];
        yield return [Source("public class C { public int P { get; set; } }"), Source("public class C { public required int P { get; set; } }"), "missing from 2.0"];
        yield return [Source("public class C { public required int P { get; set; } }"), Source("public class C { public int P { get; set; } }"), "missing from 2.0"];
        yield return [Source("public class C { public int F; }"), Source("public class C { public required int F; }"), "missing from 2.0"];
        yield return [Source("public class C { public int P { get; set; } }"), Source("public class C { public int P { get; [Obsolete(\"x\", true)] set; } }"), "N.C property System.Int32 P set [Obsolete(error)]"];
        yield return [Source("public class C { public int P { get; set; } }"), Source("public class C { public int P { [Obsolete(\"x\")] get; set; } }"), "N.C property System.Int32 P get [Obsolete]"];
        yield return [Source("public class C { public int this[int i] { get => 0; set { } } }"), Source("public class C { public int this[int i] { get => 0; [Obsolete(\"x\")] set { } } }"), "N.C indexer System.Int32 this[System.Int32 i] set [Obsolete]"];
        yield return [Source("public class C { [Obsolete(\"x\")] public int P { get; set; } }"), Source("public class C { [Obsolete(\"x\")] public int P { get; [Obsolete(\"x\", true)] set; } }"), "N.C property System.Int32 P set [Obsolete]"];
        yield return [Source("public class C { public void M(params int[] a) { } }"), Source("public class C { public void M(int[] a) { } }"), "N.C method System.Void M(params System.Int32[] a)"];
        yield return [Source("public class C { public void M(ref int a) { } }"), Source("public class C { public void M(int a) { } }"), "N.C method System.Void M(ref System.Int32 a)"];
        yield return [Source("public class C { public void M(out int a) { a = 0; } }"), Source("public class C { public void M(int a) { } }"), "N.C method System.Void M(out System.Int32 a)"];
        yield return [Source("public class C { public void M(in int a) { } }"), Source("public class C { public void M(int a) { } }"), "N.C method System.Void M(in System.Int32 a)"];
        yield return [Source("public class C { public void M(ref int a) { } }"), Source("public class C { public void M(out int a) { a = 0; } }"), "N.C method System.Void M(ref System.Int32 a)"];
        yield return [Source("public class C { public void M(ref int a) { } }"), Source("public class C { public void M(in int a) { } }"), "N.C method System.Void M(ref System.Int32 a)"];
        yield return [Source("public class C { public void M(out int a) { a = 0; } }"), Source("public class C { public void M(in int a) { } }"), "N.C method System.Void M(out System.Int32 a)"];
        yield return [Source("public interface I<out T> { }"), Source("public interface I<T> { }"), "type interface N.I<out T>"];
        yield return [Source("public interface I<in T> { }"), Source("public interface I<T> { }"), "type interface N.I<in T>"];
        yield return [Source("public class G<T> where T : notnull { }"), Source("public class G<T> { }"), "type class N.G<T> where T : notnull"];
        yield return [Source("public class G<T> where T : unmanaged { }"), Source("public class G<T> where T : struct { }"), "type class N.G<T> where T : unmanaged"];
    }

    [Theory]
    [MemberData(nameof(PairDifferences))]
    public void EveryPairDifferenceIsFound(string oldSource, string newSource, string expected)
    {
        var oldSurface = TestLibraries.Surface(oldSource);
        var newSurface = TestLibraries.Surface(newSource);
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void NullableReferenceAnnotationsFollowTheBaseline()
    {
        var oldWith = TestLibraries.Surface(Source("public class C { public string? Nul(string? s) => s; }"));
        var oldWithout = TestLibraries.Surface(Source("public class C { public string Nul(string s) => s; }"));
        var newWith = TestLibraries.Surface(Source("public class C { public string? Nul(string? s) => s; }"));
        var newWithout = TestLibraries.Surface(Source("public class C { public string Nul(string s) => s; }"));

        Assert.Empty(ApiComparison.Compare(oldWith, newWith, EmptyNotYet, EmptyAccepted));
        Assert.NotEmpty(ApiComparison.Compare(oldWith, newWithout, EmptyNotYet, EmptyAccepted));
        Assert.Empty(ApiComparison.Compare(oldWithout, newWith, EmptyNotYet, EmptyAccepted));
        Assert.Empty(ApiComparison.Compare(oldWithout, newWithout, EmptyNotYet, EmptyAccepted));

        var oldNullableValue = TestLibraries.Surface(Source("public class C { public int? V() => null; }"));
        var newValue = TestLibraries.Surface(Source("public class C { public int V() => 0; }"));
        Assert.NotEmpty(ApiComparison.Compare(oldNullableValue, newValue, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void SetterAddedToClassPropertyIsNoDifference()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int P { get; } }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public int P { get; set; } }"));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void MemberMovedToBaseClassIsNoDifference()
    {
        var oldSurface = TestLibraries.Surface(Source("public class Base { } public class C : Base { public int M() => 1; }"));
        var newSurface = TestLibraries.Surface(Source("public class Base { public int M() => 1; } public class C : Base { }"));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void MemberMovedToBaseInterfaceIsADifference()
    {
        var oldSurface = TestLibraries.Surface(Source("public interface IBase { } public interface IDerived : IBase { int M(); }"));
        var newSurface = TestLibraries.Surface(Source("public interface IBase { int M(); } public interface IDerived : IBase { }"));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("new member on interface", StringComparison.Ordinal));
    }

    [Fact]
    public void RemovedTypeCoversAllItsLines()
    {
        var oldSurface = TestLibraries.Surface(Source("public class Gone { public int A { get; } public void M() { } }"));
        var newSurface = TestLibraries.Surface(Source("public class Other { }"));
        var typeLine = oldSurface.Lines.Single(l => l.StartsWith("type class N.Gone", StringComparison.Ordinal));
        var accepted = $"# header\nremoved | {typeLine} | replaced\n";
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, accepted));
        Assert.NotEmpty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted));

        var memberLine = oldSurface.Lines.Single(l => l.Contains("N.Gone property ", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{memberLine}\n", accepted);
        Assert.Contains(problems, p => p.Contains("already covered by its removed type", StringComparison.Ordinal));

        var acceptedWithMember = accepted + $"removed | {memberLine} | also\n";
        problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, acceptedWithMember);
        Assert.Contains(problems, p => p.Contains("already covered by its removed type", StringComparison.Ordinal));
    }

    [Fact]
    public void NotYetThereValidation()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int A { get; } }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public int A { get; } }"));
        var line = oldSurface.Lines.Single(l => l.Contains("N.C property", StringComparison.Ordinal));

        var problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{line}\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("delete it", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, "# header\ntype class N.Unknown\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("not in the baseline", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{line}\n{line}\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("duplicate line in not-yet-there.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void AcceptedDifferencesValidation()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int A { get; } }"));
        var newSurface = TestLibraries.Surface(Source("public class C { }"));
        var newWith = TestLibraries.Surface(Source("public class C { public int A { get; } }"));
        var line = oldSurface.Lines.Single(l => l.Contains("N.C property", StringComparison.Ordinal));

        var problems = ApiComparison.Compare(oldSurface, newWith, EmptyNotYet, $"# header\nremoved | {line} | reason\n");
        Assert.Contains(problems, p => p.Contains("still present", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, "# header\nremoved | type class N.Unknown | reason\n");
        Assert.Contains(problems, p => p.Contains("not in the baseline", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nremoved | {line} |   \n");
        Assert.Contains(problems, p => p.Contains("empty reason", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nrenamed | {line} | reason\n");
        Assert.Contains(problems, p => p.Contains("unknown first word", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{line}\n", $"# header\nremoved | {line} | reason\n");
        Assert.Contains(problems, p => p.Contains("in both", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nremoved | {line} | reason\nremoved | {line} | reason\n");
        Assert.Contains(problems, p => p.Contains("duplicate line in accepted-differences.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void SameMemberInAnotherShapeBelongsToAcceptedDifferences()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int M() => 1; }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public long M() => 1; }"));
        var line = oldSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{line}\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("another shape", StringComparison.Ordinal) && p.Contains("accepted-differences", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains($"changed | {line} | {newLine} | ", StringComparison.Ordinal));

        oldSurface = TestLibraries.Surface(Source("public class C { public int F; }"));
        newSurface = TestLibraries.Surface(Source("public class C { public int F { get; set; } }"));
        line = oldSurface.Lines.Single(l => l.Contains("N.C field", StringComparison.Ordinal));
        problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{line}\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("another shape", StringComparison.Ordinal));

        oldSurface = TestLibraries.Surface(Source("public class C { public int P { get; } }"));
        newSurface = TestLibraries.Surface(Source("public class C { public int P; }"));
        line = oldSurface.Lines.Single(l => l.Contains("N.C property", StringComparison.Ordinal));
        problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{line}\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("another shape", StringComparison.Ordinal));

        oldSurface = TestLibraries.Surface(Source("public class C { }"));
        newSurface = TestLibraries.Surface(Source("public sealed class C { }"));
        line = oldSurface.Lines.Single(l => l.StartsWith("type class N.C", StringComparison.Ordinal));
        problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{line}\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("another shape", StringComparison.Ordinal));

        oldSurface = TestLibraries.Surface(Source("public class C { public int R { get; init; } }"));
        newSurface = TestLibraries.Surface(Source("public class C { public int R { get; set; } }"));
        line = oldSurface.Lines.Single(l => l.Contains("N.C property", StringComparison.Ordinal) && l.EndsWith(" init", StringComparison.Ordinal));
        problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{line}\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("another shape", StringComparison.Ordinal));
    }

    [Fact]
    public void ObsoleteOnOneAccessorLeavesTheOtherAccessorLineAlone()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int P { get; set; } }"));
        var newSet = TestLibraries.Surface(Source("public class C { public int P { get; [Obsolete(\"x\", true)] set; } }"));
        var problems = ApiComparison.Compare(oldSurface, newSet, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("N.C property System.Int32 P set [Obsolete(error)]", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("N.C property System.Int32 P get", StringComparison.Ordinal));

        var newGet = TestLibraries.Surface(Source("public class C { public int P { [Obsolete(\"x\")] get; set; } }"));
        problems = ApiComparison.Compare(oldSurface, newGet, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("N.C property System.Int32 P get [Obsolete]", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("N.C property System.Int32 P set", StringComparison.Ordinal));
    }

    [Fact]
    public void MethodThatBecameAnotherKindOfMemberBelongsToAcceptedDifferences()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int M() => 1; }"));
        var newProperty = TestLibraries.Surface(Source("public class C { public int M { get; } }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var newLine = newProperty.Lines.Single(l => l.Contains("N.C property", StringComparison.Ordinal));

        var pending = ApiComparison.Compare(oldSurface, newProperty, $"# header\n{oldLine}\n", EmptyAccepted);
        Assert.Contains(pending, p => p.Contains("another shape", StringComparison.Ordinal) && p.Contains($"changed | {oldLine} | {newLine} | ", StringComparison.Ordinal));

        var removed = ApiComparison.Compare(oldSurface, newProperty, EmptyNotYet, $"# header\nremoved | {oldLine} | gone\n");
        Assert.Contains(removed, p => p.Contains("in another shape", StringComparison.Ordinal));

        Assert.Empty(ApiComparison.Compare(oldSurface, newProperty, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | shape changed\n"));

        var newField = TestLibraries.Surface(Source("public class C { public int M; }"));
        var fieldProblems = ApiComparison.Compare(oldSurface, newField, $"# header\n{oldLine}\n", EmptyAccepted);
        Assert.Contains(fieldProblems, p => p.Contains("another shape", StringComparison.Ordinal));

        var newEvent = TestLibraries.Surface(Source("public class C { public event System.EventHandler M; }"));
        var eventProblems = ApiComparison.Compare(oldSurface, newEvent, $"# header\n{oldLine}\n", EmptyAccepted);
        Assert.Contains(eventProblems, p => p.Contains("another shape", StringComparison.Ordinal));

        var oldOtherKind = TestLibraries.Surface(Source("public class Base { public int M { get; } } public class Derived : Base { public new int M() => 1; }"));
        var newOtherKind = TestLibraries.Surface(Source("public class Base { public int M { get; } } public class Derived : Base { }"));
        var derivedLine = oldOtherKind.Lines.Single(l => l.Contains("N.Derived method", StringComparison.Ordinal));
        Assert.Empty(ApiComparison.Compare(oldOtherKind, newOtherKind, $"# header\n{derivedLine}\n", EmptyAccepted));
    }

    [Fact]
    public void MissingSetterIsNotAChange()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int P { get; set; } }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public int P { get; } }"));
        var setLine = oldSurface.Lines.Single(l => l.Contains("N.C property", StringComparison.Ordinal) && l.EndsWith(" set", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{setLine}\n", EmptyAccepted);
        Assert.Empty(problems);
    }

    [Fact]
    public void InterfaceAdditionsAreAlwaysProblems()
    {
        var oldSurface = TestLibraries.Surface(Source("public interface I { int A { get; } }"));
        var newAbstract = TestLibraries.Surface(Source("public interface I { int A { get; } int B { get; } }"));
        Assert.Contains(ApiComparison.Compare(oldSurface, newAbstract, EmptyNotYet, EmptyAccepted), p => p.Contains("new member on interface", StringComparison.Ordinal));

        var newDefault = TestLibraries.Surface(Source("public interface I { int A { get; } int B => 1; }"));
        Assert.Contains(ApiComparison.Compare(oldSurface, newDefault, EmptyNotYet, EmptyAccepted), p => p.Contains("new member on interface", StringComparison.Ordinal));

        var oldNoSuper = TestLibraries.Surface(Source("public interface IBase { } public interface I { int A { get; } }"));
        var newSuper = TestLibraries.Surface(Source("public interface IBase { } public interface I : IBase { int A { get; } }"));
        Assert.Contains(ApiComparison.Compare(oldNoSuper, newSuper, EmptyNotYet, EmptyAccepted), p => p.Contains("new supertype on interface", StringComparison.Ordinal));

        var oldEmpty = TestLibraries.Surface(Source("public interface I { }"));
        var newInternalAbstract = TestLibraries.Surface(Source("public interface I { internal void Lock(); }"));
        Assert.Contains(ApiComparison.Compare(oldEmpty, newInternalAbstract, EmptyNotYet, EmptyAccepted), p => p.Contains("new member on interface", StringComparison.Ordinal));

        var newInternalDefault = TestLibraries.Surface(Source("public interface I { internal void Helper() { } }"));
        Assert.Empty(ApiComparison.Compare(oldEmpty, newInternalDefault, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void NewAbstractClassMemberIsAProblem()
    {
        var oldSurface = TestLibraries.Surface(Source("public abstract class A { public abstract int X(); }"));
        var newAbstract = TestLibraries.Surface(Source("public abstract class A { public abstract int X(); public abstract int Y(); }"));
        Assert.Contains(ApiComparison.Compare(oldSurface, newAbstract, EmptyNotYet, EmptyAccepted), p => p.Contains("new abstract member of class", StringComparison.Ordinal));

        var newConcrete = TestLibraries.Surface(Source("public abstract class A { public abstract int X(); public int Y() => 1; }"));
        Assert.Empty(ApiComparison.Compare(oldSurface, newConcrete, EmptyNotYet, EmptyAccepted));

        var oldNoA = TestLibraries.Surface(Source("public class Other { }"));
        var newWithA = TestLibraries.Surface(Source("public class Other { } public abstract class A { public abstract int X(); }"));
        Assert.Empty(ApiComparison.Compare(oldNoA, newWithA, EmptyNotYet, EmptyAccepted));

        var oldBase = TestLibraries.Surface(Source("public abstract class Base { } public abstract class A : Base { }"));
        var newBase = TestLibraries.Surface(Source("public abstract class Base { public abstract int X(); } public abstract class A : Base { }"));
        Assert.Contains(ApiComparison.Compare(oldBase, newBase, EmptyNotYet, EmptyAccepted), p => p.Contains("new abstract member of class N.A", StringComparison.Ordinal));
    }

    [Fact]
    public void ExpectedNotYetThereOnlyLeavesLinesOut()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int A { get; } public int B { get; } }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public int A { get; } }"));
        var aLine = oldSurface.Lines.Single(l => l.Contains("N.C property", StringComparison.Ordinal) && l.Contains(" A get", StringComparison.Ordinal));
        var bLine = oldSurface.Lines.Single(l => l.Contains("N.C property", StringComparison.Ordinal) && l.Contains(" B get", StringComparison.Ordinal));
        var content = $"# header\n{aLine}\n# comment\n{bLine}\n";
        var result = ApiComparison.Run(oldSurface, newSurface, content, EmptyAccepted);
        Assert.Contains(result.Problems, p => p.Contains("delete it", StringComparison.Ordinal));
        Assert.NotNull(result.ExpectedNotYetThere);
        var expectedLines = result.ExpectedNotYetThere!.Split('\n');
        Assert.DoesNotContain(aLine, expectedLines);
        Assert.Contains(bLine, expectedLines);
        Assert.Contains("# comment", expectedLines);
        var originalLines = content.Split('\n');
        Assert.All(expectedLines, l => Assert.Contains(l, originalLines));
    }

    [Fact]
    public void ChangedEntryAcceptsANewShapeAndRemovedSuggestsIt()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int M() => 1; }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public long M() => 1; }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));

        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | return type changed\n"));

        var renamedSurface = TestLibraries.Surface(Source("public class C { public int Other(long a) => 1; }"));
        var renamedLine = renamedSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        Assert.Empty(ApiComparison.Compare(oldSurface, renamedSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {renamedLine} | renamed\n"));

        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nremoved | {oldLine} | gone\n");
        Assert.Contains(problems, p => p.Contains($"changed | {oldLine} | {newLine} |", StringComparison.Ordinal));
    }

    [Fact]
    public void ChangedEntryValidation()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int M() => 1; }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public long M() => 1; }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));

        var problems = ApiComparison.Compare(oldSurface, oldSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | reason\n");
        Assert.Contains(problems, p => p.Contains("still present", StringComparison.Ordinal));

        var goneSurface = TestLibraries.Surface(Source("public class C { }"));
        problems = ApiComparison.Compare(oldSurface, goneSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | reason\n");
        Assert.Contains(problems, p => p.Contains("new shape is gone", StringComparison.Ordinal));

        var twoOld = TestLibraries.Surface(Source("public class C { public int M() => 1; public int N() => 2; }"));
        var oldM = twoOld.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal) && l.Contains(" M()", StringComparison.Ordinal));
        var oldN = twoOld.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal) && l.Contains(" N()", StringComparison.Ordinal));
        var onlyN = TestLibraries.Surface(Source("public class C { public int N() => 2; }"));
        problems = ApiComparison.Compare(twoOld, onlyN, EmptyNotYet, $"# header\nchanged | {oldM} | {oldN} | reason\n");
        Assert.Contains(problems, p => p.Contains("itself in the baseline", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} |   \n");
        Assert.Contains(problems, p => p.Contains("empty reason", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | a\nchanged | {oldLine} | {newLine} | b\n");
        Assert.Contains(problems, p => p.Contains("duplicate line in accepted-differences.txt", StringComparison.Ordinal));

        problems = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{oldLine}\n", $"# header\nchanged | {oldLine} | {newLine} | reason\n");
        Assert.Contains(problems, p => p.Contains("in both", StringComparison.Ordinal));
    }

    [Fact]
    public void ChangedTypeLineDoesNotCoverItsMembers()
    {
        var oldSurface = TestLibraries.Surface(Source("public sealed class Old { private Old() { } public int A { get; } public int B { get; } }"));
        var newSurface = TestLibraries.Surface(Source("public class New { public int A { get; } }"));
        var oldType = oldSurface.Lines.Single(l => l.StartsWith("type class ", StringComparison.Ordinal) && l.Contains("N.Old", StringComparison.Ordinal));
        var newType = newSurface.Lines.Single(l => l.StartsWith("type class ", StringComparison.Ordinal) && l.Contains("N.New", StringComparison.Ordinal));
        var accepted = $"# header\nchanged | {oldType} | {newType} | renamed\n";
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, accepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.Old property System.Int32 A get", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.Old property System.Int32 B get", StringComparison.Ordinal));

        var aLine = oldSurface.Lines.Single(l => l.Contains("N.Old property", StringComparison.Ordinal) && l.Contains(" A get", StringComparison.Ordinal));
        var bLine = oldSurface.Lines.Single(l => l.Contains("N.Old property", StringComparison.Ordinal) && l.Contains(" B get", StringComparison.Ordinal));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, $"# header\n{aLine}\n{bLine}\n", accepted));
    }

    [Fact]
    public void ChangedLineOnInterfaceReplacesOneMemberOnly()
    {
        var oldSurface = TestLibraries.Surface(Source("public interface I { int A(int x); }"));
        var newSurface = TestLibraries.Surface(Source("public interface I { int A(long x); }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("I method", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("I method", StringComparison.Ordinal));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | param type\n"));

        var newWithExtra = TestLibraries.Surface(Source("public interface I { int A(long x); int B(); }"));
        var problems = ApiComparison.Compare(oldSurface, newWithExtra, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | param type\n");
        Assert.Contains(problems, p => p.Contains("new member on interface", StringComparison.Ordinal) && p.Contains(" B()", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("new member on interface", StringComparison.Ordinal) && p.Contains(" A(", StringComparison.Ordinal));

        var oldSuper = TestLibraries.Surface(Source("public interface IBase { } public interface I : IBase { }"));
        var newSuper = TestLibraries.Surface(Source("public interface IBase { } public interface IOther { } public interface I : IOther { }"));
        var oldSuperLine = oldSuper.Lines.Single(l => l.Contains("N.I : ", StringComparison.Ordinal));
        var newSuperLine = newSuper.Lines.Single(l => l.Contains("N.I : ", StringComparison.Ordinal));
        Assert.Empty(ApiComparison.Compare(oldSuper, newSuper, EmptyNotYet, $"# header\nchanged | {oldSuperLine} | {newSuperLine} | base changed\n"));
    }

    [Fact]
    public void ChangedLineDoesNotPermitNewAbstractClassMember()
    {
        var oldSurface = TestLibraries.Surface(Source("public abstract class A { public abstract int X(); }"));
        var newSurface = TestLibraries.Surface(Source("public abstract class A { public abstract int Y(); }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("A method", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("A method", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | renamed\n");
        Assert.Contains(problems, p => p.Contains("new abstract member of class", StringComparison.Ordinal));
    }

    [Fact]
    public void ConstructorIsNotInheritedFromBaseClass()
    {
        var oldSurface = TestLibraries.Surface(Source("public class Base { public Base(int a) { } } public class C : Base { public C(int a) : base(a) { } }"));
        var newSurface = TestLibraries.Surface(Source("public class Base { public Base(int a) { } } public class C : Base { public C() : base(0) { } }"));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.C ctor", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("another shape", StringComparison.Ordinal));
    }

    [Fact]
    public void SealedOverrideIsADifferenceWhenTypeIsDerivable()
    {
        var oldSurface = TestLibraries.Surface(Source(
            "public abstract class B { public abstract int M(); public abstract int P { get; } public abstract event EventHandler E; } " +
            "public class C : B { public override int M() => 1; public override int P => 1; public override event EventHandler E { add { } remove { } } }"));
        var newSurface = TestLibraries.Surface(Source(
            "public abstract class B { public abstract int M(); public abstract int P { get; } public abstract event EventHandler E; } " +
            "public class C : B { public sealed override int M() => 1; public sealed override int P => 1; public sealed override event EventHandler E { add { } remove { } } }"));
        Assert.Contains(oldSurface.Lines, l => l.Contains("N.C method virtual System.Int32 M()", StringComparison.Ordinal));
        Assert.Contains(newSurface.Lines, l => l.Contains("N.C method sealed System.Int32 M()", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.C method", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.C property", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.C event", StringComparison.Ordinal));
    }

    [Fact]
    public void SealedOverrideIsNotPrintedForNonDerivableType()
    {
        var oldSurface = TestLibraries.Surface(Source(
            "public class B { public virtual int M() => 1; } public class C : B { internal C() { } public override int M() => 1; }"));
        var newSurface = TestLibraries.Surface(Source(
            "public class B { public virtual int M() => 1; } public class C : B { internal C() { } public sealed override int M() => 1; }"));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void QuestionMarkInLiteralIsNotANullableAnnotation()
    {
        var oldConstant = TestLibraries.Surface(Source("public class C { public const string S = \"match\"; }"));
        var newConstant = TestLibraries.Surface(Source("public class C { public const string S = \"match?\"; }"));
        Assert.NotEmpty(ApiComparison.Compare(oldConstant, newConstant, EmptyNotYet, EmptyAccepted));

        var oldDefault = TestLibraries.Surface(Source("public class C { public void M(string s = \"a\") { } }"));
        var newDefault = TestLibraries.Surface(Source("public class C { public void M(string s = \"a?\") { } }"));
        Assert.NotEmpty(ApiComparison.Compare(oldDefault, newDefault, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void ChangedMethodParametersSuggestAChangedLine()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int GetEventId(string s) => 0; }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public int GetEventId(object o) => 0; }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));

        var pending = ApiComparison.Compare(oldSurface, newSurface, $"# header\n{oldLine}\n", EmptyAccepted);
        Assert.Contains(pending, p => p.Contains("another shape", StringComparison.Ordinal)
            && p.Contains($"changed | {oldLine} | {newLine} | ", StringComparison.Ordinal));

        var removed = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nremoved | {oldLine} | gone\n");
        Assert.Contains(removed, p => p.Contains($"changed | {oldLine} | {newLine} |", StringComparison.Ordinal));

        var oldCtor = TestLibraries.Surface(Source("public class C { public C(int a) { } }"));
        var newCtor = TestLibraries.Surface(Source("public class C { public C(int a, int b = 0) { } }"));
        var oldCtorLine = oldCtor.Lines.Single(l => l.Contains("N.C ctor", StringComparison.Ordinal));
        var newCtorLine = newCtor.Lines.Single(l => l.Contains("N.C ctor", StringComparison.Ordinal));
        var ctorPending = ApiComparison.Compare(oldCtor, newCtor, $"# header\n{oldCtorLine}\n", EmptyAccepted);
        Assert.Contains(ctorPending, p => p.Contains($"changed | {oldCtorLine} | {newCtorLine} | ", StringComparison.Ordinal));
    }

    [Fact]
    public void ExistingOverloadDoesNotCountAsAChangedShape()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int Get(string s) => 0; public int Get(int i) => 0; }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public int Get(int i) => 0; }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal) && l.Contains("Get(System.String s)", StringComparison.Ordinal));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, $"# header\n{oldLine}\n", EmptyAccepted));

        var newWithOther = TestLibraries.Surface(Source("public class C { public int Get(int i) => 0; public int Get(object o) => 0; }"));
        var newObjectLine = newWithOther.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal) && l.Contains("Get(System.Object o)", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newWithOther, $"# header\n{oldLine}\n", EmptyAccepted);
        Assert.Contains(problems, p => p.Contains($"changed | {oldLine} | {newObjectLine} | ", StringComparison.Ordinal));
    }

    [Fact]
    public void ChangedLineMustStayWithItsType()
    {
        var oldMember = TestLibraries.Surface(Source("public class A { public int M() => 1; } public class B { }"));
        var newMember = TestLibraries.Surface(Source("public class A { } public class B { public int P() => 2; }"));
        var oldLine = oldMember.Lines.Single(l => l.Contains("N.A method", StringComparison.Ordinal));
        var newLine = newMember.Lines.Single(l => l.Contains("N.B method", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldMember, newMember, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | moved\n");
        Assert.Contains(problems, p => p.Contains("does not belong to the same type", StringComparison.Ordinal));

        var oldBase = TestLibraries.Surface(Source("public class Base { } public class C : Base { public int M(int a) => 1; }"));
        var newBase = TestLibraries.Surface(Source("public class Base { public int M(int a, int b = 0) => 1; } public class C : Base { }"));
        var oldBaseLine = oldBase.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var newBaseLine = newBase.Lines.Single(l => l.Contains("N.Base method", StringComparison.Ordinal));
        Assert.Empty(ApiComparison.Compare(oldBase, newBase, EmptyNotYet, $"# header\nchanged | {oldBaseLine} | {newBaseLine} | moved to base\n"));

        var oldSuper = TestLibraries.Surface(Source("public interface I : IBase { } public interface J { } public interface IBase { }"));
        var newSuper = TestLibraries.Surface(Source("public interface I { } public interface J : IBase { } public interface IBase { }"));
        var oldSuperLine = oldSuper.Lines.Single(l => l.Contains("N.I : N.IBase", StringComparison.Ordinal));
        var newSuperLine = newSuper.Lines.Single(l => l.Contains("N.J : N.IBase", StringComparison.Ordinal));
        problems = ApiComparison.Compare(oldSuper, newSuper, EmptyNotYet, $"# header\nchanged | {oldSuperLine} | {newSuperLine} | moved\n");
        Assert.Contains(problems, p => p.Contains("does not belong to the same type", StringComparison.Ordinal));

        var oldType = TestLibraries.Surface(Source("public class Old { }"));
        var newType = TestLibraries.Surface(Source("public class New { public int M() => 1; }"));
        var oldTypeLine = oldType.Lines.Single(l => l.StartsWith("type class N.Old", StringComparison.Ordinal));
        var newMemberLine = newType.Lines.Single(l => l.Contains("N.New method", StringComparison.Ordinal));
        problems = ApiComparison.Compare(oldType, newType, EmptyNotYet, $"# header\nchanged | {oldTypeLine} | {newMemberLine} | renamed\n");
        Assert.Contains(problems, p => p.Contains("does not belong to the same type", StringComparison.Ordinal));

        var oldInterface = TestLibraries.Surface(Source("public interface I1 { int A(); } public interface I2 { }"));
        var newInterface = TestLibraries.Surface(Source("public interface I1 { } public interface I2 { int C(); }"));
        var oldInterfaceLine = oldInterface.Lines.Single(l => l.Contains("N.I1 method", StringComparison.Ordinal));
        var newInterfaceLine = newInterface.Lines.Single(l => l.Contains("N.I2 method", StringComparison.Ordinal));
        problems = ApiComparison.Compare(oldInterface, newInterface, EmptyNotYet, $"# header\nchanged | {oldInterfaceLine} | {newInterfaceLine} | moved\n");
        Assert.Contains(problems, p => p.Contains("does not belong to the same type", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("new member on interface N.I2", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingLineSuggestsChangedShape()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int M() => 1; }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public long M() => 1; }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("N.C method", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal)
            && p.Contains($"changed | {oldLine} | {newLine} | ", StringComparison.Ordinal));
    }

    [Fact]
    public void NullableAnnotationsAreRequiredOnlyWhere1139HasThem()
    {
        var oldWith = TestLibraries.Surface(Source("public class C { public string M(string? s) => s; }"));
        var newWithExtra = TestLibraries.Surface(Source("public class C { public string? M(string? s) => s; }"));
        Assert.Empty(ApiComparison.Compare(oldWith, newWithExtra, EmptyNotYet, EmptyAccepted));

        var newMissing = TestLibraries.Surface(Source("public class C { public string M(string s) => s; }"));
        Assert.NotEmpty(ApiComparison.Compare(oldWith, newMissing, EmptyNotYet, EmptyAccepted));

        var newMoved = TestLibraries.Surface(Source("public class C { public string? M(string s) => s; }"));
        Assert.NotEmpty(ApiComparison.Compare(oldWith, newMoved, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void DerivedMemberHidesTheBaseMember()
    {
        var oldSurface = TestLibraries.Surface(Source(
            "public class S { public int[] X => []; } public class F : S { public int[] X => []; }"));
        var newSurface = TestLibraries.Surface(Source(
            "public class S { public int[] X => []; } public class F : S { public string[] X => []; }"));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.F property", StringComparison.Ordinal));

        var oldMethod = TestLibraries.Surface(Source(
            "public class S { public int M() => 1; } public class F : S { public int M => 2; }"));
        var newMethod = TestLibraries.Surface(Source(
            "public class S { public int M() => 1; } public class F : S { public long M => 2; }"));
        problems = ApiComparison.Compare(oldMethod, newMethod, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.F property", StringComparison.Ordinal));
    }

    [Theory]
    // The class in the middle hides the member of the class above it.
    [InlineData(
        "public class A { public int X => 1; } public class B : A { } public class C : B { public int X => 1; }",
        "public class A { public int X => 1; } public class B : A { public long X => 1; } public class C : B { }",
        "N.C property System.Int32 X get")]
    // A property hides a method of the same name.
    [InlineData(
        "public class A { public int M() => 1; } public class C : A { public int M() => 1; }",
        "public class A { public int M() => 1; } public class C : A { public int M => 1; }",
        "N.C method System.Int32 M()")]
    [InlineData(
        "public class A { public int this[int i] => 1; } public class C : A { public int this[int i] => 1; }",
        "public class A { public int this[int i] => 1; } public class C : A { public long this[int i] => 1; }",
        "N.C indexer System.Int32 this[System.Int32 i] get")]
    // A class of a client may no longer override it, although the base class still allows it.
    [InlineData(
        "public class A { public override string ToString() => null; } public class C : A { public override string ToString() => null; }",
        "public class A { public override string ToString() => null; } public class C : A { public sealed override string ToString() => null; }",
        "N.C method override System.String ToString()")]
    [InlineData(
        "public class A { public virtual int P => 1; } public class B : A { } public class C : B { public override int P => 1; }",
        "public class A { public virtual int P => 1; } public class B : A { public sealed override int P => 1; } public class C : B { }",
        "N.C property virtual System.Int32 P get")]
    public void HiddenBaseMemberIsMissing(string oldTypes, string newTypes, string line)
    {
        var oldSurface = TestLibraries.Surface(Source(oldTypes));
        Assert.Contains(line, oldSurface.Lines);
        var problems = ApiComparison.Compare(oldSurface, TestLibraries.Surface(Source(newTypes)), EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains(line, StringComparison.Ordinal));
    }

    [Fact]
    public void DerivedIndexerOverloadDoesNotHideTheBaseIndexer()
    {
        var oldSurface = TestLibraries.Surface(Source(
            "public class A { public int this[int i] => 1; } public class C : A { public int this[int i] => 1; }"));
        var newSurface = TestLibraries.Surface(Source(
            "public class A { public int this[int i] => 1; } public class C : A { public int this[string s] => 1; }"));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void DerivedOverloadDoesNotHideTheBaseMethod()
    {
        var oldSurface = TestLibraries.Surface(Source(
            "public class S { public int M(int a) => 1; } public class F : S { public int M(int a) => 2; }"));
        var newSurface = TestLibraries.Surface(Source(
            "public class S { public int M(int a) => 1; } public class F : S { public int M(string s) => 2; }"));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void OverrideOfOneAccessorLeavesTheOtherOneInherited()
    {
        var oldSurface = TestLibraries.Surface(Source(
            "public class S { public virtual int P { get; set; } } public class F : S { public override int P { get; set; } }"));
        var newSurface = TestLibraries.Surface(Source(
            "public class S { public virtual int P { get; set; } } public class F : S { public override int P { get => 1; } }"));
        Assert.Empty(ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void OverrideAndNonVirtualDifferOnDerivableClassOnly()
    {
        var oldDerivable = TestLibraries.Surface(Source(
            "public class B { public virtual int M() => 1; } public class C : B { public override int M() => 1; }"));
        var newDerivable = TestLibraries.Surface(Source(
            "public class B { public virtual int M() => 1; } public class C : B { public new int M() => 1; }"));
        Assert.Contains(ApiComparison.Compare(oldDerivable, newDerivable, EmptyNotYet, EmptyAccepted),
            p => p.Contains("missing from 2.0", StringComparison.Ordinal) && p.Contains("N.C method", StringComparison.Ordinal));

        var oldSealed = TestLibraries.Surface(Source(
            "public class B { public virtual int M() => 1; } public sealed class C : B { public override int M() => 1; }"));
        var newSealed = TestLibraries.Surface(Source(
            "public class B { public virtual int M() => 1; } public sealed class C : B { public new int M() => 1; }"));
        Assert.Empty(ApiComparison.Compare(oldSealed, newSealed, EmptyNotYet, EmptyAccepted));
    }

    [Fact]
    public void ChangedIndexerSuggestsAChangedLine()
    {
        var oldSurface = TestLibraries.Surface(Source("public class C { public int this[int i] => 0; }"));
        var newSurface = TestLibraries.Surface(Source("public class C { public long this[int i] => 0; }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("N.C indexer", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains("N.C indexer", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains($"changed | {oldLine} | {newLine} | ", StringComparison.Ordinal));
    }

    [Fact]
    public void AcceptedRenameOnInterfaceDoesNotAllowTheOldNameToo()
    {
        var oldSurface = TestLibraries.Surface(Source("public interface I { int Id { get; } }"));
        var newSurface = TestLibraries.Surface(Source("public interface I { int HeroId { get; } long Id { get; } }"));
        var oldLine = oldSurface.Lines.Single(l => l.Contains("I property", StringComparison.Ordinal));
        var newLine = newSurface.Lines.Single(l => l.Contains(" HeroId ", StringComparison.Ordinal));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, $"# header\nchanged | {oldLine} | {newLine} | renamed\n");
        Assert.Contains(problems, p => p.Contains("new member on interface", StringComparison.Ordinal) && p.Contains("System.Int64 Id get", StringComparison.Ordinal));
    }

    [Fact]
    public void ChangedInterfaceMemberWithoutAcceptedLineIsAlsoANewMember()
    {
        var oldSurface = TestLibraries.Surface(Source("public interface I { int A(int x); }"));
        var newSurface = TestLibraries.Surface(Source("public interface I { int A(long x); }"));
        var problems = ApiComparison.Compare(oldSurface, newSurface, EmptyNotYet, EmptyAccepted);
        Assert.Contains(problems, p => p.Contains("missing from 2.0", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("new member on interface", StringComparison.Ordinal));
    }
}
