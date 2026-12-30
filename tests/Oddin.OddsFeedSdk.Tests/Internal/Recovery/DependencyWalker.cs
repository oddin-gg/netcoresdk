using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Reads the metadata and IL a type reaches, and reports every use that can block, wait, read a
/// clock or leave the allowed set. Types of the walked assembly are followed in full; the walk
/// stops at its interfaces and at a named list of types.
/// </summary>
internal sealed class DependencyWalker
{
    private static readonly Dictionary<short, OpCode> OpCodesByValue = BuildOpCodes();

    private static readonly HashSet<string> AllowedTaskStateMembers = new(StringComparer.Ordinal)
    {
        "IsCompleted",
        "IsFaulted",
        "IsCanceled",
        "IsCompletedSuccessfully"
    };

    /// <summary>In an allowed namespace, but a clock, I/O, a lock inside, or a way to code the walk does not see.</summary>
    private static readonly HashSet<Type> ForbiddenSystemTypes = new()
    {
        typeof(TimeProvider),
        typeof(Console),
        typeof(Lazy<>),
        typeof(Progress<>),
        typeof(AppDomain),
        typeof(Activator)
    };

    private readonly Assembly _assembly;
    private readonly IReadOnlyDictionary<Type, string> _stopped;
    private readonly Queue<Type> _pending = new();
    private readonly HashSet<Type> _walked = new();
    private readonly HashSet<Type> _reachedStopped = new();
    private readonly List<string> _violations = new();

    private DependencyWalker(Assembly assembly, IReadOnlyDictionary<Type, string> stopped)
    {
        _assembly = assembly;
        _stopped = stopped;
    }

    internal static DependencyWalkResult Walk(
        Type root, IReadOnlyDictionary<Type, string>? stopped = null)
    {
        var walker = new DependencyWalker(root.Assembly, stopped ?? new Dictionary<Type, string>());
        walker.CheckType(root, "the walk", "starts at forbidden type");
        walker.Run();
        walker.CheckStoppedList();
        return new DependencyWalkResult(walker._violations, walker._walked, walker._reachedStopped);
    }

    private void Run()
    {
        while (_pending.Count > 0)
        {
            WalkType(_pending.Dequeue());
        }
    }

    private void Enqueue(Type type)
    {
        if (type.Assembly != _assembly)
        {
            CheckExternalType(type, type, "the walk", "reaches forbidden type");
            return;
        }

        if (IsStopped(type))
        {
            MarkStoppedReached(type);
            return;
        }

        if (_walked.Add(type))
        {
            _pending.Enqueue(type);
        }
    }

    private bool IsStopped(Type type)
    {
        if (type.Assembly != _assembly)
        {
            return false;
        }

        if (type.IsInterface)
        {
            return true;
        }

        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (_stopped.ContainsKey(current))
            {
                return true;
            }
        }

        return false;
    }

    private void MarkStoppedReached(Type type)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (_stopped.ContainsKey(current))
            {
                _reachedStopped.Add(current);
            }
        }
    }

    private void CheckStoppedList()
    {
        foreach (var (type, reason) in _stopped)
        {
            if (!_reachedStopped.Contains(type))
            {
                _violations.Add($"stop-list entry {TypeDisplay(type)} was never reached ({reason})");
            }
        }
    }

    private void WalkType(Type type)
    {
        var name = TypeDisplay(type);
        if (type.BaseType != null)
        {
            CheckType(type.BaseType, name, "inherits forbidden type");
        }

        foreach (var iface in type.GetInterfaces())
        {
            CheckType(iface, name, "implements forbidden type");
        }

        foreach (var genericParameter in type.GetGenericArguments())
        {
            CheckConstraints(genericParameter, name);
        }

        foreach (var nested in type.GetNestedTypes(
                     BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
        {
            Enqueue(nested);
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
                CheckType(
                    parameter.ParameterType,
                    $"{name}.{property.Name}",
                    "has index parameter of forbidden type");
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
        var origin = $"{TypeDisplay(owner)}.{method.Name}";
        if ((method.GetMethodImplementationFlags() & MethodImplAttributes.Synchronized) != 0)
        {
            _violations.Add($"{origin} is synchronized (MethodImplOptions.Synchronized)");
        }

        if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
        {
            _violations.Add($"{origin} is native code (P/Invoke)");
        }

        if (method.IsDefined(typeof(AsyncStateMachineAttribute), false))
        {
            _violations.Add($"{origin} is async (AsyncStateMachine)");
        }

        if (method.IsGenericMethod)
        {
            foreach (var genericParameter in method.GetGenericArguments())
            {
                CheckConstraints(genericParameter, origin);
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
        DecodeIl(il, method.Module, typeArguments, methodArguments, origin);
    }

    private void CheckConstraints(Type genericParameter, string origin)
    {
        foreach (var constraint in genericParameter.GetGenericParameterConstraints())
        {
            CheckType(constraint, origin, "constrains to forbidden type");
        }
    }

    private void DecodeIl(
        byte[] il, Module module, Type[]? typeArguments, Type[]? methodArguments, string origin)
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
                    ResolveAndCheck(module, token, typeArguments, methodArguments, origin, opcode);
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
        Module module, int token, Type[]? typeArguments, Type[]? methodArguments, string origin, OpCode opcode)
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

        var verb = opcode.OperandType switch
        {
            OperandType.InlineField => "accesses field",
            OperandType.InlineType => "uses type",
            OperandType.InlineTok => "references",
            _ => "calls"
        };
        CheckMember(member, origin, verb);
    }

    private void CheckMember(MemberInfo member, string origin, string verb)
    {
        switch (member)
        {
            case Type type:
                CheckType(type, origin, "uses forbidden type");
                break;
            case MethodBase method:
                CheckMethodReference(method, origin, verb);
                break;
            case FieldInfo field:
                CheckFieldReference(field, origin, verb);
                break;
            default:
                _violations.Add($"{origin} references unknown member {member}");
                break;
        }
    }

    private void CheckMethodReference(MethodBase method, string origin, string verb)
    {
        var declaring = method.DeclaringType;
        if (declaring == null)
        {
            _violations.Add($"{origin} {verb} a method without a declaring type");
            return;
        }

        CheckType(declaring, origin, "uses forbidden type");
        if (method.IsGenericMethod)
        {
            foreach (var argument in method.GetGenericArguments())
            {
                CheckType(argument, origin, "uses forbidden type");
            }
        }

        if (declaring.Assembly == _assembly)
        {
            // The type is walked in full, or is an interface or a stopped type where the walk ends.
            return;
        }

        CheckExternalMember(declaring, MemberName(method), origin, verb);
    }

    private void CheckFieldReference(FieldInfo field, string origin, string verb)
    {
        var declaring = field.DeclaringType;
        if (declaring == null)
        {
            _violations.Add($"{origin} {verb} a field without a declaring type");
            return;
        }

        CheckType(declaring, origin, "uses forbidden type");
        if (declaring.Assembly == _assembly)
        {
            return;
        }

        CheckExternalMember(declaring, field.Name, origin, verb);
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

        if (type.Assembly == _assembly)
        {
            if (IsStopped(type))
            {
                MarkStoppedReached(type);
                return;
            }

            if (_walked.Add(type))
            {
                _pending.Enqueue(type);
            }

            return;
        }

        CheckExternalType(type, original, origin, phrase);
    }

    private void CheckExternalType(Type definition, Type original, string origin, string phrase)
    {
        var ns = definition.Namespace ?? string.Empty;
        if (ForbiddenSystemTypes.Contains(definition))
        {
            _violations.Add($"{origin} {phrase} {FullDisplay(original)}");
            return;
        }

        if (definition == typeof(MemberInfo))
        {
            // URN reads typeof(...).Name; nothing else of reflection is allowed.
            return;
        }

        if (ns == "System.Threading")
        {
            if (definition != typeof(Interlocked) && definition != typeof(Volatile))
            {
                _violations.Add($"{origin} {phrase} {FullDisplay(original)}");
            }

            return;
        }

        if (ns == "System.Threading.Tasks")
        {
            // TaskCompletionSource<T>.Task is a Task<T>; its state properties are Task's.
            if (definition != typeof(Task) && definition != typeof(Task<>) &&
                definition != typeof(TaskCompletionSource<>))
            {
                _violations.Add($"{origin} {phrase} {FullDisplay(original)}");
            }

            return;
        }

        if (ns == "System.Collections.Concurrent")
        {
            _violations.Add($"{origin} {phrase} {FullDisplay(original)}");
            return;
        }

        if (!IsAllowedNamespace(ns))
        {
            _violations.Add($"{origin} {phrase} {FullDisplay(original)}");
        }
    }

    private void CheckExternalMember(Type declaring, string memberName, string origin, string verb)
    {
        var definition = declaring.IsGenericType ? declaring.GetGenericTypeDefinition() : declaring;
        var ns = definition.Namespace ?? string.Empty;
        var display = $"{FullDisplay(declaring)}.{memberName}";
        if (ForbiddenSystemTypes.Contains(definition))
        {
            _violations.Add($"{origin} {verb} {display}");
            return;
        }

        if (definition == typeof(MemberInfo))
        {
            if (memberName != "Name")
            {
                _violations.Add($"{origin} {verb} {display}");
            }

            return;
        }

        if (ns == "System.Threading")
        {
            if (definition != typeof(Interlocked) && definition != typeof(Volatile))
            {
                _violations.Add($"{origin} {verb} {display}");
            }

            return;
        }

        if (ns == "System.Threading.Tasks")
        {
            if (definition == typeof(Task) || definition == typeof(Task<>))
            {
                if (!AllowedTaskStateMembers.Contains(memberName))
                {
                    _violations.Add($"{origin} {verb} {display}");
                }

                return;
            }

            if (definition == typeof(TaskCompletionSource<>))
            {
                if (memberName != "Task")
                {
                    _violations.Add($"{origin} {verb} {display}");
                }

                return;
            }

            _violations.Add($"{origin} {verb} {display}");
            return;
        }

        if (ns == "System.Collections.Concurrent")
        {
            _violations.Add($"{origin} {verb} {display}");
            return;
        }

        if (!IsAllowedNamespace(ns))
        {
            _violations.Add($"{origin} {verb} {display}");
            return;
        }

        switch (definition.FullName)
        {
            case "System.DateTimeOffset":
                if (memberName is "Now" or "UtcNow")
                {
                    _violations.Add($"{origin} {verb} {display}");
                }

                break;
            case "System.DateTime":
                if (memberName is "Now" or "UtcNow" or "Today")
                {
                    _violations.Add($"{origin} {verb} {display}");
                }

                break;
            case "System.Environment":
                if (memberName != "NewLine")
                {
                    _violations.Add($"{origin} {verb} {display}");
                }

                break;
            case "System.Random":
                if (memberName == "Shared")
                {
                    _violations.Add($"{origin} {verb} {display}");
                }

                break;
            case "System.Guid":
                if (memberName == "NewGuid")
                {
                    _violations.Add($"{origin} {verb} {display}");
                }

                break;
        }
    }

    private static bool IsAllowedNamespace(string ns)
        => ns == "System"
           || ns == "System.Collections"
           || ns.StartsWith("System.Collections.", StringComparison.Ordinal)
           || ns == "System.Linq"
           || ns == "System.Runtime.CompilerServices"
           || ns == "System.Globalization"
           || ns == "System.Text";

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

    private static string MemberName(MethodBase method)
    {
        var name = method.Name;
        if (method.IsSpecialName && name.Length > 4 &&
            (name.StartsWith("get_", StringComparison.Ordinal) || name.StartsWith("set_", StringComparison.Ordinal)))
        {
            return name[4..];
        }

        return name;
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

    private static string TypeDisplay(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick >= 0)
        {
            name = name[..tick];
        }

        return type.IsNested ? $"{TypeDisplay(type.DeclaringType!)}.{name}" : name;
    }
}

internal sealed record DependencyWalkResult(
    IReadOnlyList<string> Violations,
    IReadOnlySet<Type> WalkedTypes,
    IReadOnlySet<Type> ReachedStopped);
