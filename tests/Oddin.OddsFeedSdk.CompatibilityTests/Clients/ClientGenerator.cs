using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Oddin.OddsFeedSdk.CompatibilityTests.Api;

namespace Oddin.OddsFeedSdk.CompatibilityTests.Clients;

public enum PartKind
{
    Implementing,
    Derived,
    ConstructorCall,
    HandWritten,
}

public sealed record ClientPart(string Name, int Arity, PartKind Kind, string Source);

public sealed record GenerationResult(IReadOnlyList<ClientPart> Parts, IReadOnlyList<string> SkippedInterfaces);

public static class ClientGenerator
{
    public static GenerationResult Generate(IAssemblySymbol assembly)
    {
        var all = new List<INamedTypeSymbol>();
        Collect(assembly.GlobalNamespace, all);
        var accessible = all.Where(ApiSurface.IsAccessibleType)
            .OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal)
            .ToList();

        var parts = new List<ClientPart>();
        var skipped = new List<string>();
        foreach (var type in accessible.Where(t => t.TypeKind == TypeKind.Interface))
        {
            var source = TryBuildImplementing(type);
            if (source is null)
            {
                skipped.Add(type.ToDisplayString());
                continue;
            }
            parts.Add(new ClientPart("Impl_" + Sanitize(type), type.Arity, PartKind.Implementing, source));
        }

        foreach (var type in accessible.Where(t => t.TypeKind == TypeKind.Class))
        {
            if (TryBuildConstructorCall(type, out var ctorSource))
                parts.Add(new ClientPart("Ctor_" + Sanitize(type), type.Arity, PartKind.ConstructorCall, ctorSource));
            if (TryBuildDerived(type, out var derivedSource))
                parts.Add(new ClientPart("Derived_" + Sanitize(type), type.Arity, PartKind.Derived, derivedSource));
        }

        return new GenerationResult(parts, skipped);
    }

    public static IReadOnlyList<ClientPart> ReadHandWritten(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest));
        var root = tree.GetCompilationUnitRoot();
        var usings = string.Join("\n", root.Usings.Select(u => u.ToFullString().TrimEnd()));
        var parts = new List<ClientPart>();
        foreach (var cls in root.Members.OfType<ClassDeclarationSyntax>())
        {
            var name = cls.Identifier.Text;
            var text = (usings.Length > 0 ? usings + "\n" : "") + cls.ToFullString();
            parts.Add(new ClientPart(name, cls.TypeParameterList?.Parameters.Count ?? 0, PartKind.HandWritten, text));
        }
        return parts;
    }

    private static void Collect(INamespaceSymbol ns, List<INamedTypeSymbol> result)
    {
        foreach (var type in ns.GetTypeMembers())
            CollectType(type, result);
        foreach (var child in ns.GetNamespaceMembers())
            Collect(child, result);
    }

    private static void CollectType(INamedTypeSymbol type, List<INamedTypeSymbol> result)
    {
        result.Add(type);
        foreach (var nested in type.GetTypeMembers())
            CollectType(nested, result);
    }

    private static string? TryBuildImplementing(INamedTypeSymbol iface)
    {
        var interfaces = new List<INamedTypeSymbol> { iface };
        interfaces.AddRange(iface.AllInterfaces);

        foreach (var i in interfaces)
        {
            foreach (var member in i.GetMembers())
            {
                if (!member.IsAbstract)
                    continue;
                if (member is INamedTypeSymbol)
                    continue;
                if (member.DeclaredAccessibility != Accessibility.Public)
                    return null;
                if (member.IsStatic)
                    return null;
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        var className = "Impl_" + Sanitize(iface);
        var typeParams = ApiSurface.FormatTypeParameterList(iface.TypeParameters, includeVariance: false);
        var baseType = FormatCodeType(iface, includeNullable: false);
        var constraints = ApiSurface.FormatConstraints(iface.TypeParameters, includeNullable: true);
        sb.Append("public class ").Append(className).Append(typeParams).Append(" : ").Append(baseType).Append(constraints).AppendLine();
        sb.AppendLine("{");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in interfaces)
        {
            var ifaceSpec = FormatCodeType(i, includeNullable: false);
            foreach (var member in i.GetMembers())
            {
                if (!member.IsAbstract)
                    continue;
                if (member is INamedTypeSymbol)
                    continue;
                if (member.DeclaredAccessibility != Accessibility.Public)
                    continue;
                if (member.IsStatic)
                    continue;

                if (member is IMethodSymbol method)
                {
                    if (method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove)
                        continue;
                    var key = ifaceSpec + "|method|" + method.Name + "|" + ParamKey(method.Parameters) + "|" + method.TypeParameters.Length;
                    if (!seen.Add(key))
                        continue;
                    sb.Append("    ").Append(FormatMethodExplicit(ifaceSpec, method)).AppendLine();
                }
                else if (member is IPropertySymbol property)
                {
                    var key = ifaceSpec + "|property|" + property.Name + "|" + ParamKey(property.Parameters);
                    if (!seen.Add(key))
                        continue;
                    sb.Append("    ").Append(FormatPropertyExplicit(ifaceSpec, property)).AppendLine();
                }
                else if (member is IEventSymbol ev)
                {
                    var key = ifaceSpec + "|event|" + ev.Name;
                    if (!seen.Add(key))
                        continue;
                    sb.Append("    event ").Append(FormatCodeType(ev.Type)).Append(' ').Append(ifaceSpec).Append('.').Append(Escape(ev.Name)).AppendLine(" { add { } remove { } }");
                }
            }
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string FormatMethodExplicit(string ifaceSpec, IMethodSymbol method)
    {
        var returnType = FormatCodeType(method.ReturnType);
        if (method.ReturnsByRef)
            returnType = "ref " + returnType;
        else if (method.ReturnsByRefReadonly)
            returnType = "ref readonly " + returnType;
        var typeParams = ApiSurface.FormatTypeParameterList(method.TypeParameters, includeVariance: false);
        var parameters = FormatParametersSimple(method.Parameters);
        var body = method.ReturnsVoid ? "{ }" : "=> default;";
        return $"{returnType} {ifaceSpec}.{Escape(method.Name)}{typeParams}({parameters}) {body}";
    }

    private static string FormatPropertyExplicit(string ifaceSpec, IPropertySymbol property)
    {
        var type = FormatCodeType(property.Type);
        var accessors = new List<string>();
        if (property.GetMethod is { IsAbstract: true })
            accessors.Add("get => default;");
        if (property.SetMethod is { IsAbstract: true })
            accessors.Add(property.SetMethod.IsInitOnly ? "init { }" : "set { }");
        if (accessors.Count == 0)
        {
            if (property.GetMethod is not null)
                accessors.Add("get => default;");
            if (property.SetMethod is not null)
                accessors.Add(property.SetMethod.IsInitOnly ? "init { }" : "set { }");
        }
        var name = property.IsIndexer ? "this[" + FormatParametersSimple(property.Parameters) + "]" : Escape(property.Name);
        return $"{type} {ifaceSpec}.{name} {{ {string.Join(" ", accessors)} }}";
    }

    private static bool TryBuildConstructorCall(INamedTypeSymbol type, out string source)
    {
        source = "";
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic)
            return false;
        var ctors = type.InstanceConstructors
            .Where(c => !c.IsStatic && c.DeclaredAccessibility == Accessibility.Public)
            .OrderBy(c => c.ToDisplayString(), StringComparer.Ordinal)
            .ToList();
        if (ctors.Count == 0)
            return false;

        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        var typeParams = ApiSurface.FormatTypeParameterList(type.TypeParameters, includeVariance: false);
        var constraints = ApiSurface.FormatConstraints(type.TypeParameters, includeNullable: true);
        sb.Append("public static class Ctor_").Append(Sanitize(type)).Append(typeParams).Append(constraints).AppendLine();
        sb.AppendLine("{");
        var target = FormatCodeType(type, includeNullable: false);
        for (var ctorIndex = 0; ctorIndex < ctors.Count; ctorIndex++)
        {
            var ctor = ctors[ctorIndex];
            var args = new List<string>();
            var locals = new List<string>();
            var index = 0;
            foreach (var parameter in ctor.Parameters)
            {
                var parameterType = FormatCodeType(parameter.Type);
                var name = "p" + index++;
                if (parameter.RefKind is RefKind.Ref or RefKind.Out or RefKind.In or RefKind.RefReadOnlyParameter)
                {
                    locals.Add($"        {parameterType} {name} = default!;");
                    args.Add(ArgumentPrefix(parameter.RefKind) + name);
                }
                else
                {
                    args.Add($"default({parameterType})");
                }
            }
            sb.Append("    public static void Ctor").Append(ctorIndex).AppendLine("()");
            sb.AppendLine("    {");
            foreach (var local in locals)
                sb.AppendLine(local);
            sb.Append("        new ").Append(target).Append('(').Append(string.Join(", ", args)).AppendLine(");");
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");
        source = sb.ToString();
        return true;
    }

    private static bool TryBuildDerived(INamedTypeSymbol type, out string source)
    {
        source = "";
        if (type.TypeKind != TypeKind.Class || type.IsSealed || type.IsStatic)
            return false;
        var ctors = type.InstanceConstructors
            .Where(c => !c.IsStatic && ApiSurface.IsVisibleAccessibility(c.DeclaredAccessibility))
            .OrderBy(c => c.ToDisplayString(), StringComparer.Ordinal)
            .ToList();
        if (ctors.Count == 0)
            return false;

        var overrides = CollectAbstractOverrides(type);
        if (overrides is null)
            return false;

        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        var className = "Derived_" + Sanitize(type);
        var typeParams = ApiSurface.FormatTypeParameterList(type.TypeParameters, includeVariance: false);
        var baseType = FormatCodeType(type, includeNullable: false);
        var constraints = ApiSurface.FormatConstraints(type.TypeParameters, includeNullable: true);
        sb.Append("public class ").Append(className).Append(typeParams).Append(" : ").Append(baseType).Append(constraints).AppendLine();
        sb.AppendLine("{");
        foreach (var ctor in ctors)
        {
            var parameters = new List<string>();
            var args = new List<string>();
            var index = 0;
            foreach (var parameter in ctor.Parameters)
            {
                var parameterType = FormatCodeType(parameter.Type);
                var name = "p" + index++;
                parameters.Add(DeclarationPrefix(parameter.RefKind) + parameterType + " " + name);
                args.Add(ArgumentPrefix(parameter.RefKind) + name);
            }
            sb.Append("    public ").Append(className).Append('(').Append(string.Join(", ", parameters)).Append(") : base(").Append(string.Join(", ", args)).AppendLine(") { }");
        }
        foreach (var member in overrides)
        {
            var text = FormatOverride(member);
            if (text.Length > 0)
                sb.Append("    ").AppendLine(text);
        }
        sb.AppendLine("}");
        source = sb.ToString();
        return true;
    }

    private static List<ISymbol>? CollectAbstractOverrides(INamedTypeSymbol type)
    {
        var result = new List<ISymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is INamedTypeSymbol)
                    continue;
                if (member.Name.Contains('<') || member.Name.Contains('>'))
                    continue;
                if (member is IMethodSymbol method && method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet
                    or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.StaticConstructor
                    or MethodKind.Destructor or MethodKind.Constructor)
                    continue;
                var key = OverrideIdentity(member);
                if (key is null)
                    continue;
                if (!seen.Add(key))
                    continue;
                if (!member.IsAbstract)
                    continue;
                if (!ApiSurface.IsVisibleAccessibility(member.DeclaredAccessibility))
                    return null;
                result.Add(member);
            }
        }

        // An abstract class may leave interface members to its derived classes.
        foreach (var iface in type.AllInterfaces)
        {
            foreach (var member in iface.GetMembers())
            {
                if (!member.IsAbstract || member.IsStatic || member is INamedTypeSymbol)
                    continue;
                if (member.DeclaredAccessibility != Accessibility.Public)
                    continue;
                if (member is IMethodSymbol method && method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove)
                    continue;
                if (HasMemberInHierarchy(type, member))
                    continue;
                var key = OverrideIdentity(member);
                if (key is not null && !seen.Add(key))
                    continue;
                result.Add(member);
            }
        }
        return result;
    }

    private static bool HasMemberInHierarchy(INamedTypeSymbol type, ISymbol member)
    {
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers())
            {
                if (candidate is IMethodSymbol candidateMethod)
                {
                    foreach (var impl in candidateMethod.ExplicitInterfaceImplementations)
                    {
                        if (impl.Name == member.Name && member is IMethodSymbol method
                            && method.TypeParameters.Length == impl.TypeParameters.Length
                            && ParamKey(method.Parameters) == ParamKey(impl.Parameters))
                            return true;
                    }
                }
                else if (candidate is IPropertySymbol candidateProperty)
                {
                    foreach (var impl in candidateProperty.ExplicitInterfaceImplementations)
                    {
                        if (impl.Name == member.Name)
                            return true;
                    }
                }
                else if (candidate is IEventSymbol candidateEvent)
                {
                    foreach (var impl in candidateEvent.ExplicitInterfaceImplementations)
                    {
                        if (impl.Name == member.Name)
                            return true;
                    }
                }
                if (candidate.Name != member.Name)
                    continue;
                if (member is IMethodSymbol methodSymbol && candidate is IMethodSymbol candidateMethodSymbol)
                {
                    if (methodSymbol.TypeParameters.Length == candidateMethodSymbol.TypeParameters.Length
                        && ParamKey(methodSymbol.Parameters) == ParamKey(candidateMethodSymbol.Parameters))
                        return true;
                }
                else if (member is not IMethodSymbol && candidate is not IMethodSymbol)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string? OverrideIdentity(ISymbol member)
    {
        switch (member)
        {
            case IMethodSymbol method:
                return "method:" + method.Name + "`" + method.TypeParameters.Length + "(" + ParamKey(method.Parameters) + ")";
            case IPropertySymbol property:
                return "property:" + property.Name + "(" + ParamKey(property.Parameters) + ")";
            case IEventSymbol ev:
                return "event:" + ev.Name;
            default:
                return null;
        }
    }

    private static string FormatOverride(ISymbol member)
    {
        var access = member.DeclaredAccessibility == Accessibility.Public ? "public" : "protected";
        switch (member)
        {
            case IMethodSymbol method:
                {
                    var returnType = FormatCodeType(method.ReturnType);
                    if (method.ReturnsByRef)
                        returnType = "ref " + returnType;
                    else if (method.ReturnsByRefReadonly)
                        returnType = "ref readonly " + returnType;
                    var typeParams = ApiSurface.FormatTypeParameterList(method.TypeParameters, includeVariance: false);
                    var parameters = FormatParametersSimple(method.Parameters);
                    string body;
                    if (method.ReturnsVoid)
                        body = "{ }";
                    else if (method.ReturnsByRef || method.ReturnsByRefReadonly)
                        body = "=> throw new System.NotSupportedException();";
                    else
                        body = "=> default;";
                    return $"{access} override {returnType} {Escape(method.Name)}{typeParams}({parameters}) {body}";
                }
            case IPropertySymbol property:
                {
                    var type = FormatCodeType(property.Type);
                    var accessors = new List<string>();
                    if (property.GetMethod is { IsAbstract: true })
                        accessors.Add(AccessorModifier(property.GetMethod, property) + "get => default;");
                    if (property.SetMethod is { IsAbstract: true })
                        accessors.Add(AccessorModifier(property.SetMethod, property) + (property.SetMethod.IsInitOnly ? "init { }" : "set { }"));
                    if (accessors.Count == 0)
                    {
                        if (property.GetMethod is not null)
                            accessors.Add(AccessorModifier(property.GetMethod, property) + "get => default;");
                        if (property.SetMethod is not null)
                            accessors.Add(AccessorModifier(property.SetMethod, property) + (property.SetMethod.IsInitOnly ? "init { }" : "set { }"));
                    }
                    var name = property.IsIndexer ? "this[" + FormatParametersSimple(property.Parameters) + "]" : Escape(property.Name);
                    return $"{access} override {type} {name} {{ {string.Join(" ", accessors)} }}";
                }
            case IEventSymbol ev:
                return $"{access} override event {FormatCodeType(ev.Type)} {Escape(ev.Name)} {{ add {{ }} remove {{ }} }}";
            default:
                return "";
        }
    }

    private static string AccessorModifier(IMethodSymbol accessor, IPropertySymbol property)
    {
        if (accessor.DeclaredAccessibility == property.DeclaredAccessibility)
            return "";
        return accessor.DeclaredAccessibility switch
        {
            Accessibility.Protected or Accessibility.ProtectedOrInternal => "protected ",
            Accessibility.Internal => "internal ",
            Accessibility.ProtectedAndInternal => "private protected ",
            _ => "",
        };
    }

    private static string FormatParametersSimple(IReadOnlyList<IParameterSymbol> parameters)
    {
        var parts = new List<string>();
        foreach (var parameter in parameters)
            parts.Add(DeclarationPrefix(parameter.RefKind) + FormatCodeType(parameter.Type) + " " + Escape(parameter.Name));
        return string.Join(", ", parts);
    }

    private static string DeclarationPrefix(RefKind refKind) => refKind switch
    {
        RefKind.Ref => "ref ",
        RefKind.Out => "out ",
        RefKind.In => "in ",
        RefKind.RefReadOnlyParameter => "ref readonly ",
        _ => "",
    };

    private static string ArgumentPrefix(RefKind refKind) => refKind switch
    {
        RefKind.Ref => "ref ",
        RefKind.Out => "out ",
        RefKind.In => "in ",
        RefKind.RefReadOnlyParameter => "in ",
        _ => "",
    };

    private static string ParamKey(IReadOnlyList<IParameterSymbol> parameters)
    {
        var parts = new List<string>();
        foreach (var parameter in parameters)
            parts.Add(DeclarationPrefix(parameter.RefKind) + FormatCodeType(parameter.Type, includeNullable: false));
        return string.Join(", ", parts);
    }

    internal static string FormatCodeType(ITypeSymbol type, bool includeNullable = true) =>
        type.SpecialType == SpecialType.System_Void ? "void" : ApiSurface.FormatType(type, includeNullable);

    private static string Escape(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string Sanitize(INamedTypeSymbol type)
    {
        var parts = new List<string>();
        for (var current = type; current is not null; current = current.ContainingType)
            parts.Insert(0, current.Name);
        var ns = type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString() + ".";
        var raw = ns + string.Join(".", parts);
        var sb = new StringBuilder();
        foreach (var c in raw)
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        if (type.Arity > 0)
            sb.Append('_').Append(type.Arity);
        return sb.ToString();
    }
}
