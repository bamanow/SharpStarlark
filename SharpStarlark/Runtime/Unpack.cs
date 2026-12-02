using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SharpStarlark.Internal;

namespace SharpStarlark.Runtime;

/// <summary>
/// Custom argument unpacking target for <see cref="Unpack.Args"/> and <see cref="Unpack.PositionalArgs"/>
/// (ported from starlark.Unpacker in go.starlark.net/starlark/unpack.go).
/// </summary>
public interface IUnpacker
{
    void Unpack(IStarlarkValue v);
}

/// <summary>
/// Typed mutable container used to receive unpacked Starlark arguments without boxing primitives.
/// </summary>
public sealed class ArgBox<T>(T defaultValue = default!) : IUnpacker
{
    public T Value { get; set; } = defaultValue;

    public void Unpack(IStarlarkValue v)
    {
        if (typeof(T) == typeof(IStarlarkValue))
        {
            Value = (T)v;
            return;
        }

        if (typeof(T) == typeof(string))
        {
            if (v is not StarlarkString sv)
                throw new StarlarkEvalException($"got {v.TypeName}, want string");
            var s = sv.Value;
            Value = Unsafe.As<string, T>(ref s);
            return;
        }

        if (typeof(T) == typeof(bool))
        {
            if (v is not StarlarkBool bv)
                throw new StarlarkEvalException($"got {v.TypeName}, want bool");
            var b = bv.Value;
            Value = Unsafe.As<bool, T>(ref b);
            return;
        }

        if (typeof(T) == typeof(int))
        {
            var i64 = UnpackSignedInt(v, int.MinValue, int.MaxValue, 32);
            var i32 = (int)i64;
            Value = Unsafe.As<int, T>(ref i32);
            return;
        }

        if (typeof(T) == typeof(long))
        {
            var i64 = UnpackSignedInt(v, long.MinValue, long.MaxValue, 64);
            Value = Unsafe.As<long, T>(ref i64);
            return;
        }

        if (typeof(T) == typeof(uint))
        {
            var i64 = UnpackUnsignedInt(v, uint.MaxValue, 32);
            var u32 = (uint)i64;
            Value = Unsafe.As<uint, T>(ref u32);
            return;
        }

        if (typeof(T) == typeof(ulong))
        {
            if (v is not StarlarkInt iv)
                throw new StarlarkEvalException($"got {v.TypeName}, want int");
            if (!iv.TryToUInt64(out var u64))
                throw new StarlarkEvalException($"{iv} out of range (want value in unsigned 64-bit range)");
            Value = Unsafe.As<ulong, T>(ref u64);
            return;
        }

        if (typeof(T) == typeof(short))
        {
            var i64 = UnpackSignedInt(v, short.MinValue, short.MaxValue, 16);
            var i16 = (short)i64;
            Value = Unsafe.As<short, T>(ref i16);
            return;
        }

        if (typeof(T) == typeof(ushort))
        {
            var i64 = UnpackUnsignedInt(v, ushort.MaxValue, 16);
            var u16 = (ushort)i64;
            Value = Unsafe.As<ushort, T>(ref u16);
            return;
        }

        if (typeof(T) == typeof(sbyte))
        {
            var i64 = UnpackSignedInt(v, sbyte.MinValue, sbyte.MaxValue, 8);
            var i8 = (sbyte)i64;
            Value = Unsafe.As<sbyte, T>(ref i8);
            return;
        }

        if (typeof(T) == typeof(byte))
        {
            var i64 = UnpackUnsignedInt(v, byte.MaxValue, 8);
            var u8 = (byte)i64;
            Value = Unsafe.As<byte, T>(ref u8);
            return;
        }

        if (typeof(T) == typeof(double))
        {
            if (v is not StarlarkFloat fv)
                throw new StarlarkEvalException($"got {v.TypeName}, want float");
            var d = fv.Value;
            Value = Unsafe.As<double, T>(ref d);
            return;
        }

        if (v is T typed)
        {
            Value = typed;
            return;
        }

        throw new StarlarkEvalException($"got {v.TypeName}, want {ExpectedTypeName(typeof(T))}");
    }

    private static long UnpackSignedInt(IStarlarkValue v, long min, long max, int bits)
    {
        if (v is not StarlarkInt iv)
            throw new StarlarkEvalException($"got {v.TypeName}, want int");
        if (!iv.TryToInt64(out var i64) || i64 < min || i64 > max)
            throw new StarlarkEvalException($"{iv} out of range (want value in signed {bits}-bit range)");
        return i64;
    }

    private static long UnpackUnsignedInt(IStarlarkValue v, long max, int bits)
    {
        if (v is not StarlarkInt iv)
            throw new StarlarkEvalException($"got {v.TypeName}, want int");
        if (!iv.TryToInt64(out var i64) || i64 < 0 || i64 > max)
            throw new StarlarkEvalException($"{iv} out of range (want value in unsigned {bits}-bit range)");
        return i64;
    }

    private static string ExpectedTypeName(Type type)
    {
        if (type == typeof(StarlarkString)) return "string";
        if (type == typeof(StarlarkInt)) return "int";
        if (type == typeof(StarlarkFloat)) return "float";
        if (type == typeof(StarlarkBool)) return "bool";
        if (type == typeof(StarlarkBytes)) return "bytes";
        if (type == typeof(StarlarkList)) return "list";
        if (type == typeof(StarlarkTuple)) return "tuple";
        if (type == typeof(StarlarkDict)) return "dict";
        if (type == typeof(StarlarkSet)) return "set";
        if (type == typeof(IIterable)) return "iterable";
        if (type == typeof(ISequence)) return "sequence";
        if (type == typeof(ICallable)) return "callable";
        if (type == typeof(IMapping) || type == typeof(IIterableMapping)) return "mapping";
        if (type == typeof(IHasAttrs)) return "object with attributes";
        return type.Name;
    }
}

/// <summary>
/// Helpers for unpacking positional and keyword arguments in Starlark built-in functions
/// (ported from go.starlark.net/starlark/unpack.go).
/// </summary>
public static class Unpack
{
    /// <summary>
    /// Unpacks positional and keyword arguments into the specified <paramref name="pairs"/>.
    /// Parameter names ending with <c>"?"</c> are optional; names ending with <c>"??"</c> are optional
    /// and treat an explicit <c>None</c> argument as omitted.
    /// </summary>
    public static void Args(
        string fnName,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        params ReadOnlySpan<(string Name, IUnpacker Target)> pairs)
    {
        if (kwargs is (string, IStarlarkValue)[] kwArr)
        {
            ArgsSpan(fnName, args.Elems, kwArr, pairs);
            return;
        }

        if (kwargs.Count == 0)
        {
            ArgsSpan(fnName, args.Elems, ReadOnlySpan<(string, IStarlarkValue)>.Empty, pairs);
            return;
        }

        var nparams = pairs.Length;
        if (args.Len > nparams)
            throw new StarlarkEvalException($"{fnName}: got {args.Len} arguments, want at most {nparams}");

        Span<bool> defined = nparams <= 64
            ? stackalloc bool[nparams]
            : new bool[nparams];

        for (var i = 0; i < args.Len; i++)
        {
            defined[i] = true;
            var paramName = ParseParamName(pairs[i].Name, out _, out var allowNone);
            var arg = args.Index(i);
            if (allowNone && arg is StarlarkNone)
                continue;

            UnpackNamed(fnName, paramName, arg, pairs[i].Target);
        }

        for (var k = 0; k < kwargs.Count; k++)
        {
            var (kwName, kwVal) = kwargs[k];
            BindKeywordArg(fnName, kwName, kwVal, pairs, defined);
        }

        VerifyRequiredArgs(fnName, args.Len, pairs, defined);
    }

    internal static void ArgsSpan(
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        scoped ReadOnlySpan<(string Name, IUnpacker Target)> pairs)
    {
        var nparams = pairs.Length;
        if (args.Length > nparams)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most {nparams}");

        Span<bool> defined = nparams <= 64
            ? stackalloc bool[nparams]
            : new bool[nparams];

        for (var i = 0; i < args.Length; i++)
        {
            defined[i] = true;
            var paramName = ParseParamName(pairs[i].Name, out _, out var allowNone);
            var arg = args[i];
            if (allowNone && arg is StarlarkNone)
                continue;

            UnpackNamed(fnName, paramName, arg, pairs[i].Target);
        }

        for (var k = 0; k < kwargs.Length; k++)
        {
            var (kwName, kwVal) = kwargs[k];
            BindKeywordArg(fnName, kwName, kwVal, pairs, defined);
        }

        VerifyRequiredArgs(fnName, args.Length, pairs, defined);
    }

    private static void BindKeywordArg(
        string fnName,
        string kwName,
        IStarlarkValue kwVal,
        scoped ReadOnlySpan<(string Name, IUnpacker Target)> pairs,
        scoped Span<bool> defined)
    {
        var nparams = pairs.Length;
        var kwSpan = kwName.AsSpan();
        var matchIdx = -1;
        var matchAllowNone = false;
        ReadOnlySpan<char> matchName = default;

        for (var i = 0; i < nparams; i++)
        {
            var paramName = ParseParamName(pairs[i].Name, out _, out var allowNone);
            if (paramName.Equals(kwSpan, StringComparison.Ordinal))
            {
                matchIdx = i;
                matchAllowNone = allowNone;
                matchName = paramName;
                break;
            }
        }

        if (matchIdx < 0)
        {
            var paramNames = new string[nparams];
            for (var i = 0; i < nparams; i++)
                paramNames[i] = ParseParamName(pairs[i].Name, out _, out _).ToString();

            var hint = Spell.Nearest(kwName, paramNames);
            var suffix = hint.Length > 0 ? $" (did you mean {hint}?)" : "";
            throw new StarlarkEvalException($"{fnName}: unexpected keyword argument {kwName}{suffix}");
        }

        if (defined[matchIdx])
            throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {kwName}");

        defined[matchIdx] = true;
        if (matchAllowNone && kwVal is StarlarkNone)
            return;

        UnpackNamed(fnName, matchName, kwVal, pairs[matchIdx].Target);
    }

    private static void VerifyRequiredArgs(
        string fnName,
        int posCount,
        scoped ReadOnlySpan<(string Name, IUnpacker Target)> pairs,
        scoped ReadOnlySpan<bool> defined)
    {
        for (var i = posCount; i < pairs.Length; i++)
        {
            var paramName = ParseParamName(pairs[i].Name, out var isOptional, out _);
            if (isOptional)
                break;

            if (!defined[i])
                throw new StarlarkEvalException($"{fnName}: missing argument for {paramName}");
        }
    }

    /// <summary>
    /// Unpacks strictly positional arguments into <paramref name="targets"/>, requiring at least
    /// <paramref name="minArgs"/> arguments and rejecting any keyword arguments.
    /// </summary>
    public static void PositionalArgs(
        string fnName,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        int minArgs,
        params ReadOnlySpan<IUnpacker> targets)
    {
        if (kwargs.Count > 0)
            throw new StarlarkEvalException($"{fnName}: unexpected keyword arguments");

        PositionalArgsSpan(fnName, args.Elems, ReadOnlySpan<(string, IStarlarkValue)>.Empty, minArgs, targets);
    }

    internal static void PositionalArgsSpan(
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        int minArgs,
        scoped ReadOnlySpan<IUnpacker> targets)
    {
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException($"{fnName}: unexpected keyword arguments");

        var max = targets.Length;
        if (args.Length > max)
        {
            var atMost = minArgs < max ? "at most " : "";
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want {atMost}{max}");
        }

        if (args.Length < minArgs)
        {
            var atLeast = minArgs < max ? "at least " : "";
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want {atLeast}{minArgs}");
        }

        for (var i = 0; i < args.Length; i++)
        {
            try
            {
                targets[i].Unpack(args[i]);
            }
            catch (StarlarkEvalException ex)
            {
                throw new StarlarkEvalException($"{fnName}: for parameter {i + 1}: {ex.Message}", ex);
            }
        }
    }

    private static void UnpackNamed(string fnName, ReadOnlySpan<char> paramName, IStarlarkValue arg, IUnpacker target)
    {
        try
        {
            target.Unpack(arg);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: {ex.Message}", ex);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> ParseParamName(string rawName, out bool isOptional, out bool allowNone)
    {
        var span = rawName.AsSpan();
        if (span.Length >= 2 && span[^1] == '?' && span[^2] == '?')
        {
            isOptional = true;
            allowNone = true;
            return span[..^2];
        }

        if (span.Length >= 1 && span[^1] == '?')
        {
            isOptional = true;
            allowNone = false;
            return span[..^1];
        }

        isOptional = false;
        allowNone = false;
        return span;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string ExpectString(string fnName, string paramName, IStarlarkValue v) =>
        v is StarlarkString s
            ? s.Value
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: got {v.TypeName}, want string");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StarlarkString ExpectStarlarkString(string fnName, string paramName, IStarlarkValue v) =>
        v is StarlarkString s
            ? s
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: got {v.TypeName}, want string");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ExpectBool(string fnName, string paramName, IStarlarkValue v) =>
        v is StarlarkBool b
            ? b.Value
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: got {v.TypeName}, want bool");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StarlarkInt ExpectStarlarkInt(string fnName, string paramName, IStarlarkValue v) =>
        v is StarlarkInt iv
            ? iv
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: got {v.TypeName}, want int");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ExpectInt32(string fnName, string paramName, IStarlarkValue v)
    {
        if (v is not StarlarkInt iv)
            throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: got {v.TypeName}, want int");
        if (!iv.TryToInt64(out var i64) || i64 < int.MinValue || i64 > int.MaxValue)
            throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: {iv} out of range (want value in signed 32-bit range)");
        return (int)i64;
    }

    internal static StarlarkEvalException UnexpectedKwarg(string fnName, string kwName, string[] validNames)
    {
        var hint = Spell.Nearest(kwName, validNames);
        var suffix = hint.Length > 0 ? $" (did you mean {hint}?)" : "";
        return new StarlarkEvalException($"{fnName}: unexpected keyword argument {kwName}{suffix}");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static IStarlarkValue UnpackOneRequired(
        string fnName,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        string paramName,
        string[] paramNames)
    {
        if (kwargs.Count == 0 && args.Len == 1)
            return args.Index(0);
        if (kwargs is (string, IStarlarkValue)[] kwArr)
            return UnpackOneRequiredSpan(fnName, args.Elems, kwArr, paramName, paramNames);

        if (args.Len > 1)
            throw new StarlarkEvalException($"{fnName}: got {args.Len} arguments, want at most 1");

        IStarlarkValue? val = null;
        var hasVal = false;
        if (args.Len == 1)
        {
            hasVal = true;
            val = args.Index(0);
        }

        for (var i = 0; i < kwargs.Count; i++)
        {
            var (k, v) = kwargs[i];
            if (!string.Equals(k, paramName, StringComparison.Ordinal))
                throw UnexpectedKwarg(fnName, k, paramNames);
            if (hasVal)
                throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {paramName}");
            hasVal = true;
            val = v;
        }

        if (!hasVal)
            throw new StarlarkEvalException($"{fnName}: missing argument for {paramName}");

        return val!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static IStarlarkValue UnpackOneRequiredSpan(
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        string paramName,
        string[] paramNames)
    {
        if (kwargs.IsEmpty && args.Length == 1)
            return args[0];

        if (args.Length > 1)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 1");

        IStarlarkValue? val = null;
        var hasVal = false;
        if (args.Length == 1)
        {
            hasVal = true;
            val = args[0];
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (!string.Equals(k, paramName, StringComparison.Ordinal))
                throw UnexpectedKwarg(fnName, k, paramNames);
            if (hasVal)
                throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {paramName}");
            hasVal = true;
            val = v;
        }

        if (!hasVal)
            throw new StarlarkEvalException($"{fnName}: missing argument for {paramName}");

        return val!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (IStarlarkValue First, IStarlarkValue Second) UnpackTwoRequired(
        string fnName,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        string name0,
        string name1,
        string[] paramNames)
    {
        if (kwargs.Count == 0 && args.Len == 2)
            return (args.Index(0), args.Index(1));
        if (kwargs is (string, IStarlarkValue)[] kwArr)
            return UnpackTwoRequiredSpan(fnName, args.Elems, kwArr, name0, name1, paramNames);

        if (args.Len > 2)
            throw new StarlarkEvalException($"{fnName}: got {args.Len} arguments, want at most 2");

        IStarlarkValue? v0 = null;
        IStarlarkValue? v1 = null;
        var has0 = false;
        var has1 = false;

        if (args.Len >= 1)
        {
            has0 = true;
            v0 = args.Index(0);
            if (args.Len == 2)
            {
                has1 = true;
                v1 = args.Index(1);
            }
        }

        for (var i = 0; i < kwargs.Count; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, name0, StringComparison.Ordinal))
            {
                if (has0)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {name0}");
                has0 = true;
                v0 = v;
            }
            else if (string.Equals(k, name1, StringComparison.Ordinal))
            {
                if (has1)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {name1}");
                has1 = true;
                v1 = v;
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, paramNames);
            }
        }

        if (!has0)
            throw new StarlarkEvalException($"{fnName}: missing argument for {name0}");
        if (!has1)
            throw new StarlarkEvalException($"{fnName}: missing argument for {name1}");

        return (v0!, v1!);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (IStarlarkValue First, IStarlarkValue Second) UnpackTwoRequiredSpan(
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        string name0,
        string name1,
        string[] paramNames)
    {
        if (kwargs.IsEmpty && args.Length == 2)
            return (args[0], args[1]);

        if (args.Length > 2)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 2");

        IStarlarkValue? v0 = null;
        IStarlarkValue? v1 = null;
        var has0 = false;
        var has1 = false;

        if (args.Length >= 1)
        {
            has0 = true;
            v0 = args[0];
            if (args.Length == 2)
            {
                has1 = true;
                v1 = args[1];
            }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, name0, StringComparison.Ordinal))
            {
                if (has0)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {name0}");
                has0 = true;
                v0 = v;
            }
            else if (string.Equals(k, name1, StringComparison.Ordinal))
            {
                if (has1)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {name1}");
                has1 = true;
                v1 = v;
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, paramNames);
            }
        }

        if (!has0)
            throw new StarlarkEvalException($"{fnName}: missing argument for {name0}");
        if (!has1)
            throw new StarlarkEvalException($"{fnName}: missing argument for {name1}");

        return (v0!, v1!);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (IStarlarkValue First, IStarlarkValue? Second) UnpackOneRequiredOneOptional(
        string fnName,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs,
        string name0,
        string name1,
        string[] paramNames)
    {
        if (kwargs.Count == 0)
        {
            if (args.Len == 1)
                return (args.Index(0), null);
            if (args.Len == 2)
                return (args.Index(0), args.Index(1));
        }

        if (kwargs is (string, IStarlarkValue)[] kwArr)
            return UnpackOneRequiredOneOptionalSpan(fnName, args.Elems, kwArr, name0, name1, paramNames);

        if (args.Len > 2)
            throw new StarlarkEvalException($"{fnName}: got {args.Len} arguments, want at most 2");

        IStarlarkValue? v0 = null;
        IStarlarkValue? v1 = null;
        var has0 = false;
        var has1 = false;

        if (args.Len >= 1)
        {
            has0 = true;
            v0 = args.Index(0);
            if (args.Len == 2)
            {
                has1 = true;
                v1 = args.Index(1);
            }
        }

        for (var i = 0; i < kwargs.Count; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, name0, StringComparison.Ordinal))
            {
                if (has0)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {name0}");
                has0 = true;
                v0 = v;
            }
            else if (string.Equals(k, name1, StringComparison.Ordinal))
            {
                if (has1)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {name1}");
                has1 = true;
                v1 = v;
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, paramNames);
            }
        }

        if (!has0)
            throw new StarlarkEvalException($"{fnName}: missing argument for {name0}");

        return (v0!, has1 ? v1 : null);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (IStarlarkValue First, IStarlarkValue? Second) UnpackOneRequiredOneOptionalSpan(
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        string name0,
        string name1,
        string[] paramNames)
    {
        if (kwargs.IsEmpty)
        {
            if (args.Length == 1)
                return (args[0], null);
            if (args.Length == 2)
                return (args[0], args[1]);
        }

        if (args.Length > 2)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 2");

        IStarlarkValue? v0 = null;
        IStarlarkValue? v1 = null;
        var has0 = false;
        var has1 = false;

        if (args.Length >= 1)
        {
            has0 = true;
            v0 = args[0];
            if (args.Length == 2)
            {
                has1 = true;
                v1 = args[1];
            }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, name0, StringComparison.Ordinal))
            {
                if (has0)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {name0}");
                has0 = true;
                v0 = v;
            }
            else if (string.Equals(k, name1, StringComparison.Ordinal))
            {
                if (has1)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument {name1}");
                has1 = true;
                v1 = v;
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, paramNames);
            }
        }

        if (!has0)
            throw new StarlarkEvalException($"{fnName}: missing argument for {name0}");

        return (v0!, has1 ? v1 : null);
    }
}