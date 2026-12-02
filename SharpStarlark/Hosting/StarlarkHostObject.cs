using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Hosting;

/// <summary>
/// Marks a host property, field, or method as accessible to Starlark scripts (required in the default
/// <c>exportOnly: true</c> mode) and optionally customizes the exposed attribute name.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Method)]
public sealed class StarlarkExportAttribute : Attribute
{
    public StarlarkExportAttribute(string? name = null)
    {
        if (name is not null)
            StarlarkModuleBuilder.ValidateIdentifier(name, nameof(name));
        Name = name;
    }

    public string? Name { get; }
}

/// <summary>
/// Hides a public property, field, or method from Starlark scripts when wrapped in <see cref="StarlarkHostObject"/>
/// (useful when <c>exportOnly</c> is <c>false</c> or to suppress an inherited <see cref="StarlarkExportAttribute"/>).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Method)]
public sealed class StarlarkIgnoreAttribute : Attribute;

/// <summary>
/// Marks a CLR host class or struct as immutable/thread-safe for sharing across concurrent executions
/// of a compiled <see cref="StarlarkProgram"/>. Not inherited so subclasses must explicitly opt in.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class StarlarkThreadSafeAttribute : Attribute;

/// <summary>
/// Optional contract implemented by CLR host types that lock down mutable state when frozen by Starlark.
/// Implementations must guarantee that once <see cref="Freeze"/> completes without throwing, all observable
/// state and exported member behavior are immutable and safe for concurrent access across shared
/// <see cref="StarlarkProgram"/> executions.
/// </summary>
public interface IStarlarkFreezable
{
    void Freeze();
}

/// <summary>
/// Exposes a .NET object instance to Starlark as a <see cref="IHasAttrs"/> value, supporting both
/// exact C# names (<c>obj.UserName</c>) and idiomatic <c>snake_case</c> aliases (<c>obj.user_name</c>).
/// By default (<c>exportOnly: true</c>), only members marked with <see cref="StarlarkExportAttribute"/> are exposed.
/// </summary>
public sealed class StarlarkHostObject : IHasAttrsWithThread, IComparableValue
{
    private const int StateUnfrozen = 0;
    private const int StateFreezing = 1;
    private const int StateFrozen = 2;

    private sealed class MemberTable
    {
        public required FrozenDictionary<string, Func<StarlarkHostObject, StarlarkThread?, IStarlarkValue>> Lookup { get; init; }
        public required IReadOnlyList<string> SortedAttrNames { get; init; }
    }

    private sealed class TypeMemberCache
    {
        public MemberTable? ExportOnly;
        public MemberTable? Permissive;
    }

    private static readonly ConditionalWeakTable<Type, TypeMemberCache> Cache = new();
    private readonly MemberTable _table;
    private readonly Lock? _freezeLock;
    private int _freezeState;

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkHostObject(
        object target, string? typeName = null, bool exportOnly = true, bool threadSafe = false)
    {
        Target = target ?? throw new ArgumentNullException(nameof(target));
        var targetType = target.GetType();
        TypeName = typeName ?? targetType.Name;
        ExportOnly = exportOnly;
        IsThreadSafe = threadSafe
                       || target is IStarlarkFreezable
                       || targetType.IsDefined(typeof(StarlarkThreadSafeAttribute), inherit: false);
        _freezeLock = target is IStarlarkFreezable ? new Lock() : null;
        _table = GetOrBuildMemberTable(targetType, exportOnly);
    }

    /// <summary>The underlying .NET object instance.</summary>
    public object Target { get; }

    /// <summary>
    /// When <c>true</c> (default), only members explicitly marked with <see cref="StarlarkExportAttribute"/> are exposed,
    /// and any nested host objects returned by those members inherit this restriction.
    /// </summary>
    public bool ExportOnly { get; }

    /// <summary>
    /// <c>true</c> when this host object has been explicitly marked thread-safe (via <c>threadSafe: true</c>,
    /// <see cref="StarlarkThreadSafeAttribute"/>, or <see cref="IStarlarkFreezable"/>) and may be shared
    /// across concurrent executions of a compiled <see cref="StarlarkProgram"/>.
    /// </summary>
    public bool IsThreadSafe { get; }

    /// <summary>
    /// <c>true</c> only after <see cref="Freeze"/> (including any underlying <see cref="IStarlarkFreezable.Freeze"/>)
    /// has completed successfully.
    /// </summary>
    public bool IsFrozen => Volatile.Read(ref _freezeState) == StateFrozen;

    public string TypeName { get; }
    public bool Truth => true;

    public void Freeze()
    {
        if (Volatile.Read(ref _freezeState) == StateFrozen)
            return;

        if (Target is not IStarlarkFreezable freezable)
        {
            Volatile.Write(ref _freezeState, StateFrozen);
            return;
        }

        lock (_freezeLock!)
        {
            var state = Volatile.Read(ref _freezeState);
            if (state == StateFrozen || state == StateFreezing)
                return;

            Volatile.Write(ref _freezeState, StateFreezing);
            try
            {
                freezable.Freeze();
                Volatile.Write(ref _freezeState, StateFrozen);
            }
            catch (Exception ex) when (ex is not StarlarkEvalException)
            {
                Volatile.Write(ref _freezeState, StateUnfrozen);
                throw new StarlarkEvalException($"{TypeName}.Freeze(): {ex.Message}", StarlarkErrorKind.HostError, ex);
            }
            catch
            {
                Volatile.Write(ref _freezeState, StateUnfrozen);
                throw;
            }
        }
    }

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    internal StarlarkHostObject AsExportOnly()
    {
        if (ExportOnly)
            return this;

        var wrapped = new StarlarkHostObject(Target, TypeName, exportOnly: true, threadSafe: IsThreadSafe);
        if (IsFrozen)
            Volatile.Write(ref wrapped._freezeState, StateFrozen);
        return wrapped;
    }

    public override string ToString()
    {
        try
        {
            return Target.ToString() ?? $"<{TypeName}>";
        }
        catch (Exception ex) when (ex is not StarlarkEvalException)
        {
            throw new StarlarkEvalException($"{TypeName}.ToString(): {ex.Message}", StarlarkErrorKind.HostError, ex);
        }
    }

    public uint Hash() => throw new StarlarkEvalException($"unhashable type: {TypeName}");

    public bool HasAttr(string name) => _table.Lookup.ContainsKey(name);

    public IStarlarkValue? Attr(string name) => Attr(name, thread: null);

    IStarlarkValue? IHasAttrsWithThread.Attr(string name, StarlarkThread? thread) => Attr(name, thread);

    internal IStarlarkValue? Attr(string name, StarlarkThread? thread) =>
        _table.Lookup.TryGetValue(name, out var accessor) ? accessor(this, thread) : null;

    public IReadOnlyList<string> AttrNames() => _table.SortedAttrNames;

    public bool CompareSameType(Token op, IStarlarkValue other, int depth)
    {
        var y = (StarlarkHostObject)other;
        return op switch
        {
            Token.EQL => TargetsEqual(Target, y.Target),
            Token.NEQ => !TargetsEqual(Target, y.Target),
            _ => throw new StarlarkEvalException($"{TypeName} {op.ToTokenString()} {y.TypeName} not implemented"),
        };
    }

    private static bool TargetsEqual(object a, object b)
    {
        if (ReferenceEquals(a, b))
            return true;

        var typeA = a.GetType();
        if (typeA != b.GetType())
            return false;

        if (!typeA.IsValueType)
            return false;

        try
        {
            return a.Equals(b);
        }
        catch (Exception ex) when (ex is not StarlarkEvalException)
        {
            throw new StarlarkEvalException($"{typeA.Name}.Equals(): {ex.Message}", StarlarkErrorKind.HostError, ex);
        }
    }

    internal static string ToSnakeCase(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;

        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsUpper(ch))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reachable via accessors built in BuildMemberTable, which is invoked from the RequiresUnreferencedCode-annotated StarlarkHostObject constructor.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Only reachable via accessors built in BuildMemberTable, which is invoked from the RequiresDynamicCode-annotated StarlarkHostObject constructor.")]
    private static IStarlarkValue InvokePropertyGetter(
        Func<object, object?> compiledGetter,
        string attrName,
        StarlarkHostObject host,
        bool exportOnly,
        StarlarkThread? thread)
    {
        thread?.Step();

        object? raw;
        try
        {
            raw = compiledGetter(host.Target);
        }
        catch (Exception ex) when (ex is not StarlarkEvalException)
        {
            throw new StarlarkEvalException($"{attrName}: {ex.Message}", StarlarkErrorKind.HostError, ex);
        }

        return StarlarkMarshal.ToStarlarkInternal(raw, exportOnly, thread, freezeHostObjects: host.IsFrozen);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reachable via accessors built in BuildMemberTable, which is invoked from the RequiresUnreferencedCode-annotated StarlarkHostObject constructor.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Only reachable via accessors built in BuildMemberTable, which is invoked from the RequiresDynamicCode-annotated StarlarkHostObject constructor.")]
    private static IStarlarkValue InvokeFieldGetter(
        Func<object, object?> compiledGetter,
        StarlarkHostObject host,
        bool exportOnly,
        StarlarkThread? thread)
    {
        thread?.Step();
        var raw = compiledGetter(host.Target);
        return StarlarkMarshal.ToStarlarkInternal(raw, exportOnly, thread, freezeHostObjects: host.IsFrozen);
    }

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    private static MemberTable GetOrBuildMemberTable(Type targetType, bool exportOnly)
    {
        var entry = Cache.GetValue(targetType, static _ => new TypeMemberCache());
        ref var slot = ref (exportOnly ? ref entry.ExportOnly : ref entry.Permissive);
        var cached = Volatile.Read(ref slot);
        if (cached is not null)
            return cached;

        var built = BuildMemberTable(targetType, exportOnly);
        return Interlocked.CompareExchange(ref slot, built, null) ?? built;
    }

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    private static MemberTable BuildMemberTable(Type type, bool exportOnly)
    {
        var lookup = new Dictionary<string, Func<StarlarkHostObject, StarlarkThread?, IStarlarkValue>>(StringComparer.Ordinal);
        var primaryOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        var canonicalNames = new SortedSet<string>(StringComparer.Ordinal);
        var pendingAliases = new List<(string Alias, Func<StarlarkHostObject, StarlarkThread?, IStarlarkValue> Accessor)>();

        void RegisterPrimary(
            string primaryName,
            string memberDescription,
            Func<StarlarkHostObject, StarlarkThread?, IStarlarkValue> accessor,
            string? aliasName = null)
        {
            if (!primaryOwners.TryAdd(primaryName, memberDescription))
            {
                throw new InvalidOperationException(
                    $"Type '{type.FullName}' exposes conflicting Starlark attribute name '{primaryName}' " +
                    $"({primaryOwners[primaryName]} and {memberDescription}). " +
                    "Use [StarlarkExport] or [StarlarkIgnore] to disambiguate.");
            }

            canonicalNames.Add(primaryName);
            lookup[primaryName] = accessor;

            if (!string.IsNullOrEmpty(aliasName) && aliasName != primaryName)
                pendingAliases.Add((aliasName, accessor));
        }

        // Properties: resolve `new`-shadowed properties by keeping the most-derived DeclaringType per CLR name.
        var winningProps = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetIndexParameters().Length > 0)
                continue;

            if (!winningProps.TryGetValue(prop.Name, out var existing) ||
                IsMoreDerived(prop.DeclaringType, existing.DeclaringType))
            {
                winningProps[prop.Name] = prop;
            }
        }

        foreach (var prop in winningProps.Values)
        {
            if (!prop.CanRead || prop.GetGetMethod(nonPublic: false) is null)
                continue;
            if (!IsSupportedMemberType(prop.PropertyType))
                continue;
            if (ResolvePropertyPolicy(prop, out var exportAttr))
                continue;
            if (exportOnly && exportAttr is null)
                continue;

            var primary = exportAttr?.Name ?? ToSnakeCase(prop.Name);
            var alias = exportOnly && !string.IsNullOrEmpty(exportAttr?.Name) ? null : prop.Name;
            var compiledGetter = StarlarkMarshal.CompilePropertyGetter(prop, type);
            var capturedName = primary;

            RegisterPrimary(
                primary,
                $"property '{prop.Name}'",
                (host, thread) => InvokePropertyGetter(compiledGetter, capturedName, host, exportOnly, thread),
                alias);
        }

        // Fields: resolve `new`-shadowed fields by keeping the most-derived DeclaringType per CLR name.
        var winningFields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!winningFields.TryGetValue(field.Name, out var existing) ||
                IsMoreDerived(field.DeclaringType, existing.DeclaringType))
            {
                winningFields[field.Name] = field;
            }
        }

        foreach (var field in winningFields.Values)
        {
            if (!IsSupportedMemberType(field.FieldType))
                continue;
            if (field.IsDefined(typeof(StarlarkIgnoreAttribute), inherit: true))
                continue;

            var exportAttr = field.GetCustomAttribute<StarlarkExportAttribute>(inherit: true);
            if (exportOnly && exportAttr is null)
                continue;

            var primary = exportAttr?.Name ?? ToSnakeCase(field.Name);
            var alias = exportOnly && !string.IsNullOrEmpty(exportAttr?.Name) ? null : field.Name;
            var compiledGetter = StarlarkMarshal.CompileFieldGetter(field, type);

            RegisterPrimary(
                primary,
                $"field '{field.Name}'",
                (host, thread) => InvokeFieldGetter(compiledGetter, host, exportOnly, thread),
                alias);
        }

        // Methods: first collapse `new`-shadowed signatures (same CLR name + same parameter types -> most-derived wins),
        // then filter and group overloads under their exposed Starlark name.
        var winningMethodsByClrName = new Dictionary<string, List<MethodInfo>>(StringComparer.Ordinal);
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (method.IsSpecialName || !IsSupportedMethodSignature(method))
                continue;

            if (!winningMethodsByClrName.TryGetValue(method.Name, out var list))
            {
                list = new List<MethodInfo>(2);
                winningMethodsByClrName[method.Name] = list;
            }

            AddOrReplaceMostDerived(list, method, type, primaryName: null);
        }

        var methodGroups = new Dictionary<string, (HashSet<string> Aliases, List<MethodInfo> Methods)>(StringComparer.Ordinal);
        foreach (var list in winningMethodsByClrName.Values)
        {
            foreach (var method in list)
            {
                if (ResolveMethodPolicy(method, out var exportAttr))
                    continue;
                if (exportOnly && exportAttr is null)
                    continue;

                // Exclude inherited AND overridden System.Object methods unless explicitly exported.
                if (exportAttr is null && method.GetBaseDefinition().DeclaringType == typeof(object))
                    continue;

                var primary = exportAttr?.Name ?? ToSnakeCase(method.Name);
                var alias = exportOnly && !string.IsNullOrEmpty(exportAttr?.Name) ? null : method.Name;
                if (!methodGroups.TryGetValue(primary, out var group))
                {
                    group = (new HashSet<string>(StringComparer.Ordinal), new List<MethodInfo>(2));
                    methodGroups[primary] = group;
                }

                if (!string.IsNullOrEmpty(alias) && alias != primary)
                    group.Aliases.Add(alias);

                AddOrReplaceMostDerived(group.Methods, method, type, primaryName: primary);
            }
        }

        foreach (var (primary, (aliases, methods)) in methodGroups)
        {
            var compiledHandler = StarlarkMarshal.CompileMethodGroup(type, methods.ToArray(), exportOnly);
            var capturedName = primary;
            Func<StarlarkHostObject, StarlarkThread?, IStarlarkValue> accessor = (host, thread) =>
            {
                thread?.Step();
                thread?.ChargeAlloc(AllocCost.ObjectHeaderBytes, capturedName);
                var bound = new StarlarkBuiltin(capturedName, compiledHandler, host);
                if (host.IsFrozen)
                    bound.Freeze();
                return bound;
            };

            RegisterPrimary(primary, $"method '{methods[0].Name}'", accessor);
            foreach (var alias in aliases)
                pendingAliases.Add((alias, accessor));
        }

        // Second pass: register unambiguous C# aliases without overwriting primary names or colliding aliases.
        if (pendingAliases.Count > 0)
        {
            var aliasCandidates = new Dictionary<string, Func<StarlarkHostObject, StarlarkThread?, IStarlarkValue>?>(StringComparer.Ordinal);
            foreach (var (alias, accessor) in pendingAliases)
            {
                if (lookup.ContainsKey(alias))
                    continue;

                if (!aliasCandidates.TryAdd(alias, accessor))
                    aliasCandidates[alias] = null; // ambiguous alias between distinct members -> omit
            }

            foreach (var (alias, accessor) in aliasCandidates)
            {
                if (accessor is not null)
                    lookup[alias] = accessor;
            }
        }

        return new MemberTable
        {
            Lookup = lookup.ToFrozenDictionary(StringComparer.Ordinal),
            SortedAttrNames = [.. canonicalNames],
        };
    }

    /// <summary>
    /// Walks a property's virtual override chain from most-derived to base so that
    /// <see cref="StarlarkIgnoreAttribute"/> and <see cref="StarlarkExportAttribute"/> inherit
    /// properly across <c>override</c> properties (fixing <c>PropertyInfo.IsDefined</c> ignoring <c>inherit: true</c>),
    /// with the most-derived attribute winning and <c>[StarlarkIgnore]</c> taking precedence on ties.
    /// Returns <c>true</c> if the property is ignored.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    internal static bool ResolvePropertyPolicy(PropertyInfo prop, out StarlarkExportAttribute? exportAttr)
    {
        var cur = prop;
        while (cur is not null)
        {
            if (cur.IsDefined(typeof(StarlarkIgnoreAttribute), inherit: false))
            {
                exportAttr = null;
                return true;
            }

            var directExport = cur.GetCustomAttribute<StarlarkExportAttribute>(inherit: false);
            if (directExport is not null)
            {
                exportAttr = directExport;
                return false;
            }

            var getMethod = cur.GetGetMethod(nonPublic: true);
            var setMethod = cur.GetSetMethod(nonPublic: true);
            var isOverride =
                (getMethod is { IsVirtual: true } && (getMethod.Attributes & MethodAttributes.VtableLayoutMask) != MethodAttributes.NewSlot) ||
                (setMethod is { IsVirtual: true } && (setMethod.Attributes & MethodAttributes.VtableLayoutMask) != MethodAttributes.NewSlot);

            if (!isOverride)
                break;

            PropertyInfo? next = null;
            for (var baseType = cur.DeclaringType?.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                const BindingFlags DeclaredInstance =
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

                foreach (var candidate in baseType.GetProperties(DeclaredInstance))
                {
                    if (!string.Equals(candidate.Name, cur.Name, StringComparison.Ordinal) ||
                        candidate.GetIndexParameters().Length != 0)
                    {
                        continue;
                    }

                    var candAccessor = candidate.GetGetMethod(nonPublic: true) ?? candidate.GetSetMethod(nonPublic: true);
                    if (candAccessor is { IsVirtual: true })
                    {
                        next = candidate;
                        break;
                    }
                }

                if (next is not null)
                    break;
            }

            cur = next;
        }

        exportAttr = null;
        return false;
    }

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    private static bool ResolveMethodPolicy(MethodInfo method, out StarlarkExportAttribute? exportAttr)
    {
        var cur = method;
        while (cur is not null)
        {
            if (cur.IsDefined(typeof(StarlarkIgnoreAttribute), inherit: false))
            {
                exportAttr = null;
                return true;
            }

            var directExport = cur.GetCustomAttribute<StarlarkExportAttribute>(inherit: false);
            if (directExport is not null)
            {
                exportAttr = directExport;
                return false;
            }

            if (!cur.IsVirtual || (cur.Attributes & MethodAttributes.VtableLayoutMask) == MethodAttributes.NewSlot)
                break;

            MethodInfo? next = null;
            for (var baseType = cur.DeclaringType?.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                const BindingFlags DeclaredInstance =
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

                foreach (var candidate in baseType.GetMethods(DeclaredInstance))
                {
                    if (candidate.IsVirtual &&
                        string.Equals(candidate.Name, cur.Name, StringComparison.Ordinal) &&
                        SameParameterTypes(candidate, cur))
                    {
                        next = candidate;
                        break;
                    }
                }

                if (next is not null)
                    break;
            }

            cur = next;
        }

        exportAttr = null;
        return false;
    }

    private static bool IsMoreDerived(Type? candidate, Type? existing) =>
        candidate is not null && existing is not null && candidate != existing && candidate.IsSubclassOf(existing);

    private static void AddOrReplaceMostDerived(
        List<MethodInfo> list,
        MethodInfo candidate,
        Type ownerType,
        string? primaryName)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (!SameParameterTypes(list[i], candidate))
                continue;

            if (IsMoreDerived(candidate.DeclaringType, list[i].DeclaringType))
            {
                list[i] = candidate;
                return;
            }

            if (IsMoreDerived(list[i].DeclaringType, candidate.DeclaringType))
                return;

            if (primaryName is not null)
            {
                throw new InvalidOperationException(
                    $"Type '{ownerType.FullName}' exposes conflicting Starlark method name '{primaryName}' " +
                    $"(methods '{list[i].Name}' and '{candidate.Name}' share the same parameter signature). " +
                    "Use [StarlarkExport] or [StarlarkIgnore] to disambiguate.");
            }

            return;
        }

        list.Add(candidate);
    }

    private static bool SameParameterTypes(MethodInfo a, MethodInfo b)
    {
        var pa = a.GetParameters();
        var pb = b.GetParameters();
        if (pa.Length != pb.Length)
            return false;

        for (var i = 0; i < pa.Length; i++)
        {
            if (pa[i].ParameterType != pb[i].ParameterType)
                return false;
        }

        return true;
    }

    private static bool IsSupportedMemberType(Type t) =>
        !t.IsByRef && !t.IsByRefLike && !t.IsPointer;

    private static bool IsSupportedMethodSignature(MethodInfo method)
    {
        if (method.IsGenericMethodDefinition || method.ContainsGenericParameters)
            return false;

        if (!IsSupportedMemberType(method.ReturnType))
            return false;

        foreach (var p in method.GetParameters())
        {
            if (!IsSupportedMemberType(p.ParameterType))
                return false;
        }

        return true;
    }
}