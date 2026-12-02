using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;

namespace SharpStarlark.Hosting;

/// <summary>
/// Reflection-free, trim- and NativeAOT-compatible factory methods for constructing
/// <see cref="IStarlarkValue"/> scalars and frozen Starlark containers without invoking
/// <see cref="StarlarkMarshal"/>.
/// </summary>
public static class StarlarkValues
{
    private const long MaxDurationTicks = long.MaxValue / 100L;
    private const long MinDurationTicks = long.MinValue / 100L;

    /// <summary>The singleton Starlark <c>None</c> value.</summary>
    public static StarlarkNone None => StarlarkNone.Instance;

    /// <summary>The singleton Starlark <c>True</c> value.</summary>
    public static StarlarkBool True => StarlarkBool.True;

    /// <summary>The singleton Starlark <c>False</c> value.</summary>
    public static StarlarkBool False => StarlarkBool.False;

    /// <summary>Converts a <see cref="bool"/> to a <see cref="StarlarkBool"/>.</summary>
    public static StarlarkBool From(bool value) => StarlarkBool.Of(value);

    /// <summary>Converts a 32-bit signed integer to a <see cref="StarlarkInt"/>.</summary>
    public static StarlarkInt From(int value) => StarlarkInt.Of(value);

    /// <summary>Converts a 64-bit signed integer to a <see cref="StarlarkInt"/>.</summary>
    public static StarlarkInt From(long value) => StarlarkInt.Of(value);

    /// <summary>Converts a 32-bit unsigned integer to a <see cref="StarlarkInt"/>.</summary>
    public static StarlarkInt From(uint value) => StarlarkInt.Of(value);

    /// <summary>Converts a 64-bit unsigned integer to a <see cref="StarlarkInt"/>.</summary>
    public static StarlarkInt From(ulong value) => StarlarkInt.Of(value);

    /// <summary>Converts a <see cref="BigInteger"/> to a <see cref="StarlarkInt"/>.</summary>
    public static StarlarkInt From(BigInteger value) => StarlarkInt.Of(value);

    /// <summary>Converts a <see cref="double"/> to a <see cref="StarlarkFloat"/>.</summary>
    public static StarlarkFloat From(double value) => StarlarkFloat.Of(value);

    /// <summary>Converts a <see cref="float"/> to a <see cref="StarlarkFloat"/>.</summary>
    public static StarlarkFloat From(float value) => StarlarkFloat.Of(value);

    /// <summary>
    /// Converts a <see cref="decimal"/> into an exact invariant base-10 <see cref="StarlarkString"/>
    /// (<see cref="StarlarkDecimalMode.String"/>, default) or IEEE-754 <see cref="StarlarkFloat"/>.
    /// </summary>
    public static IStarlarkValue From(decimal value, StarlarkDecimalMode decimalMode = StarlarkDecimalMode.String)
    {
        if (!Enum.IsDefined(decimalMode))
            throw new ArgumentOutOfRangeException(nameof(decimalMode));

        return decimalMode == StarlarkDecimalMode.String
            ? StarlarkString.Of(value.ToString(CultureInfo.InvariantCulture))
            : StarlarkFloat.Of((double)value);
    }

    /// <summary>Converts a nullable <see cref="string"/> into a <see cref="StarlarkString"/> or <c>None</c>.</summary>
    public static IStarlarkValue From(string? value) =>
        value is null ? StarlarkNone.Instance : StarlarkString.Of(value);

    /// <summary>Converts a non-null <see cref="string"/> into a <see cref="StarlarkString"/>.</summary>
    public static StarlarkString String(string value) => StarlarkString.Of(value);

    /// <summary>Copies a byte span into an immutable <see cref="StarlarkBytes"/> value.</summary>
    public static StarlarkBytes Bytes(ReadOnlySpan<byte> value) => StarlarkBytes.Of(value);

    /// <summary>Copies a nullable byte array into an immutable <see cref="StarlarkBytes"/> value or <c>None</c>.</summary>
    public static IStarlarkValue FromBytes(byte[]? value) =>
        value is null ? StarlarkNone.Instance : StarlarkBytes.Of(value);

    /// <summary>Converts a <see cref="DateTimeOffset"/> into an immutable <c>time.time</c> value.</summary>
    public static TimeModule.StarlarkTime From(DateTimeOffset value, TimeZoneInfo? zone = null) =>
        TimeModule.StarlarkTime.FromDateTimeOffset(value, zone ?? TimeZoneInfo.Utc);

    /// <summary>Converts a <see cref="TimeSpan"/> into an immutable <c>time.duration</c> value.</summary>
    public static TimeModule.StarlarkDuration From(TimeSpan value)
    {
        if (value.Ticks is > MaxDurationTicks or < MinDurationTicks)
            throw new StarlarkEvalException($"TimeSpan value {value} out of range for time.duration");
        return new TimeModule.StarlarkDuration(value.Ticks * 100L);
    }

    /// <summary>Creates a frozen <see cref="StarlarkTuple"/> from the supplied items.</summary>
    public static StarlarkTuple Tuple(params ReadOnlySpan<IStarlarkValue> items)
    {
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i] is null)
                throw new ArgumentException($"Tuple element at index {i} cannot be null; use StarlarkValues.None.", nameof(items));
        }
        var tuple = StarlarkTuple.Of(items);
        tuple.Freeze();
        return tuple;
    }

    /// <summary>Creates a <see cref="StarlarkList"/> from <see cref="IStarlarkValue"/> items (frozen by default).</summary>
    public static StarlarkList List(ReadOnlySpan<IStarlarkValue> items, bool freeze = true)
    {
        var elems = new List<IStarlarkValue>(items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            var v = items[i] ?? throw new ArgumentException($"List element at index {i} cannot be null; use StarlarkValues.None.", nameof(items));
            elems.Add(v);
        }
        var list = StarlarkList.FromOwned(elems);
        if (freeze)
            list.Freeze();
        return list;
    }

    /// <summary>Creates a <see cref="StarlarkList"/> from an enumerable of <see cref="IStarlarkValue"/> items (frozen by default).</summary>
    public static StarlarkList List(IEnumerable<IStarlarkValue> items, bool freeze = true)
    {
        ArgumentNullException.ThrowIfNull(items);
        var elems = new List<IStarlarkValue>();
        var idx = 0;
        foreach (var item in items)
        {
            if (item is null)
                throw new ArgumentException($"List element at index {idx} cannot be null; use StarlarkValues.None.", nameof(items));
            elems.Add(item);
            idx++;
        }
        var list = StarlarkList.FromOwned(elems);
        if (freeze)
            list.Freeze();
        return list;
    }

    /// <summary>Creates a <see cref="StarlarkList"/> of strings (or <c>None</c> for null items; frozen by default).</summary>
    public static StarlarkList List(ReadOnlySpan<string?> items, bool freeze = true)
    {
        var elems = new List<IStarlarkValue>(items.Length);
        for (var i = 0; i < items.Length; i++)
            elems.Add(From(items[i]));
        var list = StarlarkList.FromOwned(elems);
        if (freeze)
            list.Freeze();
        return list;
    }

    /// <summary>Creates a <see cref="StarlarkList"/> of strings (or <c>None</c> for null items; frozen by default).</summary>
    public static StarlarkList List(IEnumerable<string?> items, bool freeze = true)
    {
        ArgumentNullException.ThrowIfNull(items);
        var elems = new List<IStarlarkValue>();
        foreach (var item in items)
            elems.Add(From(item));
        var list = StarlarkList.FromOwned(elems);
        if (freeze)
            list.Freeze();
        return list;
    }

    /// <summary>Creates a <see cref="StarlarkList"/> of 32-bit integers (frozen by default).</summary>
    public static StarlarkList List(ReadOnlySpan<int> items, bool freeze = true)
    {
        var elems = new List<IStarlarkValue>(items.Length);
        for (var i = 0; i < items.Length; i++)
            elems.Add(StarlarkInt.Of(items[i]));
        var list = StarlarkList.FromOwned(elems);
        if (freeze)
            list.Freeze();
        return list;
    }

    /// <summary>Creates a <see cref="StarlarkList"/> of 64-bit integers (frozen by default).</summary>
    public static StarlarkList List(ReadOnlySpan<long> items, bool freeze = true)
    {
        var elems = new List<IStarlarkValue>(items.Length);
        for (var i = 0; i < items.Length; i++)
            elems.Add(StarlarkInt.Of(items[i]));
        var list = StarlarkList.FromOwned(elems);
        if (freeze)
            list.Freeze();
        return list;
    }

    /// <summary>Creates a <see cref="StarlarkList"/> of floating-point numbers (frozen by default).</summary>
    public static StarlarkList List(ReadOnlySpan<double> items, bool freeze = true)
    {
        var elems = new List<IStarlarkValue>(items.Length);
        for (var i = 0; i < items.Length; i++)
            elems.Add(StarlarkFloat.Of(items[i]));
        var list = StarlarkList.FromOwned(elems);
        if (freeze)
            list.Freeze();
        return list;
    }

    /// <summary>Creates a string-keyed <see cref="StarlarkDict"/> from key/value pairs (frozen by default).</summary>
    public static StarlarkDict Dict(ReadOnlySpan<(string Key, IStarlarkValue Value)> entries, bool freeze = true)
    {
        var dict = new StarlarkDict(entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            var (k, v) = entries[i];
            ArgumentNullException.ThrowIfNull(k, nameof(entries));
            if (v is null)
                throw new ArgumentException($"Dictionary value for key '{k}' cannot be null; use StarlarkValues.None.", nameof(entries));
            dict.SetKey(StarlarkString.Of(k), v);
        }
        if (freeze)
            dict.Freeze();
        return dict;
    }

    /// <summary>Creates a string-keyed <see cref="StarlarkDict"/> from a dictionary/enumerable (frozen by default).</summary>
    public static StarlarkDict Dict(IEnumerable<KeyValuePair<string, IStarlarkValue>> entries, bool freeze = true)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var cap = entries is ICollection<KeyValuePair<string, IStarlarkValue>> col ? col.Count : 0;
        var dict = new StarlarkDict(cap);
        foreach (var (k, v) in entries)
        {
            ArgumentNullException.ThrowIfNull(k, nameof(entries));
            if (v is null)
                throw new ArgumentException($"Dictionary value for key '{k}' cannot be null; use StarlarkValues.None.", nameof(entries));
            dict.SetKey(StarlarkString.Of(k), v);
        }
        if (freeze)
            dict.Freeze();
        return dict;
    }

    /// <summary>Creates a string-keyed <see cref="StarlarkDict"/> of string values (frozen by default).</summary>
    public static StarlarkDict Dict(IEnumerable<KeyValuePair<string, string?>> entries, bool freeze = true)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var cap = entries is ICollection<KeyValuePair<string, string?>> col ? col.Count : 0;
        var dict = new StarlarkDict(cap);
        foreach (var (k, v) in entries)
        {
            ArgumentNullException.ThrowIfNull(k, nameof(entries));
            dict.SetKey(StarlarkString.Of(k), From(v));
        }
        if (freeze)
            dict.Freeze();
        return dict;
    }

    /// <summary>Creates a string-keyed <see cref="StarlarkDict"/> of 64-bit integer values (frozen by default).</summary>
    public static StarlarkDict Dict(IEnumerable<KeyValuePair<string, long>> entries, bool freeze = true)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var cap = entries is ICollection<KeyValuePair<string, long>> col ? col.Count : 0;
        var dict = new StarlarkDict(cap);
        foreach (var (k, v) in entries)
        {
            ArgumentNullException.ThrowIfNull(k, nameof(entries));
            dict.SetKey(StarlarkString.Of(k), StarlarkInt.Of(v));
        }
        if (freeze)
            dict.Freeze();
        return dict;
    }

    /// <summary>Creates an immutable <see cref="StarlarkStruct"/> from named fields (frozen by default).</summary>
    public static StarlarkStruct Struct(
        ReadOnlySpan<(string Name, IStarlarkValue Value)> fields,
        string constructorName = "struct",
        bool freeze = true)
    {
        ArgumentNullException.ThrowIfNull(constructorName);
        var map = new Dictionary<string, IStarlarkValue>(fields.Length, StringComparer.Ordinal);
        for (var i = 0; i < fields.Length; i++)
        {
            var (name, val) = fields[i];
            ArgumentNullException.ThrowIfNull(name, nameof(fields));
            if (val is null)
                throw new ArgumentException($"Struct field '{name}' cannot be null; use StarlarkValues.None.", nameof(fields));
            if (!map.TryAdd(name, val))
                throw new ArgumentException($"Duplicate struct field '{name}'.", nameof(fields));
        }

        var ctor = constructorName == "struct"
            ? StructModule.DefaultConstructor
            : StarlarkString.Of(constructorName);
        var st = StarlarkStruct.FromDictionary(ctor, map);
        if (freeze)
            st.Freeze();
        return st;
    }

    /// <summary>Creates an immutable <see cref="StarlarkStruct"/> from a field dictionary (frozen by default).</summary>
    public static StarlarkStruct Struct(
        IReadOnlyDictionary<string, IStarlarkValue> fields,
        string constructorName = "struct",
        bool freeze = true)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(constructorName);

        foreach (var (name, val) in fields)
        {
            ArgumentNullException.ThrowIfNull(name, nameof(fields));
            if (val is null)
                throw new ArgumentException($"Struct field '{name}' cannot be null; use StarlarkValues.None.", nameof(fields));
        }

        var ctor = constructorName == "struct"
            ? StructModule.DefaultConstructor
            : StarlarkString.Of(constructorName);
        var st = StarlarkStruct.FromDictionary(ctor, fields);
        if (freeze)
            st.Freeze();
        return st;
    }
}

/// <summary>
/// Reusable, reflection-free, slot-indexed per-row global binder for a compiled <see cref="StarlarkProgram"/>.
/// <para>
/// Avoids per-row <see cref="Dictionary{TKey, TValue}"/> allocation, key hashing, and value construction
/// for unreferenced columns (<c>slot == -1</c>). Not thread-safe; use one <see cref="StarlarkRowBuffer"/>
/// per worker thread in parallel batch loops and call <see cref="Reset"/> between rows.
/// </para>
/// </summary>
public sealed class StarlarkRowBuffer
{
    private readonly IStarlarkValue?[] _baseSlots;
    private readonly IStarlarkValue?[] _slots;
    private readonly bool[]? _overrideFlags;
    private ulong _overrideMask;
    private bool _hasOverrides;

    internal StarlarkRowBuffer(StarlarkProgram program, IStarlarkValue?[] baseSlots)
    {
        Program = program;
        _baseSlots = baseSlots;
        if (baseSlots.Length == 0)
        {
            _slots = [];
        }
        else
        {
            _slots = new IStarlarkValue?[baseSlots.Length];
            baseSlots.AsSpan().CopyTo(_slots);
        }

        if (baseSlots.Length > 64)
            _overrideFlags = new bool[baseSlots.Length];
    }

    /// <summary>The compiled <see cref="StarlarkProgram"/> this buffer binds into.</summary>
    public StarlarkProgram Program { get; }

    /// <summary>Number of predeclared variable slots referenced by <see cref="Program"/>.</summary>
    public int SlotCount => _slots.Length;

    internal bool HasOverrides => _hasOverrides;
    internal ulong OverrideMask => _overrideMask;
    internal ReadOnlySpan<IStarlarkValue?> SlotsSpan => _slots;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsSlotOverridden(int slot) =>
        slot < 64 ? (_overrideMask & (1UL << slot)) != 0 : _overrideFlags![slot];

    /// <summary>
    /// Resolves the zero-based slot index for <paramref name="name"/>, or <c>-1</c> if <paramref name="name"/>
    /// is not referenced by the compiled script or expression.
    /// </summary>
    public int GetSlot(string name) => Program.GetGlobalSlot(name);

    /// <summary>Restores all slots to <see cref="Program"/>'s base predeclared values for the next row.</summary>
    public void Reset()
    {
        if (!_hasOverrides)
            return;

        _baseSlots.AsSpan().CopyTo(_slots);
        _overrideMask = 0;
        _overrideFlags?.AsSpan().Clear();
        _hasOverrides = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ValidateSlot(int slot)
    {
        if (slot == -1)
            return false;
        if ((uint)slot >= (uint)_slots.Length)
            throw new ArgumentOutOfRangeException(nameof(slot));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AssignSlot(int slot, IStarlarkValue value)
    {
        _slots[slot] = value;
        if (slot < 64)
            _overrideMask |= 1UL << slot;
        else
            _overrideFlags![slot] = true;
        _hasOverrides = true;
    }

    /// <summary>Binds a raw <see cref="IStarlarkValue"/> into <paramref name="slot"/> (no-op when <paramref name="slot"/> is <c>-1</c>).</summary>
    public StarlarkRowBuffer Set(int slot, IStarlarkValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (ValidateSlot(slot))
            AssignSlot(slot, value);
        return this;
    }

    /// <summary>Binds <c>None</c> into <paramref name="slot"/> (no-op when <paramref name="slot"/> is <c>-1</c>).</summary>
    public StarlarkRowBuffer SetNone(int slot)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkNone.Instance);
        return this;
    }

    /// <summary>Binds a <see cref="bool"/> into <paramref name="slot"/> (no-op when <paramref name="slot"/> is <c>-1</c>).</summary>
    public StarlarkRowBuffer Set(int slot, bool value)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkBool.Of(value));
        return this;
    }

    /// <summary>Binds a 32-bit integer into <paramref name="slot"/> (no-op when <paramref name="slot"/> is <c>-1</c>).</summary>
    public StarlarkRowBuffer Set(int slot, int value)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkInt.Of(value));
        return this;
    }

    /// <summary>Binds a 64-bit integer into <paramref name="slot"/> (no-op when <paramref name="slot"/> is <c>-1</c>).</summary>
    public StarlarkRowBuffer Set(int slot, long value)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkInt.Of(value));
        return this;
    }

    /// <summary>Binds a <see cref="BigInteger"/> into <paramref name="slot"/> (no-op when <paramref name="slot"/> is <c>-1</c>).</summary>
    public StarlarkRowBuffer Set(int slot, BigInteger value)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkInt.Of(value));
        return this;
    }

    /// <summary>Binds a <see cref="double"/> into <paramref name="slot"/> (no-op when <paramref name="slot"/> is <c>-1</c>).</summary>
    public StarlarkRowBuffer Set(int slot, double value)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkFloat.Of(value));
        return this;
    }

    /// <summary>
    /// Binds a <see cref="decimal"/> into <paramref name="slot"/> using <see cref="StarlarkProgram.DecimalMode"/>
    /// (no-op with zero string allocation when <paramref name="slot"/> is <c>-1</c>).
    /// </summary>
    public StarlarkRowBuffer Set(int slot, decimal value)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkValues.From(value, Program.DecimalMode));
        return this;
    }

    /// <summary>
    /// Binds a nullable <see cref="string"/> into <paramref name="slot"/> (<c>None</c> if <c>null</c>;
    /// no-op with zero allocation when <paramref name="slot"/> is <c>-1</c>).
    /// </summary>
    public StarlarkRowBuffer Set(int slot, string? value)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkValues.From(value));
        return this;
    }

    /// <summary>Binds a byte span into <paramref name="slot"/> (no-op when <paramref name="slot"/> is <c>-1</c>).</summary>
    public StarlarkRowBuffer SetBytes(int slot, ReadOnlySpan<byte> value)
    {
        if (ValidateSlot(slot))
            AssignSlot(slot, StarlarkBytes.Of(value));
        return this;
    }

    /// <summary>Binds a raw <see cref="IStarlarkValue"/> by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer Set(string name, IStarlarkValue value) => Set(GetSlot(name), value);

    /// <summary>Binds <c>None</c> by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer SetNone(string name) => SetNone(GetSlot(name));

    /// <summary>Binds a <see cref="bool"/> by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer Set(string name, bool value) => Set(GetSlot(name), value);

    /// <summary>Binds a 32-bit integer by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer Set(string name, int value) => Set(GetSlot(name), value);

    /// <summary>Binds a 64-bit integer by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer Set(string name, long value) => Set(GetSlot(name), value);

    /// <summary>Binds a <see cref="BigInteger"/> by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer Set(string name, BigInteger value) => Set(GetSlot(name), value);

    /// <summary>Binds a <see cref="double"/> by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer Set(string name, double value) => Set(GetSlot(name), value);

    /// <summary>Binds a <see cref="decimal"/> by variable name using <see cref="StarlarkProgram.DecimalMode"/> (no-op if unreferenced).</summary>
    public StarlarkRowBuffer Set(string name, decimal value) => Set(GetSlot(name), value);

    /// <summary>Binds a nullable <see cref="string"/> by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer Set(string name, string? value) => Set(GetSlot(name), value);

    /// <summary>Binds a byte span by variable name (no-op if unreferenced).</summary>
    public StarlarkRowBuffer SetBytes(string name, ReadOnlySpan<byte> value) => SetBytes(GetSlot(name), value);
}