using SharpStarlark.Internal;
using SharpStarlark.Syntax;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace SharpStarlark.Runtime;

/// <summary>
/// Standard Starlark built-in functions, constants, and type methods
/// (ported from starlark/library.go).
/// </summary>
public static class StarlarkLibrary
{
    private const int MaxInitialListCapacity = 4096;

    private static readonly string[] SepParamNames = ["sep"];
    private static readonly string[] KeyParamNames = ["key"];
    private static readonly string[] IntParamNames = ["x", "base"];
    private static readonly string[] SortedParamNames = ["iterable", "key", "reverse"];

    internal static FrozenDictionary<string, StarlarkBuiltinFunc> BytesMethods { get; }
    internal static FrozenDictionary<string, StarlarkBuiltinFunc> DictMethods { get; }
    internal static FrozenDictionary<string, StarlarkBuiltinFunc> ListMethods { get; }
    internal static FrozenDictionary<string, StarlarkBuiltinFunc> StringMethods { get; }
    internal static FrozenDictionary<string, StarlarkBuiltinFunc> SetMethods { get; }

    internal static FrozenDictionary<string, StarlarkBuiltinSpanFunc> BytesSpanMethods { get; }
    internal static FrozenDictionary<string, StarlarkBuiltinSpanFunc> DictSpanMethods { get; }
    internal static FrozenDictionary<string, StarlarkBuiltinSpanFunc> ListSpanMethods { get; }
    internal static FrozenDictionary<string, StarlarkBuiltinSpanFunc> StringSpanMethods { get; }
    internal static FrozenDictionary<string, StarlarkBuiltinSpanFunc> SetSpanMethods { get; }
    internal static FrozenDictionary<string, LightweightBuiltinCallable> BuiltinMethodFrames { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryResolveReceiverSpanMethod(
        IStarlarkValue target,
        string name,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out StarlarkBuiltinSpanFunc? spanFn,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LightweightBuiltinCallable? frameCallable)
    {
        FrozenDictionary<string, StarlarkBuiltinSpanFunc>? table = target switch
        {
            StarlarkString => StringSpanMethods,
            StarlarkList => ListSpanMethods,
            StarlarkDict => DictSpanMethods,
            StarlarkSet => SetSpanMethods,
            StarlarkBytes => BytesSpanMethods,
            _ => null,
        };

        if (table is not null && table.TryGetValue(name, out spanFn))
        {
            frameCallable = BuiltinMethodFrames[name];
            return true;
        }

        spanFn = null;
        frameCallable = null;
        return false;
    }

    internal static FrozenDictionary<string, IStarlarkValue> Universe { get; }
    internal static IStarlarkValue[] UniverseValues { get; }
    internal static FrozenDictionary<string, int> UniverseIndices { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetUniverseIndex(string name, out int index) =>
        UniverseIndices.TryGetValue(name, out index);

    static StarlarkLibrary()
    {
        var universe = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
        {
            ["None"] = StarlarkNone.Instance,
            ["True"] = StarlarkBool.True,
            ["False"] = StarlarkBool.False,
            ["abs"] = Builtin("abs", Abs, AbsSpan),
            ["any"] = Builtin("any", Any, AnySpan),
            ["all"] = Builtin("all", All, AllSpan),
            ["bool"] = Builtin("bool", BoolFn, BoolFnSpan),
            ["bytes"] = Builtin("bytes", BytesFn),
            ["chr"] = Builtin("chr", Chr, ChrSpan),
            ["dict"] = Builtin("dict", DictFn),
            ["dir"] = Builtin("dir", Dir, DirSpan),
            ["enumerate"] = Builtin("enumerate", Enumerate, EnumerateSpan),
            ["fail"] = Builtin("fail", Fail),
            ["float"] = Builtin("float", FloatFn, FloatFnSpan),
            ["getattr"] = Builtin("getattr", GetAttrFn, GetAttrFnSpan),
            ["hasattr"] = Builtin("hasattr", HasAttrFn, HasAttrFnSpan),
            ["hash"] = Builtin("hash", HashFn, HashFnSpan),
            ["int"] = Builtin("int", IntFn),
            ["len"] = Builtin("len", LenFn, LenFnSpan),
            ["list"] = Builtin("list", ListFn, ListFnSpan),
            ["max"] = Builtin("max", MinMax),
            ["min"] = Builtin("min", MinMax),
            ["ord"] = Builtin("ord", Ord, OrdSpan),
            ["print"] = Builtin("print", Print),
            ["range"] = Builtin("range", Range, RangeSpan),
            ["repr"] = Builtin("repr", Repr, ReprSpan),
            ["reversed"] = Builtin("reversed", Reversed, ReversedSpan),
            ["set"] = Builtin("set", SetFn, SetFnSpan),
            ["sorted"] = Builtin("sorted", Sorted),
            ["str"] = Builtin("str", Str, StrSpan),
            ["tuple"] = Builtin("tuple", TupleFn, TupleFnSpan),
            ["type"] = Builtin("type", TypeFn, TypeFnSpan),
            ["zip"] = Builtin("zip", Zip),
        };

        foreach (var v in universe.Values)
            v.Freeze();

        Universe = universe.ToFrozenDictionary(StringComparer.Ordinal);

        var uniValues = new IStarlarkValue[universe.Count];
        var uniIndices = new Dictionary<string, int>(universe.Count, StringComparer.Ordinal);
        var uIdx = 0;
        foreach (var (k, v) in universe)
        {
            uniIndices[k] = uIdx;
            uniValues[uIdx] = v;
            uIdx++;
        }
        UniverseValues = uniValues;
        UniverseIndices = uniIndices.ToFrozenDictionary(StringComparer.Ordinal);

        BytesMethods = new Dictionary<string, StarlarkBuiltinFunc>(StringComparer.Ordinal)
        {
            ["elems"] = BytesElems,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        DictMethods = new Dictionary<string, StarlarkBuiltinFunc>(StringComparer.Ordinal)
        {
            ["clear"] = DictClear,
            ["get"] = DictGet,
            ["items"] = DictItems,
            ["keys"] = DictKeys,
            ["pop"] = DictPop,
            ["popitem"] = DictPopItem,
            ["setdefault"] = DictSetDefault,
            ["update"] = DictUpdate,
            ["values"] = DictValues,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        ListMethods = new Dictionary<string, StarlarkBuiltinFunc>(StringComparer.Ordinal)
        {
            ["append"] = ListAppend,
            ["clear"] = ListClear,
            ["extend"] = ListExtend,
            ["index"] = ListIndex,
            ["insert"] = ListInsert,
            ["pop"] = ListPop,
            ["remove"] = ListRemove,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        StringMethods = new Dictionary<string, StarlarkBuiltinFunc>(StringComparer.Ordinal)
        {
            ["capitalize"] = StringCapitalize,
            ["codepoint_ords"] = StringIterable,
            ["codepoints"] = StringIterable,
            ["count"] = StringCount,
            ["elem_ords"] = StringIterable,
            ["elems"] = StringIterable,
            ["endswith"] = StringStartsWith,
            ["find"] = StringFind,
            ["format"] = StringFormat,
            ["index"] = StringIndex,
            ["isalnum"] = StringIsAlnum,
            ["isalpha"] = StringIsAlpha,
            ["isdigit"] = StringIsDigit,
            ["islower"] = StringIsLower,
            ["isspace"] = StringIsSpace,
            ["istitle"] = StringIsTitle,
            ["isupper"] = StringIsUpper,
            ["join"] = StringJoin,
            ["lower"] = StringLower,
            ["lstrip"] = StringStrip,
            ["partition"] = StringPartition,
            ["removeprefix"] = StringRemoveFix,
            ["removesuffix"] = StringRemoveFix,
            ["replace"] = StringReplace,
            ["rfind"] = StringRFind,
            ["rindex"] = StringRIndex,
            ["rpartition"] = StringPartition,
            ["rsplit"] = StringSplit,
            ["rstrip"] = StringStrip,
            ["split"] = StringSplit,
            ["splitlines"] = StringSplitLines,
            ["startswith"] = StringStartsWith,
            ["strip"] = StringStrip,
            ["title"] = StringTitle,
            ["upper"] = StringUpper,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        SetMethods = new Dictionary<string, StarlarkBuiltinFunc>(StringComparer.Ordinal)
        {
            ["add"] = SetAdd,
            ["clear"] = SetClear,
            ["difference"] = SetDifference,
            ["discard"] = SetDiscard,
            ["intersection"] = SetIntersection,
            ["issubset"] = SetIsSubset,
            ["issuperset"] = SetIsSuperset,
            ["pop"] = SetPop,
            ["remove"] = SetRemove,
            ["symmetric_difference"] = SetSymmetricDifference,
            ["union"] = SetUnion,
            ["update"] = SetUpdate,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        BytesSpanMethods = new Dictionary<string, StarlarkBuiltinSpanFunc>(StringComparer.Ordinal)
        {
            ["elems"] = BytesElemsSpan,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        DictSpanMethods = new Dictionary<string, StarlarkBuiltinSpanFunc>(StringComparer.Ordinal)
        {
            ["clear"] = DictClearSpan,
            ["get"] = DictGetSpan,
            ["items"] = DictItemsSpan,
            ["keys"] = DictKeysSpan,
            ["pop"] = DictPopSpan,
            ["popitem"] = DictPopItemSpan,
            ["setdefault"] = DictSetDefaultSpan,
            ["values"] = DictValuesSpan,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        ListSpanMethods = new Dictionary<string, StarlarkBuiltinSpanFunc>(StringComparer.Ordinal)
        {
            ["append"] = ListAppendSpan,
            ["clear"] = ListClearSpan,
            ["extend"] = ListExtendSpan,
            ["index"] = ListIndexSpan,
            ["insert"] = ListInsertSpan,
            ["pop"] = ListPopSpan,
            ["remove"] = ListRemoveSpan,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        StringSpanMethods = new Dictionary<string, StarlarkBuiltinSpanFunc>(StringComparer.Ordinal)
        {
            ["capitalize"] = StringCapitalizeSpan,
            ["codepoint_ords"] = StringIterableSpan,
            ["codepoints"] = StringIterableSpan,
            ["count"] = StringCountSpan,
            ["elem_ords"] = StringIterableSpan,
            ["elems"] = StringIterableSpan,
            ["endswith"] = StringStartsWithSpan,
            ["find"] = StringFindSpan,
            ["index"] = StringIndexSpan,
            ["isalnum"] = StringIsAlnumSpan,
            ["isalpha"] = StringIsAlphaSpan,
            ["isdigit"] = StringIsDigitSpan,
            ["islower"] = StringIsLowerSpan,
            ["isspace"] = StringIsSpaceSpan,
            ["istitle"] = StringIsTitleSpan,
            ["isupper"] = StringIsUpperSpan,
            ["join"] = StringJoinSpan,
            ["lower"] = StringLowerSpan,
            ["lstrip"] = StringStripSpan,
            ["partition"] = StringPartitionSpan,
            ["removeprefix"] = StringRemoveFixSpan,
            ["removesuffix"] = StringRemoveFixSpan,
            ["replace"] = StringReplaceSpan,
            ["rfind"] = StringRFindSpan,
            ["rindex"] = StringRIndexSpan,
            ["rpartition"] = StringPartitionSpan,
            ["rsplit"] = StringSplitSpan,
            ["rstrip"] = StringStripSpan,
            ["split"] = StringSplitSpan,
            ["splitlines"] = StringSplitLinesSpan,
            ["startswith"] = StringStartsWithSpan,
            ["strip"] = StringStripSpan,
            ["title"] = StringTitleSpan,
            ["upper"] = StringUpperSpan,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        SetSpanMethods = new Dictionary<string, StarlarkBuiltinSpanFunc>(StringComparer.Ordinal)
        {
            ["add"] = SetAddSpan,
            ["clear"] = SetClearSpan,
            ["difference"] = SetDifferenceSpan,
            ["discard"] = SetDiscardSpan,
            ["intersection"] = SetIntersectionSpan,
            ["issubset"] = SetIsSubsetSpan,
            ["issuperset"] = SetIsSupersetSpan,
            ["pop"] = SetPopSpan,
            ["remove"] = SetRemoveSpan,
            ["symmetric_difference"] = SetSymmetricDifferenceSpan,
        }.ToFrozenDictionary(StringComparer.Ordinal);

        var methodFrames = new Dictionary<string, LightweightBuiltinCallable>(StringComparer.Ordinal);
        foreach (var table in new[] { BytesMethods, DictMethods, ListMethods, StringMethods, SetMethods })
        {
            foreach (var methodName in table.Keys)
            {
                if (!methodFrames.ContainsKey(methodName))
                    methodFrames[methodName] = new LightweightBuiltinCallable(methodName);
            }
        }
        BuiltinMethodFrames = methodFrames.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static StarlarkBuiltin Builtin(
        string name,
        StarlarkBuiltinFunc fn,
        StarlarkBuiltinSpanFunc? spanFn = null) =>
        new(name, fn, spanFn);

    private static StarlarkEvalException NameErr(StarlarkBuiltin b, string msg, Exception? inner = null) =>
        new($"{b.Name}: {msg}", inner);

    private static StarlarkEvalException NameErr(string fnName, string msg, Exception? inner = null) =>
        new($"{fnName}: {msg}", inner);

    private static int InitialCapacity(int knownLen) =>
        knownLen <= 0 ? 0 : Math.Min(knownLen, MaxInitialListCapacity);

    private static ReadOnlySpan<(string Key, IStarlarkValue Value)> KwargsAsSpan(
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (kwargs.Count == 0)
            return [];
        if (kwargs is (string, IStarlarkValue)[] arr)
            return arr;
        if (kwargs is List<(string, IStarlarkValue)> list)
            return CollectionsMarshal.AsSpan(list);

        var copy = new (string, IStarlarkValue)[kwargs.Count];
        for (var i = 0; i < copy.Length; i++)
            copy[i] = kwargs[i];
        return copy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckIteratedInt(StarlarkThread thread, IStarlarkValue elem, bool syntheticInts, string context)
    {
        if (elem is StarlarkInt xi)
        {
            if (thread.MaxIntBits > 0)
                StarlarkEval.CheckIntBits(thread, xi);
            if (syntheticInts && !xi.IsSmallCached)
                thread.ChargeAlloc(AllocCost.IntObjectBytes, context);
        }
    }

    // -----------------------------------------------------------------------
    // Zero-Allocation Direct Unpacking Helpers
    // -----------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckPositionalAritySpan(
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        int minArgs,
        int maxArgs)
    {
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException($"{fnName}: unexpected keyword arguments");

        var n = args.Length;
        if (n > maxArgs)
        {
            var atMost = minArgs < maxArgs ? "at most " : "";
            throw new StarlarkEvalException($"{fnName}: got {n} arguments, want {atMost}{maxArgs}");
        }

        if (n < minArgs)
        {
            var atLeast = minArgs < maxArgs ? "at least " : "";
            throw new StarlarkEvalException($"{fnName}: got {n} arguments, want {atLeast}{minArgs}");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IIterable ExpectIterable(string fnName, int paramIndex, IStarlarkValue v) =>
        v is IIterable it
            ? it
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramIndex}: got {v.TypeName}, want iterable");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static StarlarkString ExpectStarlarkString(string fnName, int paramIndex, IStarlarkValue v) =>
        v is StarlarkString s
            ? s
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramIndex}: got {v.TypeName}, want string");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string ExpectString(string fnName, int paramIndex, IStarlarkValue v) =>
        v is StarlarkString s
            ? s.Value
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramIndex}: got {v.TypeName}, want string");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ExpectBool(string fnName, int paramIndex, IStarlarkValue v) =>
        v is StarlarkBool flag
            ? flag.Value
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramIndex}: got {v.TypeName}, want bool");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExpectInt32(string fnName, int paramIndex, IStarlarkValue v)
    {
        if (v is not StarlarkInt iv)
            throw new StarlarkEvalException($"{fnName}: for parameter {paramIndex}: got {v.TypeName}, want int");
        if (!iv.TryToInt64(out var i64) || i64 < int.MinValue || i64 > int.MaxValue)
            throw new StarlarkEvalException($"{fnName}: for parameter {paramIndex}: {iv} out of range (want value in signed 32-bit range)");
        return (int)i64;
    }

    private static string UnpackOptionalSepKwarg(
        string fnName, IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (kwargs.Count == 0)
            return " ";

        var sep = " ";
        var seenSep = false;
        for (var i = 0; i < kwargs.Count; i++)
        {
            var (k, v) = kwargs[i];
            if (!string.Equals(k, "sep", StringComparison.Ordinal))
                throw UnexpectedKwarg(fnName, k, SepParamNames);
            if (seenSep)
                throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument sep");
            seenSep = true;
            if (v is not StarlarkString s)
                throw new StarlarkEvalException($"{fnName}: for parameter sep: got {v.TypeName}, want string");
            sep = s.Value;
        }
        return sep;
    }

    private static ICallable? UnpackOptionalKeyKwarg(
        string fnName, IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (kwargs.Count == 0)
            return null;

        ICallable? keyFunc = null;
        var seenKey = false;
        for (var i = 0; i < kwargs.Count; i++)
        {
            var (k, v) = kwargs[i];
            if (!string.Equals(k, "key", StringComparison.Ordinal))
                throw UnexpectedKwarg(fnName, k, KeyParamNames);
            if (seenKey)
                throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument key");
            seenKey = true;
            if (v is not ICallable callable)
                throw new StarlarkEvalException($"{fnName}: for parameter key: got {v.TypeName}, want callable");
            keyFunc = callable;
        }
        return keyFunc;
    }

    private static StarlarkEvalException UnexpectedKwarg(string fnName, string kwName, string[] validNames)
    {
        var hint = Spell.Nearest(kwName, validNames);
        var suffix = hint.Length > 0 ? $" (did you mean {hint}?)" : "";
        return new StarlarkEvalException($"{fnName}: unexpected keyword argument {kwName}{suffix}");
    }

    private sealed class SteppingIterator(StarlarkThread thread, IStarlarkIterator inner) : IStarlarkIterator
    {
        public bool Next(out IStarlarkValue value)
        {
            thread.Step();
            return inner.Next(out value);
        }

        public void Done() => inner.Done();
    }

    // -----------------------------------------------------------------------
    // Universal Built-in Functions
    // -----------------------------------------------------------------------

    private static IStarlarkValue Abs(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        AbsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue AbsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("abs", args, kwargs, 1, 1);
        var x = args[0];
        return x switch
        {
            StarlarkFloat f => StarlarkEval.CreateFloat(thread, Math.Abs(f.Value)),
            StarlarkInt i => i.Sign >= 0 ? i : StarlarkEval.CheckIntLimit(thread, StarlarkInt.Zero.Sub(i)),
            _ => throw new StarlarkEvalException($"got {x.TypeName}, want int or float"),
        };
    }

    private static IStarlarkValue All(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        AllSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue AllSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("all", args, kwargs, 1, 1);
        var it = ExpectIterable("all", 1, args[0]);
        using var iter = it.Iterate();
        while (iter.Next(out var x))
        {
            thread.Step();
            if (!x.Truth)
                return StarlarkBool.False;
        }
        return StarlarkBool.True;
    }

    private static IStarlarkValue Any(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        AnySpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue AnySpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("any", args, kwargs, 1, 1);
        var it = ExpectIterable("any", 1, args[0]);
        using var iter = it.Iterate();
        while (iter.Next(out var x))
        {
            thread.Step();
            if (x.Truth)
                return StarlarkBool.True;
        }
        return StarlarkBool.False;
    }

    private static IStarlarkValue BoolFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        BoolFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue BoolFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = thread;
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("bool", args, kwargs, 0, 1);
        return args.Length == 0 ? StarlarkBool.False : StarlarkBool.Of(args[0].Truth);
    }

    private static IStarlarkValue BytesFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (kwargs.Count > 0)
            throw new StarlarkEvalException("bytes does not accept keyword arguments");
        if (args.Len != 1)
            throw new StarlarkEvalException($"bytes: got {args.Len} arguments, want exactly 1");

        switch (args.Index(0))
        {
            case StarlarkBytes bytes:
                return bytes;
            case StarlarkString s:
                {
                    if (s.Len == 0)
                        return StarlarkBytes.Empty;

                    thread.Step(StarlarkThread.BulkStepCost(s.Len));
                    thread.CheckAlloc(AllocCost.BytesBytes(s.Len), "bytes");
                    var transcoded = StarlarkString.Utf8TranscodeBytes(s.Utf8Bytes);
                    thread.ChargeAlloc(AllocCost.BytesBytes(transcoded.Length), "bytes");
                    return StarlarkBytes.FromOwned(transcoded);
                }
            case IIterable iterable:
                {
                    var n = StarlarkValueOps.Len(iterable);
                    if (n > 0)
                        thread.CheckAlloc(AllocCost.BytesBytes(n), "bytes");

                    var buf = new List<byte>(InitialCapacity(n));
                    using var iter = iterable.Iterate();
                    for (var i = 0; iter.Next(out var elem); i++)
                    {
                        thread.Step();
                        byte byteVal;
                        try
                        {
                            byteVal = StarlarkInt.AsByte(elem);
                        }
                        catch (StarlarkEvalException ex)
                        {
                            throw new StarlarkEvalException($"bytes: at index {i}, {ex.Message}", ex);
                        }
                        thread.ChargeAlloc(1, "bytes");
                        buf.Add(byteVal);
                    }
                    if (buf.Count == 0)
                        return StarlarkBytes.Empty;
                    thread.ChargeAlloc(AllocCost.BytesBaseBytes, "bytes");
                    return StarlarkBytes.FromOwned([.. buf]);
                }
            default:
                throw new StarlarkEvalException($"bytes: got {args.Index(0).TypeName}, want string, bytes, or iterable of ints");
        }
    }

    private static IStarlarkValue Chr(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ChrSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ChrSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException("chr does not accept keyword arguments");
        if (args.Length != 1)
            throw new StarlarkEvalException($"chr: got {args.Length} arguments, want 1");

        int i;
        try
        {
            i = StarlarkInt.AsInt32(args[0]);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"chr: {ex.Message}", ex);
        }

        if (i < 0)
            throw new StarlarkEvalException($"chr: Unicode code point {i} out of range (<0)");
        if (i > 0x10FFFF)
            throw new StarlarkEvalException($"chr: Unicode code point U+{i:X} out of range (>0x10FFFF)");

        if (i < 0x80)
            return StarlarkString.OfSingleByte((byte)i);

        // Note: Go allows surrogates in string(rune(i)) (encoding as U+FFFD in UTF-8);
        // in C#, handle surrogates safely so Rune doesn't throw.
        if (i is >= 0xD800 and <= 0xDFFF)
        {
            thread.ChargeAlloc(AllocCost.StringBytes(3), "chr");
            return StarlarkString.Of("\uFFFD");
        }

        var r = new Rune(i);
        thread.ChargeAlloc(AllocCost.StringBytes(r.Utf8SequenceLength), "chr");
        return StarlarkString.Of(r.ToString());
    }

    private static IStarlarkValue DictFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (args.Len > 1)
            throw new StarlarkEvalException($"dict: got {args.Len} arguments, want at most 1");

        thread.ChargeAlloc(AllocCost.HashTableBaseBytes, "dict");
        var dict = new StarlarkDict();
        try
        {
            UpdateDict(thread, dict, args, kwargs);
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw new StarlarkEvalException($"dict: {ex.Message}", ex);
        }
        return dict;
    }

    private static IStarlarkValue Dir(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DirSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DirSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException("dir does not accept keyword arguments");
        if (args.Length != 1)
            throw new StarlarkEvalException($"dir: got {args.Length} arguments, want 1");

        var names = args[0] is IHasAttrs hasAttrs
            ? new List<string>(hasAttrs.AttrNames())
            : [];
        thread.Step(StarlarkThread.BulkStepCost(names.Count));
        names.Sort(StringComparer.Ordinal);

        thread.ChargeAlloc(AllocCost.ListBytes(names.Count), "dir");
        var elems = new List<IStarlarkValue>(names.Count);
        foreach (var name in names)
        {
            thread.ChargeAlloc(AllocCost.StringBytes(Encoding.UTF8.GetByteCount(name)), "dir");
            elems.Add(StarlarkString.Of(name));
        }
        return StarlarkList.FromOwned(elems);
    }

    private static IStarlarkValue Enumerate(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        EnumerateSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue EnumerateSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("enumerate", args, kwargs, 1, 2);
        var iterable = ExpectIterable("enumerate", 1, args[0]);
        long idx = args.Length > 1 ? ExpectInt32("enumerate", 2, args[1]) : 0;

        var pairEntryCost = AllocCost.RefSlotBytes + AllocCost.TupleBytes(2);
        var n = StarlarkValueOps.Len(iterable);
        if (n > 0)
            thread.CheckAlloc(AllocCost.SaturatingAdd(AllocCost.ListBaseBytes, AllocCost.SaturatingMul(n, pairEntryCost)), "enumerate");

        thread.ChargeAlloc(AllocCost.ListBaseBytes, "enumerate");
        var syntheticInts = iterable is ISyntheticIntIterable;
        using var iter = iterable.Iterate();
        var pairs = new List<IStarlarkValue>(InitialCapacity(n));

        while (iter.Next(out var x))
        {
            thread.Step();
            CheckIteratedInt(thread, x, syntheticInts, "enumerate");
            thread.ChargeAlloc(pairEntryCost, "enumerate");
            pairs.Add(StarlarkTuple.Of(StarlarkEval.CreateInt(thread, idx++), x));
        }

        return StarlarkList.FromOwned(pairs);
    }

    private static IStarlarkValue Fail(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var sep = UnpackOptionalSepKwarg("fail", kwargs);

        var sb = new StringBuilder("fail: ");
        for (var i = 0; i < args.Len; i++)
        {
            if (i > 0)
            {
                thread.ChargeAlloc((long)sep.Length * 2, "fail");
                sb.Append(sep);
            }
            var v = args.Index(i);
            if (v is StarlarkString s)
            {
                thread.ChargeAlloc((long)s.Value.Length * 2, "fail");
                sb.Append(s.Value);
            }
            else
            {
                StarlarkValueOps.WriteValue(sb, v, path: null, thread);
            }
        }
        throw new StarlarkEvalException(sb.ToString());
    }

    private static IStarlarkValue FloatFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        FloatFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue FloatFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException("float does not accept keyword arguments");
        if (args.Length == 0)
            return StarlarkFloat.Zero;
        if (args.Length != 1)
            throw new StarlarkEvalException($"float got {args.Length} arguments, wants 1");

        switch (args[0])
        {
            case StarlarkBool flag:
                return flag.Value ? StarlarkEval.CreateFloat(thread, 1.0) : StarlarkFloat.Zero;
            case StarlarkInt iv:
                return StarlarkEval.CreateFloat(thread, iv.ToFiniteDouble());
            case StarlarkFloat fv:
                return fv;
            case StarlarkString sv:
                {
                    var s = sv.Value;
                    if (s.Length == 0)
                        throw new StarlarkEvalException("float: empty string");

                    thread.Step(StarlarkThread.BulkStepCost(s.Length));

                    switch (s[^1])
                    {
                        case 'y' or 'Y':
                            if (s.Equals("infinity", StringComparison.OrdinalIgnoreCase) ||
                                s.Equals("+infinity", StringComparison.OrdinalIgnoreCase))
                                return StarlarkEval.CreateFloat(thread, double.PositiveInfinity);
                            if (s.Equals("-infinity", StringComparison.OrdinalIgnoreCase))
                                return StarlarkEval.CreateFloat(thread, double.NegativeInfinity);
                            break;
                        case 'f' or 'F':
                            if (s.Equals("inf", StringComparison.OrdinalIgnoreCase) ||
                                s.Equals("+inf", StringComparison.OrdinalIgnoreCase))
                                return StarlarkEval.CreateFloat(thread, double.PositiveInfinity);
                            if (s.Equals("-inf", StringComparison.OrdinalIgnoreCase))
                                return StarlarkEval.CreateFloat(thread, double.NegativeInfinity);
                            break;
                        case 'n' or 'N':
                            if (s.Equals("nan", StringComparison.OrdinalIgnoreCase) ||
                                s.Equals("+nan", StringComparison.OrdinalIgnoreCase) ||
                                s.Equals("-nan", StringComparison.OrdinalIgnoreCase))
                                return StarlarkEval.CreateFloat(thread, double.NaN);
                            break;
                    }

                    const NumberStyles styles =
                        NumberStyles.AllowLeadingSign |
                        NumberStyles.AllowDecimalPoint |
                        NumberStyles.AllowExponent;

                    if (!double.TryParse(s, styles, CultureInfo.InvariantCulture, out var d))
                        throw new StarlarkEvalException($"invalid float literal: {s}");
                    if (double.IsInfinity(d))
                        throw new StarlarkEvalException("floating-point number too large");

                    return StarlarkEval.CreateFloat(thread, d);
                }
            default:
                throw new StarlarkEvalException($"float got {args[0].TypeName}, want number or string");
        }
    }

    private static IStarlarkValue GetAttrFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        GetAttrFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue GetAttrFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        CheckPositionalAritySpan("getattr", args, kwargs, 2, 3);
        var obj = args[0];
        var name = ExpectString("getattr", 2, args[1]);

        if (args.Length == 2)
        {
            thread.Step();
            try
            {
                return StarlarkEval.GetAttr(thread, obj, name);
            }
            catch (StarlarkEvalException ex) when (thread.CancelReason is null)
            {
                throw NameErr(fnName, ex.Message, ex);
            }
        }

        var dflt = args[2];
        thread.Step();

        if (obj is IHasAttrs hasAttrs)
        {
            try
            {
                var v = hasAttrs is IHasAttrsWithThread hasAttrsWithThread
                    ? hasAttrsWithThread.Attr(name, thread)
                    : hasAttrs.Attr(name);
                if (v is not null)
                {
                    if (hasAttrs is not IHasAttrsWithThread && v is StarlarkBuiltin { Receiver: not null })
                        thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, name);
                    return v is StarlarkInt vi ? StarlarkEval.CheckIntBits(thread, vi) : v;
                }
            }
            catch (NoSuchAttrException) when (thread.CancelReason is null)
            {
                return dflt;
            }
            catch (StarlarkEvalException ex) when (thread.CancelReason is null)
            {
                throw NameErr(fnName, ex.Message, ex);
            }
        }

        return dflt;
    }

    private static IStarlarkValue HasAttrFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        HasAttrFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue HasAttrFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("hasattr", args, kwargs, 2, 2);
        var obj = args[0];
        var name = ExpectString("hasattr", 2, args[1]);

        thread.Step();

        if (obj is IHasAttrsWithThread hasAttrsWithThread)
            return StarlarkBool.Of(hasAttrsWithThread.HasAttr(name));

        if (obj is IHasAttrs hasAttrs)
        {
            try
            {
                return StarlarkBool.Of(hasAttrs.Attr(name) is not null);
            }
            catch (NoSuchAttrException) when (thread.CancelReason is null)
            {
                return StarlarkBool.False;
            }
            catch (StarlarkEvalException ex) when (
                thread.CancelReason is null &&
                ex.Kind is StarlarkErrorKind.Evaluation or StarlarkErrorKind.TypeError)
            {
                var names = hasAttrs.AttrNames();
                thread.Step(StarlarkThread.BulkStepCost(names.Count));
                for (var i = 0; i < names.Count; i++)
                {
                    if (string.Equals(names[i], name, StringComparison.Ordinal))
                        return StarlarkBool.True;
                }

                if (ex.Kind == StarlarkErrorKind.TypeError)
                    throw;
            }
        }
        return StarlarkBool.False;
    }

    private static IStarlarkValue HashFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        HashFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue HashFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("hash", args, kwargs, 1, 1);
        var x = args[0];

        switch (x)
        {
            case StarlarkString s:
                thread.Step(StarlarkThread.BulkStepCost(s.ApproxLen));
                return StarlarkEval.CreateInt(thread, JavaStringHash(s.Value));
            case StarlarkBytes bytes:
                thread.Step(StarlarkThread.BulkStepCost(bytes.Len));
                return StarlarkEval.CreateInt(thread, StarlarkHashTable.HashBytes(bytes.Bytes));
            default:
                throw new StarlarkEvalException($"hash: got {x.TypeName}, want string or bytes");
        }
    }

    private static int JavaStringHash(string s)
    {
        var h = 0;
        for (var i = 0; i < s.Length; i++)
            h = unchecked(31 * h + s[i]);
        return h;
    }

    private static IStarlarkValue IntFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (args.Len > 2)
            throw new StarlarkEvalException($"int: got {args.Len} arguments, want at most 2");

        IStarlarkValue? xVal = null;
        IStarlarkValue? baseVal = null;
        var hasX = false;
        var hasBase = false;

        if (args.Len >= 1)
        {
            xVal = args.Index(0);
            hasX = true;
            if (args.Len == 2)
            {
                baseVal = args.Index(1);
                hasBase = true;
            }
        }

        for (var i = 0; i < kwargs.Count; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, "x", StringComparison.Ordinal))
            {
                if (hasX)
                    throw new StarlarkEvalException("int: got multiple values for keyword argument x");
                hasX = true;
                xVal = v;
            }
            else if (string.Equals(k, "base", StringComparison.Ordinal))
            {
                if (hasBase)
                    throw new StarlarkEvalException("int: got multiple values for keyword argument base");
                hasBase = true;
                baseVal = v;
            }
            else
            {
                throw UnexpectedKwarg("int", k, IntParamNames);
            }
        }

        if (!hasX)
            throw new StarlarkEvalException("int: missing argument for x");

        if (xVal is StarlarkString s)
        {
            var radix = 10;
            if (baseVal is not null)
            {
                try
                {
                    radix = StarlarkInt.AsInt32(baseVal);
                }
                catch (StarlarkEvalException)
                {
                    throw new StarlarkEvalException($"int: for base, got {baseVal.TypeName}, want int");
                }
                if (radix != 0 && radix is < 2 or > 36)
                    throw new StarlarkEvalException("int: base must be an integer >= 2 && <= 36");
            }

            var parsed = ParseInt(s.Value, radix, thread);
            return parsed ?? throw new StarlarkEvalException($"int: invalid literal with base {radix}: {s.Value}");
        }

        if (baseVal is not null)
            throw new StarlarkEvalException("int: can't convert non-string with explicit base");

        if (xVal is StarlarkBool flag)
            return flag.Value ? StarlarkInt.One : StarlarkInt.Zero;

        if (xVal is StarlarkFloat fv &&
            double.IsFinite(fv.Value) &&
            fv.Value != 0.0 &&
            thread.MaxIntBits > 0)
        {
            var bits = Math.ILogB(fv.Value) + 1;
            if (bits > thread.MaxIntBits)
            {
                throw new StarlarkEvalException(
                    $"int: integer exceeds maximum bit length ({thread.MaxIntBits})",
                    StarlarkErrorKind.IntegerLimitExceeded);
            }
        }

        try
        {
            var result = StarlarkInt.NumberToInt(xVal!);
            return StarlarkEval.CheckIntLimit(thread, result);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"int: {ex.Message}", ex);
        }
    }

    private static StarlarkInt? ParseInt(string s, int radix, StarlarkThread thread)
    {
        var maxIntBits = thread.MaxIntBits;
        var span = s.AsSpan();
        thread.Step(StarlarkThread.BulkStepCost(span.Length));

        var neg = false;
        if (!span.IsEmpty)
        {
            if (span[0] == '+')
                span = span[1..];
            else if (span[0] == '-')
            {
                neg = true;
                span = span[1..];
            }
        }

        var basePrefix = 0;
        if (span.Length > 1 && span[0] == '0')
        {
            if (span.Length > 2)
            {
                basePrefix = span[1] switch
                {
                    'o' or 'O' => 8,
                    'x' or 'X' => 16,
                    'b' or 'B' => 2,
                    _ => 0,
                };
            }

            if (basePrefix != 0)
            {
                if (radix == 0 || basePrefix == radix)
                {
                    radix = basePrefix;
                    span = span[2..];
                }
            }
            else if (radix == 0)
            {
                for (var i = 1; i < span.Length; i++)
                {
                    if (span[i] != '0')
                        return null;
                }
                return StarlarkInt.Zero;
            }
        }

        if (radix == 0)
            radix = 10;

        if (span.IsEmpty || span[0] is '-' or '+')
            return null;

        var firstNonZero = 0;
        while (firstNonZero < span.Length && span[firstNonZero] == '0')
            firstNonZero++;

        var significant = span[firstNonZero..];
        if (significant.Length > 0 && (maxIntBits > 0 || significant.Length > 18))
        {
            // Validate digits first so syntax errors still report invalid literal, not resource limits.
            foreach (var ch in significant)
            {
                int digit;
                if (ch is >= '0' and <= '9') digit = ch - '0';
                else if (ch is >= 'a' and <= 'z') digit = ch - 'a' + 10;
                else if (ch is >= 'A' and <= 'Z') digit = ch - 'A' + 10;
                else return null;

                if (digit >= radix)
                    return null;
            }

            if (maxIntBits > 0)
            {
                var maxDigits = (long)Math.Ceiling(maxIntBits / Math.Log2(radix)) + 1L;
                if (significant.Length > maxDigits)
                {
                    throw new StarlarkEvalException(
                        $"int: integer exceeds maximum bit length ({maxIntBits})",
                        StarlarkErrorKind.IntegerLimitExceeded);
                }
            }

            var estBits = (long)Math.Ceiling(significant.Length * Math.Log2(radix));
            if (estBits > 63)
                thread.CheckAlloc(AllocCost.BigIntBytes(estBits), "int");
        }

        var acc = BigInteger.Zero;
        var digitIdx = 0;
        foreach (var ch in significant)
        {
            int digit;
            if (ch is >= '0' and <= '9') digit = ch - '0';
            else if (ch is >= 'a' and <= 'z') digit = ch - 'a' + 10;
            else if (ch is >= 'A' and <= 'Z') digit = ch - 'A' + 10;
            else return null;

            if (digit >= radix)
                return null;

            acc = acc * radix + digit;
            digitIdx++;
            if ((digitIdx & 31) == 0)
                thread.Step(StarlarkThread.BulkStepCost(acc.GetBitLength()));
        }

        var bitLen = acc.GetBitLength();
        if (maxIntBits > 0 && bitLen > maxIntBits)
        {
            throw new StarlarkEvalException(
                $"int: integer exceeds maximum bit length ({maxIntBits})",
                StarlarkErrorKind.IntegerLimitExceeded);
        }

        var signedRes = neg ? StarlarkInt.Of(-acc) : StarlarkInt.Of(acc);
        if (!signedRes.IsSmallCached)
        {
            thread.ChargeAlloc(
                signedRes.IsInline64 ? AllocCost.IntObjectBytes : AllocCost.BigIntBytes(bitLen),
                "int");
        }
        return signedRes;
    }

    private static IStarlarkValue LenFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        LenFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue LenFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("len", args, kwargs, 1, 1);
        var x = args[0];
        var len = StarlarkValueOps.Len(x);
        if (len < 0)
            throw new StarlarkEvalException($"len: value of type {x.TypeName} has no len");
        return StarlarkEval.CreateInt(thread, len);
    }

    private static IStarlarkValue ListFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ListFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ListFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("list", args, kwargs, 0, 1);
        if (args.Length == 0)
        {
            thread.ChargeAlloc(AllocCost.ListBaseBytes, "list");
            return new StarlarkList();
        }

        var iterable = ExpectIterable("list", 1, args[0]);
        var n = StarlarkValueOps.Len(iterable);
        if (n > 0)
            thread.CheckAlloc(AllocCost.ListBytes(n), "list");

        thread.ChargeAlloc(AllocCost.ListBaseBytes, "list");
        var syntheticInts = iterable is ISyntheticIntIterable;
        var elems = new List<IStarlarkValue>(InitialCapacity(n));
        using var iter = iterable.Iterate();
        while (iter.Next(out var x))
        {
            thread.Step();
            CheckIteratedInt(thread, x, syntheticInts, "list");
            thread.ChargeAlloc(AllocCost.RefSlotBytes, "list");
            elems.Add(x);
        }

        return StarlarkList.FromOwned(elems);
    }

    private static IStarlarkValue MinMax(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (args.Len == 0)
            throw new StarlarkEvalException($"{b.Name} requires at least one positional argument");

        var keyFunc = UnpackOptionalKeyKwarg(b.Name, kwargs);

        var op = b.Name == "max" ? Token.GT : Token.LT;
        var iterableVal = args.Len == 1 ? args.Index(0) : args;
        var iter = StarlarkValueOps.Iterate(iterableVal)
            ?? throw new StarlarkEvalException($"{b.Name}: {iterableVal.TypeName} value is not iterable");

        using (iter)
        {
            if (!iter.Next(out var extremum))
                throw NameErr(b, "argument is an empty sequence");

            var extremeKey = keyFunc is null
                ? extremum
                : StarlarkEval.Call(thread, keyFunc, StarlarkTuple.Of(extremum));

            while (iter.Next(out var x))
            {
                thread.Step();

                var key = keyFunc is null
                    ? x
                    : StarlarkEval.Call(thread, keyFunc, StarlarkTuple.Of(x));

                bool better;
                try
                {
                    better = StarlarkValueOps.Compare(op, key, extremeKey, thread);
                }
                catch (StarlarkEvalException ex) when (thread.CancelReason is null)
                {
                    throw NameErr(b, ex.Message, ex);
                }

                if (better)
                {
                    extremum = x;
                    extremeKey = key;
                }
            }

            return extremum;
        }
    }

    private static IStarlarkValue Ord(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        OrdSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue OrdSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException("ord does not accept keyword arguments");
        if (args.Length != 1)
            throw new StarlarkEvalException($"ord: got {args.Length} arguments, want 1");

        switch (args[0])
        {
            case StarlarkString s:
                {
                    var str = s.Value;
                    if (str.Length == 0 ||
                        Rune.DecodeFromUtf16(str, out var rune, out var consumed) != System.Buffers.OperationStatus.Done ||
                        consumed != str.Length)
                    {
                        var count = str.EnumerateRunes().Count();
                        throw new StarlarkEvalException($"ord: string encodes {count} Unicode code points, want 1");
                    }
                    return StarlarkEval.CreateInt(thread, rune.Value);
                }
            case StarlarkBytes bytes:
                {
                    if (bytes.Len != 1)
                        throw new StarlarkEvalException($"ord: bytes has length {bytes.Len}, want 1");
                    return StarlarkEval.CreateInt(thread, bytes.Bytes[0]);
                }
            default:
                throw new StarlarkEvalException($"ord: got {args[0].TypeName}, want string or bytes");
        }
    }

    private static IStarlarkValue Print(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var sep = UnpackOptionalSepKwarg("print", kwargs);

        var sb = new StringBuilder();
        for (var i = 0; i < args.Len; i++)
        {
            if (i > 0)
            {
                thread.ChargeAlloc((long)sep.Length * 2, "print");
                sb.Append(sep);
            }
            var v = args.Index(i);
            if (v is StarlarkString s)
            {
                thread.Step(StarlarkThread.BulkStepCost(s.Value.Length));
                thread.ChargeAlloc((long)s.Value.Length * 2, "print");
                sb.Append(s.Value);
            }
            else if (v is StarlarkBytes bytes)
            {
                thread.Step(StarlarkThread.BulkStepCost(bytes.Len));
                var transcoded = StarlarkString.Utf8Transcode(bytes.Bytes);
                thread.ChargeAlloc((long)transcoded.Length * 2, "print");
                sb.Append(transcoded);
            }
            else
            {
                StarlarkValueOps.WriteValue(sb, v, path: null, thread);
            }
        }

        var msg = sb.ToString();
        if (thread.Print is not null)
            thread.Print(thread, msg);
        else
            Console.Error.WriteLine(msg);

        return StarlarkNone.Instance;
    }

    private static IStarlarkValue Range(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        RangeSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue RangeSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        CheckPositionalAritySpan("range", args, kwargs, 1, 3);
        long a = ExpectInt32("range", 1, args[0]);
        long z = args.Length > 1 ? ExpectInt32("range", 2, args[1]) : 0;
        long st = args.Length > 2 ? ExpectInt32("range", 3, args[2]) : 1;

        if (args.Length == 1)
        {
            z = a;
            a = 0;
        }
        if (st == 0)
            throw NameErr(fnName, "step argument must not be zero");

        thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "range");
        return new StarlarkRange(a, z, st);
    }

    private sealed class StarlarkRange : ISequence, IComparableValue, ISliceable, IContainer, ISyntheticIntIterable
    {
        private readonly long _start;
        private readonly long _stop;
        private readonly long _step;

        public int Len { get; }

        public StarlarkRange(long start, long stop, long step)
        {
            _start = start;
            _stop = stop;
            _step = step;
            Len = ComputeLen(start, stop, step);
        }

        private static int ComputeLen(long start, long stop, long step)
        {
            Int128 count = 0;
            if (step > 0 && stop > start)
                count = ((Int128)stop - 1 - start) / step + 1;
            else if (step < 0 && start > stop)
                count = ((Int128)start - 1 - stop) / -(Int128)step + 1;

            if (count > int.MaxValue)
                throw new StarlarkEvalException("range: length exceeds maximum supported size");

            return (int)count;
        }

        public IStarlarkValue Index(int i) =>
            StarlarkInt.Of((long)((Int128)_start + (Int128)i * _step));

        public IStarlarkIterator Iterate() => new Iter(this);

        private sealed class Iter(StarlarkRange r) : IStarlarkIterator
        {
            private int _i;
            public bool Next(out IStarlarkValue value)
            {
                if (_i < r.Len)
                {
                    value = r.Index(_i++);
                    return true;
                }
                value = StarlarkNone.Instance;
                return false;
            }
            public void Done() { }
        }

        public IStarlarkValue Slice(int start, int end, int step)
        {
            var newStart = (Int128)_start + (Int128)_step * start;
            var newStop = (Int128)_start + (Int128)_step * end;
            var newStep = (Int128)_step * step;

            if (newStart < long.MinValue || newStart > long.MaxValue ||
                newStop < long.MinValue || newStop > long.MaxValue ||
                newStep < long.MinValue || newStep > long.MaxValue)
            {
                throw new StarlarkEvalException("range slice parameters out of range");
            }

            return new StarlarkRange((long)newStart, (long)newStop, (long)newStep);
        }

        public void Freeze() { }
        public string TypeName => "range";
        public bool Truth => Len > 0;
        public uint Hash() => throw new StarlarkEvalException($"unhashable: {TypeName}");

        public override string ToString()
        {
            if (_step != 1)
                return string.Create(CultureInfo.InvariantCulture, $"range({_start}, {_stop}, {_step})");
            if (_start != 0)
                return string.Create(CultureInfo.InvariantCulture, $"range({_start}, {_stop})");
            return string.Create(CultureInfo.InvariantCulture, $"range({_stop})");
        }

        public bool CompareSameType(Token op, IStarlarkValue other, int depth)
        {
            var y = (StarlarkRange)other;
            return op switch
            {
                Token.EQL => RangeEqual(this, y),
                Token.NEQ => !RangeEqual(this, y),
                _ => throw new StarlarkEvalException($"{TypeName} {op.ToTokenString()} {y.TypeName} not implemented"),
            };
        }

        private static bool RangeEqual(StarlarkRange x, StarlarkRange y)
        {
            if (x.Len != y.Len) return false;
            if (x.Len == 0) return true;
            if (x._start != y._start) return false;
            return x.Len == 1 || x._step == y._step;
        }

        public bool Has(IStarlarkValue y)
        {
            StarlarkInt iv;
            switch (y)
            {
                case StarlarkInt i:
                    iv = i;
                    break;
                case StarlarkFloat f:
                    if (!double.IsFinite(f.Value) || Math.Truncate(f.Value) != f.Value)
                        return false;
                    iv = StarlarkInt.FiniteDoubleToInt(f.Value);
                    break;
                default:
                    throw new StarlarkEvalException($"'in <range>' requires integer as left operand, not {y.TypeName}");
            }

            if (Len == 0 || !iv.TryToInt64(out var x64))
                return false;

            var delta = (Int128)x64 - _start;
            var quo = delta / _step;
            var rem = delta % _step;
            return rem == 0 && quo >= 0 && quo < Len;
        }
    }

    private static IStarlarkValue Repr(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ReprSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ReprSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("repr", args, kwargs, 1, 1);
        return StarlarkString.Of(StarlarkValueOps.ToString(args[0], thread));
    }

    private static IStarlarkValue Reversed(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ReversedSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ReversedSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("reversed", args, kwargs, 1, 1);
        var iterable = ExpectIterable("reversed", 1, args[0]);

        var n = StarlarkValueOps.Len(iterable);
        if (n > 0)
            thread.CheckAlloc(AllocCost.ListBytes(n), "reversed");

        thread.ChargeAlloc(AllocCost.ListBaseBytes, "reversed");
        var syntheticInts = iterable is ISyntheticIntIterable;
        var elems = new List<IStarlarkValue>(InitialCapacity(n));
        using (var iter = iterable.Iterate())
        {
            while (iter.Next(out var x))
            {
                thread.Step();
                CheckIteratedInt(thread, x, syntheticInts, "reversed");
                thread.ChargeAlloc(AllocCost.RefSlotBytes, "reversed");
                elems.Add(x);
            }
        }
        elems.Reverse();
        return StarlarkList.FromOwned(elems);
    }

    private static IStarlarkValue SetFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        CheckPositionalAritySpan("set", args, kwargs, 0, 1);

        thread.ChargeAlloc(AllocCost.HashTableBaseBytes, "set");
        var set = new StarlarkSet();
        if (args.Length == 1)
        {
            var iterable = ExpectIterable("set", 1, args[0]);
            var syntheticInts = iterable is ISyntheticIntIterable;
            using var iter = iterable.Iterate();
            while (iter.Next(out var x))
            {
                thread.Step();
                CheckIteratedInt(thread, x, syntheticInts, "set");
                try
                {
                    set.Insert(x, thread, "set");
                }
                catch (StarlarkEvalException ex) when (thread.CancelReason is null)
                {
                    throw NameErr(fnName, ex.Message, ex);
                }
            }
        }
        return set;
    }

    private static IStarlarkValue Sorted(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (args.Len > 3)
            throw new StarlarkEvalException($"sorted: got {args.Len} arguments, want at most 3");

        IIterable? iterable = null;
        ICallable? keyFunc = null;
        var reverse = false;
        var hasIterable = false;
        var hasKey = false;
        var hasReverse = false;

        if (args.Len >= 1)
        {
            hasIterable = true;
            var a0 = args.Index(0);
            if (a0 is not IIterable it)
                throw new StarlarkEvalException($"sorted: for parameter iterable: got {a0.TypeName}, want iterable");
            iterable = it;

            if (args.Len >= 2)
            {
                hasKey = true;
                var a1 = args.Index(1);
                if (a1 is not ICallable c)
                    throw new StarlarkEvalException($"sorted: for parameter key: got {a1.TypeName}, want callable");
                keyFunc = c;

                if (args.Len == 3)
                {
                    hasReverse = true;
                    var a2 = args.Index(2);
                    if (a2 is not StarlarkBool rev)
                        throw new StarlarkEvalException($"sorted: for parameter reverse: got {a2.TypeName}, want bool");
                    reverse = rev.Value;
                }
            }
        }

        for (var i = 0; i < kwargs.Count; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, "iterable", StringComparison.Ordinal))
            {
                if (hasIterable)
                    throw new StarlarkEvalException("sorted: got multiple values for keyword argument iterable");
                hasIterable = true;
                if (v is not IIterable it)
                    throw new StarlarkEvalException($"sorted: for parameter iterable: got {v.TypeName}, want iterable");
                iterable = it;
            }
            else if (string.Equals(k, "key", StringComparison.Ordinal))
            {
                if (hasKey)
                    throw new StarlarkEvalException("sorted: got multiple values for keyword argument key");
                hasKey = true;
                if (v is not ICallable c)
                    throw new StarlarkEvalException($"sorted: for parameter key: got {v.TypeName}, want callable");
                keyFunc = c;
            }
            else if (string.Equals(k, "reverse", StringComparison.Ordinal))
            {
                if (hasReverse)
                    throw new StarlarkEvalException("sorted: got multiple values for keyword argument reverse");
                hasReverse = true;
                if (v is not StarlarkBool rev)
                    throw new StarlarkEvalException($"sorted: for parameter reverse: got {v.TypeName}, want bool");
                reverse = rev.Value;
            }
            else
            {
                throw UnexpectedKwarg("sorted", k, SortedParamNames);
            }
        }

        if (!hasIterable)
            throw new StarlarkEvalException("sorted: missing argument for iterable");

        var n = StarlarkValueOps.Len(iterable!);
        if (n > 0)
            thread.CheckAlloc(AllocCost.ListBytes(n), "sorted");

        thread.ChargeAlloc(AllocCost.ListBaseBytes, "sorted");
        var syntheticInts = iterable is ISyntheticIntIterable;
        var values = new List<IStarlarkValue>(InitialCapacity(n));
        using (var iter = iterable!.Iterate())
        {
            while (iter.Next(out var x))
            {
                thread.Step();
                CheckIteratedInt(thread, x, syntheticInts, "sorted");
                thread.ChargeAlloc(AllocCost.RefSlotBytes, "sorted");
                values.Add(x);
            }
        }

        var count = values.Count;
        if (count == 0)
            return new StarlarkList();

        var items = new (IStarlarkValue Val, IStarlarkValue Key)[count];
        for (var i = 0; i < count; i++)
        {
            var k = keyFunc is null
                ? values[i]
                : StarlarkEval.Call(thread, keyFunc, StarlarkTuple.Of(values[i]));
            items[i] = (values[i], k);
        }

        if (count > 1)
        {
            var scratch = new (IStarlarkValue Val, IStarlarkValue Key)[count];
            StableMergeSort(thread, items, scratch, 0, count, reverse);
        }

        for (var i = 0; i < count; i++)
            values[i] = items[i].Val;

        return StarlarkList.FromOwned(values);
    }

    private static void StableMergeSort(
        StarlarkThread thread,
        (IStarlarkValue Val, IStarlarkValue Key)[] items,
        (IStarlarkValue Val, IStarlarkValue Key)[] scratch,
        int start,
        int end,
        bool reverse)
    {
        if (end - start <= 1)
            return;

        var mid = start + ((end - start) >> 1);
        StableMergeSort(thread, items, scratch, start, mid, reverse);
        StableMergeSort(thread, items, scratch, mid, end, reverse);

        var i = start;
        var j = mid;
        var k = start;

        while (i < mid && j < end)
        {
            thread.Step();

            // Matches Go's sort.Stable + sort.Reverse with Compare(LT, ...).
            var rightBeforeLeft = reverse
                ? StarlarkValueOps.Compare(Token.LT, items[i].Key, items[j].Key, thread)
                : StarlarkValueOps.Compare(Token.LT, items[j].Key, items[i].Key, thread);

            if (rightBeforeLeft)
                scratch[k++] = items[j++];
            else
                scratch[k++] = items[i++];
        }

        while (i < mid)
            scratch[k++] = items[i++];
        while (j < end)
            scratch[k++] = items[j++];

        Array.Copy(scratch, start, items, start, end - start);
    }

    private static readonly StarlarkString CachedNoneStr = CreateFrozenString("None");
    private static readonly StarlarkString CachedTrueStr = CreateFrozenString("True");
    private static readonly StarlarkString CachedFalseStr = CreateFrozenString("False");
    private static readonly StarlarkString[] CachedSmallIntStrings = BuildSmallIntStrings();

    private static readonly StarlarkString TypeNoneStr = CreateFrozenString("NoneType");
    private static readonly StarlarkString TypeBoolStr = CreateFrozenString("bool");
    private static readonly StarlarkString TypeIntStr = CreateFrozenString("int");
    private static readonly StarlarkString TypeFloatStr = CreateFrozenString("float");
    private static readonly StarlarkString TypeStringStr = CreateFrozenString("string");
    private static readonly StarlarkString TypeBytesStr = CreateFrozenString("bytes");
    private static readonly StarlarkString TypeListStr = CreateFrozenString("list");
    private static readonly StarlarkString TypeTupleStr = CreateFrozenString("tuple");
    private static readonly StarlarkString TypeDictStr = CreateFrozenString("dict");
    private static readonly StarlarkString TypeSetStr = CreateFrozenString("set");
    private static readonly StarlarkString TypeFunctionStr = CreateFrozenString("function");
    private static readonly StarlarkString TypeBuiltinStr = CreateFrozenString("builtin_function_or_method");
    private static readonly StarlarkString TypeRangeStr = CreateFrozenString("range");
    private static readonly StarlarkString TypeStructStr = CreateFrozenString("struct");
    private static readonly StarlarkString TypeModuleStr = CreateFrozenString("module");
    private static readonly StarlarkString TypeTimeStr = CreateFrozenString("time.time");
    private static readonly StarlarkString TypeDurationStr = CreateFrozenString("time.duration");

    private static StarlarkString CreateFrozenString(string value)
    {
        var s = StarlarkString.Of(value);
        s.Freeze();
        return s;
    }

    private static StarlarkString[] BuildSmallIntStrings()
    {
        var arr = new StarlarkString[100];
        for (var i = 0; i < arr.Length; i++)
            arr[i] = CreateFrozenString(i.ToString(CultureInfo.InvariantCulture));
        return arr;
    }

    private static IStarlarkValue Str(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StrSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StrSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException("str does not accept keyword arguments");
        if (args.Length != 1)
            throw new StarlarkEvalException($"str: got {args.Length} arguments, want exactly 1");

        var x = args[0];
        switch (x)
        {
            case StarlarkString s:
                return s;
            case StarlarkBytes bytes:
                return TranscodeBytesToString(thread, bytes);
            case StarlarkNone:
                thread.Step();
                return CachedNoneStr;
            case StarlarkBool flag:
                thread.Step();
                return flag.Value ? CachedTrueStr : CachedFalseStr;
            case StarlarkInt iv when iv.TryToInt64(out var i64):
                thread.Step();
                if ((ulong)i64 < (ulong)CachedSmallIntStrings.Length)
                    return CachedSmallIntStrings[(int)i64];
                var intText = i64.ToString(CultureInfo.InvariantCulture);
                thread.ChargeAlloc(
                    AllocCost.SaturatingAdd(AllocCost.StringBaseBytes, (long)intText.Length * 2),
                    "str");
                return StarlarkString.FromValidUtf16Concat(intText, intText.Length);
            default:
                return StarlarkString.Of(StarlarkValueOps.ToString(x, thread));
        }
    }

    private static StarlarkString TranscodeBytesToString(StarlarkThread thread, StarlarkBytes bytes)
    {
        if (bytes.Len == 0)
            return StarlarkString.Empty;

        thread.Step(StarlarkThread.BulkStepCost(bytes.Len));
        thread.CheckAlloc(AllocCost.StringBytes(bytes.Len), "str");
        var res = StarlarkString.Of(StarlarkString.Utf8Transcode(bytes.Bytes));
        thread.ChargeAlloc(AllocCost.StringBytes(res.Len), "str");
        return res;
    }

    private static IStarlarkValue TypeFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        TypeFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue TypeFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = thread;
        _ = fnName;
        _ = receiver;
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException("type does not accept keyword arguments");
        if (args.Length != 1)
            throw new StarlarkEvalException($"type: got {args.Length} arguments, want exactly 1");

        return args[0].TypeName switch
        {
            "string" => TypeStringStr,
            "int" => TypeIntStr,
            "bool" => TypeBoolStr,
            "NoneType" => TypeNoneStr,
            "float" => TypeFloatStr,
            "list" => TypeListStr,
            "dict" => TypeDictStr,
            "tuple" => TypeTupleStr,
            "bytes" => TypeBytesStr,
            "set" => TypeSetStr,
            "function" => TypeFunctionStr,
            "builtin_function_or_method" => TypeBuiltinStr,
            "range" => TypeRangeStr,
            "struct" => TypeStructStr,
            "module" => TypeModuleStr,
            "time.time" => TypeTimeStr,
            "time.duration" => TypeDurationStr,
            var custom => StarlarkString.Of(custom),
        };
    }

    private static IStarlarkValue TupleFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        TupleFnSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue TupleFnSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = fnName;
        _ = receiver;
        CheckPositionalAritySpan("tuple", args, kwargs, 0, 1);
        if (args.Length == 0)
            return StarlarkTuple.Empty;

        var iterable = ExpectIterable("tuple", 1, args[0]);
        var n = StarlarkValueOps.Len(iterable);
        if (n > 0)
            thread.CheckAlloc(AllocCost.TupleBytes(n), "tuple");

        var syntheticInts = iterable is ISyntheticIntIterable;
        var elems = new List<IStarlarkValue>(InitialCapacity(n));
        using var iter = iterable.Iterate();
        while (iter.Next(out var x))
        {
            thread.Step();
            CheckIteratedInt(thread, x, syntheticInts, "tuple");
            thread.ChargeAlloc(AllocCost.RefSlotBytes, "tuple");
            elems.Add(x);
        }

        if (elems.Count == 0)
            return StarlarkTuple.Empty;

        thread.ChargeAlloc(AllocCost.TupleBaseBytes, "tuple");
        return StarlarkTuple.FromOwned([.. elems]);
    }

    private static IStarlarkValue Zip(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (kwargs.Count > 0)
            throw new StarlarkEvalException("zip does not accept keyword arguments");

        var cols = args.Len;
        if (cols == 0)
        {
            thread.ChargeAlloc(AllocCost.ListBaseBytes, "zip");
            return new StarlarkList();
        }

        var iters = new IStarlarkIterator[cols];
        var rows = 0;
        var rowCost = AllocCost.SaturatingAdd(AllocCost.RefSlotBytes, AllocCost.TupleBytes(cols));
        try
        {
            var syntheticMask = 0UL;
            for (var i = 0; i < cols; i++)
            {
                var seq = args.Index(i);
                var it = StarlarkValueOps.Iterate(seq)
                    ?? throw new StarlarkEvalException($"zip: argument #{i + 1} is not iterable: {seq.TypeName}");
                iters[i] = it;
                if (i < 64 && seq is ISyntheticIntIterable)
                    syntheticMask |= 1UL << i;
                var n = StarlarkValueOps.Len(seq);
                if (i == 0 || n < rows)
                    rows = n;
            }

            if (rows > 0)
                thread.CheckAlloc(AllocCost.SaturatingAdd(AllocCost.ListBaseBytes, AllocCost.SaturatingMul(rows, rowCost)), "zip");

            thread.ChargeAlloc(AllocCost.ListBaseBytes, "zip");
            var result = new List<IStarlarkValue>(InitialCapacity(rows));
            while (true)
            {
                thread.Step();
                var row = new IStarlarkValue[cols];
                for (var j = 0; j < cols; j++)
                {
                    if (!iters[j].Next(out var elem))
                        return StarlarkList.FromOwned(result);
                    var isSynthetic = j < 64
                        ? (syntheticMask & (1UL << j)) != 0
                        : args.Index(j) is ISyntheticIntIterable;
                    CheckIteratedInt(thread, elem, isSynthetic, "zip");
                    row[j] = elem;
                }
                thread.ChargeAlloc(rowCost, "zip");
                result.Add(StarlarkTuple.FromOwned(row));
            }
        }
        finally
        {
            foreach (var it in iters)
                it?.Done();
        }
    }

    // -----------------------------------------------------------------------
    // bytes methods
    // -----------------------------------------------------------------------

    private static IStarlarkValue BytesElems(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        BytesElemsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue BytesElemsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, fnName);
        return new StarlarkBytesElems((StarlarkBytes)receiver!);
    }

    private sealed class StarlarkBytesElems(StarlarkBytes bytes) : IIterable
    {
        public override string ToString() => $"{bytes}.elems()";
        public string TypeName => "bytes.elems";
        public void Freeze() { }
        public bool Truth => true;
        public uint Hash() => throw new StarlarkEvalException($"unhashable: {TypeName}");
        public IStarlarkIterator Iterate() => new Iter(bytes.RawBytes);

        private sealed class Iter(byte[] data) : IStarlarkIterator
        {
            private int _i;
            public bool Next(out IStarlarkValue value)
            {
                if (_i < data.Length)
                {
                    value = StarlarkInt.Of(data[_i++]);
                    return true;
                }
                value = StarlarkNone.Instance;
                return false;
            }
            public void Done() { }
        }
    }

    // -----------------------------------------------------------------------
    // dict methods
    // -----------------------------------------------------------------------

    private static IStarlarkValue DictGet(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DictGetSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DictGetSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 2);
        var key = args[0];
        var dflt = args.Length > 1 ? args[1] : null;

        try
        {
            if (((StarlarkDict)receiver!).Ht.TryLookup(key, out var v, thread))
                return v;
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }

        return dflt ?? StarlarkNone.Instance;
    }

    private static IStarlarkValue DictClear(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DictClearSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DictClearSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        ((StarlarkDict)receiver!).Ht.Clear(thread);
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue DictItems(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DictItemsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DictItemsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkDict)receiver!;
        thread.Step(StarlarkThread.BulkStepCost(recv.Len));
        var totalBytes = AllocCost.SaturatingAdd(
            AllocCost.ListBytes(recv.Len),
            AllocCost.SaturatingMul(recv.Len, AllocCost.TupleBytes(2)));
        thread.ChargeAlloc(totalBytes, "dict.items");
        var items = recv.Items();
        var res = new List<IStarlarkValue>(items.Count);
        foreach (var item in items)
            res.Add(item);
        return StarlarkList.FromOwned(res);
    }

    private static IStarlarkValue DictKeys(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DictKeysSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DictKeysSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkDict)receiver!;
        thread.Step(StarlarkThread.BulkStepCost(recv.Len));
        thread.ChargeAlloc(AllocCost.ListBytes(recv.Len), "dict.keys");
        return StarlarkList.FromOwned(recv.Keys());
    }

    private static IStarlarkValue DictPop(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DictPopSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DictPopSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 2);
        var k = args[0];
        var d = args.Length > 1 ? args[1] : null;

        try
        {
            if (((StarlarkDict)receiver!).Ht.TryDelete(k, out var v, thread))
                return v;
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }

        if (d is not null)
            return d;

        throw NameErr(fnName, "missing key");
    }

    private static IStarlarkValue DictPopItem(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DictPopItemSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DictPopItemSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkDict)receiver!;
        if (!recv.Ht.TryFirst(out var k))
            throw NameErr(fnName, "empty dict");

        try
        {
            recv.Ht.TryDelete(k, out var v, thread);
            thread.ChargeAlloc(AllocCost.TupleBytes(2), "dict.popitem");
            return StarlarkTuple.Of(k, v);
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    private static IStarlarkValue DictSetDefault(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DictSetDefaultSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DictSetDefaultSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 2);
        var key = args[0];
        var dflt = args.Length > 1 ? args[1] : StarlarkNone.Instance;

        var dict = (StarlarkDict)receiver!;
        try
        {
            if (dict.Ht.TryLookup(key, out var existing, thread))
                return existing;
            dict.SetKey(key, dflt, thread, "dict.setdefault");
            return dflt;
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    private static IStarlarkValue DictUpdate(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (args.Len > 1)
            throw new StarlarkEvalException($"update: got {args.Len} arguments, want at most 1");

        try
        {
            UpdateDict(thread, (StarlarkDict)b.Receiver!, args, kwargs);
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw new StarlarkEvalException($"update: {ex.Message}", ex);
        }
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue DictValues(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DictValuesSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DictValuesSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkDict)receiver!;
        thread.Step(StarlarkThread.BulkStepCost(recv.Len));
        thread.ChargeAlloc(AllocCost.ListBytes(recv.Len), "dict.values");
        var res = new List<IStarlarkValue>(recv.Len);
        for (var e = recv.Ht.Head; e is not null; e = e.Next)
            res.Add(e.Value);
        return StarlarkList.FromOwned(res);
    }

    private static void UpdateDict(
        StarlarkThread thread,
        StarlarkDict dict,
        StarlarkTuple updates,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (updates.Len == 1)
        {
            var src = updates.Index(0);
            if (src is StarlarkDict srcDict)
            {
                if (ReferenceEquals(dict, srcDict))
                {
                    if (srcDict.Len > 0)
                        dict.Ht.CheckMutable("insert into");
                }
                else
                {
                    for (var e = srcDict.Ht.Head; e is not null; e = e.Next)
                    {
                        thread.Step();
                        dict.SetKey(e.Key, e.Value, thread, "dict");
                    }
                }
            }
            else if (src is IIterableMapping mapping)
            {
                var knownLen = StarlarkValueOps.Len(mapping);
                if (knownLen > 0)
                {
                    thread.CheckAlloc(
                        AllocCost.SaturatingAdd(
                            AllocCost.ListBaseBytes,
                            AllocCost.SaturatingMul(knownLen, AllocCost.RefSlotBytes + AllocCost.TupleBytes(2))),
                        "dict");
                }

                foreach (var pair in mapping.Items())
                {
                    thread.Step();
                    dict.SetKey(pair.Index(0), pair.Index(1), thread, "dict");
                }
            }
            else
            {
                var iter = StarlarkValueOps.Iterate(src)
                    ?? throw new StarlarkEvalException($"got {src.TypeName}, want iterable");

                using (iter)
                {
                    for (var i = 0; iter.Next(out var pair); i++)
                    {
                        thread.Step();
                        var iter2 = StarlarkValueOps.Iterate(pair)
                            ?? throw new StarlarkEvalException($"dictionary update sequence element #{i} is not iterable ({pair.TypeName})");

                        using (iter2)
                        {
                            var len = StarlarkValueOps.Len(pair);
                            if (len < 0)
                                throw new StarlarkEvalException($"dictionary update sequence element #{i} has unknown length ({pair.TypeName})");
                            if (len != 2)
                                throw new StarlarkEvalException($"dictionary update sequence element #{i} has length {len}, want 2");

                            iter2.Next(out var k);
                            iter2.Next(out var v);
                            dict.SetKey(k, v, thread, "dict");
                        }
                    }
                }
            }
        }

        var before = dict.Len;
        foreach (var (k, v) in kwargs)
        {
            thread.Step();
            dict.SetKey(StarlarkString.Of(k), v, thread, "dict");
        }

        if (dict.Len < before + kwargs.Count)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (k, _) in kwargs)
            {
                if (!seen.Add(k))
                    throw new StarlarkEvalException($"duplicate keyword arg: {StarlarkString.Of(k)}");
            }
        }
    }

    // -----------------------------------------------------------------------
    // list methods
    // -----------------------------------------------------------------------

    private static IStarlarkValue ListAppend(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ListAppendSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ListAppendSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var obj = args[0];
        var recv = (StarlarkList)receiver!;
        try
        {
            recv.CheckMutable("append to");
            thread.ChargeAlloc(AllocCost.RefSlotBytes, "list.append");
            recv.Append(obj);
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue ListClear(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ListClearSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ListClearSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkList)receiver!;
        try
        {
            recv.CheckMutable("clear");
            thread.Step(StarlarkThread.BulkStepCost(recv.Len));
            recv.Clear();
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue ListExtend(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ListExtendSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ListExtendSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var iterable = ExpectIterable(fnName, 1, args[0]);
        var recv = (StarlarkList)receiver!;
        try
        {
            recv.CheckMutable("extend");
            if (iterable is StarlarkList yList)
            {
                thread.Step(StarlarkThread.BulkStepCost(yList.Len));
                thread.ChargeAlloc(AllocCost.SaturatingMul(yList.Len, AllocCost.RefSlotBytes), "list.extend");
                recv.Extend(yList.Elems);
            }
            else
            {
                var knownLen = StarlarkValueOps.Len(iterable);
                if (knownLen > 0)
                    thread.CheckAlloc(AllocCost.SaturatingMul(knownLen, AllocCost.RefSlotBytes), "list.extend");

                var syntheticInts = iterable is ISyntheticIntIterable;
                using var iter = iterable.Iterate();
                while (iter.Next(out var z))
                {
                    thread.Step();
                    CheckIteratedInt(thread, z, syntheticInts, "list.extend");
                    thread.ChargeAlloc(AllocCost.RefSlotBytes, "list.extend");
                    recv.Append(z);
                }
            }
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue ListIndex(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ListIndexSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ListIndexSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 3);
        var value = args[0];
        var startVal = args.Length > 1 ? args[1] : null;
        var endVal = args.Length > 2 ? args[2] : null;

        var recv = (StarlarkList)receiver!;
        int start, end;
        try
        {
            (start, end) = StarlarkEval.ComputeIndices(startVal, endVal, recv.Len);
        }
        catch (StarlarkEvalException ex)
        {
            throw NameErr(fnName, ex.Message, ex);
        }

        for (var i = start; i < end; i++)
        {
            thread.Step();
            bool eq;
            try
            {
                eq = StarlarkValueOps.Equal(recv.Elems[i], value, thread);
            }
            catch (StarlarkEvalException ex) when (thread.CancelReason is null)
            {
                throw NameErr(fnName, ex.Message, ex);
            }
            if (eq)
                return StarlarkEval.CreateInt(thread, i);
        }

        throw NameErr(fnName, "value not in list");
    }

    private static IStarlarkValue ListInsert(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ListInsertSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ListInsertSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 2, 2);
        var index = ExpectInt32(fnName, 1, args[0]);
        var obj = args[1];

        var recv = (StarlarkList)receiver!;
        if (index < 0)
            index += recv.Len;
        index = Math.Clamp(index, 0, recv.Len);

        try
        {
            recv.CheckMutable("insert into");
            thread.Step(StarlarkThread.BulkStepCost(recv.Len - index));
            thread.ChargeAlloc(AllocCost.RefSlotBytes, "list.insert");
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }

        recv.Elems.Insert(index, obj);
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue ListRemove(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ListRemoveSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ListRemoveSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var value = args[0];

        var recv = (StarlarkList)receiver!;
        try
        {
            recv.CheckMutable("remove from");
        }
        catch (StarlarkEvalException ex)
        {
            throw NameErr(fnName, ex.Message, ex);
        }

        for (var i = 0; i < recv.Elems.Count; i++)
        {
            thread.Step();
            bool eq;
            try
            {
                eq = StarlarkValueOps.Equal(recv.Elems[i], value, thread);
            }
            catch (StarlarkEvalException ex) when (thread.CancelReason is null)
            {
                throw new StarlarkEvalException($"remove: {ex.Message}", ex);
            }
            if (eq)
            {
                thread.Step(StarlarkThread.BulkStepCost(recv.Elems.Count - 1 - i));
                recv.Elems.RemoveAt(i);
                return StarlarkNone.Instance;
            }
        }

        throw new StarlarkEvalException("remove: element not found");
    }

    private static IStarlarkValue ListPop(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        ListPopSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue ListPopSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 1);
        var list = (StarlarkList)receiver!;
        var n = list.Len;
        var i = args.Length == 1 ? ExpectInt32(fnName, 1, args[0]) : n - 1;

        var origI = i;
        if (i < 0)
            i += n;
        if (i < 0 || i >= n)
        {
            var rangeMsg = n == 0
                ? $"index {origI} out of range: empty list"
                : $"list index {origI} out of range [{-n}:{n - 1}]";
            throw NameErr(fnName, rangeMsg);
        }

        try
        {
            list.CheckMutable("pop from");
            thread.Step(StarlarkThread.BulkStepCost(n - 1 - i));
            return list.RemoveAt(i);
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    // -----------------------------------------------------------------------
    // string methods
    // -----------------------------------------------------------------------

    private static Rune ToTitleRune(Rune r) => r.Value switch
    {
        0x01C4 or 0x01C6 => new Rune(0x01C5), // Ǆ / ǆ -> ǅ
        0x01C7 or 0x01C9 => new Rune(0x01C8), // Ǉ / ǉ -> ǈ
        0x01CA or 0x01CC => new Rune(0x01CB), // Ǌ / ǌ -> ǋ
        0x01F1 or 0x01F3 => new Rune(0x01F2), // Ǳ / ǳ -> ǲ
        _ => Rune.ToUpperInvariant(r),
    };

    private static IStarlarkValue StringCapitalize(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringCapitalizeSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringCapitalizeSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkString)receiver!;
        if (recv.Len == 0)
            return recv;

        thread.Step(StarlarkThread.BulkStepCost(recv.Len));
        thread.CheckAlloc(AllocCost.StringBytes(recv.Len), "str.capitalize");
        var s = recv.Value;
        var sb = new StringBuilder(s.Length);
        Span<char> utf16 = stackalloc char[2];
        var first = true;
        foreach (var rune in s.EnumerateRunes())
        {
            var mapped = first ? ToTitleRune(rune) : Rune.ToLowerInvariant(rune);
            var written = mapped.EncodeToUtf16(utf16);
            sb.Append(utf16[..written]);
            first = false;
        }
        var res = StarlarkString.Of(sb.ToString());
        thread.ChargeAlloc(AllocCost.StringBytes(res.Len), "str.capitalize");
        return res;
    }

    private static IStarlarkValue StringIterable(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringIterableSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringIterableSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, fnName);
        var s = (StarlarkString)receiver!;
        var ords = fnName[^2] == 'd';
        var codepoints = fnName[0] == 'c';
        return codepoints
            ? new StarlarkStringCodepoints(s, ords)
            : new StarlarkStringElems(s, ords);
    }

    private static IStarlarkValue StringCount(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringCountSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringCountSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 3);
        var sub = ExpectStarlarkString(fnName, 1, args[0]);
        var startVal = args.Length > 1 ? args[1] : null;
        var endVal = args.Length > 2 ? args[2] : null;

        var recv = ((StarlarkString)receiver!).Utf8Bytes;
        int start, end;
        try
        {
            (start, end) = StarlarkEval.ComputeIndices(startVal, endVal, recv.Length);
        }
        catch (StarlarkEvalException ex)
        {
            throw NameErr(fnName, ex.Message, ex);
        }

        var slice = start < end ? recv.Slice(start, end - start) : ReadOnlySpan<byte>.Empty;
        thread.Step(StarlarkThread.BulkStepCost(slice.Length));
        var needle = sub.Utf8Bytes;
        if (needle.IsEmpty)
        {
            var runeCount = 0;
            var offset = 0;
            while (offset < slice.Length)
            {
                thread.Step();
                var (_, sz) = StarlarkString.DecodeUtf8Rune(slice[offset..]);
                offset += sz;
                runeCount++;
            }
            return StarlarkEval.CreateInt(thread, runeCount + 1);
        }

        var count = 0;
        while (true)
        {
            var idx = slice.IndexOf(needle);
            if (idx < 0)
                break;
            thread.Step();
            count++;
            slice = slice[(idx + needle.Length)..];
        }
        return StarlarkEval.CreateInt(thread, count);
    }

    private static IStarlarkValue StringIsAlnum(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringIsAlnumSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringIsAlnumSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = ((StarlarkString)receiver!).Value;
        var scanned = 0;
        foreach (var r in recv.EnumerateRunes())
        {
            if ((++scanned & 63) == 0)
                thread.Step();
            if (!Rune.IsLetter(r) && !Rune.IsDigit(r))
                return StarlarkBool.False;
        }
        return StarlarkBool.Of(recv.Length > 0);
    }

    private static IStarlarkValue StringIsAlpha(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringIsAlphaSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringIsAlphaSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = ((StarlarkString)receiver!).Value;
        var scanned = 0;
        foreach (var r in recv.EnumerateRunes())
        {
            if ((++scanned & 63) == 0)
                thread.Step();
            if (!Rune.IsLetter(r))
                return StarlarkBool.False;
        }
        return StarlarkBool.Of(recv.Length > 0);
    }

    private static IStarlarkValue StringIsDigit(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringIsDigitSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringIsDigitSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = ((StarlarkString)receiver!).Value;
        var scanned = 0;
        foreach (var r in recv.EnumerateRunes())
        {
            if ((++scanned & 63) == 0)
                thread.Step();
            if (!Rune.IsDigit(r))
                return StarlarkBool.False;
        }
        return StarlarkBool.Of(recv.Length > 0);
    }

    private static IStarlarkValue StringIsLower(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringIsLowerSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringIsLowerSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = ((StarlarkString)receiver!).Value;

        var cased = false;
        var scanned = 0;
        foreach (var r in recv.EnumerateRunes())
        {
            if ((++scanned & 63) == 0)
                thread.Step();
            if (Rune.ToLowerInvariant(r) != r)
                return StarlarkBool.False;
            if (!cased && IsCasedRune(r))
                cased = true;
        }
        return StarlarkBool.Of(cased);
    }

    private static bool IsCasedRune(Rune r) =>
        Rune.IsLower(r) || Rune.IsUpper(r) || Rune.GetUnicodeCategory(r) == UnicodeCategory.TitlecaseLetter;

    private static IStarlarkValue StringIsSpace(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringIsSpaceSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringIsSpaceSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = ((StarlarkString)receiver!).Value;
        var scanned = 0;
        foreach (var r in recv.EnumerateRunes())
        {
            if ((++scanned & 63) == 0)
                thread.Step();
            if (!Rune.IsWhiteSpace(r))
                return StarlarkBool.False;
        }
        return StarlarkBool.Of(recv.Length > 0);
    }

    private static IStarlarkValue StringIsTitle(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringIsTitleSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringIsTitleSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = ((StarlarkString)receiver!).Value;

        var cased = false;
        var prevCased = false;
        var scanned = 0;
        foreach (var r in recv.EnumerateRunes())
        {
            if ((++scanned & 63) == 0)
                thread.Step();

            var cat = Rune.GetUnicodeCategory(r);
            if (cat == UnicodeCategory.TitlecaseLetter || (cat == UnicodeCategory.UppercaseLetter && ToTitleRune(r) == r))
            {
                if (prevCased)
                    return StarlarkBool.False;
                prevCased = true;
                cased = true;
            }
            else if (cat == UnicodeCategory.LowercaseLetter)
            {
                if (!prevCased)
                    return StarlarkBool.False;
                prevCased = true;
                cased = true;
            }
            else if (cat == UnicodeCategory.UppercaseLetter)
            {
                return StarlarkBool.False;
            }
            else
            {
                prevCased = false;
            }
        }
        return StarlarkBool.Of(cased);
    }

    private static IStarlarkValue StringIsUpper(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringIsUpperSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringIsUpperSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = ((StarlarkString)receiver!).Value;

        var cased = false;
        var scanned = 0;
        foreach (var r in recv.EnumerateRunes())
        {
            if ((++scanned & 63) == 0)
                thread.Step();
            if (Rune.ToUpperInvariant(r) != r)
                return StarlarkBool.False;
            if (!cased && IsCasedRune(r))
                cased = true;
        }
        return StarlarkBool.Of(cased);
    }

    private static IStarlarkValue StringFind(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringFindImplSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs), allowError: true, last: false);

    private static IStarlarkValue StringFindSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs) =>
        StringFindImplSpan(thread, fnName, receiver, args, kwargs, allowError: true, last: false);

    private static IStarlarkValue StringIndex(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringFindImplSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs), allowError: false, last: false);

    private static IStarlarkValue StringIndexSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs) =>
        StringFindImplSpan(thread, fnName, receiver, args, kwargs, allowError: false, last: false);

    private static IStarlarkValue StringRFind(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringFindImplSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs), allowError: true, last: true);

    private static IStarlarkValue StringRFindSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs) =>
        StringFindImplSpan(thread, fnName, receiver, args, kwargs, allowError: true, last: true);

    private static IStarlarkValue StringRIndex(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringFindImplSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs), allowError: false, last: true);

    private static IStarlarkValue StringRIndexSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs) =>
        StringFindImplSpan(thread, fnName, receiver, args, kwargs, allowError: false, last: true);

    private static IStarlarkValue StringFindImplSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        bool allowError,
        bool last)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 3);
        var sub = ExpectStarlarkString(fnName, 1, args[0]);
        var startVal = args.Length > 1 ? args[1] : null;
        var endVal = args.Length > 2 ? args[2] : null;

        var s = ((StarlarkString)receiver!).Utf8Bytes;
        int start, end;
        try
        {
            (start, end) = StarlarkEval.ComputeIndices(startVal, endVal, s.Length);
        }
        catch (StarlarkEvalException ex)
        {
            throw NameErr(fnName, ex.Message, ex);
        }

        var slice = start < end ? s.Slice(start, end - start) : ReadOnlySpan<byte>.Empty;
        thread.Step(StarlarkThread.BulkStepCost(slice.Length));
        var needle = sub.Utf8Bytes;
        var idx = last
            ? slice.LastIndexOf(needle)
            : slice.IndexOf(needle);

        if (idx < 0)
        {
            if (!allowError)
                throw NameErr(fnName, "substring not found");
            return StarlarkInt.Of(-1);
        }
        return StarlarkEval.CreateInt(thread, idx + start);
    }

    private static IStarlarkValue StringFormat(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        Dictionary<string, IStarlarkValue>? kwDict = null;
        if (kwargs.Count > 8)
        {
            thread.Step(StarlarkThread.BulkStepCost(kwargs.Count));
            thread.ChargeAlloc(
                AllocCost.SaturatingAdd(
                    AllocCost.HashTableBaseBytes,
                    AllocCost.SaturatingMul(kwargs.Count, 32)),
                "str.format");
            kwDict = new Dictionary<string, IStarlarkValue>(kwargs.Count, StringComparer.Ordinal);
            for (var k = 0; k < kwargs.Count; k++)
            {
                var (key, val) = kwargs[k];
                if (!kwDict.TryAdd(key, val))
                    throw new StarlarkEvalException($"format: duplicate keyword argument {key}");
            }
        }
        else if (kwargs.Count > 1)
        {
            for (var k = 1; k < kwargs.Count; k++)
            {
                var key = kwargs[k].Item1;
                for (var prev = 0; prev < k; prev++)
                {
                    if (string.Equals(kwargs[prev].Item1, key, StringComparison.Ordinal))
                        throw new StarlarkEvalException($"format: duplicate keyword argument {key}");
                }
            }
        }

        var format = ((StarlarkString)b.Receiver!).Utf8Bytes;
        var auto = false;
        var manual = false;
        var buf = new List<byte>(Math.Min(format.Length + 16, MaxInitialListCapacity));
        var index = 0;
        Span<char> asciiKeyScratch = stackalloc char[128];

        while (true)
        {
            var i = format.IndexOf((byte)'{');
            var literal = i >= 0 ? format[..i] : format;
            if (literal.Length > 0)
                thread.Step(StarlarkThread.BulkStepCost(literal.Length));

            while (true)
            {
                var j = literal.IndexOf((byte)'}');
                if (j < 0)
                {
                    thread.ChargeAlloc(literal.Length, "str.format");
                    buf.AddRange(literal);
                    break;
                }
                if (literal.Length == j + 1 || literal[j + 1] != (byte)'}')
                    throw new StarlarkEvalException("format: single '}' in format");
                thread.ChargeAlloc(j + 1, "str.format");
                buf.AddRange(literal[..(j + 1)]);
                literal = literal[(j + 2)..];
            }

            if (i < 0)
                break;

            thread.Step();

            if (i + 1 < format.Length && format[i + 1] == (byte)'{')
            {
                thread.ChargeAlloc(1, "str.format");
                buf.Add((byte)'{');
                format = format[(i + 2)..];
                continue;
            }

            format = format[(i + 1)..];
            i = format.IndexOf((byte)'}');
            if (i < 0)
            {
                if (format.Length >= 64)
                    thread.Step(StarlarkThread.BulkStepCost(format.Length));
                throw new StarlarkEvalException("format: unmatched '{' in format");
            }

            var field = format[..i];
            format = format[(i + 1)..];
            if (field.Length >= 64)
                thread.Step(StarlarkThread.BulkStepCost(field.Length));

            ReadOnlySpan<byte> nameSpan;
            ReadOnlySpan<byte> convSpan = "s"u8;
            ReadOnlySpan<byte> specSpan = default;

            var bang = field.IndexOf((byte)'!');
            if (bang < 0)
            {
                var colon = field.IndexOf((byte)':');
                if (colon < 0)
                {
                    nameSpan = field;
                }
                else
                {
                    nameSpan = field[..colon];
                    specSpan = field[(colon + 1)..];
                }
            }
            else
            {
                nameSpan = field[..bang];
                var rest = field[(bang + 1)..];
                var colon = rest.IndexOf((byte)':');
                if (colon < 0)
                {
                    convSpan = rest;
                }
                else
                {
                    convSpan = rest[..colon];
                    specSpan = rest[(colon + 1)..];
                }
            }

            IStarlarkValue? arg = null;
            if (nameSpan.IsEmpty)
            {
                if (manual)
                    throw new StarlarkEvalException("format: cannot switch from manual field specification to automatic field numbering");
                auto = true;
                if (index >= args.Len)
                    throw new StarlarkEvalException("format: tuple index out of range");
                arg = args.Index(index++);
            }
            else if (IsAllAsciiDigits(nameSpan))
            {
                if (auto)
                    throw new StarlarkEvalException("format: cannot switch from automatic field numbering to manual field specification");
                manual = true;
                if (!TryParseDecimal(nameSpan, out var num) || num >= args.Len)
                    throw new StarlarkEvalException("format: tuple index out of range");
                arg = args.Index(num);
            }
            else
            {
                string? nameStr = null;
                if (nameSpan.Length <= asciiKeyScratch.Length && Ascii.IsValid(nameSpan))
                {
                    var keyChars = asciiKeyScratch[..nameSpan.Length];
                    _ = Ascii.ToUtf16(nameSpan, keyChars, out _);

                    if (kwDict is not null)
                    {
                        kwDict.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(keyChars, out arg);
                    }
                    else
                    {
                        for (var k = 0; k < kwargs.Count; k++)
                        {
                            if (kwargs[k].Item1.AsSpan().SequenceEqual(keyChars))
                            {
                                arg = kwargs[k].Item2;
                                break;
                            }
                        }
                    }

                    if (arg is null)
                        nameStr = keyChars.ToString();
                }
                else
                {
                    thread.CheckAlloc(AllocCost.StringBytes(nameSpan.Length), "str.format");
                    nameStr = StarlarkString.Utf8Transcode(nameSpan);

                    if (kwDict is not null)
                    {
                        kwDict.TryGetValue(nameStr, out arg);
                    }
                    else
                    {
                        for (var k = 0; k < kwargs.Count; k++)
                        {
                            if (string.Equals(kwargs[k].Item1, nameStr, StringComparison.Ordinal))
                            {
                                arg = kwargs[k].Item2;
                                break;
                            }
                        }
                    }
                }

                if (arg is null)
                {
                    if (nameStr!.Contains('.'))
                        throw new StarlarkEvalException($"format: attribute syntax x.y is not supported in replacement fields: {nameStr}");
                    if (nameStr.Contains('['))
                        throw new StarlarkEvalException($"format: element syntax a[i] is not supported in replacement fields: {nameStr}");
                    if (nameStr.Contains('{'))
                        throw new StarlarkEvalException("format: nested replacement fields not supported");
                    throw new StarlarkEvalException($"format: keyword {nameStr} not found");
                }
            }

            if (!specSpan.IsEmpty)
            {
                thread.CheckAlloc(AllocCost.StringBytes(specSpan.Length), "str.format");
                var spec = StarlarkString.Utf8Transcode(specSpan);
                throw new StarlarkEvalException($"format spec features not supported in replacement fields: {spec}");
            }

            if (convSpan.Length == 1 && convSpan[0] == (byte)'s')
            {
                if (arg is StarlarkString sArg)
                {
                    var argBytes = sArg.Utf8Bytes;
                    thread.Step(StarlarkThread.BulkStepCost(argBytes.Length));
                    thread.ChargeAlloc(argBytes.Length, "str.format");
                    buf.AddRange(argBytes);
                }
                else
                {
                    AppendUtf8Checked(thread, buf, StarlarkValueOps.ToString(arg, thread), "str.format");
                }
            }
            else if (convSpan.Length == 1 && convSpan[0] == (byte)'r')
            {
                AppendUtf8Checked(thread, buf, StarlarkValueOps.ToString(arg, thread), "str.format");
            }
            else
            {
                thread.CheckAlloc(AllocCost.StringBytes(convSpan.Length), "str.format");
                var conv = StarlarkString.Utf8Transcode(convSpan);
                throw new StarlarkEvalException($"format: unknown conversion \"{conv}\"");
            }
        }

        if (buf.Count == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBaseBytes, "str.format");
        return StarlarkString.FromUtf8Bytes(CollectionsMarshal.AsSpan(buf));
    }

    private static bool IsAllAsciiDigits(ReadOnlySpan<byte> s)
    {
        if (s.IsEmpty)
            return false;
        foreach (var b in s)
        {
            if ((uint)(b - (byte)'0') > 9)
                return false;
        }
        return true;
    }

    private static bool TryParseDecimal(ReadOnlySpan<byte> s, out int x)
    {
        x = 0;
        if (s.IsEmpty)
            return false;
        foreach (var b in s)
        {
            var digit = b - (byte)'0';
            if ((uint)digit > 9)
                return false;
            if (x > (int.MaxValue - digit) / 10)
                return false;
            x = x * 10 + digit;
        }
        return true;
    }

    private static void AppendUtf8Checked(StarlarkThread thread, List<byte> buf, ReadOnlySpan<char> text, string context)
    {
        if (text.IsEmpty)
            return;

        var byteCount = Encoding.UTF8.GetByteCount(text);
        thread.Step(StarlarkThread.BulkStepCost(byteCount));
        thread.ChargeAlloc(byteCount, context);

        if (byteCount <= 256)
        {
            Span<byte> tmp = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(text, tmp);
            buf.AddRange(tmp);
        }
        else
        {
            var tmp = new byte[byteCount];
            Encoding.UTF8.GetBytes(text, tmp);
            buf.AddRange(tmp);
        }
    }

    private static IStarlarkValue StringJoin(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringJoinSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringJoinSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var sepBytes = ((StarlarkString)receiver!).Utf8Bytes;
        var iterable = ExpectIterable(fnName, 1, args[0]);

        using var iter = iterable.Iterate();
        var buf = new List<byte>();
        for (var i = 0; iter.Next(out var x); i++)
        {
            if (x is not StarlarkString s)
                throw new StarlarkEvalException($"join: in list, want string, got {x.TypeName}");

            var elemBytes = s.Utf8Bytes;
            var added = (long)elemBytes.Length + (i > 0 ? sepBytes.Length : 0);
            thread.Step(StarlarkThread.BulkStepCost(added));
            thread.ChargeAlloc(added, "str.join");

            if (i > 0 && sepBytes.Length > 0)
                buf.AddRange(sepBytes);
            buf.AddRange(elemBytes);
        }

        if (buf.Count == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBaseBytes, "str.join");
        return StarlarkString.FromUtf8Bytes(CollectionsMarshal.AsSpan(buf));
    }

    private static IStarlarkValue StringLower(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringLowerSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringLowerSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkString)receiver!;
        if (recv.Len == 0)
            return recv;

        thread.Step(StarlarkThread.BulkStepCost(recv.Len));
        thread.CheckAlloc(AllocCost.StringBytes(recv.Len), "str.lower");
        var res = StarlarkString.Of(recv.Value.ToLowerInvariant());
        thread.ChargeAlloc(AllocCost.StringBytes(res.Len), "str.lower");
        return res;
    }

    private static IStarlarkValue StringPartition(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringPartitionSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringPartitionSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var recvStr = (StarlarkString)receiver!;
        var sepStr = ExpectStarlarkString(fnName, 1, args[0]);

        var sepBytes = sepStr.Utf8Bytes;
        if (sepBytes.Length == 0)
            throw NameErr(fnName, "empty separator");

        var recvBytes = recvStr.Utf8Bytes;
        thread.Step(StarlarkThread.BulkStepCost(recvBytes.Length));
        var isLeft = fnName[0] == 'p';
        var i = isLeft
            ? recvBytes.IndexOf(sepBytes)
            : recvBytes.LastIndexOf(sepBytes);

        if (i < 0)
        {
            thread.ChargeAlloc(AllocCost.TupleBytes(3), fnName);
            return isLeft
                ? StarlarkTuple.Of(recvStr, StarlarkString.Empty, StarlarkString.Empty)
                : StarlarkTuple.Of(StarlarkString.Empty, StarlarkString.Empty, recvStr);
        }

        var tailLen = recvBytes.Length - (i + sepBytes.Length);
        var cost = AllocCost.SaturatingAdd(
            AllocCost.TupleBytes(3),
            AllocCost.SaturatingAdd(AllocCost.StringBytes(i), AllocCost.StringBytes(tailLen)));
        thread.ChargeAlloc(cost, fnName);

        return StarlarkTuple.Of(
            StarlarkString.FromUtf8Bytes(recvBytes[..i]),
            sepStr,
            StarlarkString.FromUtf8Bytes(recvBytes[(i + sepBytes.Length)..]));
    }

    private static IStarlarkValue StringRemoveFix(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringRemoveFixSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringRemoveFixSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var recvStr = (StarlarkString)receiver!;
        var fixBytes = ExpectStarlarkString(fnName, 1, args[0]).Utf8Bytes;

        var recvBytes = recvStr.Utf8Bytes;
        if (fixBytes.Length == 0)
            return recvStr;

        thread.Step(StarlarkThread.BulkStepCost(Math.Min(recvBytes.Length, fixBytes.Length)));

        if (fnName["remove".Length] == 'p')
        {
            if (!recvBytes.StartsWith(fixBytes))
                return recvStr;
            var remLen = recvBytes.Length - fixBytes.Length;
            if (remLen == 0)
                return StarlarkString.Empty;
            thread.Step(StarlarkThread.BulkStepCost(remLen));
            thread.ChargeAlloc(AllocCost.StringBytes(remLen), fnName);
            return StarlarkString.FromUtf8Bytes(recvBytes[fixBytes.Length..]);
        }

        if (!recvBytes.EndsWith(fixBytes))
            return recvStr;
        var prefixLen = recvBytes.Length - fixBytes.Length;
        if (prefixLen == 0)
            return StarlarkString.Empty;
        thread.Step(StarlarkThread.BulkStepCost(prefixLen));
        thread.ChargeAlloc(AllocCost.StringBytes(prefixLen), fnName);
        return StarlarkString.FromUtf8Bytes(recvBytes[..^fixBytes.Length]);
    }

    private static IStarlarkValue StringReplace(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringReplaceSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringReplaceSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 2, 3);
        var recvStr = (StarlarkString)receiver!;
        var oldStr = ExpectStarlarkString(fnName, 1, args[0]);
        var newStr = ExpectStarlarkString(fnName, 2, args[1]);
        var count = args.Length > 2 ? ExpectInt32(fnName, 3, args[2]) : -1;

        if (count == 0)
            return recvStr;

        var recvBytes = recvStr.Utf8Bytes;
        var oldBytes = oldStr.Utf8Bytes;
        var newBytes = newStr.Utf8Bytes;

        if (oldBytes.Length == 0)
        {
            var bufEmpty = new List<byte>(Math.Min(recvBytes.Length + newBytes.Length * 2, MaxInitialListCapacity));
            var remaining = count < 0 ? int.MaxValue : count;
            if (remaining > 0)
            {
                thread.Step(StarlarkThread.BulkStepCost(newBytes.Length));
                thread.ChargeAlloc(newBytes.Length, "str.replace");
                bufEmpty.AddRange(newBytes);
                remaining--;
            }

            var offset = 0;
            while (offset < recvBytes.Length)
            {
                var (_, sz) = StarlarkString.DecodeUtf8Rune(recvBytes[offset..]);
                var extra = (long)sz + (remaining > 0 ? newBytes.Length : 0);
                thread.Step(StarlarkThread.BulkStepCost(extra));
                thread.ChargeAlloc(extra, "str.replace");
                bufEmpty.AddRange(recvBytes.Slice(offset, sz));
                offset += sz;
                if (remaining > 0)
                {
                    bufEmpty.AddRange(newBytes);
                    remaining--;
                }
            }
            if (bufEmpty.Count == 0)
                return StarlarkString.Empty;
            thread.ChargeAlloc(AllocCost.StringBaseBytes, "str.replace");
            return StarlarkString.FromUtf8Bytes(CollectionsMarshal.AsSpan(bufEmpty));
        }

        thread.Step(StarlarkThread.BulkStepCost(recvBytes.Length));

        var span = recvBytes;
        var firstIdx = span.IndexOf(oldBytes);
        if (firstIdx < 0)
            return recvStr;

        var buf = new List<byte>(Math.Min(recvBytes.Length, MaxInitialListCapacity));
        var limit = count < 0 ? int.MaxValue : count;
        var replaced = 0;
        var idx = firstIdx;

        while (replaced < limit)
        {
            var added = (long)idx + newBytes.Length;
            thread.Step(StarlarkThread.BulkStepCost(added));
            thread.ChargeAlloc(added, "str.replace");
            buf.AddRange(span[..idx]);
            buf.AddRange(newBytes);
            span = span[(idx + oldBytes.Length)..];
            replaced++;

            if (replaced >= limit)
                break;

            idx = span.IndexOf(oldBytes);
            if (idx < 0)
                break;
        }

        thread.ChargeAlloc(span.Length, "str.replace");
        buf.AddRange(span);

        if (buf.Count == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBaseBytes, "str.replace");
        return StarlarkString.FromUtf8Bytes(CollectionsMarshal.AsSpan(buf));
    }

    private static IStarlarkValue StringStartsWith(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringStartsWithSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringStartsWithSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 3);
        var x = args[0];
        var startVal = args.Length > 1 ? args[1] : StarlarkNone.Instance;
        var endVal = args.Length > 2 ? args[2] : StarlarkNone.Instance;

        var recvStr = (StarlarkString)receiver!;
        var isEnd = fnName[0] == 'e';
        var resumeTupleIndex = 0;

        // Allocation-free UTF-16 fast path when no byte-slice bounds are specified and strings are valid UTF-8.
        if (startVal is StarlarkNone && endVal is StarlarkNone && recvStr.TryGetValidUtf16() is { } recvUtf16)
        {
            if (x is StarlarkString singleFix && singleFix.TryGetValidUtf16() is { } fixUtf16)
            {
                thread.Step(StarlarkThread.BulkStepCost(Math.Min(singleFix.Len, recvStr.Len)));
                var matched = isEnd
                    ? recvUtf16.AsSpan().EndsWith(fixUtf16, StringComparison.Ordinal)
                    : recvUtf16.AsSpan().StartsWith(fixUtf16, StringComparison.Ordinal);
                return StarlarkBool.Of(matched);
            }

            if (x is StarlarkTuple utf16Tuple)
            {
                var allHandled = true;
                for (var i = 0; i < utf16Tuple.Len; i++)
                {
                    if (utf16Tuple.Index(i) is not StarlarkString elemStr)
                        throw new StarlarkEvalException($"{fnName}: want string, got {utf16Tuple.Index(i).TypeName}, for element {i}");

                    if (elemStr.TryGetValidUtf16() is not { } elemUtf16)
                    {
                        resumeTupleIndex = i;
                        allHandled = false;
                        break;
                    }

                    thread.Step(StarlarkThread.BulkStepCost(Math.Min(elemStr.Len, recvStr.Len)));
                    var matched = isEnd
                        ? recvUtf16.AsSpan().EndsWith(elemUtf16, StringComparison.Ordinal)
                        : recvUtf16.AsSpan().StartsWith(elemUtf16, StringComparison.Ordinal);
                    if (matched)
                        return StarlarkBool.True;
                }

                if (allHandled)
                    return StarlarkBool.False;
            }
        }

        var sBytes = recvStr.Utf8Bytes;
        int start, end;
        try
        {
            (start, end) = StarlarkEval.ComputeIndices(startVal, endVal, sBytes.Length);
        }
        catch (StarlarkEvalException ex)
        {
            throw NameErr(fnName, ex.Message, ex);
        }

        var slice = end < start ? ReadOnlySpan<byte>.Empty : sBytes.Slice(start, end - start);

        if (x is StarlarkTuple tuple)
        {
            for (var i = resumeTupleIndex; i < tuple.Len; i++)
            {
                if (tuple.Index(i) is not StarlarkString elemStr)
                    throw new StarlarkEvalException($"{fnName}: want string, got {tuple.Index(i).TypeName}, for element {i}");
                var fix = elemStr.Utf8Bytes;
                thread.Step(StarlarkThread.BulkStepCost(Math.Min(fix.Length, slice.Length)));
                if (StringStartsWith_IsMatch(fix, slice, isEnd))
                    return StarlarkBool.True;
            }
            return StarlarkBool.False;
        }

        if (x is StarlarkString prefixStr)
        {
            var fix = prefixStr.Utf8Bytes;
            thread.Step(StarlarkThread.BulkStepCost(Math.Min(fix.Length, slice.Length)));
            return StarlarkBool.Of(StringStartsWith_IsMatch(fix, slice, isEnd));
        }

        throw new StarlarkEvalException($"{fnName}: got {x.TypeName}, want string or tuple of string");
    }

    private static bool StringStartsWith_IsMatch(ReadOnlySpan<byte> fix, ReadOnlySpan<byte> inSlice, bool isEnd) =>
        isEnd ? inSlice.EndsWith(fix) : inSlice.StartsWith(fix);

    private static IStarlarkValue StringStrip(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringStripSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringStripSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 1);
        var charsVal = args.Length == 1 ? args[0] : null;

        var recvStr = (StarlarkString)receiver!;
        ReadOnlySpan<byte> stripSpan = default;
        var stripWhitespace = true;

        if (charsVal is null or StarlarkNone)
        {
            stripWhitespace = true;
        }
        else if (charsVal is StarlarkString cs)
        {
            // Match starlark-go: empty string "" means strip whitespace.
            stripSpan = cs.Utf8Bytes;
            stripWhitespace = stripSpan.IsEmpty;
        }
        else
        {
            throw new StarlarkEvalException($"{fnName}: for parameter 1: got {charsVal.TypeName}, want string");
        }

        var span = recvStr.Utf8Bytes;
        if (span.IsEmpty)
            return recvStr;

        Span<bool> asciiStrip = stackalloc bool[128];
        HashSet<int>? nonAsciiStrip = null;

        if (!stripWhitespace)
        {
            thread.Step(StarlarkThread.BulkStepCost(stripSpan.Length));
            var stripOff = 0;
            while (stripOff < stripSpan.Length)
            {
                var (cp, sz) = StarlarkString.DecodeUtf8Rune(stripSpan[stripOff..]);
                if (cp < 128)
                    asciiStrip[cp] = true;
                else
                    (nonAsciiStrip ??= []).Add(cp);
                stripOff += sz;
            }
        }

        static bool Matches(int cp, bool whitespace, ReadOnlySpan<bool> asciiSet, HashSet<int>? nonAsciiSet)
        {
            if (whitespace)
                return Rune.IsWhiteSpace(new Rune(cp));
            return cp < 128 ? asciiSet[cp] : nonAsciiSet is not null && nonAsciiSet.Contains(cp);
        }

        var start = 0;
        var end = span.Length;
        var mode = fnName[0]; // 's' = strip, 'l' = lstrip, 'r' = rstrip
        var scanned = 0;

        if (mode is 's' or 'l')
        {
            while (start < end)
            {
                if ((++scanned & 63) == 0)
                    thread.Step();
                var (cp, sz) = StarlarkString.DecodeUtf8Rune(span[start..end]);
                if (!Matches(cp, stripWhitespace, asciiStrip, nonAsciiStrip))
                    break;
                start += sz;
            }
        }

        if (mode is 's' or 'r')
        {
            while (start < end)
            {
                if ((++scanned & 63) == 0)
                    thread.Step();
                var (cp, sz) = StarlarkString.DecodeLastUtf8Rune(span[start..end]);
                if (!Matches(cp, stripWhitespace, asciiStrip, nonAsciiStrip))
                    break;
                end -= sz;
            }
        }

        if (start == 0 && end == span.Length)
            return recvStr;
        if (start == end)
            return StarlarkString.Empty;

        var remLen = end - start;
        thread.Step(StarlarkThread.BulkStepCost(remLen));
        thread.ChargeAlloc(AllocCost.StringBytes(remLen), fnName);
        return StarlarkString.FromUtf8Bytes(span[start..end]);
    }

    private static IStarlarkValue StringTitle(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringTitleSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringTitleSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkString)receiver!;
        if (recv.Len == 0)
            return recv;

        thread.Step(StarlarkThread.BulkStepCost(recv.Len));
        thread.CheckAlloc(AllocCost.StringBytes(recv.Len), "str.title");
        var s = recv.Value;
        var sb = new StringBuilder(s.Length);
        Span<char> utf16 = stackalloc char[2];
        var prevCased = false;
        foreach (var r in s.EnumerateRunes())
        {
            var mapped = prevCased ? Rune.ToLowerInvariant(r) : ToTitleRune(r);
            prevCased = IsCasedRune(mapped);
            var written = mapped.EncodeToUtf16(utf16);
            sb.Append(utf16[..written]);
        }
        var res = StarlarkString.Of(sb.ToString());
        thread.ChargeAlloc(AllocCost.StringBytes(res.Len), "str.title");
        return res;
    }

    private static IStarlarkValue StringUpper(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringUpperSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringUpperSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkString)receiver!;
        if (recv.Len == 0)
            return recv;

        thread.Step(StarlarkThread.BulkStepCost(recv.Len));
        thread.CheckAlloc(AllocCost.StringBytes(recv.Len), "str.upper");
        var res = StarlarkString.Of(recv.Value.ToUpperInvariant());
        thread.ChargeAlloc(AllocCost.StringBytes(res.Len), "str.upper");
        return res;
    }

    private static IStarlarkValue StringSplit(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringSplitSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringSplitSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 2);
        var recvStr = (StarlarkString)receiver!;
        var recvBytes = recvStr.Utf8Bytes;
        var sepVal = args.Length > 0 ? args[0] : null;
        var maxSplit = args.Length > 1 ? ExpectInt32(fnName, 2, args[1]) : -1;

        List<IStarlarkValue> list;

        if (sepVal is null or StarlarkNone)
        {
            list = maxSplit < 0
                ? SplitWhitespaceAllBytes(thread, recvBytes, fnName)
                : fnName == "split"
                    ? SplitWhitespaceLeftBytes(thread, recvBytes, maxSplit, fnName)
                    : SplitWhitespaceRightBytes(thread, recvBytes, maxSplit, fnName);
        }
        else if (sepVal is StarlarkString sepStr)
        {
            var sepBytes = sepStr.Utf8Bytes;
            if (sepBytes.Length == 0)
                throw new StarlarkEvalException($"{fnName}: empty separator");

            list = fnName == "rsplit"
                ? SplitRightBytes(thread, recvStr, sepBytes, maxSplit, fnName)
                : SplitLeftBytes(thread, recvStr, sepBytes, maxSplit, fnName);
        }
        else
        {
            throw new StarlarkEvalException($"{fnName}: got {sepVal.TypeName} for separator, want string");
        }

        return StarlarkList.FromOwned(list);
    }

    private static List<IStarlarkValue> SplitLeftBytes(
        StarlarkThread thread, StarlarkString recvStr, ReadOnlySpan<byte> sepSpan, int maxSplit, string fnName)
    {
        if (maxSplit == 0)
        {
            thread.ChargeAlloc(AllocCost.ListBytes(1), fnName);
            return [recvStr];
        }

        thread.Step(StarlarkThread.BulkStepCost(recvStr.Len));
        thread.ChargeAlloc(AllocCost.ListBaseBytes, fnName);
        var parts = new List<IStarlarkValue>();
        var remaining = recvStr.Utf8Bytes;

        while (maxSplit < 0 || parts.Count < maxSplit)
        {
            var idx = remaining.IndexOf(sepSpan);
            if (idx < 0)
                break;

            thread.Step();
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(idx), fnName);
            parts.Add(StarlarkString.FromUtf8Bytes(remaining[..idx]));
            remaining = remaining[(idx + sepSpan.Length)..];
        }

        if (parts.Count == 0)
        {
            thread.ChargeAlloc(AllocCost.RefSlotBytes, fnName);
            parts.Add(recvStr);
        }
        else
        {
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(remaining.Length), fnName);
            parts.Add(StarlarkString.FromUtf8Bytes(remaining));
        }
        return parts;
    }

    private static List<IStarlarkValue> SplitRightBytes(
        StarlarkThread thread, StarlarkString recvStr, ReadOnlySpan<byte> sepSpan, int maxSplit, string fnName)
    {
        if (maxSplit == 0)
        {
            thread.ChargeAlloc(AllocCost.ListBytes(1), fnName);
            return [recvStr];
        }

        thread.Step(StarlarkThread.BulkStepCost(recvStr.Len));
        thread.ChargeAlloc(AllocCost.ListBaseBytes, fnName);
        var parts = new List<IStarlarkValue>();
        var remaining = recvStr.Utf8Bytes;

        while (maxSplit < 0 || parts.Count < maxSplit)
        {
            var idx = remaining.LastIndexOf(sepSpan);
            if (idx < 0)
                break;

            thread.Step();
            var piece = remaining[(idx + sepSpan.Length)..];
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(piece.Length), fnName);
            parts.Add(StarlarkString.FromUtf8Bytes(piece));
            remaining = remaining[..idx];
        }

        if (parts.Count == 0)
        {
            thread.ChargeAlloc(AllocCost.RefSlotBytes, fnName);
            parts.Add(recvStr);
        }
        else
        {
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(remaining.Length), fnName);
            parts.Add(StarlarkString.FromUtf8Bytes(remaining));
        }
        parts.Reverse();
        return parts;
    }

    private static List<IStarlarkValue> SplitWhitespaceAllBytes(StarlarkThread thread, ReadOnlySpan<byte> span, string fnName)
    {
        thread.Step(StarlarkThread.BulkStepCost(span.Length));
        thread.ChargeAlloc(AllocCost.ListBaseBytes, fnName);
        var res = new List<IStarlarkValue>();
        var start = -1;
        var i = 0;

        while (i < span.Length)
        {
            var (cp, sz) = StarlarkString.DecodeUtf8Rune(span[i..]);
            if (Rune.IsWhiteSpace(new Rune(cp)))
            {
                if (start >= 0)
                {
                    thread.Step();
                    thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(i - start), fnName);
                    res.Add(StarlarkString.FromUtf8Bytes(span[start..i]));
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = i;
            }
            i += sz;
        }

        if (start >= 0)
        {
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(span.Length - start), fnName);
            res.Add(StarlarkString.FromUtf8Bytes(span[start..]));
        }
        return res;
    }

    private static List<IStarlarkValue> SplitWhitespaceLeftBytes(StarlarkThread thread, ReadOnlySpan<byte> span, int max, string fnName)
    {
        thread.Step(StarlarkThread.BulkStepCost(span.Length));
        thread.ChargeAlloc(AllocCost.ListBaseBytes, fnName);
        var res = new List<IStarlarkValue>();
        var start = -1;
        var i = 0;

        while (i < span.Length)
        {
            var (cp, sz) = StarlarkString.DecodeUtf8Rune(span[i..]);
            if (Rune.IsWhiteSpace(new Rune(cp)))
            {
                if (start >= 0)
                {
                    if (res.Count == max)
                        break;
                    thread.Step();
                    thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(i - start), fnName);
                    res.Add(StarlarkString.FromUtf8Bytes(span[start..i]));
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = i;
            }
            i += sz;
        }

        if (start >= 0)
        {
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(span.Length - start), fnName);
            res.Add(StarlarkString.FromUtf8Bytes(span[start..]));
        }
        return res;
    }

    private static List<IStarlarkValue> SplitWhitespaceRightBytes(StarlarkThread thread, ReadOnlySpan<byte> span, int max, string fnName)
    {
        thread.Step(StarlarkThread.BulkStepCost(span.Length));
        thread.ChargeAlloc(AllocCost.ListBaseBytes, fnName);
        var res = new List<IStarlarkValue>(Math.Min(max, 64) + 1);
        var end = -1;
        var i = span.Length;

        while (i > 0)
        {
            var (cp, sz) = StarlarkString.DecodeLastUtf8Rune(span[..i]);
            if (Rune.IsWhiteSpace(new Rune(cp)))
            {
                if (end >= 0)
                {
                    if (res.Count == max)
                        break;
                    thread.Step();
                    thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(end - i), fnName);
                    res.Add(StarlarkString.FromUtf8Bytes(span[i..end]));
                    end = -1;
                }
            }
            else if (end < 0)
            {
                end = i;
            }
            i -= sz;
        }

        if (end >= 0)
        {
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(end), fnName);
            res.Add(StarlarkString.FromUtf8Bytes(span[..end]));
        }
        res.Reverse();
        return res;
    }

    private static IStarlarkValue StringSplitLines(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StringSplitLinesSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StringSplitLinesSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 1);
        var keepEnds = args.Length == 1 && ExpectBool(fnName, 1, args[0]);

        var bytes = ((StarlarkString)receiver!).Utf8Bytes;
        thread.Step(StarlarkThread.BulkStepCost(bytes.Length));
        thread.ChargeAlloc(AllocCost.ListBaseBytes, "splitlines");
        var list = new List<IStarlarkValue>();
        var i = 0;

        while (i < bytes.Length)
        {
            thread.Step();
            var lineStart = i;
            while (i < bytes.Length && bytes[i] is not ((byte)'\n' or (byte)'\r'))
                i++;

            var lineEnd = i;
            if (i < bytes.Length)
            {
                if (bytes[i] == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')
                    i += 2;
                else
                    i++;
            }

            var sliceEnd = keepEnds ? i : lineEnd;
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(sliceEnd - lineStart), "splitlines");
            list.Add(StarlarkString.FromUtf8Bytes(bytes[lineStart..sliceEnd]));
        }

        return StarlarkList.FromOwned(list);
    }

    // -----------------------------------------------------------------------
    // set methods
    // -----------------------------------------------------------------------

    private static IStarlarkValue SetAdd(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetAddSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetAddSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var elem = args[0];
        var recv = (StarlarkSet)receiver!;
        try
        {
            recv.Insert(elem, thread, "set.add");
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue SetClear(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetClearSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetClearSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkSet)receiver!;
        if (recv.Len > 0)
        {
            try
            {
                recv.Ht.Clear(thread);
            }
            catch (StarlarkEvalException ex) when (thread.CancelReason is null)
            {
                throw NameErr(fnName, ex.Message, ex);
            }
        }
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue SetDifference(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetDifferenceSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetDifferenceSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var other = ExpectIterable(fnName, 1, args[0]);
        using var iter = other.Iterate();
        try
        {
            return ((StarlarkSet)receiver!).Difference(iter, thread, "set.difference");
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    private static IStarlarkValue SetIntersection(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetIntersectionSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetIntersectionSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var other = ExpectIterable(fnName, 1, args[0]);
        using var iter = other.Iterate();
        try
        {
            return ((StarlarkSet)receiver!).Intersection(iter, thread, "set.intersection");
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    private static IStarlarkValue SetIsSubset(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetIsSubsetSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetIsSubsetSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var other = ExpectIterable(fnName, 1, args[0]);
        using var iter = new SteppingIterator(thread, other.Iterate());
        try
        {
            return StarlarkBool.Of(((StarlarkSet)receiver!).IsSubset(iter, thread));
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    private static IStarlarkValue SetIsSuperset(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetIsSupersetSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetIsSupersetSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var other = ExpectIterable(fnName, 1, args[0]);
        using var iter = new SteppingIterator(thread, other.Iterate());
        try
        {
            return StarlarkBool.Of(((StarlarkSet)receiver!).IsSuperset(iter, thread));
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    private static IStarlarkValue SetDiscard(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetDiscardSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetDiscardSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var k = args[0];
        try
        {
            ((StarlarkSet)receiver!).Ht.TryDelete(k, out _, thread);
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue SetPop(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetPopSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetPopSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 0, 0);
        var recv = (StarlarkSet)receiver!;
        if (!recv.Ht.TryFirst(out var k))
            throw NameErr(fnName, "empty set");

        try
        {
            recv.Ht.TryDelete(k, out _, thread);
            return k;
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    private static IStarlarkValue SetRemove(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetRemoveSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetRemoveSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var k = args[0];
        try
        {
            if (((StarlarkSet)receiver!).Ht.TryDelete(k, out _, thread))
                return StarlarkNone.Instance;
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
        throw NameErr(fnName, "missing key");
    }

    private static IStarlarkValue SetSymmetricDifference(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SetSymmetricDifferenceSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SetSymmetricDifferenceSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        CheckPositionalAritySpan(fnName, args, kwargs, 1, 1);
        var other = ExpectIterable(fnName, 1, args[0]);
        using var iter = other.Iterate();
        try
        {
            return ((StarlarkSet)receiver!).SymmetricDifference(iter, thread, "set.symmetric_difference");
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(fnName, ex.Message, ex);
        }
    }

    private static IStarlarkValue SetUnion(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var recv = (StarlarkSet)b.Receiver!;
        thread.ChargeAlloc(AllocCost.HashTableBaseBytes, "set.union");
        var copy = new StarlarkSet();
        for (var e = recv.Ht.Head; e is not null; e = e.Next)
        {
            thread.Step();
            copy.Insert(e.Key, thread, "set.union");
        }

        try
        {
            SetUpdateImpl(thread, copy, args, kwargs);
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(b, ex.Message, ex);
        }
        return copy;
    }

    private static IStarlarkValue SetUpdate(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        try
        {
            SetUpdateImpl(thread, (StarlarkSet)b.Receiver!, args, kwargs);
        }
        catch (StarlarkEvalException ex) when (thread.CancelReason is null)
        {
            throw NameErr(b, ex.Message, ex);
        }
        return StarlarkNone.Instance;
    }

    private static void SetUpdateImpl(
        StarlarkThread thread,
        StarlarkSet s,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (kwargs.Count > 0)
            throw new StarlarkEvalException("does not accept keyword arguments");

        for (var i = 0; i < args.Len; i++)
        {
            var arg = args.Index(i);
            if (arg is not IIterable iterable)
                throw new StarlarkEvalException($"argument #{i + 1} is not iterable: {arg.TypeName}");

            var syntheticInts = iterable is ISyntheticIntIterable;
            using var iter = iterable.Iterate();
            while (iter.Next(out var x))
            {
                thread.Step();
                CheckIteratedInt(thread, x, syntheticInts, "set");
                s.Insert(x, thread, "set");
            }
        }
    }
}