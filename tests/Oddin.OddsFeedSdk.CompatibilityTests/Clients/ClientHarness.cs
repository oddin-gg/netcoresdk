using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Oddin.OddsFeedSdk.CompatibilityTests.Api;

namespace Oddin.OddsFeedSdk.CompatibilityTests.Clients;

public enum PartStatus
{
    Waiting,
    LeftOut,
    Active,
    AcceptedChange,
}

public sealed record PartAnalysis(ClientPart Part, IReadOnlyList<string> UsedLines, PartStatus Status);

public sealed class ClientCompilation
{
    public CSharpCompilation Compilation { get; init; } = null!;
    public IReadOnlyList<SyntaxTree> Trees { get; init; } = [];
    public byte[] AssemblyBytes { get; init; } = [];
    public IReadOnlyList<Diagnostic> Errors { get; init; } = [];
}

public sealed record RunOutcome(IReadOnlyList<string> Failures, IReadOnlyList<string> AcceptedMissingDependencies, IReadOnlyList<string> RanParts);

public sealed record VerificationOutcome(IReadOnlyList<string> CompileFailures, RunOutcome Run)
{
    public IReadOnlyList<string> Failures => [.. CompileFailures, .. Run.Failures];
}

public static class ClientHarness
{
    private static readonly string[] ForeignPrefixes =
    [
        "RabbitMQ.Client",
        "Flurl",
        "System.Reactive",
        "Microsoft.Extensions.",
        "System.Configuration.ConfigurationManager",
        "System.Runtime.Caching",
    ];

    public static ClientCompilation Compile(IReadOnlyList<ClientPart> parts, string dllPath) =>
        Compile(parts, MetadataReference.CreateFromFile(dllPath));

    public static ClientCompilation Compile(IReadOnlyList<ClientPart> parts, MetadataReference reference)
    {
        var trees = parts
            .Select(p => CSharpSyntaxTree.ParseText(p.Source, new CSharpParseOptions(LanguageVersion.Latest), path: p.Name + ".cs"))
            .ToList();
        var compilation = RoslynReferences.CreateCompilation("Client", trees, [reference]);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        byte[] bytes = [];
        if (errors.Count == 0 && parts.Count > 0)
        {
            using var stream = new MemoryStream();
            var emit = compilation.Emit(stream);
            if (!emit.Success)
                errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            else
                bytes = stream.ToArray();
        }
        return new ClientCompilation { Compilation = compilation, Trees = trees, AssemblyBytes = bytes, Errors = errors };
    }

    public static IReadOnlyList<PartAnalysis> Analyze(
        ApiSurface baseline,
        ApiSurface current,
        IReadOnlyList<ClientPart> parts,
        string notYetThereContent,
        string acceptedDifferencesContent,
        ClientCompilation baselineCompilation)
    {
        var linesByDocKey = BuildLinesByDocKey(baseline);

        var (notYetEntries, _) = ApiComparison.ParseNotYet(notYetThereContent);
        var notYetSet = new HashSet<string>(notYetEntries.Select(e => e.Line), StringComparer.Ordinal);

        var acceptedEntries = ApiComparison.ParseAccepted(acceptedDifferencesContent, []);
        var acceptedSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in acceptedEntries)
        {
            if (!baseline.LineByString.TryGetValue(entry.Line, out var descriptor))
                continue;
            acceptedSet.Add(entry.Line);
            if (entry.Kind == "removed" && descriptor.Kind == LineKind.Type && !current.Types.ContainsKey(descriptor.TypeIdentity))
            {
                foreach (var other in baseline.AllLineDescriptors)
                {
                    if (other.TypeIdentity == descriptor.TypeIdentity)
                        acceptedSet.Add(other.FullLine);
                }
            }
        }

        var result = new List<PartAnalysis>();
        foreach (var part in parts)
        {
            var tree = baselineCompilation.Trees.First(t => t.FilePath == part.Name + ".cs");
            var used = CollectUsedLines(baselineCompilation.Compilation, tree, linesByDocKey);
            PartStatus status;
            if (used.Any(notYetSet.Contains))
                status = PartStatus.Waiting;
            else if (used.Any(acceptedSet.Contains))
                status = part.Kind == PartKind.HandWritten ? PartStatus.AcceptedChange : PartStatus.LeftOut;
            else
                status = PartStatus.Active;
            result.Add(new PartAnalysis(part, used.OrderBy(l => l, StringComparer.Ordinal).ToList(), status));
        }
        return result;
    }

    // The active parts must compile against the dll under test, and the assembly compiled against 1.1.39 must run with it.
    public static VerificationOutcome Verify(
        ClientCompilation baselineCompilation,
        IReadOnlyList<PartAnalysis> analyses,
        string dllUnderTestPath,
        bool allowMissingForeignDependencies) =>
        Verify(
            baselineCompilation,
            analyses,
            File.ReadAllBytes(dllUnderTestPath),
            MetadataReference.CreateFromFile(dllUnderTestPath),
            allowMissingForeignDependencies);

    public static VerificationOutcome Verify(
        ClientCompilation baselineCompilation,
        IReadOnlyList<PartAnalysis> analyses,
        byte[] dllUnderTestBytes,
        bool allowMissingForeignDependencies) =>
        Verify(
            baselineCompilation,
            analyses,
            dllUnderTestBytes,
            MetadataReference.CreateFromImage(dllUnderTestBytes),
            allowMissingForeignDependencies);

    private static VerificationOutcome Verify(
        ClientCompilation baselineCompilation,
        IReadOnlyList<PartAnalysis> analyses,
        byte[] dllUnderTestBytes,
        MetadataReference dllUnderTestReference,
        bool allowMissingForeignDependencies)
    {
        var activeParts = analyses.Where(a => a.Status == PartStatus.Active).Select(a => a.Part).ToList();
        var compiled = Compile(activeParts, dllUnderTestReference);
        var compileFailures = compiled.Errors.Select(e => "compile: " + e).ToList();
        var run = Run(analyses, baselineCompilation.AssemblyBytes, dllUnderTestBytes, allowMissingForeignDependencies);
        return new VerificationOutcome(compileFailures, run);
    }

    public static RunOutcome Run(
        IReadOnlyList<PartAnalysis> analyses,
        byte[] clientAssemblyBytes,
        string dllUnderTestPath,
        bool allowMissingForeignDependencies) =>
        Run(analyses, clientAssemblyBytes, File.ReadAllBytes(dllUnderTestPath), allowMissingForeignDependencies);

    public static RunOutcome Run(
        IReadOnlyList<PartAnalysis> analyses,
        byte[] clientAssemblyBytes,
        byte[] dllUnderTestBytes,
        bool allowMissingForeignDependencies)
    {
        var failures = new List<string>();
        var acceptedMissing = new List<string>();
        var ranParts = new List<string>();
        var active = analyses.Where(a => a.Status == PartStatus.Active).ToList();
        if (active.Count == 0)
            return new RunOutcome(failures, acceptedMissing, ranParts);

        var context = new DllLoadContext(dllUnderTestBytes);
        try
        {
            using var stream = new MemoryStream(clientAssemblyBytes);
            var clientAssembly = context.LoadFromStream(stream);
            foreach (var analysis in active)
            {
                var part = analysis.Part;
                try
                {
                    var type = FindType(clientAssembly, part);
                    if (type is null)
                    {
                        failures.Add($"{part.Name}: type not found in the compiled client");
                        continue;
                    }
                    if (type.IsGenericTypeDefinition)
                    {
                        var arguments = ResolveTypeArguments(type.GetGenericArguments(), clientAssembly);
                        type = type.MakeGenericType(arguments);
                    }

                    foreach (var caught in ExecutePart(type, part.Kind))
                    {
                        if (allowMissingForeignDependencies && TryMissingDependency(caught, out var dependency))
                        {
                            acceptedMissing.Add($"{part.Name}: {dependency}");
                            continue;
                        }
                        if (part.Kind == PartKind.HandWritten)
                        {
                            failures.Add($"{part.Name}: {Describe(caught)}");
                            continue;
                        }
                        var forbidden = FirstForbidden(caught);
                        if (forbidden is null)
                            continue;
                        failures.Add($"{part.Name}: {Describe(caught)}");
                    }
                    ranParts.Add(part.Name);
                }
                catch (Exception ex)
                {
                    if (allowMissingForeignDependencies && TryMissingDependency(ex, out var dependency))
                    {
                        acceptedMissing.Add($"{part.Name}: {dependency}");
                        continue;
                    }
                    failures.Add($"{part.Name}: {Describe(ex)}");
                }
            }
        }
        finally
        {
            context.Unload();
        }
        return new RunOutcome(failures, acceptedMissing, ranParts);
    }

    private static Dictionary<string, List<string>> BuildLinesByDocKey(ApiSurface baseline)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var type in baseline.Types.Values)
        {
            var typeDocId = type.TypeLine.DocId;
            AddMap(map, typeDocId, type.TypeLine.FullLine);
            foreach (var supertype in type.SupertypeLines)
                AddMap(map, typeDocId, supertype.FullLine);
            foreach (var member in type.MemberLines)
                AddMap(map, member.DocId, member.FullLine);
        }
        return map;
    }

    private static void AddMap(Dictionary<string, List<string>> map, string? key, string line)
    {
        if (key is null)
            return;
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        if (!list.Contains(line))
            list.Add(line);
    }

    private static HashSet<string> CollectUsedLines(
        CSharpCompilation compilation,
        SyntaxTree tree,
        Dictionary<string, List<string>> map)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var model = compilation.GetSemanticModel(tree);
        var classNode = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (classNode is null)
            return used;

        foreach (var node in classNode.DescendantNodesAndSelf())
        {
            var symbolInfo = model.GetSymbolInfo(node);
            if (symbolInfo.Symbol is not null)
                AddSymbol(symbolInfo.Symbol, node, used, map);

            if (node is ExpressionSyntax)
            {
                var typeInfo = model.GetTypeInfo(node);
                AddType(typeInfo.Type, used, map);
                AddType(typeInfo.ConvertedType, used, map);
                var conversion = model.GetConversion(node);
                if (conversion.IsUserDefined && conversion.MethodSymbol is not null)
                    AddSymbol(conversion.MethodSymbol, node, used, map);
            }

            var declared = model.GetDeclaredSymbol(node);
            AddDeclared(declared, used, map);
        }
        return used;
    }

    private static void AddSymbol(
        ISymbol symbol,
        SyntaxNode node,
        HashSet<string> used,
        Dictionary<string, List<string>> map)
    {
        switch (symbol)
        {
            case IMethodSymbol method:
                if (method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove)
                    return;
                AddByDocId(method.OriginalDefinition.GetDocumentationCommentId(), used, map);
                AddType(method.ContainingType, used, map);
                break;
            case IPropertySymbol property:
                foreach (var kind in PropertyAccessorKinds(node, property))
                    AddByDocId(property.OriginalDefinition.GetDocumentationCommentId() + "#" + kind, used, map);
                AddType(property.ContainingType, used, map);
                break;
            case IEventSymbol ev:
                AddByDocId(ev.OriginalDefinition.GetDocumentationCommentId(), used, map);
                AddType(ev.ContainingType, used, map);
                break;
            case IFieldSymbol field:
                AddByDocId(field.OriginalDefinition.GetDocumentationCommentId(), used, map);
                AddType(field.ContainingType, used, map);
                break;
            case INamedTypeSymbol type:
                AddType(type, used, map);
                break;
        }
    }

    private static void AddDeclared(ISymbol? declared, HashSet<string> used, Dictionary<string, List<string>> map)
    {
        switch (declared)
        {
            case IMethodSymbol method:
                foreach (var impl in method.ExplicitInterfaceImplementations)
                {
                    AddByDocId(impl.OriginalDefinition.GetDocumentationCommentId(), used, map);
                    AddType(impl.ContainingType, used, map);
                }
                if (method.OverriddenMethod is not null)
                {
                    AddByDocId(method.OverriddenMethod.OriginalDefinition.GetDocumentationCommentId(), used, map);
                    AddType(method.OverriddenMethod.ContainingType, used, map);
                }
                break;
            case IPropertySymbol property:
                foreach (var impl in property.ExplicitInterfaceImplementations)
                {
                    AddAllAccessors(impl, used, map);
                    AddType(impl.ContainingType, used, map);
                }
                if (property.OverriddenProperty is not null)
                {
                    AddAllAccessors(property.OverriddenProperty, used, map);
                    AddType(property.OverriddenProperty.ContainingType, used, map);
                }
                break;
            case IEventSymbol ev:
                foreach (var impl in ev.ExplicitInterfaceImplementations)
                {
                    AddByDocId(impl.OriginalDefinition.GetDocumentationCommentId(), used, map);
                    AddType(impl.ContainingType, used, map);
                }
                if (ev.OverriddenEvent is not null)
                {
                    AddByDocId(ev.OverriddenEvent.OriginalDefinition.GetDocumentationCommentId(), used, map);
                    AddType(ev.OverriddenEvent.ContainingType, used, map);
                }
                break;
        }
    }

    private static void AddAllAccessors(IPropertySymbol property, HashSet<string> used, Dictionary<string, List<string>> map)
    {
        var docId = property.OriginalDefinition.GetDocumentationCommentId();
        if (docId is null)
            return;
        if (property.GetMethod is not null)
            AddByDocId(docId + "#get", used, map);
        if (property.SetMethod is not null)
            AddByDocId(docId + (property.SetMethod.IsInitOnly ? "#init" : "#set"), used, map);
    }

    private static void AddType(ITypeSymbol? type, HashSet<string> used, Dictionary<string, List<string>> map)
    {
        if (type is null)
            return;
        switch (type)
        {
            case IArrayTypeSymbol array:
                AddType(array.ElementType, used, map);
                break;
            case IPointerTypeSymbol pointer:
                AddType(pointer.PointedAtType, used, map);
                break;
            case INamedTypeSymbol named:
                if (named.IsTupleType)
                {
                    foreach (var element in named.TupleElements)
                        AddType(element.Type, used, map);
                    break;
                }
                var definition = named.OriginalDefinition;
                AddByDocId(definition.GetDocumentationCommentId(), used, map);
                foreach (var argument in named.TypeArguments)
                    AddType(argument, used, map);
                break;
        }
    }

    private static void AddByDocId(string? docId, HashSet<string> used, Dictionary<string, List<string>> map)
    {
        if (docId is not null && map.TryGetValue(docId, out var lines))
        {
            foreach (var line in lines)
                used.Add(line);
        }
    }

    private static IEnumerable<string> PropertyAccessorKinds(SyntaxNode node, IPropertySymbol property)
    {
        var setKind = property.SetMethod?.IsInitOnly == true ? "init" : "set";
        for (var current = node; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case AssignmentExpressionSyntax assignment:
                    if (assignment.Left.Span.Contains(node.Span))
                    {
                        if (assignment.Kind() != SyntaxKind.SimpleAssignmentExpression)
                            return ["get", setKind];
                        return [setKind];
                    }
                    return ["get"];
                case PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression):
                    if (prefix.Operand.Span.Contains(node.Span))
                        return ["get", setKind];
                    break;
                case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression):
                    if (postfix.Operand.Span.Contains(node.Span))
                        return ["get", setKind];
                    break;
                case ArgumentSyntax argument when argument.RefKindKeyword.RawKind != 0:
                    if (argument.Expression.Span.Contains(node.Span))
                        return ["get", setKind];
                    break;
                case StatementSyntax:
                case ArrowExpressionClauseSyntax:
                case EqualsValueClauseSyntax:
                case LambdaExpressionSyntax:
                case ClassDeclarationSyntax:
                    return ["get"];
            }
        }
        return ["get"];
    }

    private static Type? FindType(Assembly assembly, ClientPart part)
    {
        var name = part.Arity > 0 ? $"{part.Name}`{part.Arity}" : part.Name;
        return assembly.GetType(name, throwOnError: false);
    }

    private static List<Exception> ExecutePart(Type type, PartKind kind)
    {
        var caught = new List<Exception>();
        // Compile every member first, so a missing member is found in a handler nobody calls.
        foreach (var member in MembersToPrepare(type))
        {
            try
            {
                RuntimeHelpers.PrepareMethod(member.MethodHandle);
            }
            catch (Exception ex)
            {
                caught.Add(ex);
            }
        }
        switch (kind)
        {
            case PartKind.Implementing:
                try
                {
                    Activator.CreateInstance(type);
                }
                catch (TargetInvocationException ex)
                {
                    caught.Add(ex.InnerException ?? ex);
                }
                catch (Exception ex)
                {
                    caught.Add(ex);
                }
                break;
            case PartKind.Derived:
                foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                {
                    try
                    {
                        var args = ctor.GetParameters().Select(p => DefaultValue(p.ParameterType)).ToArray();
                        ctor.Invoke(args);
                    }
                    catch (TargetInvocationException ex)
                    {
                        caught.Add(ex.InnerException ?? ex);
                    }
                    catch (Exception ex)
                    {
                        caught.Add(ex);
                    }
                }
                break;
            case PartKind.ConstructorCall:
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                             .OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    try
                    {
                        method.Invoke(null, null);
                    }
                    catch (TargetInvocationException ex)
                    {
                        caught.Add(ex.InnerException ?? ex);
                    }
                    catch (Exception ex)
                    {
                        caught.Add(ex);
                    }
                }
                break;
            case PartKind.HandWritten:
                try
                {
                    var run = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
                    if (run is null)
                        throw new MissingMethodException(type.FullName, "Run");
                    run.Invoke(null, null);
                }
                catch (TargetInvocationException ex)
                {
                    caught.Add(ex.InnerException ?? ex);
                }
                catch (Exception ex)
                {
                    caught.Add(ex);
                }
                break;
        }
        return caught;
    }

    private static IEnumerable<MethodBase> MembersToPrepare(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var ctor in type.GetConstructors(flags))
            yield return ctor;
        foreach (var method in type.GetMethods(flags))
        {
            if (!method.IsGenericMethodDefinition)
            {
                yield return method;
                continue;
            }
            yield return method.MakeGenericMethod(ResolveTypeArguments(method.GetGenericArguments(), type.Assembly));
        }
    }

    private static object? DefaultValue(Type type)
    {
        if (type.IsByRef)
            type = type.GetElementType()!;
        if (type.IsValueType)
            return Activator.CreateInstance(type);
        return null;
    }

    private static Type[] ResolveTypeArguments(Type[] parameters, Assembly clientAssembly)
    {
        var result = new Type[parameters.Length];
        var candidates = GetCandidateTypes(clientAssembly);
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            var attributes = parameter.GenericParameterAttributes;
            var constraints = parameter.GetGenericParameterConstraints();
            Type? chosen = null;
            if ((attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0)
            {
                chosen = typeof(int);
            }
            else
            {
                foreach (var constraint in constraints)
                {
                    if (!constraint.IsInterface && !constraint.IsClass)
                        continue;
                    if (Satisfies(constraint, attributes, constraints))
                    {
                        chosen = constraint;
                        break;
                    }
                }
                if (chosen is null)
                {
                    foreach (var candidate in candidates)
                    {
                        if (Satisfies(candidate, attributes, constraints))
                        {
                            chosen = candidate;
                            break;
                        }
                    }
                }
            }
            if (chosen is null)
                throw new InvalidOperationException($"No type argument satisfies the constraints of {parameter.Name}");
            result[i] = chosen;
        }
        return result;
    }

    private static bool Satisfies(Type candidate, GenericParameterAttributes attributes, Type[] constraints)
    {
        if (candidate.ContainsGenericParameters)
            return false;
        if ((attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0 && candidate.IsValueType)
            return false;
        if ((attributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0
            && !candidate.IsValueType
            && candidate.GetConstructor(Type.EmptyTypes) is null)
            return false;
        foreach (var constraint in constraints)
        {
            if (constraint.IsGenericParameter)
                continue;
            if (!constraint.IsAssignableFrom(candidate))
                return false;
        }
        return true;
    }

    private static List<Type> GetCandidateTypes(Assembly assembly)
    {
        var list = new List<Type> { typeof(object), typeof(int), typeof(DayOfWeek) };
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).ToArray()!;
        }
        foreach (var type in types.Where(t => t.IsPublic && !t.IsAbstract && !t.IsInterface && !t.IsGenericTypeDefinition))
        {
            if (type != typeof(object))
                list.Add(type);
        }
        return list;
    }

    private static Exception? FirstForbidden(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is ReflectionTypeLoadException reflection)
            {
                foreach (var loader in reflection.LoaderExceptions)
                {
                    if (loader is not null && FirstForbidden(loader) is { } inner)
                        return inner;
                }
            }
            if (current is TypeLoadException or MemberAccessException or FileNotFoundException or FileLoadException or BadImageFormatException
                or InvalidProgramException or EntryPointNotFoundException)
                return current;
        }
        return null;
    }

    private static bool TryMissingDependency(Exception ex, out string dependency)
    {
        dependency = "";
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is ReflectionTypeLoadException reflection)
            {
                foreach (var loader in reflection.LoaderExceptions)
                {
                    if (loader is not null && TryMissingDependency(loader, out dependency))
                        return true;
                }
            }
            if (current is FileNotFoundException notFound)
            {
                var name = notFound.FileName ?? notFound.Message;
                foreach (var prefix in ForeignPrefixes)
                {
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        dependency = prefix;
                        return true;
                    }
                }
            }
            if (current is TypeLoadException typeLoad)
            {
                foreach (var prefix in ForeignPrefixes)
                {
                    if (typeLoad.Message.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        dependency = prefix;
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var current = ex; current is not null; current = current.InnerException)
            parts.Add($"{current.GetType().Name}: {current.Message}");
        return string.Join(" -> ", parts);
    }

    private sealed class DllLoadContext : AssemblyLoadContext
    {
        private readonly Assembly _sdk;

        public DllLoadContext(byte[] dllBytes) : base(isCollectible: true)
        {
            using var stream = new MemoryStream(dllBytes);
            _sdk = LoadFromStream(stream);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, "Oddin.OddsFeedSdk", StringComparison.Ordinal))
                return _sdk;
            return null;
        }
    }
}
