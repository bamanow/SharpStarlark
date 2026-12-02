using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Lib;

/// <summary>
/// Starlark <c>struct</c> and <c>module</c> extensions (ported from go.starlark.net/starlarkstruct).
/// </summary>
public static class StructModule
{
    /// <summary>
    /// Default constructor for unbranded structs (<c>"struct"</c>).
    /// </summary>
    public static readonly StarlarkString DefaultConstructor = StarlarkString.Of("struct");

    /// <summary>
    /// Built-in function <c>struct(**kwargs)</c>.
    /// </summary>
    public static IStarlarkValue Make(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (args.Len > 0)
            throw new StarlarkEvalException("struct: unexpected positional arguments");

        thread.Step(StarlarkThread.BulkStepCost(kwargs.Count));
        thread.ChargeAlloc(AllocCost.StructBytes(kwargs.Count), "struct");
        return StarlarkStruct.FromKeywords(DefaultConstructor, kwargs);
    }

    /// <summary>
    /// Built-in function <c>module(name, **kwargs)</c>.
    /// </summary>
    public static IStarlarkValue MakeModule(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var name = new ArgBox<string>();
        Unpack.PositionalArgs(b.Name, args, [], 1, name);

        thread.Step(StarlarkThread.BulkStepCost(kwargs.Count));

        var bytes = AllocCost.SaturatingAdd(
            AllocCost.HashTableBaseBytes,
            AllocCost.SaturatingMul(kwargs.Count, AllocCost.HashEntryBytes));
        thread.ChargeAlloc(bytes, "module");

        var members = new Dictionary<string, IStarlarkValue>(kwargs.Count, StringComparer.Ordinal);
        foreach (var (k, v) in kwargs)
        {
            if (!members.TryAdd(k, v))
                throw new StarlarkEvalException($"module: duplicate keyword: {k}");
        }
        return new StarlarkEvalModule(name.Value, members);
    }
}

/// <summary>
/// Immutable Starlark <c>struct</c> value mapping sorted field names to values
/// (ported from go.starlark.net/starlarkstruct/struct.go).
/// </summary>
public sealed class StarlarkStruct
    : IStarlarkValue, IHasAttrs, IHasBinaryWithThread, IComparableValueWithThread, IWriteValue, IFreezableContainer, IHasHashDepth
{
    private readonly ImmutableArray<(string Name, IStarlarkValue Value)> _entries;
    private int _frozen;

    private StarlarkStruct(
        IStarlarkValue constructor,
        ImmutableArray<(string Name, IStarlarkValue Value)> sortedEntries)
    {
        Constructor = constructor ?? throw new ArgumentNullException(nameof(constructor));
        _entries = sortedEntries;
    }

    public IStarlarkValue Constructor { get; }
    public int Len => _entries.Length;
    public string TypeName => "struct";
    public bool Truth => true;

    public static StarlarkStruct FromKeywords(
        IStarlarkValue constructor, IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (constructor is null)
            throw new ArgumentNullException(nameof(constructor));

        var count = kwargs.Count;
        if (count == 0)
            return new StarlarkStruct(constructor, []);

        var arr = new (string Name, IStarlarkValue Value)[count];
        for (var i = 0; i < count; i++)
            arr[i] = kwargs[i];

        if (count > 1)
        {
            Array.Sort(arr, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            for (var i = 1; i < count; i++)
            {
                if (string.Equals(arr[i].Name, arr[i - 1].Name, StringComparison.Ordinal))
                    ThrowFirstDuplicateKeyword(kwargs);
            }
        }

        return new StarlarkStruct(constructor, ImmutableCollectionsMarshal.AsImmutableArray(arr));
    }

    private static void ThrowFirstDuplicateKeyword(IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        var seen = new HashSet<string>(kwargs.Count, StringComparer.Ordinal);
        for (var i = 0; i < kwargs.Count; i++)
        {
            if (!seen.Add(kwargs[i].Key))
                throw new StarlarkEvalException($"duplicate keyword: {kwargs[i].Key}");
        }
    }

    public static StarlarkStruct FromDictionary(
        IStarlarkValue constructor, IReadOnlyDictionary<string, IStarlarkValue> entries)
    {
        if (constructor is null)
            throw new ArgumentNullException(nameof(constructor));

        if (entries.Count == 0)
            return new StarlarkStruct(constructor, []);

        var arr = new (string Name, IStarlarkValue Value)[entries.Count];
        var idx = 0;
        foreach (var (k, v) in entries)
            arr[idx++] = (k, v);

        Array.Sort(arr, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return new StarlarkStruct(constructor, ImmutableCollectionsMarshal.AsImmutableArray(arr));
    }

    public void ToDictionary(IDictionary<string, IStarlarkValue> dest)
    {
        foreach (var (name, value) in _entries)
            dest[name] = value;
    }

    public (string Name, IStarlarkValue Value) AttrAt(int index) => _entries[index];

    public ImmutableArray<(string Name, IStarlarkValue Value)> Entries => _entries;

    public override string ToString() => StarlarkValueOps.ToString(this);

    void IWriteValue.WriteValue(
        StringBuilder outBuf, List<IStarlarkValue>? path, StarlarkThread? thread, int remainingDepth)
    {
        if (remainingDepth < 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new StarlarkEvalException("formatting exceeded maximum nesting depth", StarlarkErrorKind.TraversalLimitExceeded);

        if (Constructor is StarlarkString cs)
            StarlarkValueOps.AppendChecked(outBuf, cs.Value, thread);
        else
            StarlarkValueOps.WriteValue(outBuf, Constructor, path, thread, remainingDepth - 1);

        StarlarkValueOps.AppendChecked(outBuf, '(', thread);
        if (StarlarkValueOps.PathContains(path, this))
        {
            StarlarkValueOps.AppendChecked(outBuf, "...", thread);
        }
        else
        {
            path ??= [];
            path.Add(this);
            try
            {
                for (var i = 0; i < _entries.Length; i++)
                {
                    if (i > 0)
                        StarlarkValueOps.AppendChecked(outBuf, ", ", thread);
                    StarlarkValueOps.AppendChecked(outBuf, _entries[i].Name, thread);
                    StarlarkValueOps.AppendChecked(outBuf, " = ", thread);
                    StarlarkValueOps.WriteValue(outBuf, _entries[i].Value, path, thread, remainingDepth - 1);
                }
            }
            finally
            {
                path.RemoveAt(path.Count - 1);
            }
        }
        StarlarkValueOps.AppendChecked(outBuf, ')', thread);
    }

    public uint Hash() => HashDepth(StarlarkThread.DefaultMaxTraversalDepth, thread: null);

    uint IHasHashDepth.HashDepth(int remainingDepth, StarlarkThread? thread) =>
        HashDepth(remainingDepth, thread);

    internal uint HashDepth(int remainingDepth, StarlarkThread? thread)
    {
        if (remainingDepth < 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new StarlarkEvalException("hashing exceeded maximum nesting depth", StarlarkErrorKind.TraversalLimitExceeded);

        thread?.Step();

        uint x = 8731u;
        uint m = 9839u;
        foreach (var (name, value) in _entries)
        {
            if (thread is not null && name.Length >= 64)
                thread.Step((ulong)(name.Length / 64));
            var nameHash = StarlarkHashTable.HashString(name);
            x ^= 3u * nameHash;
            var y = StarlarkValueOps.HashDepth(value, remainingDepth - 1, thread);
            x ^= y * m;
            m += 7349u;
        }
        return x;
    }

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);
    bool IFreezableContainer.IsFrozen => Volatile.Read(ref _frozen) != 0;
    int IFreezableContainer.ChildCount => 1 + _entries.Length;

    bool IFreezableContainer.TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    void IFreezableContainer.RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist)
    {
        worklist.Push(Constructor);
        for (var i = 0; i < _entries.Length; i++)
            worklist.Push(_entries[i].Value);
    }

    public IStarlarkValue? Binary(Token op, IStarlarkValue y, Side side) =>
        Binary(thread: null, op, y, side);

    IStarlarkValue? IHasBinaryWithThread.Binary(StarlarkThread? thread, Token op, IStarlarkValue y, Side side) =>
        Binary(thread, op, y, side);

    private IStarlarkValue? Binary(StarlarkThread? thread, Token op, IStarlarkValue y, Side side)
    {
        if (op == Token.PLUS && y is StarlarkStruct other)
        {
            var left = side == Side.Right ? other : this;
            var right = side == Side.Right ? this : other;

            bool eq;
            try
            {
                eq = StarlarkValueOps.Equal(left.Constructor, right.Constructor, thread);
            }
            catch (StarlarkEvalException ex)
            {
                throw new StarlarkEvalException(
                    $"in {left.Constructor} + {right.Constructor}: error comparing constructors: {ex.Message}", ex);
            }

            if (!eq)
            {
                throw new StarlarkEvalException(
                    $"cannot add structs of different constructors: {left.Constructor} + {right.Constructor}");
            }

            var minFields = Math.Max(left.Len, right.Len);
            StarlarkEval.CheckAllocLimit(thread, AllocCost.StructBytes(minFields), "struct concatenation");
            StarlarkEval.ChargeAllocLimit(thread, AllocCost.StructBaseBytes, "struct concatenation");

            var maxCap = thread is not null
                ? (int)Math.Min(4096, Math.Max(0, (thread.MaxAllocBytes - thread.AllocatedBytes) / AllocCost.StructFieldBytes))
                : 4096;
            var initialCap = (int)Math.Min((long)left.Len + right.Len, maxCap);

            var merged = new Dictionary<string, IStarlarkValue>(initialCap, StringComparer.Ordinal);
            foreach (var (k, v) in left._entries)
            {
                thread?.Step();
                StarlarkEval.ChargeAllocLimit(thread, AllocCost.StructFieldBytes, "struct concatenation");
                merged[k] = v;
            }
            foreach (var (k, v) in right._entries)
            {
                thread?.Step();
                if (!merged.ContainsKey(k))
                    StarlarkEval.ChargeAllocLimit(thread, AllocCost.StructFieldBytes, "struct concatenation");
                merged[k] = v;
            }

            return FromDictionary(left.Constructor, merged);
        }

        return null;
    }

    public IStarlarkValue? Attr(string name)
    {
        int i = 0, j = _entries.Length;
        while (i < j)
        {
            var h = (int)((uint)(i + j) >> 1);
            var cmp = string.CompareOrdinal(_entries[h].Name, name);
            if (cmp < 0)
                i = h + 1;
            else
                j = h;
        }

        if (i < _entries.Length && _entries[i].Name == name)
            return _entries[i].Value;

        var ctorPrefix = Constructor is StarlarkString cs && cs.Value == "struct"
            ? ""
            : $"{Constructor} ";
        throw new NoSuchAttrException($"{ctorPrefix}struct has no .{name} attribute");
    }

    public IReadOnlyList<string> AttrNames()
    {
        if (_entries.Length == 0)
            return ReadOnlyCollection<string>.Empty;

        var names = new string[_entries.Length];
        for (var i = 0; i < _entries.Length; i++)
            names[i] = _entries[i].Name;
        return Array.AsReadOnly(names);
    }

    public bool CompareSameType(Token op, IStarlarkValue other, int depth) =>
        CompareSameType(op, other, depth, thread: null);

    bool IComparableValueWithThread.CompareSameType(
        Token op, IStarlarkValue other, int depth, StarlarkThread? thread) =>
        CompareSameType(op, other, depth, thread);

    private bool CompareSameType(Token op, IStarlarkValue other, int depth, StarlarkThread? thread)
    {
        var y = (StarlarkStruct)other;
        return op switch
        {
            Token.EQL => StructsEqual(this, y, depth, thread),
            Token.NEQ => !StructsEqual(this, y, depth, thread),
            _ => throw new StarlarkEvalException($"{TypeName} {op.ToTokenString()} {y.TypeName} not implemented"),
        };
    }

    private static bool StructsEqual(StarlarkStruct x, StarlarkStruct y, int depth, StarlarkThread? thread)
    {
        if (x.Len != y.Len)
            return false;

        bool ctorEq;
        try
        {
            ctorEq = StarlarkValueOps.EqualDepth(x.Constructor, y.Constructor, depth - 1, thread);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException(
                $"error comparing struct constructors {x.Constructor} and {y.Constructor}: {ex.Message}", ex);
        }

        if (!ctorEq)
            return false;

        for (var i = 0; i < x._entries.Length; i++)
        {
            thread?.Step();
            if (x._entries[i].Name != y._entries[i].Name)
                return false;
            if (!StarlarkValueOps.EqualDepth(x._entries[i].Value, y._entries[i].Value, depth - 1, thread))
                return false;
        }

        return true;
    }
}

/// <summary>
/// Named Starlark <c>module</c> container (ported from go.starlark.net/starlarkstruct/module.go).
/// </summary>
internal sealed class StarlarkEvalModule : IStarlarkValue, IHasAttrs, IFreezableContainer
{
    private readonly IReadOnlyList<string> _sortedNames;
    private int _frozen;

    public StarlarkEvalModule(string name, IReadOnlyDictionary<string, IStarlarkValue> members)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(members);
        Name = name;
        Members = members.ToFrozenDictionary(StringComparer.Ordinal);
        var names = new string[Members.Count];
        var i = 0;
        foreach (var key in Members.Keys)
            names[i++] = key;
        Array.Sort(names, StringComparer.Ordinal);
        _sortedNames = Array.AsReadOnly(names);
    }

    public string Name { get; }
    public FrozenDictionary<string, IStarlarkValue> Members { get; }
    public string TypeName => "module";
    public bool Truth => true;
    public override string ToString() => $"<module {QuoteUtil.Quote(Name)}>";
    public uint Hash() => throw new StarlarkEvalException($"unhashable: {TypeName}");

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);
    bool IFreezableContainer.IsFrozen => Volatile.Read(ref _frozen) != 0;
    int IFreezableContainer.ChildCount => Members.Count;

    bool IFreezableContainer.TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    void IFreezableContainer.RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist)
    {
        foreach (var v in Members.Values)
            worklist.Push(v);
    }

    public IStarlarkValue? Attr(string name) =>
        Members.TryGetValue(name, out var val) ? val : null;

    public IReadOnlyList<string> AttrNames() => _sortedNames;
}