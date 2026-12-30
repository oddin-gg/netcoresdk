using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Oddin.OddsFeedSdk.CompatibilityTests.Api;

public enum LineKind
{
    Type,
    Supertype,
    Field,
    EnumMember,
    PropertyAccessor,
    IndexerAccessor,
    Event,
    Constructor,
    Method,
    Operator,
}

public sealed class LineDescriptor
{
    public string FullLine { get; init; } = "";
    public LineKind Kind { get; init; }
    public string TypeName { get; init; } = "";
    public string TypeIdentity { get; init; } = "";
    public string MemberName { get; init; } = "";
    public string? Accessor { get; init; }
    public string? ParamKey { get; init; }
    public string Identity { get; init; } = "";
    public bool IsAbstract { get; init; }
    public bool IsOverride { get; init; }
    public bool IsVisible { get; init; }
    public string? DocId { get; init; }
}

public sealed class SurfaceType
{
    public string DisplayName { get; init; } = "";
    public string Identity { get; init; } = "";
    public TypeKind Kind { get; init; }
    public bool IsAccessible { get; init; }
    public bool IsAbstract { get; init; }
    public bool IsSealed { get; init; }
    public bool IsStatic { get; init; }
    public bool HasAccessibleConstructor { get; init; }
    public bool IsDerivable => Kind == TypeKind.Class && !IsSealed && !IsStatic && HasAccessibleConstructor;
    public LineDescriptor TypeLine { get; init; } = null!;
    public IReadOnlyList<LineDescriptor> SupertypeLines { get; init; } = [];
    public IReadOnlyList<LineDescriptor> MemberLines { get; init; } = [];
    public IReadOnlyList<SurfaceType> BaseTypes { get; init; } = [];
    public IReadOnlyList<LineDescriptor> AllLines => [TypeLine, .. SupertypeLines, .. MemberLines];
}

public sealed class ApiSurface
{
    private static readonly SymbolDisplayFormat FallbackWithNullable = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    private static readonly SymbolDisplayFormat FallbackWithoutNullable = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    private ApiSurface(
        IReadOnlyList<string> lines,
        IReadOnlyList<LineDescriptor> allLineDescriptors,
        IReadOnlyDictionary<string, SurfaceType> types,
        IReadOnlyDictionary<string, SurfaceType> allTypes)
    {
        Lines = lines;
        AllLineDescriptors = allLineDescriptors;
        Types = types;
        AllTypes = allTypes;
        var byString = new Dictionary<string, LineDescriptor>(StringComparer.Ordinal);
        foreach (var d in allLineDescriptors)
            byString[d.FullLine] = d;
        LineByString = byString;
    }

    public IReadOnlyList<string> Lines { get; }
    public IReadOnlyList<LineDescriptor> AllLineDescriptors { get; }
    public IReadOnlyDictionary<string, SurfaceType> Types { get; }
    public IReadOnlyDictionary<string, SurfaceType> AllTypes { get; }
    public IReadOnlyDictionary<string, LineDescriptor> LineByString { get; }

    public static ApiSurface Read(string dllPath) => Read(MetadataReference.CreateFromFile(dllPath));

    public static ApiSurface Read(MetadataReference reference)
    {
        var references = new List<MetadataReference>(RoslynReferences.RuntimeReferences) { reference };
        var compilation = CSharpCompilation.Create("Surface", references: references);
        var assembly = compilation.GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol
            ?? throw new InvalidOperationException("The reference is not an assembly: " + reference.Display);

        var allSymbols = new List<INamedTypeSymbol>();
        CollectTypes(assembly.GlobalNamespace, allSymbols);

        var allTypes = new Dictionary<string, SurfaceType>(StringComparer.Ordinal);
        foreach (var symbol in allSymbols)
        {
            var type = BuildType(symbol, assembly);
            allTypes[type.Identity] = type;
        }

        // Base classes in the same assembly are linked after all types exist.
        var linked = new Dictionary<string, SurfaceType>(StringComparer.Ordinal);
        foreach (var symbol in allSymbols)
        {
            var type = allTypes[TypeIdentity(symbol)];
            var bases = new List<SurfaceType>();
            for (var b = symbol.BaseType; b is not null; b = b.BaseType)
            {
                if (b.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum)
                    continue;
                if (!SymbolEqualityComparer.Default.Equals(b.ContainingAssembly, assembly))
                    continue;
                var baseId = TypeIdentity(b.OriginalDefinition);
                if (allTypes.TryGetValue(baseId, out var baseType))
                    bases.Add(baseType);
            }
            linked[type.Identity] = new SurfaceType
            {
                DisplayName = type.DisplayName,
                Identity = type.Identity,
                Kind = type.Kind,
                IsAccessible = type.IsAccessible,
                IsAbstract = type.IsAbstract,
                IsSealed = type.IsSealed,
                IsStatic = type.IsStatic,
                HasAccessibleConstructor = type.HasAccessibleConstructor,
                TypeLine = type.TypeLine,
                SupertypeLines = type.SupertypeLines,
                MemberLines = type.MemberLines,
                BaseTypes = bases,
            };
        }

        var accessibleTypes = new Dictionary<string, SurfaceType>(StringComparer.Ordinal);
        var descriptors = new List<LineDescriptor>();
        foreach (var type in linked.Values)
        {
            if (!type.IsAccessible)
                continue;
            accessibleTypes[type.Identity] = type;
            descriptors.AddRange(type.AllLines);
        }

        var lines = descriptors.Select(d => d.FullLine).Distinct(StringComparer.Ordinal).OrderBy(l => l, StringComparer.Ordinal).ToList();
        return new ApiSurface(lines, descriptors, accessibleTypes, linked);
    }

    private static void CollectTypes(INamespaceSymbol ns, List<INamedTypeSymbol> result)
    {
        foreach (var type in ns.GetTypeMembers())
            CollectType(type, result);
        foreach (var child in ns.GetNamespaceMembers())
            CollectTypes(child, result);
    }

    private static void CollectType(INamedTypeSymbol type, List<INamedTypeSymbol> result)
    {
        result.Add(type);
        foreach (var nested in type.GetTypeMembers())
            CollectType(nested, result);
    }

    private static SurfaceType BuildType(INamedTypeSymbol symbol, IAssemblySymbol assembly)
    {
        var displayName = FormatTypeDefinitionName(symbol, includeVariance: false);
        var identity = TypeIdentity(symbol);
        var accessible = IsAccessibleType(symbol);
        var hasAccessibleCtor = symbol.InstanceConstructors.Any(c => IsVisibleAccessibility(c.DeclaredAccessibility));

        var typeLineFull = BuildTypeLine(symbol, displayName, includeNullable: true);
        var typeLine = new LineDescriptor
        {
            FullLine = typeLineFull,
            Kind = LineKind.Type,
            TypeName = displayName,
            TypeIdentity = identity,
            MemberName = displayName,
            Identity = identity,
            DocId = symbol.GetDocumentationCommentId(),
        };

        var supertypeLines = new List<LineDescriptor>();
        var seenSupertypeLines = new HashSet<string>(StringComparer.Ordinal);
        // Enums only get framework interfaces from System.Enum, which depend on the runtime.
        if (symbol.TypeKind != TypeKind.Enum)
        {
            var ownInterfaces = new List<INamedTypeSymbol>();
            foreach (var iface in symbol.Interfaces)
                ownInterfaces.Add(iface);

            for (var b = symbol.BaseType; b is not null; b = b.BaseType)
            {
                if (b.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum)
                    break;
                if (IsAccessibleType(b))
                    AddSupertypeLine(supertypeLines, seenSupertypeLines, displayName, identity, b, symbol);
                // Nothing inherited through a framework base class belongs to our API.
                if (!SymbolEqualityComparer.Default.Equals(b.ContainingAssembly, assembly))
                    break;
                foreach (var iface in b.Interfaces)
                    ownInterfaces.Add(iface);
            }

            var queue = new Queue<INamedTypeSymbol>(ownInterfaces);
            var seenInterfaces = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            while (queue.Count > 0)
            {
                var iface = queue.Dequeue();
                if (!seenInterfaces.Add(iface))
                    continue;
                if (IsAccessibleType(iface))
                    AddSupertypeLine(supertypeLines, seenSupertypeLines, displayName, identity, iface, symbol);
                foreach (var parent in iface.Interfaces)
                    queue.Enqueue(parent);
            }
        }

        var memberLines = new List<LineDescriptor>();
        BuildMemberLines(symbol, assembly, displayName, identity, memberLines);

        return new SurfaceType
        {
            DisplayName = displayName,
            Identity = identity,
            Kind = symbol.TypeKind,
            IsAccessible = accessible,
            IsAbstract = symbol.IsAbstract,
            IsSealed = symbol.IsSealed,
            IsStatic = symbol.IsStatic,
            HasAccessibleConstructor = hasAccessibleCtor,
            TypeLine = typeLine,
            SupertypeLines = supertypeLines,
            MemberLines = memberLines,
        };
    }

    private static void AddSupertypeLine(
        List<LineDescriptor> lines,
        HashSet<string> seen,
        string displayName,
        string identity,
        INamedTypeSymbol supertype,
        INamedTypeSymbol derived)
    {
        var full = $"{displayName} : {FormatType(supertype, includeNullable: true)}";
        if (!seen.Add(full))
            return;
        lines.Add(new LineDescriptor
        {
            FullLine = full,
            Kind = LineKind.Supertype,
            TypeName = displayName,
            TypeIdentity = identity,
            MemberName = FormatType(supertype, includeNullable: false),
            Identity = identity + " : " + FormatType(supertype, includeNullable: false),
            DocId = derived.GetDocumentationCommentId(),
        });
    }

    private static string BuildTypeLine(INamedTypeSymbol symbol, string displayName, bool includeNullable)
    {
        var kind = symbol.TypeKind switch
        {
            TypeKind.Class => "class",
            TypeKind.Struct => "struct",
            TypeKind.Interface => "interface",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => symbol.TypeKind.ToString().ToLowerInvariant(),
        };
        var modifiers = TypeModifiers(symbol);
        var name = FormatTypeDefinitionName(symbol, includeVariance: true);
        var sb = new StringBuilder();
        sb.Append("type ").Append(kind).Append(' ');
        if (modifiers.Length > 0)
            sb.Append(modifiers);
        sb.Append(name);
        if (symbol.TypeKind == TypeKind.Enum && symbol.EnumUnderlyingType is not null)
            sb.Append(" : ").Append(FormatType(symbol.EnumUnderlyingType, includeNullable));
        sb.Append(FormatConstraints(symbol.TypeParameters, includeNullable));
        sb.Append(ObsoleteSuffix(symbol));
        return sb.ToString();
    }

    private static string TypeModifiers(INamedTypeSymbol symbol)
    {
        switch (symbol.TypeKind)
        {
            case TypeKind.Class:
                if (symbol.IsStatic) return "static ";
                if (symbol.IsAbstract) return "abstract ";
                if (symbol.IsSealed) return "sealed ";
                return "";
            case TypeKind.Struct:
                var mods = "";
                if (symbol.IsRefLikeType) mods += "ref ";
                if (symbol.IsReadOnly) mods += "readonly ";
                return mods;
            default:
                return "";
        }
    }

    private static void BuildMemberLines(INamedTypeSymbol typeSymbol, IAssemblySymbol assembly, string typeDisplay, string typeIdentity, List<LineDescriptor> lines)
    {
        var typeKind = typeSymbol.TypeKind;
        var isDerivable = typeKind == TypeKind.Class && !typeSymbol.IsSealed && !typeSymbol.IsStatic
            && typeSymbol.InstanceConstructors.Any(c => IsVisibleAccessibility(c.DeclaredAccessibility));

        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is INamedTypeSymbol)
                continue;
            if (member.Name.Contains('<') || member.Name.Contains('>'))
                continue;

            if (member is IMethodSymbol method)
            {
                if (method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd
                    or MethodKind.EventRemove or MethodKind.StaticConstructor or MethodKind.Destructor)
                    continue;
                if (typeKind == TypeKind.Enum && method.MethodKind == MethodKind.Constructor)
                    continue;
            }

            if (member is IFieldSymbol field)
            {
                if (typeKind == TypeKind.Enum)
                {
                    if (!field.IsStatic || !field.IsConst)
                        continue;
                    var value = FormatConstant(field.ConstantValue);
                    var full = $"{typeDisplay} enum-member {field.Name} = {value}{ObsoleteSuffix(field)}";
                    lines.Add(new LineDescriptor
                    {
                        FullLine = full,
                        Kind = LineKind.EnumMember,
                        TypeName = typeDisplay,
                        TypeIdentity = typeIdentity,
                        MemberName = field.Name,
                        Identity = "named:" + field.Name,
                        IsVisible = IsVisibleAccessibility(field.DeclaredAccessibility),
                        DocId = field.GetDocumentationCommentId(),
                    });
                    continue;
                }

                if (!IsVisibleAccessibility(field.DeclaredAccessibility))
                    continue;

                string FieldLine()
                {
                    var mods = new List<string>();
                    if (field.IsConst)
                    {
                        var acc = AccessibilityModifier(field.DeclaredAccessibility);
                        if (acc.Length > 0) mods.Add(acc);
                        mods.Add("const");
                    }
                    else
                    {
                        if (field.IsStatic) mods.Add("static");
                        var acc = AccessibilityModifier(field.DeclaredAccessibility);
                        if (acc.Length > 0) mods.Add(acc);
                        if (field.IsRequired) mods.Add("required");
                        if (field.IsReadOnly) mods.Add("readonly");
                        if (field.IsVolatile) mods.Add("volatile");
                    }
                    var modText = mods.Count == 0 ? "" : string.Join(" ", mods) + " ";
                    var value = field.IsConst ? " = " + FormatConstant(field.ConstantValue) : "";
                    return $"{typeDisplay} field {modText}{FormatType(field.Type, includeNullable: true)} {field.Name}{value}{ObsoleteSuffix(field)}";
                }

                lines.Add(new LineDescriptor
                {
                    FullLine = FieldLine(),
                    Kind = LineKind.Field,
                    TypeName = typeDisplay,
                    TypeIdentity = typeIdentity,
                    MemberName = field.Name,
                    Identity = "named:" + field.Name,
                    IsVisible = true,
                    DocId = field.GetDocumentationCommentId(),
                });
                continue;
            }

            if (member is IPropertySymbol property)
            {
                var propertyVisible = IsVisibleAccessibility(property.DeclaredAccessibility);
                if (!propertyVisible && !property.IsAbstract)
                    continue;

                AddAccessor(property.GetMethod, "get");
                AddAccessor(property.SetMethod, property.SetMethod?.IsInitOnly == true ? "init" : "set");

                void AddAccessor(IMethodSymbol? accessor, string accessorKind)
                {
                    if (accessor is null)
                        return;
                    var accessorVisible = IsVisibleAccessibility(accessor.DeclaredAccessibility)
                        || (property.IsAbstract && accessor.DeclaredAccessibility != Accessibility.Private);
                    if (!accessorVisible)
                        return;

                    string Line()
                    {
                        var mods = MemberModifiers(
                            property.IsStatic,
                            accessor.DeclaredAccessibility,
                            property.IsAbstract,
                            property.IsVirtual,
                            property.IsOverride,
                            property.IsOverride && IsOverrideRootOutsideAssembly(property, assembly),
                            property.IsSealed,
                            property.IsRequired,
                            typeKind,
                            isDerivable);
                        var modText = mods.Count == 0 ? "" : string.Join(" ", mods) + " ";
                        var typeText = FormatType(property.Type, includeNullable: true);
                        if (property.ReturnsByRef)
                            typeText = "ref " + typeText;
                        else if (property.ReturnsByRefReadonly)
                            typeText = "ref readonly " + typeText;
                        // The stricter of the two attributes counts; its text is the longer one.
                        var obsolete = ObsoleteSuffix(property);
                        var accessorObsolete = ObsoleteSuffix(accessor);
                        if (accessorObsolete.Length > obsolete.Length)
                            obsolete = accessorObsolete;
                        if (property.IsIndexer)
                        {
                            var parameters = FormatParameters(property.Parameters, includeNullable: true, isExtensionMethod: false);
                            return $"{typeDisplay} indexer {modText}{typeText} this[{parameters}] {accessorKind}{obsolete}";
                        }
                        return $"{typeDisplay} property {modText}{typeText} {property.Name} {accessorKind}{obsolete}";
                    }

                    var paramKey = property.IsIndexer ? ParamKey(property.Parameters) : null;
                    lines.Add(new LineDescriptor
                    {
                        FullLine = Line(),
                        Kind = property.IsIndexer ? LineKind.IndexerAccessor : LineKind.PropertyAccessor,
                        TypeName = typeDisplay,
                        TypeIdentity = typeIdentity,
                        MemberName = property.IsIndexer ? "this" : property.Name,
                        Accessor = accessorKind,
                        ParamKey = paramKey,
                        Identity = property.IsIndexer ? "named:this[" + paramKey + "]" : "named:" + property.Name,
                        IsAbstract = property.IsAbstract,
                        IsOverride = property.IsOverride,
                        IsVisible = IsVisibleAccessibility(accessor.DeclaredAccessibility),
                        DocId = property.GetDocumentationCommentId() + "#" + accessorKind,
                    });
                }
                continue;
            }

            if (member is IEventSymbol ev)
            {
                var eventVisible = IsVisibleAccessibility(ev.DeclaredAccessibility);
                if (!eventVisible && !ev.IsAbstract)
                    continue;

                string EventLine()
                {
                    var mods = MemberModifiers(
                        ev.IsStatic,
                        ev.DeclaredAccessibility,
                        ev.IsAbstract,
                        ev.IsVirtual,
                        ev.IsOverride,
                        ev.IsOverride && IsOverrideRootOutsideAssembly(ev, assembly),
                        ev.IsSealed,
                        isRequired: false,
                        typeKind,
                        isDerivable);
                    var modText = mods.Count == 0 ? "" : string.Join(" ", mods) + " ";
                    return $"{typeDisplay} event {modText}{FormatType(ev.Type, includeNullable: true)} {ev.Name}{ObsoleteSuffix(ev)}";
                }

                lines.Add(new LineDescriptor
                {
                    FullLine = EventLine(),
                    Kind = LineKind.Event,
                    TypeName = typeDisplay,
                    TypeIdentity = typeIdentity,
                    MemberName = ev.Name,
                    Identity = "named:" + ev.Name,
                    IsAbstract = ev.IsAbstract,
                    IsOverride = ev.IsOverride,
                    IsVisible = eventVisible,
                    DocId = ev.GetDocumentationCommentId(),
                });
                continue;
            }

            if (member is IMethodSymbol methodSymbol)
            {
                var visible = IsVisibleAccessibility(methodSymbol.DeclaredAccessibility);
                if (!visible && !methodSymbol.IsAbstract)
                    continue;
                if (methodSymbol.MethodKind == MethodKind.Constructor && methodSymbol.IsStatic)
                    continue;

                var isCtor = methodSymbol.MethodKind == MethodKind.Constructor;
                var isOperator = methodSymbol.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion;
                var kind = isCtor ? LineKind.Constructor : isOperator ? LineKind.Operator : LineKind.Method;
                var paramKey = ParamKey(methodSymbol.Parameters);

                string MethodLine()
                {
                    var mods = MemberModifiers(
                        methodSymbol.IsStatic,
                        methodSymbol.DeclaredAccessibility,
                        methodSymbol.IsAbstract,
                        methodSymbol.IsVirtual,
                        methodSymbol.IsOverride,
                        methodSymbol.IsOverride && IsOverrideRootOutsideAssembly(methodSymbol, assembly),
                        methodSymbol.IsSealed,
                        isRequired: false,
                        typeKind,
                        isDerivable);
                    var modText = mods.Count == 0 ? "" : string.Join(" ", mods) + " ";
                    var parameters = FormatParameters(methodSymbol.Parameters, includeNullable: true, methodSymbol.IsExtensionMethod);
                    var obsolete = ObsoleteSuffix(methodSymbol);
                    if (isCtor)
                        return $"{typeDisplay} ctor {modText}({parameters}){obsolete}";

                    var returnType = FormatType(methodSymbol.ReturnType, includeNullable: true);
                    if (methodSymbol.ReturnsByRef)
                        returnType = "ref " + returnType;
                    else if (methodSymbol.ReturnsByRefReadonly)
                        returnType = "ref readonly " + returnType;
                    var typeParams = FormatTypeParameterList(methodSymbol.TypeParameters, includeVariance: false);
                    var constraints = FormatConstraints(methodSymbol.TypeParameters, includeNullable: true);
                    var keyword = isOperator ? "operator" : "method";
                    return $"{typeDisplay} {keyword} {modText}{returnType} {methodSymbol.Name}{typeParams}({parameters}){constraints}{obsolete}";
                }

                lines.Add(new LineDescriptor
                {
                    FullLine = MethodLine(),
                    Kind = kind,
                    TypeName = typeDisplay,
                    TypeIdentity = typeIdentity,
                    MemberName = methodSymbol.Name,
                    ParamKey = paramKey,
                    Identity = isCtor
                        ? "ctor:" + methodSymbol.Name + "(" + paramKey + ")"
                        : isOperator
                            ? "operator:" + methodSymbol.Name + "(" + paramKey + ")"
                                + (methodSymbol.MethodKind == MethodKind.Conversion ? "->" + FormatType(methodSymbol.ReturnType, includeNullable: false) : "")
                            : "method:" + methodSymbol.Name + "`" + methodSymbol.TypeParameters.Length + "(" + paramKey + ")",
                    IsAbstract = methodSymbol.IsAbstract,
                    IsOverride = methodSymbol.IsOverride,
                    IsVisible = visible,
                    DocId = methodSymbol.GetDocumentationCommentId(),
                });
            }
        }
    }

    private static bool IsOverrideRootOutsideAssembly(ISymbol symbol, IAssemblySymbol assembly)
    {
        ISymbol root = symbol;
        while (true)
        {
            ISymbol? overridden = root switch
            {
                IMethodSymbol method => method.OverriddenMethod,
                IPropertySymbol property => property.OverriddenProperty,
                IEventSymbol ev => ev.OverriddenEvent,
                _ => null,
            };
            if (overridden is null)
                break;
            root = overridden;
        }
        return !SymbolEqualityComparer.Default.Equals(root.ContainingAssembly, assembly);
    }

    private static List<string> MemberModifiers(
        bool isStatic,
        Accessibility accessibility,
        bool isAbstract,
        bool isVirtual,
        bool isOverride,
        bool overrideRootOutsideAssembly,
        bool isSealed,
        bool isRequired,
        TypeKind typeKind,
        bool isDerivable)
    {
        var mods = new List<string>();
        if (isStatic) mods.Add("static");
        var acc = AccessibilityModifier(accessibility);
        if (acc.Length > 0) mods.Add(acc);
        if (isRequired) mods.Add("required");
        if (isAbstract)
        {
            mods.Add("abstract");
        }
        else if (isOverride && overrideRootOutsideAssembly)
        {
            if (isSealed && typeKind == TypeKind.Class && isDerivable)
                mods.Add("sealed");
            mods.Add("override");
        }
        else if (isSealed)
        {
            // A sealed override blocks a derived class that overrides it.
            if (typeKind == TypeKind.Class && isDerivable)
                mods.Add("sealed");
        }
        else if (isVirtual || isOverride)
        {
            if (typeKind == TypeKind.Interface)
                mods.Add("virtual");
            else if (typeKind == TypeKind.Class && isDerivable)
                mods.Add("virtual");
        }
        return mods;
    }

    private static string AccessibilityModifier(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Protected or Accessibility.ProtectedOrInternal => "protected",
        Accessibility.Internal => "internal",
        Accessibility.ProtectedAndInternal => "private protected",
        _ => "",
    };

    internal static bool IsVisibleAccessibility(Accessibility accessibility) =>
        accessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;

    internal static bool IsAccessibleType(INamedTypeSymbol type)
    {
        if (type.ContainingType is not null && !IsAccessibleType(type.ContainingType))
            return false;
        return type.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;
    }

    private static string TypeIdentity(INamedTypeSymbol type) =>
        type.GetDocumentationCommentId() ?? FormatTypeDefinitionName(type, includeVariance: false);

    private static string FormatTypeDefinitionName(INamedTypeSymbol type, bool includeVariance)
    {
        var sb = new StringBuilder();
        AppendDefinitionName(sb, type, includeVariance);
        return sb.ToString();
    }

    private static void AppendDefinitionName(StringBuilder sb, INamedTypeSymbol type, bool includeVariance)
    {
        if (type.ContainingType is not null)
        {
            AppendDefinitionName(sb, type.ContainingType, includeVariance: false);
            sb.Append('.');
        }
        else if (!type.ContainingNamespace.IsGlobalNamespace)
        {
            sb.Append(type.ContainingNamespace.ToDisplayString());
            sb.Append('.');
        }
        sb.Append(type.Name);
        if (type.TypeParameters.Length > 0)
        {
            sb.Append('<');
            for (var i = 0; i < type.TypeParameters.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                var tp = type.TypeParameters[i];
                if (includeVariance)
                {
                    if (tp.Variance == VarianceKind.Out) sb.Append("out ");
                    else if (tp.Variance == VarianceKind.In) sb.Append("in ");
                }
                sb.Append(tp.Name);
            }
            sb.Append('>');
        }
    }

    internal static string FormatType(ITypeSymbol type, bool includeNullable)
    {
        var suffix = includeNullable && type.NullableAnnotation == NullableAnnotation.Annotated && !type.IsValueType ? "?" : "";
        switch (type)
        {
            case IArrayTypeSymbol array:
                return FormatType(array.ElementType, includeNullable) + "[" + new string(',', array.Rank - 1) + "]" + suffix;
            case IPointerTypeSymbol pointer:
                return FormatType(pointer.PointedAtType, includeNullable) + "*" + suffix;
            case ITypeParameterSymbol typeParameter:
                return typeParameter.Name + suffix;
            case IDynamicTypeSymbol:
                return "dynamic";
            case INamedTypeSymbol named:
                if (named.IsTupleType)
                {
                    var elements = named.TupleElements;
                    var parts = new List<string>();
                    foreach (var element in elements)
                    {
                        var name = string.IsNullOrEmpty(element.Name) ? "" : " " + element.Name;
                        parts.Add(FormatType(element.Type, includeNullable) + name);
                    }
                    return "(" + string.Join(", ", parts) + ")" + suffix;
                }
                var sb = new StringBuilder();
                AppendNamedName(sb, named, includeNullable);
                sb.Append(suffix);
                return sb.ToString();
            default:
                return type.ToDisplayString(includeNullable ? FallbackWithNullable : FallbackWithoutNullable) + suffix;
        }
    }

    private static void AppendNamedName(StringBuilder sb, INamedTypeSymbol named, bool includeNullable)
    {
        if (named.ContainingType is not null)
        {
            AppendNamedName(sb, named.ContainingType, includeNullable);
            sb.Append('.');
        }
        else if (!named.ContainingNamespace.IsGlobalNamespace)
        {
            sb.Append(named.ContainingNamespace.ToDisplayString());
            sb.Append('.');
        }
        sb.Append(named.Name);
        if (named.TypeArguments.Length > 0)
        {
            sb.Append('<');
            for (var i = 0; i < named.TypeArguments.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(FormatType(named.TypeArguments[i], includeNullable));
            }
            sb.Append('>');
        }
    }

    internal static string FormatTypeParameterList(IReadOnlyList<ITypeParameterSymbol> typeParameters, bool includeVariance)
    {
        if (typeParameters.Count == 0)
            return "";
        var parts = new List<string>();
        foreach (var tp in typeParameters)
        {
            var prefix = "";
            if (includeVariance)
            {
                if (tp.Variance == VarianceKind.Out) prefix = "out ";
                else if (tp.Variance == VarianceKind.In) prefix = "in ";
            }
            parts.Add(prefix + tp.Name);
        }
        return "<" + string.Join(", ", parts) + ">";
    }

    internal static string FormatConstraints(IReadOnlyList<ITypeParameterSymbol> typeParameters, bool includeNullable)
    {
        var parts = new List<string>();
        foreach (var tp in typeParameters)
        {
            var constraints = new List<string>();
            if (tp.HasReferenceTypeConstraint)
            {
                var q = includeNullable && tp.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated ? "?" : "";
                constraints.Add("class" + q);
            }
            if (tp.HasUnmanagedTypeConstraint)
                constraints.Add("unmanaged");
            else if (tp.HasValueTypeConstraint)
                constraints.Add("struct");
            if (tp.HasNotNullConstraint)
                constraints.Add("notnull");
            foreach (var constraintType in tp.ConstraintTypes)
                constraints.Add(FormatType(constraintType, includeNullable));
            if (tp.HasConstructorConstraint)
                constraints.Add("new()");
            if (constraints.Count > 0)
                parts.Add($"where {tp.Name} : {string.Join(", ", constraints)}");
        }
        return parts.Count == 0 ? "" : " " + string.Join(" ", parts);
    }

    private static string FormatParameters(IReadOnlyList<IParameterSymbol> parameters, bool includeNullable, bool isExtensionMethod)
    {
        var parts = new List<string>();
        foreach (var p in parameters)
        {
            var sb = new StringBuilder();
            if (isExtensionMethod && p.Ordinal == 0)
                sb.Append("this ");
            sb.Append(RefPrefix(p.RefKind));
            if (p.IsParams)
                sb.Append("params ");
            sb.Append(FormatType(p.Type, includeNullable));
            sb.Append(' ');
            sb.Append(EscapeIdentifier(p.Name));
            if (p.HasExplicitDefaultValue)
            {
                sb.Append(" = ");
                sb.Append(FormatConstant(p.ExplicitDefaultValue));
            }
            parts.Add(sb.ToString());
        }
        return string.Join(", ", parts);
    }

    private static string ParamKey(IReadOnlyList<IParameterSymbol> parameters)
    {
        var parts = new List<string>();
        foreach (var p in parameters)
            parts.Add(RefPrefix(p.RefKind) + FormatType(p.Type, includeNullable: false));
        return string.Join(", ", parts);
    }

    private static string RefPrefix(RefKind refKind) => refKind switch
    {
        RefKind.Ref => "ref ",
        RefKind.Out => "out ",
        RefKind.In => "in ",
        RefKind.RefReadOnlyParameter => "ref readonly ",
        _ => "",
    };

    private static string EscapeIdentifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    internal static string FormatConstant(object? value)
    {
        switch (value)
        {
            case null:
                return "null";
            case string s:
                return FormatLiteral(SymbolDisplay.FormatLiteral(s, quote: true));
            case char c:
                return FormatLiteral(SymbolDisplay.FormatLiteral(c, quote: true));
            case bool b:
                return b ? "true" : "false";
            case float f:
                return f.ToString("R", CultureInfo.InvariantCulture);
            case double d:
                return d.ToString("R", CultureInfo.InvariantCulture);
            case decimal m:
                return m.ToString(CultureInfo.InvariantCulture);
            case IFormattable formattable:
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            default:
                return value.ToString() ?? "";
        }
    }

    // A '?' in a literal would look like a nullable annotation to the line comparison.
    private static string FormatLiteral(string literal) => literal.Replace("?", "\\u003F");

    private static string ObsoleteSuffix(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass is not { Name: "ObsoleteAttribute" } attributeClass)
                continue;
            if (attributeClass.ContainingNamespace.ToDisplayString() != "System")
                continue;
            var error = false;
            if (attribute.ConstructorArguments.Length >= 2 && attribute.ConstructorArguments[1].Value is true)
                error = true;
            foreach (var named in attribute.NamedArguments)
            {
                if (named.Key == "Error" && named.Value.Value is true)
                    error = true;
            }
            return error ? " [Obsolete(error)]" : " [Obsolete]";
        }
        return "";
    }
}
