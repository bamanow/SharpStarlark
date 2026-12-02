using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Hosting;

/// <summary>
/// Controls how .NET <see cref="decimal"/> values are marshaled into Starlark.
/// </summary>
public enum StarlarkDecimalMode
{
    /// <summary>Converts <see cref="decimal"/> to IEEE-754 <see cref="StarlarkFloat"/> (default, standard Starlark semantics).</summary>
    Float = 0,

    /// <summary>Converts <see cref="decimal"/> to a lossless invariant base-10 <see cref="StarlarkString"/>.</summary>
    String = 1,
}

/// <summary>
/// Bidirectional marshaler between .NET CLR values/delegates and <see cref="IStarlarkValue"/> instances.
/// </summary>
public static class StarlarkMarshal
{
    internal const string ReflectionUnreferencedCodeMessage =
        "Marshaling arbitrary CLR types, POCOs, delegates, and host objects uses reflection and may be incompatible with trimming. Use IStarlarkValue APIs or preserve target types explicitly.";

    internal const string ReflectionDynamicCodeMessage =
        "Marshaling arbitrary CLR types, delegates, and host objects may use dynamic code generation or runtime generic instantiation. Use IStarlarkValue APIs for guaranteed AOT compatibility.";

    private const string DecimalModeLocalKey = "marshal.decimal_mode";
    private const long MaxDurationTicks = long.MaxValue / 100L;
    private const long MinDurationTicks = long.MinValue / 100L;
    private const int MaxInitialCapacity = 4096;

    /// <summary>
    /// Default maximum container nesting depth permitted during CLR &lt;-&gt; Starlark marshaling.
    /// </summary>
    public const int DefaultMaxDepth = StarlarkThread.DefaultMaxTraversalDepth;

    private static bool PreferExpressionInterpretation => !RuntimeFeature.IsDynamicCodeCompiled;

    /// <summary>
    /// Sets the <see cref="StarlarkDecimalMode"/> used when marshaling CLR <see cref="decimal"/> values on <paramref name="thread"/>.
    /// </summary>
    public static void SetDecimalMode(StarlarkThread thread, StarlarkDecimalMode decimalMode)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (!Enum.IsDefined(decimalMode))
            throw new ArgumentOutOfRangeException(nameof(decimalMode));
        thread.SetLocal(DecimalModeLocalKey, decimalMode);
    }

    /// <summary>
    /// Gets the effective <see cref="StarlarkDecimalMode"/> for <paramref name="thread"/>
    /// (defaults to <see cref="StarlarkDecimalMode.Float"/>).
    /// </summary>
    public static StarlarkDecimalMode GetDecimalMode(StarlarkThread? thread)
    {
        if (thread is null)
            return StarlarkDecimalMode.Float;
        if (thread.TryGetLocal(DecimalModeLocalKey, out var val))
            return val is StarlarkDecimalMode mode ? mode : StarlarkDecimalMode.Float;
        return thread.Config is { } cfg ? cfg.DecimalMode : StarlarkDecimalMode.Float;
    }

    private sealed class CacheEntry<T>(T? value) where T : class
    {
        public T? Value { get; } = value;
    }

    private readonly struct CompiledParam(
        string name,
        Type parameterType,
        bool hasDefaultValue,
        object? defaultValue)
    {
        public string Name { get; } = name;
        public Type ParameterType { get; } = parameterType;
        public bool HasDefaultValue { get; } = hasDefaultValue;
        public object? DefaultValue { get; } = defaultValue;
    }

    private sealed class CompiledMethodEntry
    {
        public required int TotalParamCount { get; init; }
        public required CompiledParam[] ScriptParams { get; init; }
        public required bool InjectThread { get; init; }
        public required bool IsVoid { get; init; }
        public required Func<object?, object?[], object?> Invoker { get; init; }
    }

    private sealed class GenericDictAdapter(
        Func<object, int> getCount,
        Func<object, object?> getKey,
        Func<object, object?> getValue)
    {
        public Func<object, int> GetCount { get; } = getCount;
        public Func<object, object?> GetKey { get; } = getKey;
        public Func<object, object?> GetValue { get; } = getValue;
    }

    private sealed class PocoPropEntry(string name, Type propertyType, Action<object, object?> setter)
    {
        public string Name { get; } = name;
        public Type PropertyType { get; } = propertyType;
        public Action<object, object?> Setter { get; } = setter;
    }

    private sealed class PocoTargetInfo(
        Func<object> createInstance,
        Dictionary<string, PocoPropEntry> exportLookup,
        Dictionary<string, PocoPropEntry> caseInsensitiveLookup,
        Dictionary<string, PocoPropEntry> snakeLookup)
    {
        public Func<object> CreateInstance { get; } = createInstance;

        public bool TryFind(string fieldName, [NotNullWhen(true)] out PocoPropEntry? entry) =>
            exportLookup.TryGetValue(fieldName, out entry) ||
            caseInsensitiveLookup.TryGetValue(fieldName, out entry) ||
            snakeLookup.TryGetValue(fieldName, out entry);
    }

    private static readonly ConditionalWeakTable<Type, CacheEntry<GenericDictAdapter>> GenericDictAdapterCache = new();
    private static readonly ConditionalWeakTable<Type, CacheEntry<PocoTargetInfo>> PocoTargetCache = new();

    private static int InitialCapacity(int knownLen) =>
        knownLen <= 0 ? 0 : Math.Min(knownLen, MaxInitialCapacity);

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static GenericDictAdapter? TryGetGenericDictAdapter(Type type)
    {
        if (GenericDictAdapterCache.TryGetValue(type, out var cached))
            return cached.Value;

        var built = BuildGenericDictAdapter(type);
        GenericDictAdapterCache.AddOrUpdate(type, new CacheEntry<GenericDictAdapter>(built));
        return built;
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static GenericDictAdapter? BuildGenericDictAdapter(Type type)
    {
        Type? dictInterface = null;
        foreach (var iface in type.GetInterfaces())
        {
            if (!iface.IsGenericType)
                continue;

            var genDef = iface.GetGenericTypeDefinition();
            if (genDef == typeof(IDictionary<,>) || genDef == typeof(IReadOnlyDictionary<,>))
            {
                dictInterface = iface;
                break;
            }
        }

        if (dictInterface is null)
            return null;

        Type? kvpType = null;
        Type? countInterface = null;
        foreach (var sub in dictInterface.GetInterfaces())
        {
            if (!sub.IsGenericType)
                continue;

            var subDef = sub.GetGenericTypeDefinition();
            if (subDef == typeof(IEnumerable<>))
                kvpType = sub.GetGenericArguments()[0];
            else if (subDef == typeof(ICollection<>) || subDef == typeof(IReadOnlyCollection<>))
                countInterface = sub;
        }

        if (kvpType is null)
            return null;

        var keyProp = kvpType.GetProperty("Key");
        var valueProp = kvpType.GetProperty("Value");
        if (keyProp is null || valueProp is null)
            return null;

        Func<object, int> getCount;
        if (countInterface?.GetProperty("Count") is { } countProp)
        {
            if (RuntimeFeature.IsDynamicCodeSupported)
            {
                var targetParam = Expression.Parameter(typeof(object), "target");
                var countAccess = Expression.Property(Expression.Convert(targetParam, countInterface), countProp);
                getCount = Expression.Lambda<Func<object, int>>(countAccess, targetParam)
                    .Compile(PreferExpressionInterpretation);
            }
            else
            {
                getCount = target => (int)InvokePropertyGetReflection(countProp, target)!;
            }
        }
        else
        {
            getCount = static _ => 0;
        }

        return new GenericDictAdapter(
            getCount,
            CompilePropertyGetter(keyProp, kvpType),
            CompilePropertyGetter(valueProp, kvpType));
    }

    /// <summary>
    /// Converts a .NET object into its corresponding <see cref="IStarlarkValue"/> representation.
    /// When <paramref name="exportOnly"/> is <c>true</c> (default), any wrapped host objects and nested
    /// return values expose only members marked with <see cref="StarlarkExportAttribute"/>, and any
    /// pre-wrapped permissive <see cref="StarlarkHostObject"/> is tightened to <c>exportOnly: true</c>.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    public static IStarlarkValue ToStarlark(
        object? value,
        bool exportOnly = true,
        int maxDepth = DefaultMaxDepth,
        StarlarkDecimalMode decimalMode = StarlarkDecimalMode.Float)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth);
        if (!Enum.IsDefined(decimalMode))
            throw new ArgumentOutOfRangeException(nameof(decimalMode));
        return ToStarlarkCore(value, exportOnly, visited: null, maxDepth, thread: null, freezeHostObjects: false, decimalMode);
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    internal static IStarlarkValue ToStarlarkInternal(
        object? value,
        bool exportOnly,
        StarlarkThread? thread,
        bool freezeHostObjects = false,
        int? maxDepth = null,
        StarlarkDecimalMode? decimalMode = null)
    {
        var depth = maxDepth ?? thread?.MaxTraversalDepth ?? DefaultMaxDepth;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth, nameof(maxDepth));
        var effectiveDecimalMode = decimalMode ?? GetDecimalMode(thread);
        return ToStarlarkCore(value, exportOnly, visited: null, depth, thread, freezeHostObjects, effectiveDecimalMode);
    }

    private static StarlarkString MarshalString(string s, StarlarkThread? thread)
    {
        if (s.Length == 0)
            return StarlarkString.Empty;

        if (thread is not null)
        {
            thread.Step(StarlarkThread.BulkStepCost(s.Length));
            thread.ChargeAlloc(AllocCost.StringBytes(Encoding.UTF8.GetByteCount(s)), "host marshal");
        }

        return StarlarkString.Of(s);
    }

    private static void ValidateNestedStarlarkValue(IStarlarkValue root, bool exportOnly, StarlarkThread? thread)
    {
        var checkInts = thread is { MaxIntBits: > 0 };
        if (!exportOnly && !checkInts)
            return;

        StarlarkValueOps.WalkValueGraph([root], node =>
        {
            if (checkInts && node is StarlarkInt nestedInt)
            {
                StarlarkEval.CheckIntBits(thread, nestedInt);
            }
            else if (exportOnly && node is StarlarkHostObject { ExportOnly: false } nestedHost)
            {
                throw new InvalidOperationException(
                    $"Cannot marshal permissive StarlarkHostObject '{nestedHost.TypeName}' inside a pre-built " +
                    $"Starlark '{root.TypeName}' container while exportOnly is enabled. " +
                    "Construct the StarlarkHostObject with exportOnly: true or marshal CLR collections instead.");
            }
        }, thread, "host marshal");
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static IStarlarkValue ToStarlarkCore(
        object? value,
        bool exportOnly,
        HashSet<object>? visited,
        int remainingDepth,
        StarlarkThread? thread,
        bool freezeHostObjects,
        StarlarkDecimalMode decimalMode)
    {
        switch (value)
        {
            case null:
                return StarlarkNone.Instance;

            case StarlarkNone:
            case StarlarkBool:
            case StarlarkFloat:
            case StarlarkString:
            case StarlarkBytes:
                return (IStarlarkValue)value;

            case StarlarkHostObject hostObj:
                {
                    thread?.Step();
                    var wrapped = exportOnly ? hostObj.AsExportOnly() : hostObj;
                    if (!ReferenceEquals(wrapped, hostObj))
                        thread?.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host marshal");
                    if (freezeHostObjects)
                        wrapped.Freeze();
                    return wrapped;
                }

            case StarlarkInt si:
                return StarlarkEval.CheckIntLimit(thread, si);

            case IStarlarkValue sv:
                ValidateNestedStarlarkValue(sv, exportOnly, thread);
                if (freezeHostObjects)
                    sv.Freeze();
                return sv;

            case bool b:
                return StarlarkBool.Of(b);

            case byte u8:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(u8));
            case sbyte i8:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(i8));
            case short i16:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(i16));
            case ushort u16:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(u16));
            case int i32:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(i32));
            case uint u32:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(u32));
            case long i64:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(i64));
            case ulong u64:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(u64));
            case BigInteger bi:
                return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(bi));

            case Half f16:
                return new StarlarkFloat((double)f16);
            case float f32:
                return new StarlarkFloat(f32);
            case double f64:
                return new StarlarkFloat(f64);
            case decimal dec:
                return decimalMode == StarlarkDecimalMode.String
                    ? MarshalString(dec.ToString(CultureInfo.InvariantCulture), thread)
                    : new StarlarkFloat((double)dec);

            case Enum enumVal:
                return MarshalString(enumVal.ToString(), thread);

            case string s:
                return MarshalString(s, thread);

            case char ch:
                {
                    if (thread is not null)
                    {
                        thread.Step();
                        var utf8Len = ch < 0x80 ? 1 : Encoding.UTF8.GetByteCount(new ReadOnlySpan<char>(in ch));
                        thread.ChargeAlloc(AllocCost.StringBytes(utf8Len), "host marshal");
                    }
                    return StarlarkString.Of(ch.ToString());
                }

            case ReadOnlyMemory<char> mem:
                {
                    if (mem.IsEmpty)
                        return StarlarkString.Empty;
                    if (thread is not null)
                    {
                        thread.Step(StarlarkThread.BulkStepCost(mem.Length));
                        thread.ChargeAlloc(AllocCost.StringBytes(Encoding.UTF8.GetByteCount(mem.Span)), "host marshal");
                    }
                    return StarlarkString.Of(mem.ToString());
                }

            case byte[] byteArr:
                {
                    if (byteArr.Length == 0)
                        return StarlarkBytes.Empty;
                    if (thread is not null)
                    {
                        thread.Step(StarlarkThread.BulkStepCost(byteArr.Length));
                        thread.ChargeAlloc(AllocCost.BytesBytes(byteArr.Length), "host marshal");
                    }
                    return StarlarkBytes.Of(byteArr);
                }

            case ReadOnlyMemory<byte> byteMem:
                {
                    if (byteMem.IsEmpty)
                        return StarlarkBytes.Empty;
                    if (thread is not null)
                    {
                        thread.Step(StarlarkThread.BulkStepCost(byteMem.Length));
                        thread.ChargeAlloc(AllocCost.BytesBytes(byteMem.Length), "host marshal");
                    }
                    return StarlarkBytes.Of(byteMem.Span);
                }

            case DateTimeOffset dto:
                return TimeModule.StarlarkTime.FromDateTimeOffset(dto, TimeZoneInfo.Utc);

            case DateTime dt:
                {
                    var utcDto = dt.Kind == DateTimeKind.Unspecified
                        ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc))
                        : new DateTimeOffset(dt.ToUniversalTime());
                    return TimeModule.StarlarkTime.FromDateTimeOffset(utcDto, TimeZoneInfo.Utc);
                }

            case TimeSpan ts:
                if (ts.Ticks is > MaxDurationTicks or < MinDurationTicks)
                    throw new StarlarkEvalException($"TimeSpan value {ts} out of range for time.duration");
                return new TimeModule.StarlarkDuration(ts.Ticks * 100L);

            case Dictionary<string, object?> concreteStrDict:
                {
                    EnterClrCycleGuard(concreteStrDict, ref visited, remainingDepth);
                    try
                    {
                        var count = concreteStrDict.Count;
                        if (count > 0)
                        {
                            thread?.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.HashTableBaseBytes,
                                    AllocCost.SaturatingMul(count, AllocCost.HashEntryBytes)),
                                "host marshal");
                        }
                        thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");

                        var result = new StarlarkDict(InitialCapacity(count));
                        var nextDepth = remainingDepth - 1;
                        foreach (var (k, val) in concreteStrDict)
                        {
                            thread?.Step();
                            var kStr = MarshalString(k, thread);
                            var valStar = ToStarlarkCore(val, exportOnly, visited, nextDepth, thread, freezeHostObjects, decimalMode);
                            result.SetKey(kStr, valStar, thread, "host marshal");
                        }
                        return result;
                    }
                    finally
                    {
                        visited!.Remove(concreteStrDict);
                    }
                }

            case IDictionary<string, object?> strDict:
                {
                    EnterClrCycleGuard(strDict, ref visited, remainingDepth);
                    try
                    {
                        var count = strDict.Count;
                        if (count > 0)
                        {
                            thread?.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.HashTableBaseBytes,
                                    AllocCost.SaturatingMul(count, AllocCost.HashEntryBytes)),
                                "host marshal");
                        }
                        thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");

                        var result = new StarlarkDict(InitialCapacity(count));
                        var nextDepth = remainingDepth - 1;
                        foreach (var (k, val) in strDict)
                        {
                            thread?.Step();
                            var kStr = MarshalString(k, thread);
                            var valStar = ToStarlarkCore(val, exportOnly, visited, nextDepth, thread, freezeHostObjects, decimalMode);
                            result.SetKey(kStr, valStar, thread, "host marshal");
                        }
                        return result;
                    }
                    finally
                    {
                        visited!.Remove(strDict);
                    }
                }

            case IReadOnlyDictionary<string, object?> roStrDict:
                {
                    EnterClrCycleGuard(roStrDict, ref visited, remainingDepth);
                    try
                    {
                        var count = roStrDict.Count;
                        if (count > 0)
                        {
                            thread?.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.HashTableBaseBytes,
                                    AllocCost.SaturatingMul(count, AllocCost.HashEntryBytes)),
                                "host marshal");
                        }
                        thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");

                        var result = new StarlarkDict(InitialCapacity(count));
                        var nextDepth = remainingDepth - 1;
                        foreach (var (k, val) in roStrDict)
                        {
                            thread?.Step();
                            var kStr = MarshalString(k, thread);
                            var valStar = ToStarlarkCore(val, exportOnly, visited, nextDepth, thread, freezeHostObjects, decimalMode);
                            result.SetKey(kStr, valStar, thread, "host marshal");
                        }
                        return result;
                    }
                    finally
                    {
                        visited!.Remove(roStrDict);
                    }
                }

            case IDictionary dict:
                {
                    EnterClrCycleGuard(dict, ref visited, remainingDepth);
                    try
                    {
                        var count = dict.Count;
                        if (count > 0)
                        {
                            thread?.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.HashTableBaseBytes,
                                    AllocCost.SaturatingMul(count, AllocCost.HashEntryBytes)),
                                "host marshal");
                        }
                        thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");

                        var result = new StarlarkDict(InitialCapacity(count));
                        var nextDepth = remainingDepth - 1;
                        foreach (DictionaryEntry entry in dict)
                        {
                            thread?.Step();
                            var k = ToStarlarkCore(entry.Key, exportOnly, visited, nextDepth, thread, freezeHostObjects, decimalMode);
                            var val = ToStarlarkCore(entry.Value, exportOnly, visited, nextDepth, thread, freezeHostObjects, decimalMode);
                            result.SetKey(k, val, thread, "host marshal");
                        }
                        return result;
                    }
                    finally
                    {
                        visited!.Remove(dict);
                    }
                }

            case IEnumerable enumerable:
                if (enumerable is not Array &&
                    TryGetGenericDictAdapter(enumerable.GetType()) is { } dictAdapter)
                {
                    EnterClrCycleGuard(enumerable, ref visited, remainingDepth);
                    try
                    {
                        var count = dictAdapter.GetCount(enumerable);
                        if (count > 0)
                        {
                            thread?.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.HashTableBaseBytes,
                                    AllocCost.SaturatingMul(count, AllocCost.HashEntryBytes)),
                                "host marshal");
                        }
                        thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");

                        var result = new StarlarkDict(InitialCapacity(count));
                        var nextDepth = remainingDepth - 1;
                        foreach (var entry in enumerable)
                        {
                            thread?.Step();
                            var k = dictAdapter.GetKey(entry!);
                            var val = dictAdapter.GetValue(entry!);
                            result.SetKey(
                                ToStarlarkCore(k, exportOnly, visited, nextDepth, thread, freezeHostObjects, decimalMode),
                                ToStarlarkCore(val, exportOnly, visited, nextDepth, thread, freezeHostObjects, decimalMode),
                                thread,
                                "host marshal");
                        }
                        return result;
                    }
                    finally
                    {
                        visited!.Remove(enumerable);
                    }
                }

                {
                    EnterClrCycleGuard(enumerable, ref visited, remainingDepth);
                    try
                    {
                        var knownCount = enumerable is ICollection col ? col.Count : -1;
                        if (knownCount > 0)
                            thread?.CheckAlloc(AllocCost.ListBytes(knownCount), "host marshal");
                        thread?.ChargeAlloc(AllocCost.ListBaseBytes, "host marshal");

                        var items = new List<IStarlarkValue>(InitialCapacity(knownCount));
                        var nextDepth = remainingDepth - 1;
                        foreach (var item in enumerable)
                        {
                            thread?.Step();
                            thread?.ChargeAlloc(AllocCost.RefSlotBytes, "host marshal");
                            items.Add(ToStarlarkCore(item, exportOnly, visited, nextDepth, thread, freezeHostObjects, decimalMode));
                        }
                        return StarlarkList.FromOwned(items);
                    }
                    finally
                    {
                        visited!.Remove(enumerable);
                    }
                }

            case Delegate del:
                {
                    thread?.Step();
                    thread?.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host marshal");
                    var wrappedDel = WrapDelegate(del.Method.Name, del, exportOnly);
                    if (freezeHostObjects)
                        wrappedDel.Freeze();
                    return wrappedDel;
                }

            default:
                {
                    thread?.Step();
                    thread?.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host marshal");
                    var host = new StarlarkHostObject(value, typeName: null, exportOnly);
                    if (freezeHostObjects)
                        host.Freeze();
                    return host;
                }
        }
    }

    /// <summary>
    /// Converts a <see cref="IStarlarkValue"/> into an idiomatic .NET object (<c>null</c>, <see cref="bool"/>,
    /// <see cref="long"/>, <see cref="BigInteger"/>, <see cref="double"/>, <see cref="string"/>,
    /// <see cref="List{T}"/>, <see cref="Dictionary{TKey, TValue}"/>, or the underlying host target).
    /// This overload is completely trim- and AOT-compatible.
    /// </summary>
    public static object? FromStarlark(IStarlarkValue value, int maxDepth = DefaultMaxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth);
        return FromStarlarkCore(value, visited: null, maxDepth, thread: null);
    }

    /// <summary>
    /// Converts a <see cref="IStarlarkValue"/> to the requested .NET type <typeparamref name="T"/>.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    public static T FromStarlark<T>(IStarlarkValue value, int maxDepth = DefaultMaxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth);
        return (T)FromStarlark(value, typeof(T), visited: null, maxDepth, thread: null)!;
    }

    /// <summary>
    /// Converts a <see cref="IStarlarkValue"/> to the specified runtime <paramref name="targetType"/>.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    public static object? FromStarlark(
        IStarlarkValue value, Type targetType, int maxDepth = DefaultMaxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth);
        return FromStarlark(value, targetType, visited: null, maxDepth, thread: null);
    }

    /// <summary>
    /// Thread-budgeted conversion to an idiomatic .NET object. Trim- and AOT-compatible.
    /// </summary>
    internal static object? FromStarlarkInternal(
        IStarlarkValue value, StarlarkThread? thread, int? maxDepth = null)
    {
        var depth = maxDepth ?? thread?.MaxTraversalDepth ?? DefaultMaxDepth;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth, nameof(maxDepth));
        return FromStarlarkCore(value, visited: null, depth, thread);
    }

    /// <summary>
    /// Thread-budgeted conversion to <typeparamref name="T"/>.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    internal static T FromStarlarkInternal<T>(
        IStarlarkValue value, StarlarkThread? thread, int? maxDepth = null)
    {
        var depth = maxDepth ?? thread?.MaxTraversalDepth ?? DefaultMaxDepth;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth, nameof(maxDepth));
        return (T)FromStarlark(value, typeof(T), visited: null, depth, thread)!;
    }

    /// <summary>
    /// Thread-budgeted conversion to the specified runtime <paramref name="targetType"/>.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    internal static object? FromStarlarkInternal(
        IStarlarkValue value, Type targetType, StarlarkThread? thread, int? maxDepth = null)
    {
        var depth = maxDepth ?? thread?.MaxTraversalDepth ?? DefaultMaxDepth;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth, nameof(maxDepth));
        return FromStarlark(value, targetType, visited: null, depth, thread);
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static object? FromStarlark(
        IStarlarkValue value, Type targetType, HashSet<object>? visited, int remainingDepth, StarlarkThread? thread)
    {
        thread?.Step();

        if (targetType == typeof(object))
            return FromStarlarkCore(value, visited, remainingDepth, thread);

        if (targetType.IsInstanceOfType(value))
            return value;

        if (value is StarlarkHostObject hostObj && targetType.IsInstanceOfType(hostObj.Target))
            return hostObj.Target;

        var underlying = Nullable.GetUnderlyingType(targetType);
        if (value is StarlarkNone)
        {
            if (!targetType.IsValueType || underlying is not null)
                return null;
            throw new StarlarkEvalException($"cannot convert None to {targetType.Name}");
        }

        if (underlying is not null)
            targetType = underlying;

        if (targetType.IsEnum)
            return ConvertEnum(value, targetType);

        if (targetType == typeof(bool))
        {
            if (value is StarlarkBool b)
                return b.Value;
            throw new StarlarkEvalException($"got {value.TypeName}, want bool");
        }

        if (targetType == typeof(string))
        {
            if (value is StarlarkString s)
            {
                if (thread is not null && s.ApproxLen >= 64)
                    thread.Step(StarlarkThread.BulkStepCost(s.ApproxLen));
                return s.Value;
            }
            throw new StarlarkEvalException($"got {value.TypeName}, want string");
        }

        if (targetType == typeof(char))
        {
            if (value is StarlarkString { Value.Length: 1 } cs)
                return cs.Value[0];
            throw new StarlarkEvalException($"got {value.TypeName}, want 1-character string");
        }

        if (IsNumericTarget(targetType))
            return ConvertNumber(value, targetType);

        if (targetType == typeof(DateTimeOffset))
        {
            if (value is TimeModule.StarlarkTime t)
                return ToDateTimeOffset(t, targetType.Name);
            throw new StarlarkEvalException($"got {value.TypeName}, want time.time");
        }

        if (targetType == typeof(DateTime))
        {
            if (value is TimeModule.StarlarkTime t)
                return ToDateTimeOffset(t, targetType.Name).UtcDateTime;
            throw new StarlarkEvalException($"got {value.TypeName}, want time.time");
        }

        if (targetType == typeof(TimeSpan))
        {
            if (value is TimeModule.StarlarkDuration d)
                return TimeSpan.FromTicks(d.Nanoseconds / 100L);
            throw new StarlarkEvalException($"got {value.TypeName}, want time.duration");
        }

        if (targetType == typeof(byte[]))
        {
            if (value is StarlarkBytes sb)
            {
                if (sb.Len > 0 && thread is not null)
                {
                    thread.Step(StarlarkThread.BulkStepCost(sb.Len));
                    thread.ChargeAlloc(AllocCost.BytesBytes(sb.Len), "host marshal");
                }
                return sb.ToByteArray();
            }

            if (value is IIterable)
            {
                var list = ConvertSequence(value, typeof(byte), visited, remainingDepth, thread);
                thread?.ChargeAlloc(AllocCost.BytesBytes(list.Count), "host marshal");
                return CreateTypedArray(typeof(byte), list);
            }

            throw new StarlarkEvalException($"got {value.TypeName}, want bytes or iterable of ints", StarlarkErrorKind.TypeError);
        }

        if (targetType == typeof(ReadOnlyMemory<byte>))
        {
            if (value is StarlarkBytes sb)
            {
                if (sb.Len > 0 && thread is not null)
                {
                    thread.Step(StarlarkThread.BulkStepCost(sb.Len));
                    thread.ChargeAlloc(AllocCost.BytesBytes(sb.Len), "host marshal");
                }
                return new ReadOnlyMemory<byte>(sb.ToByteArray());
            }

            if (value is IIterable)
            {
                var list = ConvertSequence(value, typeof(byte), visited, remainingDepth, thread);
                thread?.ChargeAlloc(AllocCost.BytesBytes(list.Count), "host marshal");
                return new ReadOnlyMemory<byte>((byte[])CreateTypedArray(typeof(byte), list));
            }

            throw new StarlarkEvalException($"got {value.TypeName}, want bytes or iterable of ints", StarlarkErrorKind.TypeError);
        }

        // Typed arrays & generic lists/sequences
        if (targetType.IsArray && targetType.GetArrayRank() == 1)
        {
            var elemType = targetType.GetElementType()!;
            var list = ConvertSequence(value, elemType, visited, remainingDepth, thread);
            thread?.ChargeAlloc(
                AllocCost.SaturatingAdd(AllocCost.ObjectHeaderBytes, AllocCost.SaturatingMul(list.Count, AllocCost.RefSlotBytes)),
                "host marshal");
            return CreateTypedArray(elemType, list);
        }

        if (targetType.IsGenericType)
        {
            var genDef = targetType.GetGenericTypeDefinition();
            var genArgs = targetType.GetGenericArguments();

            if (genDef == typeof(List<>) ||
                genDef == typeof(IList<>) ||
                genDef == typeof(IReadOnlyList<>) ||
                genDef == typeof(IEnumerable<>) ||
                genDef == typeof(ICollection<>) ||
                genDef == typeof(IReadOnlyCollection<>))
            {
                return ConvertSequence(value, genArgs[0], visited, remainingDepth, thread);
            }

            if (genDef == typeof(Dictionary<,>) ||
                genDef == typeof(IDictionary<,>) ||
                genDef == typeof(IReadOnlyDictionary<,>))
            {
                return ConvertDictionary(value, genArgs[0], genArgs[1], visited, remainingDepth, thread);
            }
        }

        // Map a Starlark dict or struct onto a C# POCO/record with writable properties
        if (value is IIterableMapping or StarlarkStruct)
            return ConvertToPoco(value, targetType, visited, remainingDepth, thread);

        throw new StarlarkEvalException($"cannot convert Starlark {value.TypeName} to {targetType.Name}");
    }

    private static object? FromStarlarkCore(
        IStarlarkValue value, HashSet<object>? visited, int remainingDepth, StarlarkThread? thread)
    {
        thread?.Step();

        switch (value)
        {
            case StarlarkNone:
                return null;
            case StarlarkBool b:
                return b.Value;
            case StarlarkInt i:
                return i.TryToInt64(out var i64) ? (object)i64 : i.ToBigInteger();
            case StarlarkFloat f:
                return f.Value;
            case StarlarkBytes bytesVal:
                if (bytesVal.Len > 0 && thread is not null)
                {
                    thread.Step(StarlarkThread.BulkStepCost(bytesVal.Len));
                    thread.ChargeAlloc(AllocCost.BytesBytes(bytesVal.Len), "host marshal");
                }
                return bytesVal.ToByteArray();
            case StarlarkString s:
                if (thread is not null && s.ApproxLen >= 64)
                    thread.Step(StarlarkThread.BulkStepCost(s.ApproxLen));
                return s.Value;
            case TimeModule.StarlarkTime t:
                return ToDateTimeOffset(t, nameof(DateTimeOffset));
            case TimeModule.StarlarkDuration d:
                return TimeSpan.FromTicks(d.Nanoseconds / 100L);
            case StarlarkHostObject host:
                return host.Target;

            case StarlarkStruct st:
                {
                    EnterCycleGuard(st, ref visited, remainingDepth);
                    try
                    {
                        if (st.Len > 0)
                        {
                            thread?.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.HashTableBaseBytes,
                                    AllocCost.SaturatingMul(st.Len, AllocCost.HashEntryBytes)),
                                "host marshal");
                        }
                        thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");

                        var dict = new Dictionary<string, object?>(InitialCapacity(st.Len), StringComparer.Ordinal);
                        var nextDepth = remainingDepth - 1;
                        foreach (var (name, fieldVal) in st.Entries)
                        {
                            thread?.Step();
                            thread?.ChargeAlloc(AllocCost.HashEntryBytes, "host marshal");
                            dict[name] = FromStarlarkCore(fieldVal, visited, nextDepth, thread);
                        }
                        return dict;
                    }
                    finally
                    {
                        visited!.Remove(st);
                    }
                }

            case StarlarkDict starDict:
                {
                    EnterCycleGuard(starDict, ref visited, remainingDepth);
                    try
                    {
                        var count = starDict.Len;
                        if (count > 0)
                        {
                            thread?.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.HashTableBaseBytes,
                                    AllocCost.SaturatingMul(count, AllocCost.HashEntryBytes)),
                                "host marshal");
                        }

                        var allStringKeys = true;
                        for (var e = starDict.Ht.Head; e is not null; e = e.Next)
                        {
                            thread?.Step();
                            if (e.Key is not StarlarkString)
                            {
                                allStringKeys = false;
                                break;
                            }
                        }

                        thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");
                        var nextDepth = remainingDepth - 1;

                        if (allStringKeys)
                        {
                            var strDict = new Dictionary<string, object?>(InitialCapacity(count), StringComparer.Ordinal);
                            for (var e = starDict.Ht.Head; e is not null; e = e.Next)
                            {
                                thread?.Step();
                                thread?.ChargeAlloc(AllocCost.HashEntryBytes, "host marshal");
                                var key = ((StarlarkString)e.Key).Value;
                                var val = FromStarlarkCore(e.Value, visited, nextDepth, thread);
                                if (!strDict.TryAdd(key, val))
                                {
                                    throw new StarlarkEvalException(
                                        $"dictionary key collision during CLR conversion: {QuoteUtil.Quote(key)}");
                                }
                            }
                            return strDict;
                        }

                        var objDict = new Dictionary<object, object?>(InitialCapacity(count));
                        for (var e = starDict.Ht.Head; e is not null; e = e.Next)
                        {
                            thread?.Step();
                            thread?.ChargeAlloc(AllocCost.HashEntryBytes, "host marshal");
                            var k = FromStarlarkCore(e.Key, visited, nextDepth, thread)
                                    ?? throw new StarlarkEvalException("cannot convert None dictionary key to CLR object key");
                            var val = FromStarlarkCore(e.Value, visited, nextDepth, thread);
                            if (!objDict.TryAdd(k, val))
                            {
                                throw new StarlarkEvalException(
                                    $"dictionary key collision during CLR conversion: {k}");
                            }
                        }
                        return objDict;
                    }
                    finally
                    {
                        visited!.Remove(starDict);
                    }
                }

            case IIterableMapping mapping:
                {
                    EnterCycleGuard(mapping, ref visited, remainingDepth);
                    try
                    {
                        var knownLen = StarlarkValueOps.Len(mapping);
                        if (knownLen > 0)
                        {
                            thread?.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.HashTableBaseBytes,
                                    AllocCost.SaturatingMul(knownLen, AllocCost.HashEntryBytes)),
                                "host marshal");
                        }

                        var items = mapping.Items();
                        var allStringKeys = true;
                        foreach (var pair in items)
                        {
                            thread?.Step();
                            if (pair.Index(0) is not StarlarkString)
                            {
                                allStringKeys = false;
                                break;
                            }
                        }

                        thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");
                        var nextDepth = remainingDepth - 1;

                        if (allStringKeys)
                        {
                            var strDict = new Dictionary<string, object?>(InitialCapacity(items.Count), StringComparer.Ordinal);
                            foreach (var pair in items)
                            {
                                thread?.Step();
                                thread?.ChargeAlloc(AllocCost.HashEntryBytes, "host marshal");
                                var key = ((StarlarkString)pair.Index(0)).Value;
                                var val = FromStarlarkCore(pair.Index(1), visited, nextDepth, thread);
                                if (!strDict.TryAdd(key, val))
                                {
                                    throw new StarlarkEvalException(
                                        $"dictionary key collision during CLR conversion: {QuoteUtil.Quote(key)}");
                                }
                            }
                            return strDict;
                        }

                        var objDict = new Dictionary<object, object?>(InitialCapacity(items.Count));
                        foreach (var pair in items)
                        {
                            thread?.Step();
                            thread?.ChargeAlloc(AllocCost.HashEntryBytes, "host marshal");
                            var k = FromStarlarkCore(pair.Index(0), visited, nextDepth, thread)
                                    ?? throw new StarlarkEvalException("cannot convert None dictionary key to CLR object key");
                            var val = FromStarlarkCore(pair.Index(1), visited, nextDepth, thread);
                            if (!objDict.TryAdd(k, val))
                            {
                                throw new StarlarkEvalException(
                                    $"dictionary key collision during CLR conversion: {k}");
                            }
                        }
                        return objDict;
                    }
                    finally
                    {
                        visited!.Remove(mapping);
                    }
                }

            case IIterable iterable:
                {
                    EnterCycleGuard(iterable, ref visited, remainingDepth);
                    try
                    {
                        var knownLen = StarlarkValueOps.Len(iterable);
                        if (knownLen > 0)
                            thread?.CheckAlloc(AllocCost.ListBytes(knownLen), "host marshal");
                        thread?.ChargeAlloc(AllocCost.ListBaseBytes, "host marshal");

                        var list = new List<object?>(InitialCapacity(knownLen));
                        var nextDepth = remainingDepth - 1;
                        using var iter = iterable.Iterate();
                        while (iter.Next(out var elem))
                        {
                            thread?.Step();
                            thread?.ChargeAlloc(AllocCost.RefSlotBytes, "host marshal");
                            list.Add(FromStarlarkCore(elem, visited, nextDepth, thread));
                        }
                        return list;
                    }
                    finally
                    {
                        visited!.Remove(iterable);
                    }
                }

            default:
                return value;
        }
    }

    private static DateTimeOffset ToDateTimeOffset(TimeModule.StarlarkTime t, string targetTypeName)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(t.UnixSeconds).AddTicks(t.SubsecondNanos / 100L);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new StarlarkEvalException($"time value {t} out of range for {targetTypeName}", ex);
        }
    }

    private static void EnterClrCycleGuard(object value, ref HashSet<object>? visited, int remainingDepth)
    {
        if (remainingDepth <= 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new StarlarkEvalException(
                $"nesting too deep while marshaling {value.GetType().Name} to Starlark",
                StarlarkErrorKind.TraversalLimitExceeded);
        }

        visited ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (!visited.Add(value))
            throw new StarlarkEvalException($"cycle detected while marshaling {value.GetType().Name} to Starlark");
    }

    private static void EnterCycleGuard(IStarlarkValue value, ref HashSet<object>? visited, int remainingDepth)
    {
        if (remainingDepth <= 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new StarlarkEvalException(
                $"nesting too deep while marshaling {value.TypeName} to CLR",
                StarlarkErrorKind.TraversalLimitExceeded);
        }

        visited ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (!visited.Add(value))
            throw new StarlarkEvalException($"cycle detected while marshaling {value.TypeName} to CLR");
    }

    // -----------------------------------------------------------------------
    // Compiled Host Accessors & Delegate / Method-Group Wrapping
    // -----------------------------------------------------------------------

    private static object? InvokePropertyGetReflection(PropertyInfo prop, object target)
    {
        try
        {
            return prop.GetValue(target);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
    }

    private static void InvokePropertySetReflection(PropertyInfo prop, object target, object? value)
    {
        try
        {
            prop.SetValue(target, value);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    internal static Func<object, object?> CompilePropertyGetter(PropertyInfo prop, Type ownerType)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return target => InvokePropertyGetReflection(prop, target);

        var targetParam = Expression.Parameter(typeof(object), "target");
        var declaringType = prop.DeclaringType ?? ownerType;
        var typedTarget = Expression.Convert(targetParam, declaringType);
        var propAccess = Expression.Property(typedTarget, prop);
        var boxed = Expression.Convert(propAccess, typeof(object));
        return Expression.Lambda<Func<object, object?>>(boxed, targetParam)
            .Compile(PreferExpressionInterpretation);
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static Action<object, object?> CompilePropertySetter(PropertyInfo prop, Type ownerType)
    {
        var declaringType = prop.DeclaringType ?? ownerType;
        if (!RuntimeFeature.IsDynamicCodeSupported ||
            (!RuntimeFeature.IsDynamicCodeCompiled && declaringType.IsValueType))
        {
            return (target, val) => InvokePropertySetReflection(prop, target, val);
        }

        var targetParam = Expression.Parameter(typeof(object), "target");
        var valueParam = Expression.Parameter(typeof(object), "value");
        var typedTarget = declaringType.IsValueType
            ? Expression.Unbox(targetParam, declaringType)
            : Expression.Convert(targetParam, declaringType);
        var typedValue = ConvertArgExpression(valueParam, prop.PropertyType);
        var assign = Expression.Assign(Expression.Property(typedTarget, prop), typedValue);
        return Expression.Lambda<Action<object, object?>>(assign, targetParam, valueParam)
            .Compile(PreferExpressionInterpretation);
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    internal static Func<object, object?> CompileFieldGetter(FieldInfo field, Type ownerType)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return field.GetValue;

        var targetParam = Expression.Parameter(typeof(object), "target");
        var declaringType = field.DeclaringType ?? ownerType;
        var typedTarget = Expression.Convert(targetParam, declaringType);
        var fieldAccess = Expression.Field(typedTarget, field);
        var boxed = Expression.Convert(fieldAccess, typeof(object));
        return Expression.Lambda<Func<object, object?>>(boxed, targetParam)
            .Compile(PreferExpressionInterpretation);
    }

    private static bool IsSupportedDelegateSignatureType(Type t) =>
        !t.IsByRef && !t.IsByRefLike && !t.IsPointer;

    /// <summary>
    /// Wraps any C# <see cref="Delegate"/> into a <see cref="StarlarkBuiltin"/> function using a compiled invoker.
    /// If the delegate's first parameter is <see cref="StarlarkThread"/>, the active thread is injected automatically.
    /// When <paramref name="exportOnly"/> is <c>true</c> (default), any host objects returned by the delegate
    /// expose only members marked with <see cref="StarlarkExportAttribute"/>.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    public static StarlarkBuiltin WrapDelegate(string name, Delegate del, bool exportOnly = true)
    {
        ArgumentNullException.ThrowIfNull(del);

        var invokeMethod = del.GetType().GetMethod("Invoke")!;
        if (!IsSupportedDelegateSignatureType(invokeMethod.ReturnType))
        {
            throw new ArgumentException(
                $"Delegate '{name}' has unsupported by-ref, ref-struct, or pointer return type '{invokeMethod.ReturnType}'.",
                nameof(del));
        }

        var invokeParams = invokeMethod.GetParameters();
        foreach (var p in invokeParams)
        {
            if (!IsSupportedDelegateSignatureType(p.ParameterType))
            {
                throw new ArgumentException(
                    $"Delegate '{name}' parameter '{p.Name}' has unsupported by-ref, ref-struct, or pointer type '{p.ParameterType}'.",
                    nameof(del));
            }
        }

        var methodParams = del.Method.GetParameters();

        // Preserve user parameter names and default values from del.Method while matching Invoke's signature.
        var metadataParams = methodParams.Length >= invokeParams.Length
            ? methodParams[^invokeParams.Length..]
            : invokeParams;

        var entry = BuildDelegateEntry(del, invokeMethod.ReturnType, invokeParams, metadataParams);

        return new StarlarkBuiltin(name, (thread, b, args, kwargs) =>
            InvokeBoundMethodEntry(thread, b.Name, target: null, entry, args, kwargs, exportOnly, freezeHostObjects: false));
    }

    /// <summary>
    /// Precompiles overload metadata and expression-tree invokers for a host object's method group.
    /// The returned <see cref="StarlarkBuiltinFunc"/> expects <see cref="StarlarkBuiltin.Receiver"/>
    /// to be a <see cref="StarlarkHostObject"/>.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    internal static StarlarkBuiltinFunc CompileMethodGroup(
        Type ownerType, MethodInfo[] overloads, bool exportOnly = true)
    {
        var entries = new CompiledMethodEntry[overloads.Length];
        for (var i = 0; i < overloads.Length; i++)
            entries[i] = BuildMethodEntry(ownerType, overloads[i]);

        if (entries.Length == 1)
        {
            var single = entries[0];
            return (thread, b, args, kwargs) =>
            {
                var host = (StarlarkHostObject)b.Receiver!;
                return InvokeBoundMethodEntry(thread, b.Name, host.Target, single, args, kwargs, exportOnly, host.IsFrozen);
            };
        }

        return (thread, b, args, kwargs) =>
        {
            var host = (StarlarkHostObject)b.Receiver!;
            return DispatchBoundOverloads(thread, b.Name, host.Target, entries, args, kwargs, exportOnly, host.IsFrozen);
        };
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reachable from WrapDelegate and CompileMethodGroup, which are already annotated with RequiresUnreferencedCode.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Only reachable from WrapDelegate and CompileMethodGroup, which are already annotated with RequiresDynamicCode.")]
    private static IStarlarkValue InvokeBoundMethodEntry(
        StarlarkThread thread,
        string fnName,
        object? target,
        CompiledMethodEntry entry,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        bool exportOnly,
        bool freezeHostObjects) =>
        InvokeMethodEntry(thread, fnName, target, entry, args, kwargs, exportOnly, freezeHostObjects);

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reachable from CompileMethodGroup, which is already annotated with RequiresUnreferencedCode.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Only reachable from CompileMethodGroup, which is already annotated with RequiresDynamicCode.")]
    private static IStarlarkValue DispatchBoundOverloads(
        StarlarkThread thread,
        string fnName,
        object target,
        CompiledMethodEntry[] entries,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        bool exportOnly,
        bool freezeHostObjects) =>
        DispatchOverloads(thread, fnName, target, entries, args, kwargs, exportOnly, freezeHostObjects);

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static CompiledMethodEntry BuildMethodEntry(Type ownerType, MethodInfo method)
    {
        var allParams = method.GetParameters();
        var injectThread = allParams.Length > 0 && allParams[0].ParameterType == typeof(StarlarkThread);
        var scriptParams = BuildCompiledParams(allParams, allParams, injectThread ? 1 : 0);

        return new CompiledMethodEntry
        {
            TotalParamCount = allParams.Length,
            ScriptParams = scriptParams,
            InjectThread = injectThread,
            IsVoid = method.ReturnType == typeof(void),
            Invoker = CompileMethodInvoker(ownerType, method, allParams),
        };
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static CompiledMethodEntry BuildDelegateEntry(
        Delegate del,
        Type returnType,
        ParameterInfo[] invokeParams,
        ParameterInfo[] metadataParams)
    {
        var injectThread = invokeParams.Length > 0 && invokeParams[0].ParameterType == typeof(StarlarkThread);
        var scriptParams = BuildCompiledParams(invokeParams, metadataParams, injectThread ? 1 : 0);

        return new CompiledMethodEntry
        {
            TotalParamCount = invokeParams.Length,
            ScriptParams = scriptParams,
            InjectThread = injectThread,
            IsVoid = returnType == typeof(void),
            Invoker = CompileDelegateInvoker(del, returnType, invokeParams),
        };
    }

    private static CompiledParam[] BuildCompiledParams(
        ParameterInfo[] signatureParams,
        ParameterInfo[] metadataParams,
        int startIndex)
    {
        var count = signatureParams.Length - startIndex;
        if (count <= 0)
            return [];

        var result = new CompiledParam[count];
        for (var i = 0; i < count; i++)
        {
            var sig = signatureParams[startIndex + i];
            var meta = metadataParams[startIndex + i];
            var hasDefault = meta.HasDefaultValue;
            object? defaultVal = null;
            if (hasDefault)
            {
                defaultVal = meta.DefaultValue;
                if (defaultVal is DBNull || defaultVal is Missing)
                    defaultVal = null;
            }

            result[i] = new CompiledParam(
                meta.Name ?? $"arg{i + 1}",
                sig.ParameterType,
                hasDefault,
                defaultVal);
        }
        return result;
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static Func<object?, object?[], object?> CompileMethodInvoker(
        Type ownerType, MethodInfo method, ParameterInfo[] allParams)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            return (target, args) =>
            {
                try
                {
                    return method.Invoke(method.IsStatic ? null : target, args);
                }
                catch (TargetInvocationException tie) when (tie.InnerException is not null)
                {
                    ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                    throw;
                }
            };
        }

        var targetParam = Expression.Parameter(typeof(object), "target");
        var argsParam = Expression.Parameter(typeof(object?[]), "args");

        var argExprs = new Expression[allParams.Length];
        for (var i = 0; i < allParams.Length; i++)
        {
            var access = Expression.ArrayIndex(argsParam, Expression.Constant(i));
            argExprs[i] = ConvertArgExpression(access, allParams[i].ParameterType);
        }

        var instanceExpr = method.IsStatic
            ? null
            : Expression.Convert(targetParam, method.DeclaringType ?? ownerType);

        var callExpr = Expression.Call(instanceExpr, method, argExprs);
        Expression body = method.ReturnType == typeof(void)
            ? Expression.Block(callExpr, Expression.Constant(null, typeof(object)))
            : Expression.Convert(callExpr, typeof(object));

        return Expression.Lambda<Func<object?, object?[], object?>>(body, targetParam, argsParam)
            .Compile(PreferExpressionInterpretation);
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static Func<object?, object?[], object?> CompileDelegateInvoker(
        Delegate del, Type returnType, ParameterInfo[] invokeParams)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            return (_, args) =>
            {
                try
                {
                    return del.DynamicInvoke(args);
                }
                catch (TargetInvocationException tie) when (tie.InnerException is not null)
                {
                    ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                    throw;
                }
            };
        }

        var targetParam = Expression.Parameter(typeof(object), "_");
        var argsParam = Expression.Parameter(typeof(object?[]), "args");

        var argExprs = new Expression[invokeParams.Length];
        for (var i = 0; i < invokeParams.Length; i++)
        {
            var access = Expression.ArrayIndex(argsParam, Expression.Constant(i));
            argExprs[i] = ConvertArgExpression(access, invokeParams[i].ParameterType);
        }

        var invokeExpr = Expression.Invoke(Expression.Constant(del), argExprs);
        Expression body = returnType == typeof(void)
            ? Expression.Block(invokeExpr, Expression.Constant(null, typeof(object)))
            : Expression.Convert(invokeExpr, typeof(object));

        return Expression.Lambda<Func<object?, object?[], object?>>(body, targetParam, argsParam)
            .Compile(PreferExpressionInterpretation);
    }

    private static Expression ConvertArgExpression(Expression argAccess, Type paramType)
    {
        if (paramType.IsValueType && Nullable.GetUnderlyingType(paramType) is null)
        {
            return Expression.Condition(
                Expression.ReferenceEqual(argAccess, Expression.Constant(null, typeof(object))),
                Expression.Default(paramType),
                Expression.Convert(argAccess, paramType));
        }

        return Expression.Convert(argAccess, paramType);
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static IStarlarkValue DispatchOverloads(
        StarlarkThread thread,
        string fnName,
        object target,
        CompiledMethodEntry[] entries,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        bool exportOnly,
        bool freezeHostObjects)
    {
        thread.Step();

        // First pass: collect overloads matching arity & parameter names.
        Span<int> candidates = entries.Length <= 32
            ? stackalloc int[entries.Length]
            : new int[entries.Length];
        var candidateCount = 0;

        for (var i = 0; i < entries.Length; i++)
        {
            if (CanBindSignature(entries[i].ScriptParams, args, kwargs))
                candidates[candidateCount++] = i;
        }

        if (candidateCount == 0)
            throw new StarlarkEvalException($"{fnName}: no matching overload for {args.Len} positional and {kwargs.Count} keyword argument(s)");

        if (candidateCount == 1)
            return InvokeMethodEntry(thread, fnName, target, entries[candidates[0]], args, kwargs, exportOnly, freezeHostObjects);

        // Second pass: disambiguate matching-arity overloads by argument type compatibility.
        var bestIdx = -1;
        var bestScore = -1;
        var tied = false;

        for (var c = 0; c < candidateCount; c++)
        {
            var idx = candidates[c];
            if (!TryScoreOverload(entries[idx].ScriptParams, args, kwargs, out var score))
                continue;

            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = idx;
                tied = false;
            }
            else if (score == bestScore)
            {
                tied = true;
            }
        }

        if (bestIdx < 0)
            throw new StarlarkEvalException($"{fnName}: no matching overload for {args.Len} positional and {kwargs.Count} keyword argument(s)");

        if (tied)
            throw new StarlarkEvalException($"{fnName}: ambiguous overload call for {args.Len} positional and {kwargs.Count} keyword argument(s)");

        return InvokeMethodEntry(thread, fnName, target, entries[bestIdx], args, kwargs, exportOnly, freezeHostObjects);
    }

    private static bool CanBindSignature(
        CompiledParam[] scriptParams,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (args.Len > scriptParams.Length)
            return false;

        Span<bool> assigned = scriptParams.Length <= 32
            ? stackalloc bool[scriptParams.Length]
            : new bool[scriptParams.Length];

        for (var i = 0; i < args.Len; i++)
            assigned[i] = true;

        for (var k = 0; k < kwargs.Count; k++)
        {
            var idx = FindParameterIndex(scriptParams, kwargs[k].Key);
            if (idx < 0 || assigned[idx])
                return false;
            assigned[idx] = true;
        }

        for (var i = 0; i < scriptParams.Length; i++)
        {
            if (!assigned[i] && !scriptParams[i].HasDefaultValue)
                return false;
        }

        return true;
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    private static bool TryScoreOverload(
        CompiledParam[] scriptParams,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        out int totalScore)
    {
        totalScore = 0;

        for (var i = 0; i < args.Len; i++)
        {
            var s = ScoreArgument(args.Index(i), scriptParams[i].ParameterType);
            if (s == 0)
                return false;
            totalScore += s;
        }

        for (var k = 0; k < kwargs.Count; k++)
        {
            var (kwName, kwVal) = kwargs[k];
            var idx = FindParameterIndex(scriptParams, kwName);
            var s = ScoreArgument(kwVal, scriptParams[idx].ParameterType);
            if (s == 0)
                return false;
            totalScore += s;
        }

        return true;
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    private static bool CanConstructPoco(Type targetType) =>
        !targetType.IsAbstract &&
        !targetType.IsInterface &&
        !targetType.IsPrimitive &&
        !targetType.IsEnum &&
        !targetType.IsArray &&
        !targetType.IsByRef &&
        !targetType.IsByRefLike &&
        !targetType.IsPointer &&
        !targetType.ContainsGenericParameters &&
        targetType != typeof(string) &&
        targetType != typeof(decimal) &&
        targetType != typeof(Half) &&
        targetType != typeof(Int128) &&
        targetType != typeof(UInt128) &&
        targetType != typeof(BigInteger) &&
        targetType != typeof(Guid) &&
        targetType != typeof(DateTime) &&
        targetType != typeof(DateTimeOffset) &&
        targetType != typeof(TimeSpan) &&
        (targetType.IsValueType || targetType.GetConstructor(Type.EmptyTypes) is not null);

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    private static int ScoreArgument(IStarlarkValue value, Type targetType)
    {
        if (targetType == typeof(object))
            return 1;

        if (targetType.IsInstanceOfType(value))
            return 4;

        if (value is StarlarkHostObject hostObj && targetType.IsInstanceOfType(hostObj.Target))
            return 4;

        var underlying = Nullable.GetUnderlyingType(targetType);
        if (value is StarlarkNone)
            return (!targetType.IsValueType || underlying is not null) ? 3 : 0;

        if (underlying is not null)
            targetType = underlying;

        if (targetType.IsEnum)
        {
            return value switch
            {
                StarlarkString s when TryParseNamedEnum(targetType, s.Value, out _) => 3,
                StarlarkInt => 2,
                _ => 0,
            };
        }

        if (targetType == typeof(bool))
            return value is StarlarkBool ? 3 : 0;

        if (targetType == typeof(string))
            return value is StarlarkString ? 3 : 0;

        if (targetType == typeof(char))
            return value is StarlarkString { Value.Length: 1 } ? 3 : 0;

        if (targetType == typeof(double) || targetType == typeof(float))
        {
            return value switch
            {
                StarlarkFloat => 3,
                StarlarkInt => 2,
                _ => 0,
            };
        }

        if (targetType == typeof(decimal))
        {
            return value switch
            {
                StarlarkFloat => 3,
                StarlarkInt => 2,
                StarlarkString s when IsValidAsciiDecimalSyntax(s.Value.AsSpan().Trim()) => 2,
                _ => 0,
            };
        }

        if (IsIntegerTarget(targetType))
            return value is StarlarkInt ? 3 : 0;

        if (targetType == typeof(DateTimeOffset) || targetType == typeof(DateTime))
            return value is TimeModule.StarlarkTime ? 3 : 0;

        if (targetType == typeof(TimeSpan))
            return value is TimeModule.StarlarkDuration ? 3 : 0;

        if (targetType == typeof(byte[]) || targetType == typeof(ReadOnlyMemory<byte>))
        {
            return value switch
            {
                StarlarkBytes => 3,
                IIterable => 2,
                _ => 0,
            };
        }

        if (targetType.IsArray && targetType.GetArrayRank() == 1)
            return value is IIterable ? 2 : 0;

        if (targetType.IsGenericType)
        {
            var genDef = targetType.GetGenericTypeDefinition();
            if (genDef == typeof(List<>) ||
                genDef == typeof(IList<>) ||
                genDef == typeof(IReadOnlyList<>) ||
                genDef == typeof(IEnumerable<>) ||
                genDef == typeof(ICollection<>) ||
                genDef == typeof(IReadOnlyCollection<>))
            {
                return value is IIterable ? 2 : 0;
            }

            if (genDef == typeof(Dictionary<,>) ||
                genDef == typeof(IDictionary<,>) ||
                genDef == typeof(IReadOnlyDictionary<,>))
            {
                return value is IIterableMapping ? 3 : 0;
            }
        }

        if (value is IIterableMapping or StarlarkStruct &&
            CanConstructPoco(targetType))
        {
            return 1;
        }

        return 0;
    }

    private static bool TryParseNamedEnum(Type enumType, string raw, [NotNullWhen(true)] out object? parsed)
    {
        var span = raw.AsSpan().Trim();
        if (span.IsEmpty || span[0] is '+' or '-' or (>= '0' and <= '9'))
        {
            parsed = null;
            return false;
        }
        return Enum.TryParse(enumType, span, ignoreCase: true, out parsed) && parsed is not null;
    }

    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static object ConvertEnum(IStarlarkValue value, Type enumType)
    {
        switch (value)
        {
            case StarlarkString s:
                if (TryParseNamedEnum(enumType, s.Value, out var parsed))
                    return parsed;
                throw new StarlarkEvalException($"invalid {enumType.Name} value {s}");

            case StarlarkInt i:
                var rawNum = ConvertNumber(i, Enum.GetUnderlyingType(enumType));
                return Enum.ToObject(enumType, rawNum);

            default:
                throw new StarlarkEvalException($"got {value.TypeName}, want {enumType.Name} string or int", StarlarkErrorKind.TypeError);
        }
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static IStarlarkValue InvokeMethodEntry(
        StarlarkThread thread,
        string fnName,
        object? target,
        CompiledMethodEntry entry,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        bool exportOnly,
        bool freezeHostObjects)
    {
        thread.Step();

        var invokeArgs = BindArguments(fnName, entry, thread, args, kwargs);

        object? ret;
        try
        {
            ret = entry.Invoker(target, invokeArgs);
        }
        catch (Exception ex) when (ex is not StarlarkEvalException)
        {
            throw new StarlarkEvalException($"{fnName}: {ex.Message}", StarlarkErrorKind.HostError, ex);
        }

        return entry.IsVoid
            ? StarlarkNone.Instance
            : ToStarlarkInternal(ret, exportOnly, thread, freezeHostObjects);
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static object?[] BindArguments(
        string fnName,
        CompiledMethodEntry entry,
        StarlarkThread thread,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        var scriptParams = entry.ScriptParams;
        if (args.Len > scriptParams.Length)
            throw new StarlarkEvalException($"{fnName}: got {args.Len} arguments, want at most {scriptParams.Length}");

        if (entry.TotalParamCount == 0)
        {
            if (kwargs.Count > 0)
                throw new StarlarkEvalException($"{fnName}: unexpected keyword argument {kwargs[0].Key}");
            return [];
        }

        var invokeArgs = new object?[entry.TotalParamCount];
        var offset = entry.InjectThread ? 1 : 0;
        if (entry.InjectThread)
            invokeArgs[0] = thread;

        Span<bool> assigned = scriptParams.Length <= 32
            ? stackalloc bool[scriptParams.Length]
            : new bool[scriptParams.Length];

        var maxDepth = thread.MaxTraversalDepth;

        for (var i = 0; i < args.Len; i++)
        {
            try
            {
                invokeArgs[offset + i] = FromStarlark(args.Index(i), scriptParams[i].ParameterType, visited: null, maxDepth, thread);
            }
            catch (StarlarkEvalException ex) when (thread.CancelReason is null)
            {
                throw new StarlarkEvalException($"{fnName}: for parameter {scriptParams[i].Name}: {ex.Message}", ex);
            }
            assigned[i] = true;
        }

        for (var k = 0; k < kwargs.Count; k++)
        {
            var (kwName, kwVal) = kwargs[k];
            var idx = FindParameterIndex(scriptParams, kwName);
            if (idx < 0)
                throw new StarlarkEvalException($"{fnName}: unexpected keyword argument {kwName}");
            if (assigned[idx])
                throw new StarlarkEvalException($"{fnName}: got multiple values for parameter {kwName}");

            try
            {
                invokeArgs[offset + idx] = FromStarlark(kwVal, scriptParams[idx].ParameterType, visited: null, maxDepth, thread);
            }
            catch (StarlarkEvalException ex) when (thread.CancelReason is null)
            {
                throw new StarlarkEvalException($"{fnName}: for parameter {kwName}: {ex.Message}", ex);
            }
            assigned[idx] = true;
        }

        for (var i = 0; i < scriptParams.Length; i++)
        {
            if (assigned[i])
                continue;
            if (scriptParams[i].HasDefaultValue)
            {
                invokeArgs[offset + i] = scriptParams[i].DefaultValue;
                continue;
            }
            throw new StarlarkEvalException($"{fnName}: missing argument for {scriptParams[i].Name}");
        }

        return invokeArgs;
    }

    private static int FindParameterIndex(CompiledParam[] parameters, string name)
    {
        for (var i = 0; i < parameters.Length; i++)
        {
            if (string.Equals(parameters[i].Name, name, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static bool IsIntegerTarget(Type t) =>
        t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(sbyte) ||
        t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort) || t == typeof(byte) ||
        t == typeof(BigInteger);

    private static bool IsNumericTarget(Type t) =>
        IsIntegerTarget(t) || t == typeof(double) || t == typeof(float) || t == typeof(decimal);

    private static object ConvertNumber(IStarlarkValue value, Type targetType)
    {
        if (targetType == typeof(double))
        {
            return value switch
            {
                StarlarkFloat f => f.Value,
                StarlarkInt i => i.ToDouble(),
                _ => throw new StarlarkEvalException($"got {value.TypeName}, want float or int"),
            };
        }
        if (targetType == typeof(float))
        {
            return value switch
            {
                StarlarkFloat f => (float)f.Value,
                StarlarkInt i => (float)i.ToDouble(),
                _ => throw new StarlarkEvalException($"got {value.TypeName}, want float or int"),
            };
        }
        if (targetType == typeof(decimal))
        {
            try
            {
                return value switch
                {
                    StarlarkFloat f when double.IsFinite(f.Value) => (decimal)f.Value,
                    StarlarkFloat f => throw new StarlarkEvalException($"cannot convert non-finite float {f} to decimal"),
                    StarlarkInt i => ConvertStarlarkIntToDecimal(i),
                    StarlarkString s => ParseClrDecimal(s.Value),
                    _ => throw new StarlarkEvalException($"got {value.TypeName}, want float, int, or decimal string"),
                };
            }
            catch (OverflowException ex)
            {
                throw new StarlarkEvalException($"numeric value {value} out of range for decimal", ex);
            }
        }

        if (value is not StarlarkInt iv)
            throw new StarlarkEvalException($"got {value.TypeName}, want int");

        if (targetType == typeof(BigInteger))
            return iv.ToBigInteger();

        if (targetType == typeof(ulong))
        {
            if (!iv.TryToUInt64(out var u64))
                throw new StarlarkEvalException($"int value {iv} out of range for UInt64");
            return u64;
        }

        if (!iv.TryToInt64(out var i64))
            throw new StarlarkEvalException($"int value {iv} out of range for {targetType.Name}");

        try
        {
            if (targetType == typeof(long)) return i64;
            if (targetType == typeof(int)) return checked((int)i64);
            if (targetType == typeof(short)) return checked((short)i64);
            if (targetType == typeof(sbyte)) return checked((sbyte)i64);
            if (targetType == typeof(uint)) return checked((uint)i64);
            if (targetType == typeof(ushort)) return checked((ushort)i64);
            if (targetType == typeof(byte)) return checked((byte)i64);
            throw new StarlarkEvalException($"unsupported integer target {targetType.Name}");
        }
        catch (OverflowException ex)
        {
            throw new StarlarkEvalException($"int value {iv} out of range for {targetType.Name}", ex);
        }
    }

    private static decimal ConvertStarlarkIntToDecimal(StarlarkInt i)
    {
        if (i.TryToInt64(out var i64))
            return new decimal(i64);

        var bi = i.ToBigInteger();
        if (BigInteger.Abs(bi).GetBitLength() > 96)
            throw new StarlarkEvalException("int value out of range for decimal");

        return (decimal)bi;
    }

    private static decimal ParseClrDecimal(string raw)
    {
        var trimmed = raw.AsSpan().Trim();
        if (!IsValidAsciiDecimalSyntax(trimmed))
            throw new StarlarkEvalException($"invalid decimal string {QuoteUtil.Quote(raw)}");

        const NumberStyles styles =
            NumberStyles.AllowLeadingSign |
            NumberStyles.AllowDecimalPoint |
            NumberStyles.AllowExponent;

        try
        {
            return decimal.Parse(trimmed, styles, CultureInfo.InvariantCulture);
        }
        catch (FormatException ex)
        {
            throw new StarlarkEvalException($"invalid decimal string {QuoteUtil.Quote(raw)}", ex);
        }
    }

    private static bool IsValidAsciiDecimalSyntax(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
            return false;

        var i = 0;
        if (span[i] is '+' or '-')
            i++;

        var hasDigits = false;
        while (i < span.Length && span[i] is >= '0' and <= '9')
        {
            hasDigits = true;
            i++;
        }

        if (i < span.Length && span[i] == '.')
        {
            i++;
            while (i < span.Length && span[i] is >= '0' and <= '9')
            {
                hasDigits = true;
                i++;
            }
        }

        if (!hasDigits)
            return false;

        if (i < span.Length && span[i] is 'e' or 'E')
        {
            i++;
            if (i < span.Length && span[i] is '+' or '-')
                i++;
            var hasExpDigits = false;
            while (i < span.Length && span[i] is >= '0' and <= '9')
            {
                hasExpDigits = true;
                i++;
            }
            if (!hasExpDigits)
                return false;
        }

        return i == span.Length;
    }

    // -----------------------------------------------------------------------
    // AOT-Friendly Collection & Array Instantiation Helpers
    // -----------------------------------------------------------------------

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static IList CreateTypedList(Type elemType, int capacity)
    {
        if (elemType == typeof(object)) return new List<object?>(capacity);
        if (elemType == typeof(string)) return new List<string>(capacity);
        if (elemType == typeof(bool)) return new List<bool>(capacity);
        if (elemType == typeof(int)) return new List<int>(capacity);
        if (elemType == typeof(long)) return new List<long>(capacity);
        if (elemType == typeof(double)) return new List<double>(capacity);
        if (elemType == typeof(float)) return new List<float>(capacity);
        if (elemType == typeof(decimal)) return new List<decimal>(capacity);
        if (elemType == typeof(byte)) return new List<byte>(capacity);
        if (elemType == typeof(sbyte)) return new List<sbyte>(capacity);
        if (elemType == typeof(short)) return new List<short>(capacity);
        if (elemType == typeof(ushort)) return new List<ushort>(capacity);
        if (elemType == typeof(uint)) return new List<uint>(capacity);
        if (elemType == typeof(ulong)) return new List<ulong>(capacity);
        if (elemType == typeof(char)) return new List<char>(capacity);
        if (elemType == typeof(BigInteger)) return new List<BigInteger>(capacity);
        if (elemType == typeof(DateTime)) return new List<DateTime>(capacity);
        if (elemType == typeof(DateTimeOffset)) return new List<DateTimeOffset>(capacity);
        if (elemType == typeof(TimeSpan)) return new List<TimeSpan>(capacity);
        if (elemType == typeof(IStarlarkValue)) return new List<IStarlarkValue>(capacity);
        if (elemType == typeof(bool?)) return new List<bool?>(capacity);
        if (elemType == typeof(int?)) return new List<int?>(capacity);
        if (elemType == typeof(long?)) return new List<long?>(capacity);
        if (elemType == typeof(double?)) return new List<double?>(capacity);
        if (elemType == typeof(float?)) return new List<float?>(capacity);
        if (elemType == typeof(decimal?)) return new List<decimal?>(capacity);
        if (elemType == typeof(DateTime?)) return new List<DateTime?>(capacity);
        if (elemType == typeof(DateTimeOffset?)) return new List<DateTimeOffset?>(capacity);
        if (elemType == typeof(TimeSpan?)) return new List<TimeSpan?>(capacity);

        try
        {
            var listType = typeof(List<>).MakeGenericType(elemType);
            return (IList)Activator.CreateInstance(listType, capacity)!;
        }
        catch (NotSupportedException ex)
        {
            throw new StarlarkEvalException($"cannot dynamically instantiate List<{elemType.Name}> under AOT: {ex.Message}", ex);
        }
        catch (MissingMethodException ex)
        {
            throw new StarlarkEvalException($"cannot dynamically instantiate List<{elemType.Name}> under AOT: {ex.Message}", ex);
        }
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static IDictionary CreateTypedDictionary(Type keyType, Type valType, int capacity)
    {
        if (keyType == typeof(string))
        {
            if (valType == typeof(object)) return new Dictionary<string, object?>(capacity);
            if (valType == typeof(string)) return new Dictionary<string, string>(capacity);
            if (valType == typeof(bool)) return new Dictionary<string, bool>(capacity);
            if (valType == typeof(int)) return new Dictionary<string, int>(capacity);
            if (valType == typeof(long)) return new Dictionary<string, long>(capacity);
            if (valType == typeof(double)) return new Dictionary<string, double>(capacity);
            if (valType == typeof(float)) return new Dictionary<string, float>(capacity);
            if (valType == typeof(decimal)) return new Dictionary<string, decimal>(capacity);
            if (valType == typeof(byte)) return new Dictionary<string, byte>(capacity);
            if (valType == typeof(BigInteger)) return new Dictionary<string, BigInteger>(capacity);
            if (valType == typeof(DateTime)) return new Dictionary<string, DateTime>(capacity);
            if (valType == typeof(DateTimeOffset)) return new Dictionary<string, DateTimeOffset>(capacity);
            if (valType == typeof(TimeSpan)) return new Dictionary<string, TimeSpan>(capacity);
            if (valType == typeof(IStarlarkValue)) return new Dictionary<string, IStarlarkValue>(capacity);
        }
        else if (keyType == typeof(int))
        {
            if (valType == typeof(object)) return new Dictionary<int, object?>(capacity);
            if (valType == typeof(string)) return new Dictionary<int, string>(capacity);
            if (valType == typeof(bool)) return new Dictionary<int, bool>(capacity);
            if (valType == typeof(int)) return new Dictionary<int, int>(capacity);
            if (valType == typeof(long)) return new Dictionary<int, long>(capacity);
            if (valType == typeof(double)) return new Dictionary<int, double>(capacity);
            if (valType == typeof(decimal)) return new Dictionary<int, decimal>(capacity);
            if (valType == typeof(IStarlarkValue)) return new Dictionary<int, IStarlarkValue>(capacity);
        }
        else if (keyType == typeof(long))
        {
            if (valType == typeof(object)) return new Dictionary<long, object?>(capacity);
            if (valType == typeof(string)) return new Dictionary<long, string>(capacity);
            if (valType == typeof(bool)) return new Dictionary<long, bool>(capacity);
            if (valType == typeof(int)) return new Dictionary<long, int>(capacity);
            if (valType == typeof(long)) return new Dictionary<long, long>(capacity);
            if (valType == typeof(double)) return new Dictionary<long, double>(capacity);
            if (valType == typeof(decimal)) return new Dictionary<long, decimal>(capacity);
            if (valType == typeof(IStarlarkValue)) return new Dictionary<long, IStarlarkValue>(capacity);
        }
        else if (keyType == typeof(object))
        {
            if (valType == typeof(object)) return new Dictionary<object, object?>(capacity);
            if (valType == typeof(string)) return new Dictionary<object, string>(capacity);
            if (valType == typeof(bool)) return new Dictionary<object, bool>(capacity);
            if (valType == typeof(int)) return new Dictionary<object, int>(capacity);
            if (valType == typeof(long)) return new Dictionary<object, long>(capacity);
            if (valType == typeof(double)) return new Dictionary<object, double>(capacity);
            if (valType == typeof(IStarlarkValue)) return new Dictionary<object, IStarlarkValue>(capacity);
        }

        try
        {
            var dictType = typeof(Dictionary<,>).MakeGenericType(keyType, valType);
            return (IDictionary)Activator.CreateInstance(dictType, capacity)!;
        }
        catch (NotSupportedException ex)
        {
            throw new StarlarkEvalException(
                $"cannot dynamically instantiate Dictionary<{keyType.Name}, {valType.Name}> under AOT: {ex.Message}", ex);
        }
        catch (MissingMethodException ex)
        {
            throw new StarlarkEvalException(
                $"cannot dynamically instantiate Dictionary<{keyType.Name}, {valType.Name}> under AOT: {ex.Message}", ex);
        }
    }

    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static Array CreateTypedArray(Type elemType, IList list)
    {
        if (elemType == typeof(object)) return ToArray<object?>(list);
        if (elemType == typeof(string)) return ToArray<string>(list);
        if (elemType == typeof(bool)) return ToArray<bool>(list);
        if (elemType == typeof(int)) return ToArray<int>(list);
        if (elemType == typeof(long)) return ToArray<long>(list);
        if (elemType == typeof(double)) return ToArray<double>(list);
        if (elemType == typeof(float)) return ToArray<float>(list);
        if (elemType == typeof(decimal)) return ToArray<decimal>(list);
        if (elemType == typeof(byte)) return ToArray<byte>(list);
        if (elemType == typeof(sbyte)) return ToArray<sbyte>(list);
        if (elemType == typeof(short)) return ToArray<short>(list);
        if (elemType == typeof(ushort)) return ToArray<ushort>(list);
        if (elemType == typeof(uint)) return ToArray<uint>(list);
        if (elemType == typeof(ulong)) return ToArray<ulong>(list);
        if (elemType == typeof(char)) return ToArray<char>(list);
        if (elemType == typeof(BigInteger)) return ToArray<BigInteger>(list);
        if (elemType == typeof(DateTime)) return ToArray<DateTime>(list);
        if (elemType == typeof(DateTimeOffset)) return ToArray<DateTimeOffset>(list);
        if (elemType == typeof(TimeSpan)) return ToArray<TimeSpan>(list);
        if (elemType == typeof(IStarlarkValue)) return ToArray<IStarlarkValue>(list);
        if (elemType == typeof(bool?)) return ToArray<bool?>(list);
        if (elemType == typeof(int?)) return ToArray<int?>(list);
        if (elemType == typeof(long?)) return ToArray<long?>(list);
        if (elemType == typeof(double?)) return ToArray<double?>(list);
        if (elemType == typeof(float?)) return ToArray<float?>(list);
        if (elemType == typeof(decimal?)) return ToArray<decimal?>(list);
        if (elemType == typeof(DateTime?)) return ToArray<DateTime?>(list);
        if (elemType == typeof(DateTimeOffset?)) return ToArray<DateTimeOffset?>(list);
        if (elemType == typeof(TimeSpan?)) return ToArray<TimeSpan?>(list);

        try
        {
            var arr = Array.CreateInstance(elemType, list.Count);
            for (var i = 0; i < list.Count; i++)
                arr.SetValue(list[i], i);
            return arr;
        }
        catch (NotSupportedException ex)
        {
            throw new StarlarkEvalException($"cannot dynamically create {elemType.Name}[] under AOT: {ex.Message}", ex);
        }
    }

    private static T[] ToArray<T>(IList list)
    {
        if (list is List<T> typed)
            return typed.ToArray();

        var arr = new T[list.Count];
        for (var i = 0; i < list.Count; i++)
            arr[i] = (T)list[i]!;
        return arr;
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static IList ConvertSequence(
        IStarlarkValue value, Type elemType, HashSet<object>? visited, int remainingDepth, StarlarkThread? thread)
    {
        if (value is not IIterable iterable)
            throw new StarlarkEvalException($"got {value.TypeName}, want iterable");

        EnterCycleGuard(iterable, ref visited, remainingDepth);
        try
        {
            var knownLen = StarlarkValueOps.Len(iterable);
            if (knownLen > 0)
                thread?.CheckAlloc(AllocCost.ListBytes(knownLen), "host marshal");
            thread?.ChargeAlloc(AllocCost.ListBaseBytes, "host marshal");

            var list = CreateTypedList(elemType, InitialCapacity(knownLen));
            var nextDepth = remainingDepth - 1;
            using var iter = iterable.Iterate();
            while (iter.Next(out var elem))
            {
                thread?.Step();
                thread?.ChargeAlloc(AllocCost.RefSlotBytes, "host marshal");
                list.Add(FromStarlark(elem, elemType, visited, nextDepth, thread));
            }
            return list;
        }
        finally
        {
            visited!.Remove(iterable);
        }
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static IDictionary ConvertDictionary(
        IStarlarkValue value,
        Type keyType,
        Type valType,
        HashSet<object>? visited,
        int remainingDepth,
        StarlarkThread? thread)
    {
        if (value is not IIterableMapping mapping)
            throw new StarlarkEvalException($"got {value.TypeName}, want dict");

        EnterCycleGuard(mapping, ref visited, remainingDepth);
        try
        {
            var knownLen = StarlarkValueOps.Len(mapping);
            if (knownLen > 0)
            {
                thread?.CheckAlloc(
                    AllocCost.SaturatingAdd(
                        AllocCost.HashTableBaseBytes,
                        AllocCost.SaturatingMul(knownLen, AllocCost.HashEntryBytes)),
                    "host marshal");
            }
            thread?.ChargeAlloc(AllocCost.HashTableBaseBytes, "host marshal");

            var dict = CreateTypedDictionary(keyType, valType, InitialCapacity(knownLen));
            var nextDepth = remainingDepth - 1;

            if (mapping is StarlarkDict starDict)
            {
                for (var e = starDict.Ht.Head; e is not null; e = e.Next)
                {
                    thread?.Step();
                    thread?.ChargeAlloc(AllocCost.HashEntryBytes, "host marshal");
                    var k = FromStarlark(e.Key, keyType, visited, nextDepth, thread)
                            ?? throw new StarlarkEvalException("cannot convert None dictionary key");
                    var val = FromStarlark(e.Value, valType, visited, nextDepth, thread);
                    if (dict.Contains(k))
                    {
                        throw new StarlarkEvalException(
                            $"dictionary key collision during CLR conversion: {k}");
                    }
                    dict.Add(k, val);
                }
            }
            else
            {
                foreach (var pair in mapping.Items())
                {
                    thread?.Step();
                    thread?.ChargeAlloc(AllocCost.HashEntryBytes, "host marshal");
                    var k = FromStarlark(pair.Index(0), keyType, visited, nextDepth, thread)
                            ?? throw new StarlarkEvalException("cannot convert None dictionary key");
                    var val = FromStarlark(pair.Index(1), valType, visited, nextDepth, thread);
                    if (dict.Contains(k))
                    {
                        throw new StarlarkEvalException(
                            $"dictionary key collision during CLR conversion: {k}");
                    }
                    dict.Add(k, val);
                }
            }
            return dict;
        }
        finally
        {
            visited!.Remove(mapping);
        }
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static PocoTargetInfo? TryGetPocoTargetInfo(Type targetType)
    {
        if (PocoTargetCache.TryGetValue(targetType, out var cached))
            return cached.Value;

        var built = BuildPocoTargetInfo(targetType);
        PocoTargetCache.AddOrUpdate(targetType, new CacheEntry<PocoTargetInfo>(built));
        return built;
    }

    private static bool IsMoreDerived(Type? candidate, Type? existing) =>
        candidate is not null && existing is not null && candidate != existing && candidate.IsSubclassOf(existing);

    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Only reachable via delegates built in BuildPocoTargetInfo, which is annotated with RequiresUnreferencedCode.")]
    private static object CreateDefaultValueType(Type valueType) =>
        Activator.CreateInstance(valueType)!;

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static PocoTargetInfo? BuildPocoTargetInfo(Type targetType)
    {
        if (!CanConstructPoco(targetType))
            return null;

        var ctor = targetType.GetConstructor(Type.EmptyTypes);
        Func<object> factory;
        if (ctor is not null)
        {
            if (RuntimeFeature.IsDynamicCodeSupported)
            {
                var newExpr = Expression.Convert(Expression.New(ctor), typeof(object));
                factory = Expression.Lambda<Func<object>>(newExpr).Compile(PreferExpressionInterpretation);
            }
            else
            {
                factory = () =>
                {
                    try
                    {
                        return ctor.Invoke(null);
                    }
                    catch (TargetInvocationException tie) when (tie.InnerException is not null)
                    {
                        ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                        throw;
                    }
                };
            }
        }
        else if (targetType.IsValueType)
        {
            if (RuntimeFeature.IsDynamicCodeSupported)
            {
                var defaultExpr = Expression.Convert(Expression.Default(targetType), typeof(object));
                factory = Expression.Lambda<Func<object>>(defaultExpr).Compile(PreferExpressionInterpretation);
            }
            else
            {
                factory = () => CreateDefaultValueType(targetType);
            }
        }
        else
        {
            return null;
        }

        // Resolve `new`-shadowed properties by keeping the most-derived DeclaringType per CLR name.
        var winningProps = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
        foreach (var prop in targetType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetIndexParameters().Length > 0)
                continue;

            if (!winningProps.TryGetValue(prop.Name, out var existing) ||
                IsMoreDerived(prop.DeclaringType, existing.DeclaringType))
            {
                winningProps[prop.Name] = prop;
            }
        }

        var exportLookup = new Dictionary<string, PocoPropEntry>(StringComparer.Ordinal);
        var ciLookup = new Dictionary<string, PocoPropEntry>(StringComparer.OrdinalIgnoreCase);
        var snakeLookup = new Dictionary<string, PocoPropEntry>(StringComparer.Ordinal);

        foreach (var prop in winningProps.Values)
        {
            if (!prop.CanWrite ||
                prop.SetMethod is not { IsPublic: true } ||
                prop.PropertyType.IsByRef ||
                prop.PropertyType.IsByRefLike ||
                prop.PropertyType.IsPointer ||
                StarlarkHostObject.ResolvePropertyPolicy(prop, out var exportAttr))
            {
                continue;
            }

            var entry = new PocoPropEntry(prop.Name, prop.PropertyType, CompilePropertySetter(prop, targetType));
            if (!string.IsNullOrEmpty(exportAttr?.Name))
                exportLookup.TryAdd(exportAttr.Name, entry);

            ciLookup.TryAdd(prop.Name, entry);
            snakeLookup.TryAdd(StarlarkHostObject.ToSnakeCase(prop.Name), entry);
        }

        return new PocoTargetInfo(factory, exportLookup, ciLookup, snakeLookup);
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static object ConvertToPoco(IStarlarkValue value, Type targetType, HashSet<object>? visited, int remainingDepth, StarlarkThread? thread)
    {
        EnterCycleGuard(value, ref visited, remainingDepth);
        try
        {
            var info = TryGetPocoTargetInfo(targetType)
                       ?? throw new StarlarkEvalException(
                           targetType.IsValueType
                               ? $"cannot convert Starlark {value.TypeName} to {targetType.Name}"
                               : $"type {targetType.Name} must have a parameterless constructor");
            thread?.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host marshal");

            object instance;
            try
            {
                instance = info.CreateInstance();
            }
            catch (Exception ex) when (ex is not StarlarkEvalException)
            {
                throw new StarlarkEvalException($"{targetType.Name}(): {ex.Message}", StarlarkErrorKind.HostError, ex);
            }

            var nextDepth = remainingDepth - 1;

            if (value is StarlarkStruct st)
            {
                foreach (var (name, fieldVal) in st.Entries)
                    ApplyPocoField(targetType, instance, info, name, fieldVal, visited, nextDepth, thread);
            }
            else if (value is StarlarkDict starDict)
            {
                for (var e = starDict.Ht.Head; e is not null; e = e.Next)
                {
                    if (e.Key is StarlarkString ks)
                        ApplyPocoField(targetType, instance, info, ks.Value, e.Value, visited, nextDepth, thread);
                    else
                        thread?.Step();
                }
            }
            else if (value is IIterableMapping mapping)
            {
                var knownLen = StarlarkValueOps.Len(mapping);
                if (knownLen > 0)
                {
                    thread?.CheckAlloc(
                        AllocCost.SaturatingAdd(
                            AllocCost.ListBaseBytes,
                            AllocCost.SaturatingMul(knownLen, AllocCost.RefSlotBytes + AllocCost.TupleBytes(2))),
                        "host marshal");
                }

                foreach (var pair in mapping.Items())
                {
                    if (pair.Index(0) is StarlarkString ks)
                        ApplyPocoField(targetType, instance, info, ks.Value, pair.Index(1), visited, nextDepth, thread);
                    else
                        thread?.Step();
                }
            }

            return instance;
        }
        finally
        {
            visited!.Remove(value);
        }
    }

    [RequiresUnreferencedCode(ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(ReflectionDynamicCodeMessage)]
    private static void ApplyPocoField(
        Type targetType,
        object instance,
        PocoTargetInfo info,
        string fieldName,
        IStarlarkValue fieldVal,
        HashSet<object>? visited,
        int nextDepth,
        StarlarkThread? thread)
    {
        thread?.Step();
        if (!info.TryFind(fieldName, out var entry))
            return;

        var converted = FromStarlark(fieldVal, entry.PropertyType, visited, nextDepth, thread);
        try
        {
            entry.Setter(instance, converted);
        }
        catch (Exception ex) when (ex is not StarlarkEvalException)
        {
            throw new StarlarkEvalException($"{targetType.Name}.{entry.Name}: {ex.Message}", StarlarkErrorKind.HostError, ex);
        }
    }
}