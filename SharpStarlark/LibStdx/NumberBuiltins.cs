using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using SharpStarlark.Runtime;

namespace SharpStarlark.Lib;

/// <summary>
/// Locale-independent, deterministic numeric formatting, safe parsing, and exact base-10 decimal helpers:
/// <c>format_int</c>, <c>format_number</c>, <c>try_int</c>, <c>try_float</c>,
/// <c>try_decimal</c>, <c>dec_add</c>, <c>dec_sub</c>, <c>dec_mul</c>, <c>dec_div</c>,
/// <c>dec_round</c>, <c>dec_abs</c>, and <c>dec_cmp</c>.
/// </summary>
public static class NumberBuiltins
{
    private const string MaxWidthLocalKey = "number.max_width";
    private const string MaxDecimalsLocalKey = "number.max_decimals";
    private const string MaxDigitsLocalKey = "number.max_digits";

    private const string UpperDigits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string LowerDigits = "0123456789abcdefghijklmnopqrstuvwxyz";
    private const long ScaleSentinelLimit = long.MaxValue / 4;

    private static readonly StarlarkString ZeroString = StarlarkString.Of("0");
    private static readonly BigInteger MaxUInt64Big = new(ulong.MaxValue);
    private static readonly string[] FormatIntParams = ["val", "width", "fill", "base", "upper"];
    private static readonly string[] FormatNumberParams = ["val", "decimals", "dec_sep", "thousands_sep", "rounding"];
    private static readonly string[] TryValDefaultParams = ["val", "default"];
    private static readonly string[] AbParams = ["a", "b"];
    private static readonly string[] DecDivParams = ["a", "b", "decimals", "rounding"];
    private static readonly string[] DecRoundParams = ["val", "decimals", "rounding"];
    private static readonly string[] ValParams = ["val"];

    /// <summary>
    /// Default maximum allowed target width for <c>format_int</c>
    /// when no per-thread limit is configured via <see cref="SetMaxWidth"/>.
    /// </summary>
    public const int DefaultMaxWidth = 10_000;

    /// <summary>
    /// Default maximum allowed decimal places for <c>format_number</c>, <c>dec_div</c>, and <c>dec_round</c>
    /// when no per-thread limit is configured via <see cref="SetMaxDecimals"/>.
    /// </summary>
    public const int DefaultMaxDecimals = 100;

    /// <summary>
    /// Default maximum plain base-10 digit count permitted for exact decimal helpers (<c>try_decimal</c>,
    /// <c>dec_*</c>) and <c>format_number</c> (across int, float, and string inputs).
    /// </summary>
    public const int DefaultMaxDigits = 1_000;

    /// <summary>
    /// Sets or clears a thread-local maximum width for <c>format_int</c>.
    /// </summary>
    public static void SetMaxWidth(StarlarkThread thread, int? maxWidth)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (maxWidth.HasValue)
            ArgumentOutOfRangeException.ThrowIfNegative(maxWidth.Value, nameof(maxWidth));
        thread.SetLocal(MaxWidthLocalKey, maxWidth);
    }

    /// <summary>
    /// Gets the effective maximum width for <paramref name="thread"/>.
    /// </summary>
    public static int GetMaxWidth(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(MaxWidthLocalKey, out var val)
            ? (val is int w ? w : DefaultMaxWidth)
            : (thread.Config?.NumberMaxWidth ?? DefaultMaxWidth);
    }

    /// <summary>
    /// Sets or clears a thread-local maximum decimal precision for <c>format_number</c>, <c>dec_div</c>, and <c>dec_round</c>.
    /// </summary>
    public static void SetMaxDecimals(StarlarkThread thread, int? maxDecimals)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (maxDecimals.HasValue)
            ArgumentOutOfRangeException.ThrowIfNegative(maxDecimals.Value, nameof(maxDecimals));
        thread.SetLocal(MaxDecimalsLocalKey, maxDecimals);
    }

    /// <summary>
    /// Gets the effective maximum decimal precision for <paramref name="thread"/>.
    /// </summary>
    public static int GetMaxDecimals(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(MaxDecimalsLocalKey, out var val)
            ? (val is int d ? d : DefaultMaxDecimals)
            : (thread.Config?.NumberMaxDecimals ?? DefaultMaxDecimals);
    }

    /// <summary>
    /// Sets or clears a thread-local maximum base-10 digit count for exact decimal helpers (<c>try_decimal</c>,
    /// <c>dec_*</c>) and <c>format_number</c>.
    /// </summary>
    public static void SetMaxDigits(StarlarkThread thread, int? maxDigits)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (maxDigits.HasValue)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDigits.Value, nameof(maxDigits));
        thread.SetLocal(MaxDigitsLocalKey, maxDigits);
    }

    /// <summary>
    /// Gets the effective maximum base-10 digit count for <paramref name="thread"/>.
    /// </summary>
    public static int GetMaxDigits(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(MaxDigitsLocalKey, out var val)
            ? (val is int d ? d : DefaultMaxDigits)
            : (thread.Config?.NumberMaxDigits ?? DefaultMaxDigits);
    }

    /// <summary>
    /// Optional <c>number</c> module exposing all helpers as attributes (e.g. <c>number.format_number(...)</c>).
    /// </summary>
    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule("number", CreateDictionary());
        module.Freeze();
        return module;
    }

    /// <summary>
    /// Registers all numeric and decimal helpers directly into a predeclared <see cref="StringDict"/>
    /// so leaf expressions can call them without <c>load()</c>.
    /// </summary>
    public static void RegisterGlobals(StringDict target)
    {
        ArgumentNullException.ThrowIfNull(target);
        foreach (var name in Module.AttrNames())
        {
            var fn = Module.Attr(name);
            if (fn is not null)
                target[name] = fn;
        }
    }

    private static Dictionary<string, IStarlarkValue> CreateDictionary() => new(StringComparer.Ordinal)
    {
        ["format_int"] = new StarlarkBuiltin("format_int", FormatInt, FormatIntSpan),
        ["format_number"] = new StarlarkBuiltin("format_number", FormatNumber, FormatNumberSpan),
        ["try_int"] = new StarlarkBuiltin("try_int", TryInt, TryIntSpan),
        ["try_float"] = new StarlarkBuiltin("try_float", TryFloat, TryFloatSpan),
        ["try_decimal"] = new StarlarkBuiltin("try_decimal", TryDecimal, TryDecimalSpan),
        ["dec_add"] = new StarlarkBuiltin("dec_add", DecAdd, DecAddSpan),
        ["dec_sub"] = new StarlarkBuiltin("dec_sub", DecSub, DecSubSpan),
        ["dec_mul"] = new StarlarkBuiltin("dec_mul", DecMul, DecMulSpan),
        ["dec_div"] = new StarlarkBuiltin("dec_div", DecDiv, DecDivSpan),
        ["dec_round"] = new StarlarkBuiltin("dec_round", DecRound, DecRoundSpan),
        ["dec_abs"] = new StarlarkBuiltin("dec_abs", DecAbs, DecAbsSpan),
        ["dec_cmp"] = new StarlarkBuiltin("dec_cmp", DecCmp, DecCmpSpan),
    };

    private static ReadOnlySpan<(string Key, IStarlarkValue Value)> KwargsAsSpan(
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (kwargs.Count == 0)
            return [];
        if (kwargs is (string, IStarlarkValue)[] arr)
            return arr;
        if (kwargs is List<(string, IStarlarkValue)> list)
            return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

        var copy = new (string, IStarlarkValue)[kwargs.Count];
        for (var i = 0; i < copy.Length; i++)
            copy[i] = kwargs[i];
        return copy;
    }

    // -----------------------------------------------------------------------
    // format_int(val, width=0, fill="0", base=10, upper=True)
    // -----------------------------------------------------------------------
    public static IStarlarkValue FormatInt(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        FormatIntSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue FormatIntSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 5)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 5");

        StarlarkInt? val = null;
        var width = 0;
        var fillStr = "0";
        var radix = 10;
        var upper = true;
        var assignedMask = 0;

        if (args.Length >= 1)
        {
            assignedMask |= 1 << 0;
            val = Unpack.ExpectStarlarkInt(fnName, "val", args[0]);
            if (args.Length >= 2) { assignedMask |= 1 << 1; width = Unpack.ExpectInt32(fnName, "width", args[1]); }
            if (args.Length >= 3) { assignedMask |= 1 << 2; fillStr = Unpack.ExpectString(fnName, "fill", args[2]); }
            if (args.Length >= 4) { assignedMask |= 1 << 3; radix = Unpack.ExpectInt32(fnName, "base", args[3]); }
            if (args.Length == 5) { assignedMask |= 1 << 4; upper = Unpack.ExpectBool(fnName, "upper", args[4]); }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            switch (k)
            {
                case "val":
                    if ((assignedMask & (1 << 0)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument val");
                    assignedMask |= 1 << 0;
                    val = Unpack.ExpectStarlarkInt(fnName, "val", v);
                    break;
                case "width":
                    if ((assignedMask & (1 << 1)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument width");
                    assignedMask |= 1 << 1;
                    width = Unpack.ExpectInt32(fnName, "width", v);
                    break;
                case "fill":
                    if ((assignedMask & (1 << 2)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument fill");
                    assignedMask |= 1 << 2;
                    fillStr = Unpack.ExpectString(fnName, "fill", v);
                    break;
                case "base":
                    if ((assignedMask & (1 << 3)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument base");
                    assignedMask |= 1 << 3;
                    radix = Unpack.ExpectInt32(fnName, "base", v);
                    break;
                case "upper":
                    if ((assignedMask & (1 << 4)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument upper");
                    assignedMask |= 1 << 4;
                    upper = Unpack.ExpectBool(fnName, "upper", v);
                    break;
                default:
                    throw Unpack.UnexpectedKwarg(fnName, k, FormatIntParams);
            }
        }

        if ((assignedMask & 1) == 0)
            throw new StarlarkEvalException($"{fnName}: missing argument for val");

        thread.Step();

        if (radix is < 2 or > 36)
            throw new StarlarkEvalException($"{fnName}: base must be between 2 and 36 (got {radix})");

        if (width < 0)
            throw new StarlarkEvalException($"{fnName}: width must be non-negative (got {width})");

        var maxWidth = GetMaxWidth(thread);
        if (width > maxWidth)
        {
            throw new StarlarkEvalException(
                $"{fnName}: width {width} exceeds maximum allowed ({maxWidth})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }
        if (fillStr.Length == 0 ||
            Rune.DecodeFromUtf16(fillStr, out _, out var consumed) != OperationStatus.Done ||
            consumed != fillStr.Length)
        {
            throw new StarlarkEvalException($"{fnName}: fill must be a single Unicode character");
        }

        var big = val!.ToBigInteger();
        var isNeg = big.Sign < 0;
        var abs = BigInteger.Abs(big);

        if (!abs.IsZero)
        {
            var estDigits = (long)Math.Floor((abs.GetBitLength() - 1) / Math.Log2(radix)) + 1;
            thread.CheckAlloc(AllocCost.StringBytes(AllocCost.SaturatingAdd(estDigits, isNeg ? 1 : 0)), fnName);
        }

        var digits = FormatBigIntBase(thread, abs, radix, upper, fnName);

        var totalChars = digits.Length + (isNeg ? 1 : 0);
        var padCount = width - totalChars;

        if (padCount <= 0)
        {
            thread.ChargeAlloc(AllocCost.StringBytes(totalChars), fnName);
            return StarlarkString.Of(isNeg ? "-" + digits : digits);
        }

        var padWork = AllocCost.SaturatingMul(padCount, fillStr.Length);
        if (padWork >= 64)
            thread.Step((ulong)(padWork / 64));

        var estimatedBytes = AllocCost.SaturatingAdd(
            totalChars,
            AllocCost.SaturatingMul(padCount, Encoding.UTF8.GetByteCount(fillStr)));
        thread.ChargeAlloc(AllocCost.StringBytes(estimatedBytes), fnName);

        var sb = new StringBuilder(totalChars + padCount * fillStr.Length);
        if (isNeg && fillStr == "0")
        {
            sb.Append('-');
            sb.Append('0', padCount);
            sb.Append(digits);
        }
        else
        {
            AppendRepeated(sb, fillStr, padCount);
            if (isNeg)
                sb.Append('-');
            sb.Append(digits);
        }

        return StarlarkString.Of(sb.ToString());
    }

    // -----------------------------------------------------------------------
    // format_number(val, decimals=2, dec_sep=".", thousands_sep="", rounding="half_up")
    // -----------------------------------------------------------------------
    public static IStarlarkValue FormatNumber(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        FormatNumberSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue FormatNumberSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 5)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 5");

        IStarlarkValue? val = null;
        var decimals = 2;
        var decSep = ".";
        var thousandsSep = "";
        var rounding = "half_up";
        var assignedMask = 0;

        if (args.Length >= 1)
        {
            assignedMask |= 1 << 0;
            val = args[0];
            if (args.Length >= 2) { assignedMask |= 1 << 1; decimals = Unpack.ExpectInt32(fnName, "decimals", args[1]); }
            if (args.Length >= 3) { assignedMask |= 1 << 2; decSep = Unpack.ExpectString(fnName, "dec_sep", args[2]); }
            if (args.Length >= 4) { assignedMask |= 1 << 3; thousandsSep = Unpack.ExpectString(fnName, "thousands_sep", args[3]); }
            if (args.Length == 5) { assignedMask |= 1 << 4; rounding = Unpack.ExpectString(fnName, "rounding", args[4]); }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            switch (k)
            {
                case "val":
                    if ((assignedMask & (1 << 0)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument val");
                    assignedMask |= 1 << 0;
                    val = v;
                    break;
                case "decimals":
                    if ((assignedMask & (1 << 1)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument decimals");
                    assignedMask |= 1 << 1;
                    decimals = Unpack.ExpectInt32(fnName, "decimals", v);
                    break;
                case "dec_sep":
                    if ((assignedMask & (1 << 2)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument dec_sep");
                    assignedMask |= 1 << 2;
                    decSep = Unpack.ExpectString(fnName, "dec_sep", v);
                    break;
                case "thousands_sep":
                    if ((assignedMask & (1 << 3)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument thousands_sep");
                    assignedMask |= 1 << 3;
                    thousandsSep = Unpack.ExpectString(fnName, "thousands_sep", v);
                    break;
                case "rounding":
                    if ((assignedMask & (1 << 4)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument rounding");
                    assignedMask |= 1 << 4;
                    rounding = Unpack.ExpectString(fnName, "rounding", v);
                    break;
                default:
                    throw Unpack.UnexpectedKwarg(fnName, k, FormatNumberParams);
            }
        }

        if ((assignedMask & 1) == 0)
            throw new StarlarkEvalException($"{fnName}: missing argument for val");

        thread.Step();

        if (decimals < 0)
            throw new StarlarkEvalException($"{fnName}: decimals must be non-negative (got {decimals})");

        var maxDecimals = GetMaxDecimals(thread);
        if (decimals > maxDecimals)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimals {decimals} exceeds maximum allowed ({maxDecimals})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        var mode = ParseRoundingMode(fnName, rounding);
        var maxDigits = GetMaxDigits(thread);

        bool isNeg;
        BigInteger mag;
        long scale;

        switch (val!)
        {
            case StarlarkInt iv:
                {
                    var big = iv.ToBigInteger();
                    isNeg = big.Sign < 0;
                    mag = BigInteger.Abs(big);
                    scale = 0;
                    break;
                }

            case StarlarkFloat fv:
                {
                    if (!double.IsFinite(fv.Value))
                        throw new StarlarkEvalException($"{fnName}: cannot format non-finite float {fv}");
                    ParseShortestDecimal(fv.Value, out isNeg, out mag, out scale);
                    break;
                }

            case StarlarkString sv:
                {
                    if (!TryParseBase10String(sv.Value, thread, fnName, maxDigits, out var dec))
                        throw new StarlarkEvalException($"{fnName}: invalid numeric string {sv}");
                    isNeg = dec.IsNegative;
                    mag = dec.Magnitude;
                    scale = dec.Scale;
                    break;
                }

            default:
                throw new StarlarkEvalException(
                    $"{fnName}: for parameter val: got {val!.TypeName}, want int, float, or numeric string");
        }

        mag = RescaleAndRound(thread, fnName, mag, scale, decimals, isNeg, mode, maxDigits);

        Span<char> u64DigitsBuf = stackalloc char[24];
        scoped ReadOnlySpan<char> rawDigits;

        if (mag.IsZero)
        {
            isNeg = false;
            rawDigits = "0";
        }
        else if (mag <= MaxUInt64Big)
        {
            ((ulong)mag).TryFormat(u64DigitsBuf, out var written, default, CultureInfo.InvariantCulture);
            rawDigits = u64DigitsBuf[..written];
        }
        else
        {
            CheckBigIntDecimalStringAlloc(thread, mag, fnName);
            ChargeBigIntDecimalStep(thread, mag.GetBitLength());
            rawDigits = mag.ToString(CultureInfo.InvariantCulture).AsSpan();
        }

        if (rawDigits.Length > maxDigits)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimal exceeds maximum allowed precision ({maxDigits} digits)",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        scoped ReadOnlySpan<char> intDigits;
        scoped ReadOnlySpan<char> fracTail;
        var leadingFracZeros = 0;

        if (decimals == 0)
        {
            intDigits = rawDigits;
            fracTail = default;
        }
        else if (rawDigits.Length <= decimals)
        {
            intDigits = "0";
            leadingFracZeros = decimals - rawDigits.Length;
            fracTail = rawDigits;
        }
        else
        {
            var splitAt = rawDigits.Length - decimals;
            intDigits = rawDigits[..splitAt];
            fracTail = rawDigits[splitAt..];
        }

        var groupCount = thousandsSep.Length > 0 && intDigits.Length > 3
            ? (intDigits.Length - 1) / 3
            : 0;

        var estimatedBytes = AllocCost.SaturatingAdd(
            (isNeg ? 1L : 0L) + intDigits.Length,
            AllocCost.SaturatingAdd(
                AllocCost.SaturatingMul(groupCount, Encoding.UTF8.GetByteCount(thousandsSep)),
                decimals > 0 ? AllocCost.SaturatingAdd(Encoding.UTF8.GetByteCount(decSep), decimals) : 0L));
        if (estimatedBytes >= 64)
            thread.Step((ulong)(estimatedBytes / 64));
        thread.ChargeAlloc(AllocCost.StringBytes(estimatedBytes), fnName);

        var totalUtf16Len = (isNeg ? 1L : 0L)
                            + intDigits.Length
                            + (long)groupCount * thousandsSep.Length
                            + (decimals > 0 ? (long)decSep.Length + decimals : 0L);

        if (totalUtf16Len > Array.MaxLength)
            throw new StarlarkEvalException($"{fnName}: formatted output too large", StarlarkErrorKind.AllocationLimitExceeded);

        char[]? rented = null;
        scoped Span<char> outBuf = totalUtf16Len <= 256
            ? stackalloc char[(int)totalUtf16Len]
            : (rented = ArrayPool<char>.Shared.Rent((int)totalUtf16Len)).AsSpan(0, (int)totalUtf16Len);

        string formatted;
        try
        {
            var written = WriteFormattedNumber(
                outBuf,
                isNeg,
                intDigits,
                groupCount,
                thousandsSep,
                decimals,
                decSep,
                leadingFracZeros,
                fracTail);
            formatted = new string(outBuf[..written]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }

        return totalUtf16Len == estimatedBytes
            ? StarlarkString.FromValidUtf16Concat(formatted, (int)estimatedBytes)
            : StarlarkString.Of(formatted);
    }

    // -----------------------------------------------------------------------
    // try_int, try_float, try_decimal
    // -----------------------------------------------------------------------
    public static IStarlarkValue TryInt(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        TryIntSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue TryIntSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (val, dfltOpt) = Unpack.UnpackOneRequiredOneOptionalSpan(fnName, args, kwargs, "val", "default", TryValDefaultParams);
        var dflt = dfltOpt ?? StarlarkNone.Instance;

        switch (val)
        {
            case StarlarkInt iv:
                thread.Step();
                return iv;

            case StarlarkFloat fv:
                thread.Step();
                if (!double.IsFinite(fv.Value))
                    return dflt;
                {
                    var converted = StarlarkInt.FiniteDoubleToInt(fv.Value);
                    return StarlarkEval.CheckIntLimit(thread, converted);
                }

            case StarlarkString sv:
                return TryParseBase10Int(sv.Value, thread, fnName, out var parsed)
                    ? parsed
                    : dflt;

            default:
                thread.Step();
                return dflt;
        }
    }

    public static IStarlarkValue TryFloat(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        TryFloatSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue TryFloatSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (val, dfltOpt) = Unpack.UnpackOneRequiredOneOptionalSpan(fnName, args, kwargs, "val", "default", TryValDefaultParams);
        var dflt = dfltOpt ?? StarlarkNone.Instance;

        switch (val)
        {
            case StarlarkFloat fv:
                thread.Step();
                return double.IsFinite(fv.Value) ? fv : dflt;

            case StarlarkInt iv:
                thread.Step();
                {
                    var d = iv.ToDouble();
                    return double.IsFinite(d) ? StarlarkFloat.Of(d) : dflt;
                }

            case StarlarkString sv:
                thread.Step(StarlarkThread.BulkStepCost(sv.Value.Length));
                {
                    var trimmed = sv.Value.AsSpan().Trim();
                    if (trimmed.IsEmpty)
                        return dflt;

                    const NumberStyles styles =
                        NumberStyles.AllowLeadingSign |
                        NumberStyles.AllowDecimalPoint |
                        NumberStyles.AllowExponent;

                    if (double.TryParse(trimmed, styles, CultureInfo.InvariantCulture, out var d) &&
                        double.IsFinite(d))
                    {
                        return StarlarkFloat.Of(d);
                    }
                    return dflt;
                }

            default:
                thread.Step();
                return dflt;
        }
    }

    public static IStarlarkValue TryDecimal(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        TryDecimalSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue TryDecimalSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (val, dfltOpt) = Unpack.UnpackOneRequiredOneOptionalSpan(fnName, args, kwargs, "val", "default", TryValDefaultParams);
        var dflt = dfltOpt ?? StarlarkNone.Instance;
        var maxDigits = GetMaxDigits(thread);

        switch (val)
        {
            case StarlarkInt iv:
                thread.Step();
                return FormatCanonical(thread, ParseStarlarkIntDecimal(iv, thread, fnName, maxDigits), maxDigits, fnName);

            case StarlarkString sv:
                if (!TryParseBase10String(sv.Value, thread, fnName, maxDigits, out var parsed))
                    return dflt;
                ValidatePlainDigits(parsed, maxDigits, fnName);
                return FormatCanonical(thread, parsed, maxDigits, fnName);

            default:
                thread.Step();
                return dflt;
        }
    }

    // -----------------------------------------------------------------------
    // dec_add, dec_sub, dec_mul, dec_div, dec_round, dec_abs, dec_cmp
    // -----------------------------------------------------------------------

    public static IStarlarkValue DecAdd(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DecAddSubCoreSpan(thread, b.Name, args.Elems, KwargsAsSpan(kwargs), subtract: false);

    private static IStarlarkValue DecAddSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        return DecAddSubCoreSpan(thread, fnName, args, kwargs, subtract: false);
    }

    public static IStarlarkValue DecSub(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DecAddSubCoreSpan(thread, b.Name, args.Elems, KwargsAsSpan(kwargs), subtract: true);

    private static IStarlarkValue DecSubSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        return DecAddSubCoreSpan(thread, fnName, args, kwargs, subtract: true);
    }

    private static IStarlarkValue DecAddSubCoreSpan(
        StarlarkThread thread,
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        bool subtract)
    {
        var (aRaw, bRaw) = Unpack.UnpackTwoRequiredSpan(fnName, args, kwargs, "a", "b", AbParams);

        thread.Step();
        var maxDigits = GetMaxDigits(thread);

        var a = ParseExactDecimalArg(aRaw, "a", thread, fnName, maxDigits);
        var bVal = ParseExactDecimalArg(bRaw, "b", thread, fnName, maxDigits);
        if (subtract && !bVal.Magnitude.IsZero)
            bVal = bVal with { IsNegative = !bVal.IsNegative };

        if (a.Magnitude.IsZero)
            return FormatCanonical(thread, bVal, maxDigits, fnName);
        if (bVal.Magnitude.IsZero)
            return FormatCanonical(thread, a, maxDigits, fnName);

        var targetScale = Math.Max(a.Scale, bVal.Scale);
        var shiftA = targetScale - a.Scale;
        var shiftB = targetScale - bVal.Scale;

        if (shiftA > maxDigits || shiftB > maxDigits)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimal exceeds maximum allowed precision ({maxDigits} digits)",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        var magA = ScaleUp(thread, a.Magnitude, (int)shiftA, fnName);
        var magB = ScaleUp(thread, bVal.Magnitude, (int)shiftB, fnName);

        var signedSum = (a.IsNegative ? -magA : magA) + (bVal.IsNegative ? -magB : magB);
        if (signedSum.IsZero)
            return ZeroString;

        return FormatCanonical(
            thread,
            new ExactDecimal(signedSum.Sign < 0, BigInteger.Abs(signedSum), targetScale),
            maxDigits,
            fnName);
    }

    public static IStarlarkValue DecMul(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DecMulSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DecMulSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (aRaw, bRaw) = Unpack.UnpackTwoRequiredSpan(fnName, args, kwargs, "a", "b", AbParams);

        thread.Step();
        var maxDigits = GetMaxDigits(thread);

        var a = ParseExactDecimalArg(aRaw, "a", thread, fnName, maxDigits);
        var bVal = ParseExactDecimalArg(bRaw, "b", thread, fnName, maxDigits);

        if (a.Magnitude.IsZero || bVal.Magnitude.IsZero)
            return ZeroString;

        var aBits = a.Magnitude.GetBitLength();
        var bBits = bVal.Magnitude.GetBitLength();
        thread.CheckAlloc(AllocCost.BigIntBytes(AllocCost.SaturatingAdd(aBits, bBits)), fnName);
        if (aBits > 64 || bBits > 64)
            ChargeBigIntQuadraticStep(thread, aBits, bBits);

        var prod = a.Magnitude * bVal.Magnitude;
        var resultScale = a.Scale + bVal.Scale;
        return FormatCanonical(
            thread,
            new ExactDecimal(a.IsNegative != bVal.IsNegative, prod, resultScale),
            maxDigits,
            fnName);
    }

    public static IStarlarkValue DecDiv(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DecDivSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DecDivSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 4)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 4");

        IStarlarkValue? aRaw = null;
        IStarlarkValue? bRaw = null;
        var decimals = 6;
        var rounding = "half_up";
        var assignedMask = 0;

        if (args.Length >= 1)
        {
            assignedMask |= 1 << 0;
            aRaw = args[0];
            if (args.Length >= 2) { assignedMask |= 1 << 1; bRaw = args[1]; }
            if (args.Length >= 3) { assignedMask |= 1 << 2; decimals = Unpack.ExpectInt32(fnName, "decimals", args[2]); }
            if (args.Length == 4) { assignedMask |= 1 << 3; rounding = Unpack.ExpectString(fnName, "rounding", args[3]); }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            switch (k)
            {
                case "a":
                    if ((assignedMask & (1 << 0)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument a");
                    assignedMask |= 1 << 0;
                    aRaw = v;
                    break;
                case "b":
                    if ((assignedMask & (1 << 1)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument b");
                    assignedMask |= 1 << 1;
                    bRaw = v;
                    break;
                case "decimals":
                    if ((assignedMask & (1 << 2)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument decimals");
                    assignedMask |= 1 << 2;
                    decimals = Unpack.ExpectInt32(fnName, "decimals", v);
                    break;
                case "rounding":
                    if ((assignedMask & (1 << 3)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument rounding");
                    assignedMask |= 1 << 3;
                    rounding = Unpack.ExpectString(fnName, "rounding", v);
                    break;
                default:
                    throw Unpack.UnexpectedKwarg(fnName, k, DecDivParams);
            }
        }

        if ((assignedMask & (1 << 0)) == 0)
            throw new StarlarkEvalException($"{fnName}: missing argument for a");
        if ((assignedMask & (1 << 1)) == 0)
            throw new StarlarkEvalException($"{fnName}: missing argument for b");

        thread.Step();

        if (decimals < 0)
            throw new StarlarkEvalException($"{fnName}: decimals must be non-negative (got {decimals})");

        var maxDecimals = GetMaxDecimals(thread);
        if (decimals > maxDecimals)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimals {decimals} exceeds maximum allowed ({maxDecimals})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        var mode = ParseRoundingMode(fnName, rounding);
        var maxDigits = GetMaxDigits(thread);

        var a = ParseExactDecimalArg(aRaw!, "a", thread, fnName, maxDigits);
        var bVal = ParseExactDecimalArg(bRaw!, "b", thread, fnName, maxDigits);

        if (bVal.Magnitude.IsZero)
            throw new StarlarkEvalException($"{fnName}: division by zero");

        if (a.Magnitude.IsZero)
            return ZeroString;

        var isNeg = a.IsNegative != bVal.IsNegative;
        var shift = (long)decimals + bVal.Scale - a.Scale;

        BigInteger quo;
        if (shift >= 0)
        {
            var estDigitsA = EstimateMaxDecimalDigits(a.Magnitude);
            var estMinDigitsB = EstimateMinDecimalDigits(bVal.Magnitude);
            if (estDigitsA + shift - estMinDigitsB > (long)maxDigits + decimals + 2)
            {
                throw new StarlarkEvalException(
                    $"{fnName}: decimal exceeds maximum allowed precision ({maxDigits} digits)",
                    StarlarkErrorKind.AllocationLimitExceeded);
            }
            if (shift > int.MaxValue)
                throw new StarlarkEvalException($"{fnName}: decimal scale overflow", StarlarkErrorKind.AllocationLimitExceeded);

            var numerator = ScaleUp(thread, a.Magnitude, (int)shift, fnName);
            var numBits = numerator.GetBitLength();
            var denBits = bVal.Magnitude.GetBitLength();
            if (numBits > 64 || denBits > 64)
                ChargeBigIntQuadraticStep(thread, numBits, denBits);

            quo = BigInteger.DivRem(numerator, bVal.Magnitude, out var rem);
            if (!rem.IsZero && ShouldRoundAwayFromZero(quo, rem, bVal.Magnitude, isNeg, mode))
                quo += BigInteger.One;
        }
        else
        {
            var negShift = -shift;
            var estMaxDigitsA = EstimateMaxDecimalDigits(a.Magnitude);
            var estMinDigitsB = EstimateMinDecimalDigits(bVal.Magnitude);

            if (negShift > estMaxDigitsA - estMinDigitsB + 1)
            {
                quo = ShouldRoundTinyPositiveRemainder(isNeg, mode) ? BigInteger.One : BigInteger.Zero;
            }
            else
            {
                if (negShift > int.MaxValue)
                    throw new StarlarkEvalException($"{fnName}: decimal scale overflow", StarlarkErrorKind.AllocationLimitExceeded);

                var denominator = ScaleUp(thread, bVal.Magnitude, (int)negShift, fnName);
                var numBits = a.Magnitude.GetBitLength();
                var denBits = denominator.GetBitLength();
                if (numBits > 64 || denBits > 64)
                    ChargeBigIntQuadraticStep(thread, numBits, denBits);

                quo = BigInteger.DivRem(a.Magnitude, denominator, out var rem);
                if (!rem.IsZero && ShouldRoundAwayFromZero(quo, rem, denominator, isNeg, mode))
                    quo += BigInteger.One;
            }
        }

        if (quo.IsZero)
            return ZeroString;

        return FormatCanonical(thread, new ExactDecimal(isNeg, quo, decimals), maxDigits, fnName);
    }

    public static IStarlarkValue DecRound(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DecRoundSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DecRoundSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 3)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 3");

        IStarlarkValue? val = null;
        var decimals = 0;
        var rounding = "half_up";
        var assignedMask = 0;

        if (args.Length >= 1)
        {
            assignedMask |= 1 << 0;
            val = args[0];
            if (args.Length >= 2) { assignedMask |= 1 << 1; decimals = Unpack.ExpectInt32(fnName, "decimals", args[1]); }
            if (args.Length == 3) { assignedMask |= 1 << 2; rounding = Unpack.ExpectString(fnName, "rounding", args[2]); }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            switch (k)
            {
                case "val":
                    if ((assignedMask & (1 << 0)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument val");
                    assignedMask |= 1 << 0;
                    val = v;
                    break;
                case "decimals":
                    if ((assignedMask & (1 << 1)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument decimals");
                    assignedMask |= 1 << 1;
                    decimals = Unpack.ExpectInt32(fnName, "decimals", v);
                    break;
                case "rounding":
                    if ((assignedMask & (1 << 2)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument rounding");
                    assignedMask |= 1 << 2;
                    rounding = Unpack.ExpectString(fnName, "rounding", v);
                    break;
                default:
                    throw Unpack.UnexpectedKwarg(fnName, k, DecRoundParams);
            }
        }

        if ((assignedMask & 1) == 0)
            throw new StarlarkEvalException($"{fnName}: missing argument for val");

        thread.Step();

        if (decimals < 0)
            throw new StarlarkEvalException($"{fnName}: decimals must be non-negative (got {decimals})");

        var maxDecimals = GetMaxDecimals(thread);
        if (decimals > maxDecimals)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimals {decimals} exceeds maximum allowed ({maxDecimals})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        var mode = ParseRoundingMode(fnName, rounding);
        var maxDigits = GetMaxDigits(thread);
        var d = ParseExactDecimalArg(val!, "val", thread, fnName, maxDigits);

        if (d.Magnitude.IsZero)
            return ZeroString;

        if (d.Scale <= decimals)
            return FormatCanonical(thread, d, maxDigits, fnName);

        var rounded = RescaleAndRound(thread, fnName, d.Magnitude, d.Scale, decimals, d.IsNegative, mode, maxDigits);
        if (rounded.IsZero)
            return ZeroString;

        return FormatCanonical(thread, new ExactDecimal(d.IsNegative, rounded, decimals), maxDigits, fnName);
    }

    public static IStarlarkValue DecAbs(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DecAbsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DecAbsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var val = Unpack.UnpackOneRequiredSpan(fnName, args, kwargs, "val", ValParams);

        thread.Step();
        var maxDigits = GetMaxDigits(thread);
        var d = ParseExactDecimalArg(val, "val", thread, fnName, maxDigits);

        return FormatCanonical(thread, d with { IsNegative = false }, maxDigits, fnName);
    }

    public static IStarlarkValue DecCmp(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DecCmpSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DecCmpSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (aRaw, bRaw) = Unpack.UnpackTwoRequiredSpan(fnName, args, kwargs, "a", "b", AbParams);

        thread.Step();
        var maxDigits = GetMaxDigits(thread);

        var a = ParseExactDecimalArg(aRaw, "a", thread, fnName, maxDigits);
        var bVal = ParseExactDecimalArg(bRaw, "b", thread, fnName, maxDigits);

        if (a.Magnitude.IsZero)
            return bVal.Magnitude.IsZero ? StarlarkInt.Zero : StarlarkInt.Of(bVal.IsNegative ? 1 : -1);
        if (bVal.Magnitude.IsZero)
            return StarlarkInt.Of(a.IsNegative ? -1 : 1);
        if (a.IsNegative != bVal.IsNegative)
            return StarlarkInt.Of(a.IsNegative ? -1 : 1);

        Span<char> bufA = stackalloc char[24];
        Span<char> bufB = stackalloc char[24];
        scoped ReadOnlySpan<char> strA;
        scoped ReadOnlySpan<char> strB;

        if (a.Magnitude <= MaxUInt64Big)
        {
            ((ulong)a.Magnitude).TryFormat(bufA, out var lenA, default, CultureInfo.InvariantCulture);
            strA = bufA[..lenA];
        }
        else
        {
            CheckBigIntDecimalStringAlloc(thread, a.Magnitude, fnName);
            ChargeBigIntDecimalStep(thread, a.Magnitude.GetBitLength());
            strA = a.Magnitude.ToString(CultureInfo.InvariantCulture).AsSpan();
        }

        if (bVal.Magnitude <= MaxUInt64Big)
        {
            ((ulong)bVal.Magnitude).TryFormat(bufB, out var lenB, default, CultureInfo.InvariantCulture);
            strB = bufB[..lenB];
        }
        else
        {
            CheckBigIntDecimalStringAlloc(thread, bVal.Magnitude, fnName);
            ChargeBigIntDecimalStep(thread, bVal.Magnitude.GetBitLength());
            strB = bVal.Magnitude.ToString(CultureInfo.InvariantCulture).AsSpan();
        }

        var ordA = (long)strA.Length - 1 - a.Scale;
        var ordB = (long)strB.Length - 1 - bVal.Scale;

        var magCmp = ordA != ordB
            ? ordA.CompareTo(ordB)
            : Math.Sign(strA.SequenceCompareTo(strB));

        return StarlarkInt.Of(a.IsNegative ? -magCmp : magCmp);
    }

    // -----------------------------------------------------------------------
    // Internal Exact-Decimal & Rounding Helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Normalized base-10 value <c>(-1)^IsNegative * Magnitude * 10^(-Scale)</c>.
    /// Invariant: either <c>Magnitude == 0 &amp;&amp; !IsNegative &amp;&amp; Scale == 0</c>,
    /// or <c>Magnitude &gt; 0 &amp;&amp; Magnitude % 10 != 0</c>.
    /// </summary>
    private readonly record struct ExactDecimal(bool IsNegative, BigInteger Magnitude, long Scale)
    {
        public static readonly ExactDecimal Zero = new(false, BigInteger.Zero, 0);
    }

    private enum RoundingMode : byte
    {
        HalfUp,
        HalfEven,
        HalfDown,
        Up,
        Down,
        Floor,
        Ceiling,
    }

    private static RoundingMode ParseRoundingMode(string fnName, string mode) => mode switch
    {
        "half_up" => RoundingMode.HalfUp,
        "half_even" => RoundingMode.HalfEven,
        "half_down" => RoundingMode.HalfDown,
        "up" => RoundingMode.Up,
        "down" or "truncate" => RoundingMode.Down,
        "floor" => RoundingMode.Floor,
        "ceil" or "ceiling" => RoundingMode.Ceiling,
        _ => throw new StarlarkEvalException(
            $"{fnName}: unknown rounding mode \"{mode}\" (want half_up, half_even, half_down, up, down, floor, or ceil)"),
    };

    private static bool ShouldRoundAwayFromZero(
        BigInteger quotient,
        BigInteger remainder,
        BigInteger divisor,
        bool isNegative,
        RoundingMode mode)
    {
        return mode switch
        {
            RoundingMode.Up => true,
            RoundingMode.Down => false,
            RoundingMode.Floor => isNegative,
            RoundingMode.Ceiling => !isNegative,
            RoundingMode.HalfUp => (remainder << 1).CompareTo(divisor) >= 0,
            RoundingMode.HalfDown => (remainder << 1).CompareTo(divisor) > 0,
            RoundingMode.HalfEven => (remainder << 1).CompareTo(divisor) switch
            {
                > 0 => true,
                < 0 => false,
                0 => !quotient.IsEven,
            },
            _ => false,
        };
    }

    private static bool ShouldRoundTinyPositiveRemainder(bool isNegative, RoundingMode mode) => mode switch
    {
        RoundingMode.Up => true,
        RoundingMode.Floor => isNegative,
        RoundingMode.Ceiling => !isNegative,
        _ => false,
    };

    private static BigInteger RescaleAndRound(
        StarlarkThread thread,
        string fnName,
        BigInteger mag,
        long scale,
        int decimals,
        bool isNeg,
        RoundingMode mode,
        int? maxScaledDigits)
    {
        if (mag.IsZero)
            return BigInteger.Zero;

        if (scale <= decimals)
        {
            var grow = (long)decimals - scale;
            var approxDigits = EstimateMinDecimalDigits(mag);
            var scaledDigits = AllocCost.SaturatingAdd(approxDigits, grow);
            if (maxScaledDigits.HasValue && scaledDigits > maxScaledDigits.Value)
            {
                throw new StarlarkEvalException(
                    $"{fnName}: decimal exceeds maximum allowed precision ({maxScaledDigits.Value} digits)",
                    StarlarkErrorKind.AllocationLimitExceeded);
            }
            thread.CheckAlloc(AllocCost.StringBytes(scaledDigits), fnName);

            if (grow == 0)
                return mag;
            if (grow > int.MaxValue)
                throw new StarlarkEvalException($"{fnName}: decimal scale overflow", StarlarkErrorKind.AllocationLimitExceeded);

            return ScaleUp(thread, mag, (int)grow, fnName);
        }

        var drop = scale - decimals;
        var maxMagDigits = EstimateMaxDecimalDigits(mag);

        // When drop > maxMagDigits, strictly 0 < 2 * mag < 10^drop -> quo = 0 without allocating 10^drop.
        if (drop > maxMagDigits)
            return ShouldRoundTinyPositiveRemainder(isNeg, mode) ? BigInteger.One : BigInteger.Zero;

        var magBits = mag.GetBitLength();
        var powBits = (long)Math.Ceiling(drop * 3.3219280948873626);
        if (magBits > 64 || powBits > 64)
            ChargeBigIntQuadraticStep(thread, Math.Max(magBits, 1), Math.Max(powBits, 1));

        var divisor = BigInteger.Pow(10, (int)drop);
        var quo = BigInteger.DivRem(mag, divisor, out var rem);
        if (!rem.IsZero && ShouldRoundAwayFromZero(quo, rem, divisor, isNeg, mode))
            quo += BigInteger.One;
        return quo;
    }

    private static BigInteger ScaleUp(StarlarkThread thread, BigInteger mag, int shift, string fnName)
    {
        if (shift <= 0 || mag.IsZero)
            return mag;

        var magBits = mag.GetBitLength();
        var powBits = (long)Math.Ceiling(shift * 3.3219280948873626);
        thread.CheckAlloc(AllocCost.BigIntBytes(AllocCost.SaturatingAdd(magBits, powBits)), fnName);
        if (magBits > 64 || powBits > 64)
            ChargeBigIntQuadraticStep(thread, Math.Max(magBits, 1), Math.Max(powBits, 1));

        return mag * BigInteger.Pow(10, shift);
    }

    private static ExactDecimal ParseExactDecimalArg(
        IStarlarkValue v,
        string paramName,
        StarlarkThread thread,
        string fnName,
        int maxDigits)
    {
        switch (v)
        {
            case StarlarkInt iv:
                return ParseStarlarkIntDecimal(iv, thread, fnName, maxDigits);

            case StarlarkString sv:
                if (!TryParseBase10String(sv.Value, thread, fnName, maxDigits, out var parsed))
                    throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: invalid decimal string {sv}");
                ValidatePlainDigits(parsed, maxDigits, fnName);
                return parsed;

            default:
                throw new StarlarkEvalException(
                    $"{fnName}: for parameter {paramName}: got {v.TypeName}, want string or int");
        }
    }

    private static ExactDecimal ParseStarlarkIntDecimal(
        StarlarkInt iv,
        StarlarkThread thread,
        string fnName,
        int maxDigits)
    {
        if (iv.TryToInt64(out var i64))
        {
            if (i64 == 0)
                return ExactDecimal.Zero;

            var isNegSmall = i64 < 0;
            var u = isNegSmall ? unchecked((ulong)-(i64 + 1) + 1UL) : (ulong)i64;
            var digitCount = CountDigitsUInt64(u);
            if (digitCount > maxDigits)
            {
                throw new StarlarkEvalException(
                    $"{fnName}: decimal exceeds maximum allowed precision ({maxDigits} digits)",
                    StarlarkErrorKind.AllocationLimitExceeded);
            }

            var trimmedSmall = 0;
            while (u >= 10 && (u % 10) == 0)
            {
                u /= 10;
                trimmedSmall++;
            }

            return new ExactDecimal(isNegSmall, new BigInteger(u), -trimmedSmall);
        }

        var big = iv.ToBigInteger();
        var isNeg = big.Sign < 0;
        var abs = BigInteger.Abs(big);
        var bitLen = abs.GetBitLength();
        if (EstimateMinDecimalDigits(abs) > maxDigits)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimal exceeds maximum allowed precision ({maxDigits} digits)",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        CheckBigIntDecimalStringAlloc(thread, abs, fnName);
        ChargeBigIntDecimalStep(thread, bitLen);
        var raw = abs.ToString(CultureInfo.InvariantCulture);
        if (raw.Length > maxDigits)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimal exceeds maximum allowed precision ({maxDigits} digits)",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        var end = raw.Length;
        while (end > 1 && raw[end - 1] == '0')
            end--;

        var trimmed = raw.Length - end;
        var mag = trimmed == 0
            ? abs
            : BigInteger.Parse(raw.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture);
        return new ExactDecimal(isNeg, mag, -trimmed);
    }

    private static int CountDigitsUInt64(ulong value)
    {
        var digits = 1;
        while (value >= 10_000)
        {
            value /= 10_000;
            digits += 4;
        }
        while (value >= 10)
        {
            value /= 10;
            digits++;
        }
        return digits;
    }

    private static void CheckBigIntDecimalStringAlloc(
        StarlarkThread thread,
        BigInteger positiveMagnitude,
        string fnName)
    {
        var minDigits = EstimateMinDecimalDigits(positiveMagnitude);
        var utf16Bytes = AllocCost.SaturatingAdd(
            AllocCost.StringBaseBytes,
            AllocCost.SaturatingMul(minDigits, 2));
        thread.CheckAlloc(utf16Bytes, fnName);
    }

    private static bool TryParseBase10String(
        string raw,
        StarlarkThread thread,
        string fnName,
        int maxSignificantDigits,
        out ExactDecimal result)
    {
        result = ExactDecimal.Zero;
        thread.Step(StarlarkThread.BulkStepCost(raw.Length));

        var span = raw.AsSpan().Trim();
        if (span.IsEmpty)
            return false;

        var i = 0;
        var isNeg = false;
        if (span[i] is '+' or '-')
        {
            isNeg = span[i] == '-';
            i++;
        }

        var dotIdx = -1;
        var hasDigits = false;
        var firstNonZeroIdx = -1;
        var lastNonZeroIdx = -1;
        var sigCount = 0;
        var trailingZeros = 0;

        while (i < span.Length)
        {
            var ch = span[i];
            if (ch is >= '0' and <= '9')
            {
                hasDigits = true;
                if (ch != '0')
                {
                    if (firstNonZeroIdx < 0)
                        firstNonZeroIdx = i;
                    lastNonZeroIdx = i;
                    sigCount += trailingZeros + 1;
                    trailingZeros = 0;
                }
                else if (firstNonZeroIdx >= 0)
                {
                    trailingZeros++;
                }
                i++;
            }
            else if (ch == '.' && dotIdx < 0)
            {
                dotIdx = i;
                i++;
            }
            else
            {
                break;
            }
        }

        if (!hasDigits)
            return false;

        var fracDigitsLen = dotIdx >= 0 ? (i - dotIdx - 1) : 0;

        long exp = 0;
        if (i < span.Length)
        {
            if (span[i] is not ('e' or 'E'))
                return false;

            i++;
            var expNeg = false;
            if (i < span.Length && span[i] is '+' or '-')
            {
                expNeg = span[i] == '-';
                i++;
            }

            if (i >= span.Length)
                return false;

            var expDigitsStart = i;
            while (i < span.Length && span[i] is >= '0' and <= '9')
                i++;

            if (i != span.Length)
                return false;

            var expDigits = span[expDigitsStart..];
            var nz = 0;
            while (nz < expDigits.Length && expDigits[nz] == '0')
                nz++;

            var sigExp = expDigits[nz..];
            if (!sigExp.IsEmpty)
            {
                if (sigExp.Length > 18 ||
                    !long.TryParse(sigExp, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedExp) ||
                    parsedExp > ScaleSentinelLimit)
                {
                    exp = expNeg ? -ScaleSentinelLimit : ScaleSentinelLimit;
                }
                else
                {
                    exp = expNeg ? -parsedExp : parsedExp;
                }
            }
        }

        // All-zero mantissa (e.g. "-0.00", "0e9999999") normalizes to exact zero.
        if (firstNonZeroIdx < 0)
        {
            result = ExactDecimal.Zero;
            return true;
        }

        if (sigCount > maxSignificantDigits)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimal exceeds maximum allowed precision ({maxSignificantDigits} digits)",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        if (sigCount > 10)
        {
            var estBits = (long)Math.Ceiling(sigCount * 3.3219280948873626);
            thread.CheckAlloc(AllocCost.BigIntBytes(estBits), fnName);
            if (sigCount > 18)
                ChargeBigIntDecimalStep(thread, estBits);
        }

        char[]? rented = null;
        scoped Span<char> digitBuf = sigCount <= 256
            ? stackalloc char[sigCount]
            : (rented = ArrayPool<char>.Shared.Rent(sigCount)).AsSpan(0, sigCount);

        BigInteger mag;
        try
        {
            var w = 0;
            for (var k = firstNonZeroIdx; k <= lastNonZeroIdx; k++)
            {
                var ch = span[k];
                if (ch != '.')
                    digitBuf[w++] = ch;
            }

            mag = w <= 19 && ulong.TryParse(digitBuf[..w], NumberStyles.None, CultureInfo.InvariantCulture, out var u64)
                ? new BigInteger(u64)
                : BigInteger.TryParse(digitBuf[..w], NumberStyles.None, CultureInfo.InvariantCulture, out var bigVal)                
                    ? bigVal
                    : throw new StarlarkEvalException($"{fnName}: invalid decimal digits");
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }

        var scale128 = (Int128)fracDigitsLen - trailingZeros - exp;
        var clampedScale = scale128 > ScaleSentinelLimit
            ? ScaleSentinelLimit
            : scale128 < -ScaleSentinelLimit
                ? -ScaleSentinelLimit
                : (long)scale128;

        result = new ExactDecimal(isNeg, mag, clampedScale);
        return true;
    }

    private static void ValidatePlainDigits(ExactDecimal d, int maxDigits, string fnName)
    {
        if (d.Magnitude.IsZero)
            return;

        var sigDigits = EstimateMinDecimalDigits(d.Magnitude);
        long minPlainDigits;
        if (d.Scale <= 0)
            minPlainDigits = AllocCost.SaturatingAdd(sigDigits, -d.Scale);
        else if (d.Scale < sigDigits)
            minPlainDigits = sigDigits;
        else
            minPlainDigits = AllocCost.SaturatingAdd(1L, d.Scale);

        if (minPlainDigits > maxDigits)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimal exceeds maximum allowed precision ({maxDigits} digits)",
                StarlarkErrorKind.AllocationLimitExceeded);
        }
    }

    private static StarlarkString FormatCanonical(
        StarlarkThread thread,
        ExactDecimal d,
        int maxDigits,
        string fnName)
    {
        if (d.Magnitude.IsZero)
            return ZeroString;

        Span<char> u64Buf = stackalloc char[24];
        scoped ReadOnlySpan<char> raw;
        if (d.Magnitude <= MaxUInt64Big)
        {
            ((ulong)d.Magnitude).TryFormat(u64Buf, out var written, default, CultureInfo.InvariantCulture);
            raw = u64Buf[..written];
        }
        else
        {
            CheckBigIntDecimalStringAlloc(thread, d.Magnitude, fnName);
            ChargeBigIntDecimalStep(thread, d.Magnitude.GetBitLength());
            raw = d.Magnitude.ToString(CultureInfo.InvariantCulture).AsSpan();
        }

        var end = raw.Length;
        while (end > 1 && raw[end - 1] == '0')
            end--;

        var trimmed = raw.Length - end;
        var effScale = d.Scale - trimmed;
        scoped ReadOnlySpan<char> sig = raw[..end];

        var plainDigits = effScale <= 0
            ? AllocCost.SaturatingAdd(sig.Length, -effScale)
            : effScale < sig.Length
                ? sig.Length
                : AllocCost.SaturatingAdd(1L, effScale);

        if (plainDigits > maxDigits)
        {
            throw new StarlarkEvalException(
                $"{fnName}: decimal exceeds maximum allowed precision ({maxDigits} digits)",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        var outLen = (d.IsNegative ? 1L : 0L) + plainDigits + (effScale > 0 ? 1L : 0L);
        if (outLen > Array.MaxLength)
            throw new StarlarkEvalException($"{fnName}: decimal output too large", StarlarkErrorKind.AllocationLimitExceeded);

        if (outLen >= 64)
            thread.Step((ulong)(outLen / 64));
        thread.ChargeAlloc(AllocCost.StringBytes(outLen), fnName);

        if (outLen == 1)
            return StarlarkString.OfSingleByte((byte)sig[0]);

        char[]? rented = null;
        scoped Span<char> outBuf = outLen <= 256
            ? stackalloc char[(int)outLen]
            : (rented = ArrayPool<char>.Shared.Rent((int)outLen)).AsSpan(0, (int)outLen);

        try
        {
            var written = WriteCanonicalDecimal(outBuf, d.IsNegative, sig, effScale);
            return StarlarkString.FromValidUtf16Concat(new string(outBuf[..written]), written);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static int WriteCanonicalDecimal(
        scoped Span<char> dest,
        bool isNegative,
        scoped ReadOnlySpan<char> sig,
        long effScale)
    {
        var pos = 0;
        if (isNegative)
            dest[pos++] = '-';

        if (effScale <= 0)
        {
            sig.CopyTo(dest[pos..]);
            pos += sig.Length;
            if (effScale < 0)
            {
                var zeros = (int)(-effScale);
                dest.Slice(pos, zeros).Fill('0');
                pos += zeros;
            }
        }
        else if (effScale < sig.Length)
        {
            var splitAt = sig.Length - (int)effScale;
            sig[..splitAt].CopyTo(dest[pos..]);
            pos += splitAt;
            dest[pos++] = '.';
            sig[splitAt..].CopyTo(dest[pos..]);
            pos += (int)effScale;
        }
        else
        {
            dest[pos++] = '0';
            dest[pos++] = '.';
            var zeros = (int)effScale - sig.Length;
            if (zeros > 0)
            {
                dest.Slice(pos, zeros).Fill('0');
                pos += zeros;
            }
            sig.CopyTo(dest[pos..]);
            pos += sig.Length;
        }

        return pos;
    }

    private static int WriteFormattedNumber(
        scoped Span<char> dest,
        bool isNeg,
        scoped ReadOnlySpan<char> intDigits,
        int groupCount,
        string thousandsSep,
        int decimals,
        string decSep,
        int leadingFracZeros,
        scoped ReadOnlySpan<char> fracTail)
    {
        var pos = 0;
        if (isNeg)
            dest[pos++] = '-';

        if (groupCount > 0)
        {
            var firstGroup = intDigits.Length % 3;
            if (firstGroup == 0)
                firstGroup = 3;

            intDigits[..firstGroup].CopyTo(dest[pos..]);
            pos += firstGroup;

            var sepSpan = thousandsSep.AsSpan();
            for (var i = firstGroup; i < intDigits.Length; i += 3)
            {
                sepSpan.CopyTo(dest[pos..]);
                pos += sepSpan.Length;
                intDigits.Slice(i, 3).CopyTo(dest[pos..]);
                pos += 3;
            }
        }
        else
        {
            intDigits.CopyTo(dest[pos..]);
            pos += intDigits.Length;
        }

        if (decimals > 0)
        {
            var decSpan = decSep.AsSpan();
            decSpan.CopyTo(dest[pos..]);
            pos += decSpan.Length;

            if (leadingFracZeros > 0)
            {
                dest.Slice(pos, leadingFracZeros).Fill('0');
                pos += leadingFracZeros;
            }

            fracTail.CopyTo(dest[pos..]);
            pos += fracTail.Length;
        }

        return pos;
    }

    private static long EstimateMinDecimalDigits(BigInteger positive) =>
        positive.IsZero ? 1L : (long)Math.Floor((positive.GetBitLength() - 1) * 0.3010299956639812) + 1;

    private static long EstimateMaxDecimalDigits(BigInteger positive) =>
        positive.IsZero ? 1L : (long)Math.Ceiling(positive.GetBitLength() * 0.3010299956639812) + 1;

    private static void ChargeBigIntQuadraticStep(StarlarkThread thread, long bitsA, long bitsB)
    {
        var words = AllocCost.SaturatingMul((bitsA + 63) >> 6, (bitsB + 63) >> 6);
        thread.Step(StarlarkThread.BulkStepCost(words, divisor: 16));
    }

    private static void ChargeBigIntDecimalStep(StarlarkThread thread, long bitLength)
    {
        if (bitLength > 64)
            ChargeBigIntQuadraticStep(thread, bitLength, bitLength);
    }

    /// <summary>
    /// Converts a finite IEEE-754 double into its exact shortest round-trip decimal form
    /// (<c>(-1)^isNeg * mag * 10^(-scale)</c>) to eliminate binary float rounding drift (e.g. 1.005 -> 1005e-3).
    /// </summary>
    private static void ParseShortestDecimal(double value, out bool isNeg, out BigInteger mag, out long scale)
    {
        var raw = value.ToString("G", CultureInfo.InvariantCulture);
        var span = raw.AsSpan();

        isNeg = false;
        if (span.StartsWith('-'))
        {
            isNeg = true;
            span = span[1..];
        }

        var exp = 0L;
        var eIdx = span.IndexOfAny('E', 'e');
        if (eIdx >= 0)
        {
            exp = long.Parse(span[(eIdx + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            span = span[..eIdx];
        }

        var dotIdx = span.IndexOf('.');
        if (dotIdx >= 0)
        {
            var fracLen = span.Length - dotIdx - 1;
            var digits = string.Concat(span[..dotIdx], span[(dotIdx + 1)..]);
            mag = BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
            scale = fracLen - exp;
        }
        else
        {
            mag = BigInteger.Parse(span, NumberStyles.None, CultureInfo.InvariantCulture);
            scale = -exp;
        }
    }

    private static string FormatBigIntBase(
        StarlarkThread thread, BigInteger absValue, int radix, bool upper, string fnName)
    {
        if (absValue.IsZero)
            return "0";

        if (radix == 10)
        {
            if (absValue > MaxUInt64Big)
                CheckBigIntDecimalStringAlloc(thread, absValue, fnName);
            ChargeBigIntDecimalStep(thread, absValue.GetBitLength());
            return absValue.ToString(CultureInfo.InvariantCulture);
        }

        var alphabet = upper ? UpperDigits : LowerDigits;
        var chars = new List<char>(32);
        var cur = absValue;

        while (cur > 0)
        {
            thread.Step(StarlarkThread.BulkStepCost(cur.GetBitLength()));
            cur = BigInteger.DivRem(cur, radix, out var rem);
            chars.Add(alphabet[(int)rem]);
        }

        chars.Reverse();
        return new string(CollectionsMarshal.AsSpan(chars));
    }

    private static bool TryParseBase10Int(string raw, StarlarkThread thread, string fnName, out StarlarkInt result)
    {
        result = StarlarkInt.Zero;
        thread.Step(StarlarkThread.BulkStepCost(raw.Length));

        var span = raw.AsSpan().Trim();
        if (span.IsEmpty)
            return false;

        var neg = false;
        if (span[0] is '+' or '-')
        {
            neg = span[0] == '-';
            span = span[1..];
        }

        if (span.IsEmpty)
            return false;

        foreach (var ch in span)
        {
            if (ch is < '0' or > '9')
                return false;
        }

        var firstNonZero = 0;
        while (firstNonZero < span.Length && span[firstNonZero] == '0')
            firstNonZero++;

        var significant = span[firstNonZero..];
        if (significant.IsEmpty)
        {
            result = StarlarkInt.Zero;
            return true;
        }

        var maxIntBits = thread.MaxIntBits;
        if (significant.Length <= 18)
        {
            var u64 = ulong.Parse(significant, NumberStyles.None, CultureInfo.InvariantCulture);
            var i64Bits = 64 - BitOperations.LeadingZeroCount(u64);
            if (maxIntBits > 0 && i64Bits > maxIntBits)
            {
                throw new StarlarkEvalException(
                    $"{fnName}: integer exceeds maximum bit length ({maxIntBits})",
                    StarlarkErrorKind.IntegerLimitExceeded);
            }

            var smallCandidate = StarlarkInt.Of(neg ? -(long)u64 : (long)u64);
            if (!smallCandidate.IsSmallCached)
                thread.ChargeAlloc(AllocCost.IntObjectBytes, fnName);

            result = smallCandidate;
            return true;
        }

        if (maxIntBits > 0)
        {
            var maxDigits = (long)Math.Ceiling(maxIntBits / Math.Log2(10)) + 1L;
            if (significant.Length > maxDigits)
            {
                throw new StarlarkEvalException(
                    $"{fnName}: integer exceeds maximum bit length ({maxIntBits})",
                    StarlarkErrorKind.IntegerLimitExceeded);
            }
        }

        var estBits = (long)Math.Ceiling(significant.Length * Math.Log2(10));
        thread.CheckAlloc(AllocCost.BigIntBytes(estBits), fnName);
        ChargeBigIntDecimalStep(thread, estBits);

        if (!BigInteger.TryParse(significant, NumberStyles.None, CultureInfo.InvariantCulture, out var mag))
            return false;

        var bitLen = mag.GetBitLength();
        if (maxIntBits > 0 && bitLen > maxIntBits)
        {
            throw new StarlarkEvalException(
                $"{fnName}: integer exceeds maximum bit length ({maxIntBits})",
                StarlarkErrorKind.IntegerLimitExceeded);
        }

        var bigCandidate = StarlarkInt.Of(neg ? -mag : mag);
        if (!bigCandidate.IsSmallCached)
        {
            thread.ChargeAlloc(
                bigCandidate.IsInline64 ? AllocCost.IntObjectBytes : AllocCost.BigIntBytes(bitLen),
                fnName);
        }

        result = bigCandidate;
        return true;
    }

    private static void AppendRepeated(StringBuilder sb, string singleRuneStr, int count)
    {
        if (singleRuneStr.Length == 1)
        {
            sb.Append(singleRuneStr[0], count);
            return;
        }

        for (var i = 0; i < count; i++)
            sb.Append(singleRuneStr);
    }
}