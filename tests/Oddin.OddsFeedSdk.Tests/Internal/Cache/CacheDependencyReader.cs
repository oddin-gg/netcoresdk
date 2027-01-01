using System.Reflection;
using System.Reflection.Emit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>
/// Reads the metadata and IL of the given types, their nested and compiler-made types included, and
/// reports every reference to a type of a forbidden namespace: in a base type, an interface, a
/// generic argument or constraint, a field, a property, an event, a method's signature, a local, a
/// catch clause or an IL token. It also lists every member the IL refers to, with the type whose
/// code refers to it, for a test that asks which members are used.
/// </summary>
internal sealed class CacheDependencyReader
{
    private static readonly string[] ForbiddenNamespaces =
    [
        "Oddin.OddsFeedSdk.Internal.Loader",
        "Oddin.OddsFeedSdk.Internal.Rest",
        "Oddin.OddsFeedSdk.Internal.Amqp",
        "System.Net.Http",
        "RabbitMQ"
    ];

    private static readonly Dictionary<short, OpCode> OpCodesByValue = BuildOpCodes();

    private readonly List<string> _violations = new();
    private readonly HashSet<string> _checked = new(StringComparer.Ordinal);
    private readonly HashSet<CacheDependencyMember> _members = new();

    private CacheDependencyReader()
    {
    }

    internal static CacheDependencyReadResult Read(IEnumerable<Type> roots)
    {
        var reader = new CacheDependencyReader();
        foreach (var root in roots)
        {
            reader.WalkType(root);
        }

        return new CacheDependencyReadResult(reader._violations, reader._checked, reader._members);
    }

    private void WalkType(Type type)
    {
        var name = type.FullName ?? type.Name;
        if (!_checked.Add(name))
        {
            return;
        }

        if (type.BaseType != null)
        {
            CheckType(type.BaseType, name, "inherits forbidden type");
        }

        foreach (var iface in type.GetInterfaces())
        {
            CheckType(iface, name, "implements forbidden type");
        }

        foreach (var argument in type.GetGenericArguments())
        {
            CheckConstraints(argument, name);
        }

        foreach (var nested in type.GetNestedTypes(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
        {
            WalkType(nested);
        }

        foreach (var field in type.GetFields(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                     BindingFlags.DeclaredOnly))
        {
            CheckType(field.FieldType, $"{name}.{field.Name}", "has field of forbidden type");
        }

        foreach (var property in type.GetProperties(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                     BindingFlags.DeclaredOnly))
        {
            CheckType(property.PropertyType, $"{name}.{property.Name}", "has property of forbidden type");
            foreach (var parameter in property.GetIndexParameters())
            {
                CheckType(parameter.ParameterType, $"{name}.{property.Name}", "has index parameter of forbidden type");
            }
        }

        foreach (var ev in type.GetEvents(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                     BindingFlags.DeclaredOnly))
        {
            if (ev.EventHandlerType != null)
            {
                CheckType(ev.EventHandlerType, $"{name}.{ev.Name}", "has event of forbidden type");
            }
        }

        var methods = new HashSet<MethodBase>();
        foreach (var ctor in type.GetConstructors(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                     BindingFlags.DeclaredOnly))
        {
            methods.Add(ctor);
        }

        if (type.TypeInitializer != null)
        {
            methods.Add(type.TypeInitializer);
        }

        foreach (var method in type.GetMethods(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                     BindingFlags.DeclaredOnly))
        {
            methods.Add(method);
        }

        foreach (var method in methods)
        {
            WalkMethod(type, method);
        }
    }

    private void WalkMethod(Type owner, MethodBase method)
    {
        var ownerName = owner.FullName ?? owner.Name;
        var origin = $"{ownerName}.{method.Name}";
        if (method.IsGenericMethod)
        {
            foreach (var argument in method.GetGenericArguments())
            {
                CheckConstraints(argument, origin);
            }
        }

        if (method is MethodInfo methodInfo)
        {
            CheckType(methodInfo.ReturnType, origin, "returns forbidden type");
        }

        foreach (var parameter in method.GetParameters())
        {
            CheckType(parameter.ParameterType, origin, "takes forbidden type");
        }

        var body = method.GetMethodBody();
        if (body == null)
        {
            return;
        }

        foreach (var local in body.LocalVariables)
        {
            CheckType(local.LocalType, origin, "has local of forbidden type");
        }

        foreach (var clause in body.ExceptionHandlingClauses)
        {
            if (clause.Flags == ExceptionHandlingClauseOptions.Clause && clause.CatchType != null)
            {
                CheckType(clause.CatchType, origin, "catches forbidden type");
            }
        }

        var il = body.GetILAsByteArray();
        if (il == null)
        {
            return;
        }

        var typeArguments = owner.IsGenericType ? owner.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        DecodeIl(il, method.Module, typeArguments, methodArguments, origin, ownerName);
    }

    private void CheckConstraints(Type genericParameter, string origin)
    {
        if (!genericParameter.IsGenericParameter)
        {
            return;
        }

        foreach (var constraint in genericParameter.GetGenericParameterConstraints())
        {
            CheckType(constraint, origin, "constrains to forbidden type");
        }
    }

    private void DecodeIl(
        byte[] il, Module module, Type[]? typeArguments, Type[]? methodArguments, string origin, string ownerName)
    {
        var position = 0;
        while (position < il.Length)
        {
            short value = il[position] == 0xFE
                ? unchecked((short)(0xFE00 | il[position + 1]))
                : il[position];
            if (!OpCodesByValue.TryGetValue(value, out var opcode))
            {
                _violations.Add($"{origin} has an unknown IL opcode 0x{value:X4} at offset {position}");
                return;
            }

            position += opcode.Size;
            switch (opcode.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    position += 1;
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.ShortInlineR:
                    position += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;
                case OperandType.InlineSwitch:
                    var count = BitConverter.ToInt32(il, position);
                    position += 4 + (4 * count);
                    break;
                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    var token = BitConverter.ToInt32(il, position);
                    position += 4;
                    ResolveAndCheck(module, token, typeArguments, methodArguments, origin, ownerName);
                    break;
                case OperandType.InlineSig:
                case OperandType.InlineString:
                    position += 4;
                    break;
                default:
                    _violations.Add(
                        $"{origin} has an unsupported IL operand {opcode.OperandType} at offset {position}");
                    return;
            }
        }
    }

    private void ResolveAndCheck(
        Module module, int token, Type[]? typeArguments, Type[]? methodArguments, string origin, string ownerName)
    {
        MemberInfo? member;
        try
        {
            member = module.ResolveMember(token, typeArguments, methodArguments);
        }
        catch (Exception exception)
            when (exception is ArgumentException or TypeLoadException or FileNotFoundException
                      or BadImageFormatException or MissingMemberException)
        {
            _violations.Add($"{origin} has an unresolved IL token 0x{token:X8}: {exception.Message}");
            return;
        }

        if (member == null)
        {
            _violations.Add($"{origin} has an unresolved IL token 0x{token:X8}");
            return;
        }

        switch (member)
        {
            case Type type:
                CheckType(type, origin, "uses forbidden type");
                break;
            case MethodBase method:
                CheckMethod(method, origin);
                RecordMethod(method, ownerName);
                break;
            case FieldInfo field:
                CheckField(field, origin);
                RecordField(field, ownerName);
                break;
            default:
                _violations.Add($"{origin} references unknown member {member}");
                break;
        }
    }

    private void CheckMethod(MethodBase method, string origin)
    {
        var declaring = method.DeclaringType;
        if (declaring == null)
        {
            _violations.Add($"{origin} calls a method without a declaring type");
            return;
        }

        CheckType(declaring, origin, "uses forbidden type");
        if (method.IsGenericMethod)
        {
            foreach (var argument in method.GetGenericArguments())
            {
                CheckType(argument, origin, "uses forbidden type");
                CheckConstraints(argument, origin);
            }
        }

        if (method is MethodInfo methodInfo)
        {
            CheckType(methodInfo.ReturnType, origin, "uses forbidden type");
        }

        foreach (var parameter in method.GetParameters())
        {
            CheckType(parameter.ParameterType, origin, "uses forbidden type");
        }
    }

    private void RecordMethod(MethodBase method, string ownerName)
    {
        var declaring = method.DeclaringType;
        if (declaring == null)
        {
            return;
        }

        var parameters = string.Join(
            ",",
            method.GetParameters().Select(parameter => TypeName(parameter.ParameterType)));
        _members.Add(new CacheDependencyMember(ownerName, TypeName(declaring), method.Name, parameters));
    }

    private void RecordField(FieldInfo field, string ownerName)
    {
        var declaring = field.DeclaringType;
        if (declaring == null)
        {
            return;
        }

        _members.Add(new CacheDependencyMember(ownerName, TypeName(declaring), field.Name, string.Empty));
    }

    private static string TypeName(Type type)
    {
        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        if (type.IsArray)
        {
            return TypeName(type.GetElementType()!) + "[]";
        }

        if (type.IsByRef)
        {
            return TypeName(type.GetElementType()!) + "&";
        }

        if (type.IsPointer)
        {
            return TypeName(type.GetElementType()!) + "*";
        }

        if (type.IsGenericType)
        {
            type = type.GetGenericTypeDefinition();
        }

        return type.FullName ?? type.Name;
    }

    private void CheckField(FieldInfo field, string origin)
    {
        var declaring = field.DeclaringType;
        if (declaring == null)
        {
            _violations.Add($"{origin} accesses a field without a declaring type");
            return;
        }

        CheckType(declaring, origin, "uses forbidden type");
        CheckType(field.FieldType, origin, "uses forbidden type");
    }

    private void CheckType(Type type, string origin, string phrase)
    {
        if (type.IsGenericParameter)
        {
            return;
        }

        if (type.HasElementType)
        {
            CheckType(type.GetElementType()!, origin, phrase);
            return;
        }

        var original = type;
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                CheckType(argument, origin, phrase);
            }

            type = type.GetGenericTypeDefinition();
        }

        if (IsForbidden(type))
        {
            _violations.Add($"{origin} {phrase} {FullDisplay(original)}");
        }
    }

    private static bool IsForbidden(Type type)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            var ns = current.Namespace;
            if (ns == null)
            {
                continue;
            }

            foreach (var forbidden in ForbiddenNamespaces)
            {
                if (ns == forbidden || ns.StartsWith(forbidden + ".", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static Dictionary<short, OpCode> BuildOpCodes()
    {
        var map = new Dictionary<short, OpCode>();
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is OpCode opcode)
            {
                map[opcode.Value] = opcode;
            }
        }

        return map;
    }

    private static string FullDisplay(Type type)
    {
        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        if (type.IsArray)
        {
            return FullDisplay(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        }

        if (type.IsByRef)
        {
            return FullDisplay(type.GetElementType()!) + "&";
        }

        if (type.IsPointer)
        {
            return FullDisplay(type.GetElementType()!) + "*";
        }

        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var definition = type.GetGenericTypeDefinition();
            var arguments = string.Join(", ", type.GetGenericArguments().Select(FullDisplay));
            return $"{FullDisplay(definition)}<{arguments}>";
        }

        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick >= 0)
        {
            name = name[..tick];
        }

        if (type.IsNested)
        {
            return $"{FullDisplay(type.DeclaringType!)}.{name}";
        }

        var ns = type.Namespace;
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }
}

internal sealed record CacheDependencyReadResult(
    IReadOnlyList<string> Violations,
    IReadOnlySet<string> Checked,
    IReadOnlySet<CacheDependencyMember> Members);

/// <summary>
/// One member the IL of <paramref name="Origin"/> refers to: its declaring type, its name (a property's
/// getter is <c>get_Name</c>, a constructor <c>.ctor</c>) and its parameter types, comma-separated.
/// </summary>
internal sealed record CacheDependencyMember(
    string Origin,
    string DeclaringType,
    string Name,
    string Parameters);
