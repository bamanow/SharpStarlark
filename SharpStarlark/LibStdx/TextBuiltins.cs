using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using SharpStarlark.Internal;
using SharpStarlark.Runtime;

namespace SharpStarlark.Lib;

// str already covers strip/lstrip/rstrip, upper/lower/title, replace,
// split/join, startswith/endswith, removeprefix/removesuffix,
// and collapsing whitespace (" ".join(s.split())).

/// <summary>
/// Unicode code-point-safe text helpers:
/// <c>len_chars</c>, <c>slice_chars</c>, <c>pad_left</c>, <c>pad_right</c>,
/// <c>truncate</c>, <c>keep_chars</c>, <c>digits_only</c>, <c>strip_accents</c>, and <c>wrap_chars</c>.
/// </summary>
public static class TextBuiltins
{
    private const string MaxPadWidthLocalKey = "text.max_pad_width";

    /// <summary>
    /// Default maximum allowed target width for <c>pad_left</c> and <c>pad_right</c>
    /// when no per-thread limit is configured via <see cref="SetMaxPadWidth"/>.
    /// </summary>
    public const int DefaultMaxPadWidth = 10_000;

    private static readonly string[] SingleSParam = ["s"];
    private static readonly string[] SliceCharsParams = ["s", "start", "end"];
    private static readonly string[] PadParams = ["s", "width", "fill"];
    private static readonly string[] TruncateParams = ["s", "max_chars", "suffix"];
    private static readonly string[] KeepCharsParams = ["s", "allowed"];
    private static readonly string[] WrapCharsParams = ["s", "max_chars"];

    /// <summary>
    /// <c>true</c> when the current runtime provides Unicode normalization data (ICU/NLS) required for
    /// deterministic <c>strip_accents()</c> execution. Returns <c>false</c> under
    /// <c>InvariantGlobalization</c> (e.g. trimmed browser WASM deployments without ICU data), where
    /// <see cref="string.Normalize(NormalizationForm)"/> would otherwise silently act as a no-op.
    /// </summary>
    public static bool IsUnicodeNormalizationSupported { get; } = ProbeUnicodeNormalizationSupport();

    /// <summary>
    /// Verifies that the current runtime supports Unicode FormD/FormC normalization.
    /// Call during application startup (especially in browser WebAssembly hosts) to fail fast if
    /// <c>InvariantGlobalization</c> was enabled accidentally.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">
    /// Thrown when Unicode normalization is unavailable in the current runtime configuration.
    /// </exception>
    public static void EnsureUnicodeNormalizationSupported()
    {
        if (!IsUnicodeNormalizationSupported)
        {
            throw new PlatformNotSupportedException(
                "Unicode normalization (FormD/FormC) is unavailable in the current runtime " +
                "(InvariantGlobalization is enabled or ICU data is missing). " +
                "Disable InvariantGlobalization or bundle ICU data for deterministic stdx.strip_accents() output.");
        }
    }

    private static bool ProbeUnicodeNormalizationSupport()
    {
        try
        {
            return string.Equals("\u00E9".Normalize(NormalizationForm.FormD), "e\u0301", StringComparison.Ordinal)
                   && string.Equals("e\u0301".Normalize(NormalizationForm.FormC), "\u00E9", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Sets or clears a thread-local maximum pad width for <c>pad_left</c> and <c>pad_right</c>.
    /// </summary>
    public static void SetMaxPadWidth(StarlarkThread thread, int? maxPadWidth)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (maxPadWidth.HasValue)
            ArgumentOutOfRangeException.ThrowIfNegative(maxPadWidth.Value, nameof(maxPadWidth));
        thread.SetLocal(MaxPadWidthLocalKey, maxPadWidth);
    }

    /// <summary>
    /// Gets the effective maximum pad width for <paramref name="thread"/>.
    /// </summary>
    public static int GetMaxPadWidth(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(MaxPadWidthLocalKey, out var val)
            ? (val is int w ? w : DefaultMaxPadWidth)
            : (thread.Config?.TextMaxPadWidth ?? DefaultMaxPadWidth);
    }

    /// <summary>
    /// Optional <c>text</c> module exposing all helpers as attributes (e.g. <c>text.pad_left(...)</c>).
    /// </summary>
    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule("text", CreateDictionary());
        module.Freeze();
        return module;
    }

    /// <summary>
    /// Registers all text helpers directly into a predeclared <see cref="StringDict"/>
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
        ["len_chars"] = new StarlarkBuiltin("len_chars", LenChars, LenCharsSpan),
        ["slice_chars"] = new StarlarkBuiltin("slice_chars", SliceChars, SliceCharsSpan),
        ["pad_left"] = new StarlarkBuiltin("pad_left", PadLeft, PadLeftSpan),
        ["pad_right"] = new StarlarkBuiltin("pad_right", PadRight, PadRightSpan),
        ["truncate"] = new StarlarkBuiltin("truncate", Truncate, TruncateSpan),
        ["keep_chars"] = new StarlarkBuiltin("keep_chars", KeepChars, KeepCharsSpan),
        ["digits_only"] = new StarlarkBuiltin("digits_only", DigitsOnly, DigitsOnlySpan),
        ["strip_accents"] = new StarlarkBuiltin("strip_accents", StripAccents, StripAccentsSpan),
        ["wrap_chars"] = new StarlarkBuiltin("wrap_chars", WrapChars, WrapCharsSpan),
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
    // len_chars(s) — Unicode code-point length
    // -----------------------------------------------------------------------
    public static IStarlarkValue LenChars(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        LenCharsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue LenCharsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var s = UnpackSingleStringArgSpan(fnName, args, kwargs);
        thread.Step(StarlarkThread.BulkStepCost(s.Value.Length));
        return StarlarkInt.Of(CountRunes(s.Value));
    }

    // -----------------------------------------------------------------------
    // slice_chars(s, start, end=None)
    // -----------------------------------------------------------------------
    public static IStarlarkValue SliceChars(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        SliceCharsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue SliceCharsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 3)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 3");

        StarlarkString? sVal = null;
        int? startVal = null;
        int? endVal = null;
        var hasS = false;
        var hasStart = false;
        var hasEnd = false;

        if (args.Length >= 1)
        {
            hasS = true;
            sVal = ExpectStarlarkString(fnName, "s", args[0]);
            if (args.Length >= 2)
            {
                hasStart = true;
                startVal = ExpectNullableInt32(fnName, "start", args[1]);
                if (args.Length == 3)
                {
                    hasEnd = true;
                    endVal = ExpectNullableInt32(fnName, "end", args[2]);
                }
            }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, "s", StringComparison.Ordinal))
            {
                if (hasS)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument s");
                hasS = true;
                sVal = ExpectStarlarkString(fnName, "s", v);
            }
            else if (string.Equals(k, "start", StringComparison.Ordinal))
            {
                if (hasStart)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument start");
                hasStart = true;
                startVal = ExpectNullableInt32(fnName, "start", v);
            }
            else if (string.Equals(k, "end", StringComparison.Ordinal))
            {
                if (hasEnd)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument end");
                hasEnd = true;
                endVal = ExpectNullableInt32(fnName, "end", v);
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, SliceCharsParams);
            }
        }

        if (!hasS)
            throw new StarlarkEvalException($"{fnName}: missing argument for s");
        if (!hasStart)
            throw new StarlarkEvalException($"{fnName}: missing argument for start");

        var str = sVal!.Value;
        thread.Step(StarlarkThread.BulkStepCost(str.Length));

        if (str.Length == 0)
            return StarlarkString.Empty;

        var total = CountRunes(str);

        var lo = startVal ?? 0;
        if (lo < 0) lo += total;
        lo = Math.Clamp(lo, 0, total);

        var hi = endVal ?? total;
        if (hi < 0) hi += total;
        hi = Math.Clamp(hi, 0, total);

        if (hi <= lo)
            return StarlarkString.Empty;
        if (lo == 0 && hi == total)
            return sVal;

        var charStart = -1;
        var charEnd = str.Length;
        var runeIdx = 0;
        var charIdx = 0;

        foreach (var rune in str.AsSpan().EnumerateRunes())
        {
            if (runeIdx == lo)
                charStart = charIdx;

            charIdx += rune.Utf16SequenceLength;
            runeIdx++;

            if (runeIdx == hi)
            {
                charEnd = charIdx;
                break;
            }
        }

        if (charStart < 0 || charEnd <= charStart)
            return StarlarkString.Empty;

        var sliceSpan = str.AsSpan(charStart, charEnd - charStart);
        thread.ChargeAlloc(AllocCost.StringBytes(Encoding.UTF8.GetByteCount(sliceSpan)), fnName);
        return StarlarkString.Of(str[charStart..charEnd]);
    }

    // -----------------------------------------------------------------------
    // pad_left(s, width, fill=" ") & pad_right(s, width, fill=" ")
    // -----------------------------------------------------------------------
    public static IStarlarkValue PadLeft(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        PadCoreSpan(thread, b.Name, args.Elems, KwargsAsSpan(kwargs), padLeft: true);

    private static IStarlarkValue PadLeftSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        return PadCoreSpan(thread, fnName, args, kwargs, padLeft: true);
    }

    public static IStarlarkValue PadRight(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        PadCoreSpan(thread, b.Name, args.Elems, KwargsAsSpan(kwargs), padLeft: false);

    private static IStarlarkValue PadRightSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        return PadCoreSpan(thread, fnName, args, kwargs, padLeft: false);
    }

    private static IStarlarkValue PadCoreSpan(
        StarlarkThread thread,
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs,
        bool padLeft)
    {
        if (args.Length > 3)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 3");

        StarlarkString? sVal = null;
        var widthVal = 0;
        var fillStr = " ";
        var hasS = false;
        var hasWidth = false;
        var hasFill = false;

        if (args.Length >= 1)
        {
            hasS = true;
            sVal = ExpectStarlarkString(fnName, "s", args[0]);
            if (args.Length >= 2)
            {
                hasWidth = true;
                widthVal = ExpectInt32(fnName, "width", args[1]);
                if (args.Length == 3)
                {
                    hasFill = true;
                    fillStr = ExpectString(fnName, "fill", args[2]);
                }
            }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, "s", StringComparison.Ordinal))
            {
                if (hasS)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument s");
                hasS = true;
                sVal = ExpectStarlarkString(fnName, "s", v);
            }
            else if (string.Equals(k, "width", StringComparison.Ordinal))
            {
                if (hasWidth)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument width");
                hasWidth = true;
                widthVal = ExpectInt32(fnName, "width", v);
            }
            else if (string.Equals(k, "fill", StringComparison.Ordinal))
            {
                if (hasFill)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument fill");
                hasFill = true;
                fillStr = ExpectString(fnName, "fill", v);
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, PadParams);
            }
        }

        if (!hasS)
            throw new StarlarkEvalException($"{fnName}: missing argument for s");
        if (!hasWidth)
            throw new StarlarkEvalException($"{fnName}: missing argument for width");

        var str = sVal!.Value;
        thread.Step(StarlarkThread.BulkStepCost(str.Length));

        if (widthVal < 0)
            throw new StarlarkEvalException($"{fnName}: width must be non-negative (got {widthVal})");

        if (fillStr.Length == 0 ||
            Rune.DecodeFromUtf16(fillStr, out _, out var consumed) != OperationStatus.Done ||
            consumed != fillStr.Length)
        {
            throw new StarlarkEvalException($"{fnName}: fill must be a single Unicode character");
        }

        var maxWidth = GetMaxPadWidth(thread);
        if (widthVal > maxWidth)
        {
            throw new StarlarkEvalException(
                $"{fnName}: width {widthVal} exceeds maximum allowed ({maxWidth})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        var currentLen = CountRunes(str);
        var padCount = widthVal - currentLen;
        if (padCount <= 0)
            return sVal;

        var padWork = AllocCost.SaturatingMul(padCount, fillStr.Length);
        if (padWork >= 64)
            thread.Step((ulong)(padWork / 64));

        var totalUtf8 = AllocCost.SaturatingAdd(
            sVal.Len,
            AllocCost.SaturatingMul(padCount, Encoding.UTF8.GetByteCount(fillStr)));
        thread.ChargeAlloc(AllocCost.StringBytes(totalUtf8), fnName);

        var sb = new StringBuilder(str.Length + padCount * fillStr.Length);
        if (padLeft)
        {
            AppendRepeated(sb, fillStr, padCount);
            sb.Append(str);
        }
        else
        {
            sb.Append(str);
            AppendRepeated(sb, fillStr, padCount);
        }

        return StarlarkString.Of(sb.ToString());
    }

    // -----------------------------------------------------------------------
    // truncate(s, max_chars, suffix="")
    // -----------------------------------------------------------------------
    public static IStarlarkValue Truncate(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        TruncateSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue TruncateSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 3)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 3");

        StarlarkString? sVal = null;
        var maxCharsVal = 0;
        var suffixStr = "";
        var hasS = false;
        var hasMaxChars = false;
        var hasSuffix = false;

        if (args.Length >= 1)
        {
            hasS = true;
            sVal = ExpectStarlarkString(fnName, "s", args[0]);
            if (args.Length >= 2)
            {
                hasMaxChars = true;
                maxCharsVal = ExpectInt32(fnName, "max_chars", args[1]);
                if (args.Length == 3)
                {
                    hasSuffix = true;
                    suffixStr = ExpectString(fnName, "suffix", args[2]);
                }
            }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, "s", StringComparison.Ordinal))
            {
                if (hasS)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument s");
                hasS = true;
                sVal = ExpectStarlarkString(fnName, "s", v);
            }
            else if (string.Equals(k, "max_chars", StringComparison.Ordinal))
            {
                if (hasMaxChars)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument max_chars");
                hasMaxChars = true;
                maxCharsVal = ExpectInt32(fnName, "max_chars", v);
            }
            else if (string.Equals(k, "suffix", StringComparison.Ordinal))
            {
                if (hasSuffix)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument suffix");
                hasSuffix = true;
                suffixStr = ExpectString(fnName, "suffix", v);
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, TruncateParams);
            }
        }

        if (!hasS)
            throw new StarlarkEvalException($"{fnName}: missing argument for s");
        if (!hasMaxChars)
            throw new StarlarkEvalException($"{fnName}: missing argument for max_chars");

        var str = sVal!.Value;
        thread.Step(StarlarkThread.BulkStepCost((long)str.Length + suffixStr.Length));

        if (maxCharsVal < 0)
            throw new StarlarkEvalException($"{fnName}: max_chars must be non-negative (got {maxCharsVal})");

        var total = CountRunes(str);
        if (total <= maxCharsVal)
            return sVal;

        if (maxCharsVal == 0)
            return StarlarkString.Empty;

        var suffixLen = CountRunes(suffixStr);
        if (suffixLen >= maxCharsVal)
        {
            var sufCharLen = TakePrefixRunesLength(suffixStr, maxCharsVal);
            if (sufCharLen == 0)
                return StarlarkString.Empty;
            var sufSpan = suffixStr.AsSpan(0, sufCharLen);
            thread.ChargeAlloc(AllocCost.StringBytes(Encoding.UTF8.GetByteCount(sufSpan)), fnName);
            return StarlarkString.Of(sufCharLen == suffixStr.Length ? suffixStr : suffixStr[..sufCharLen]);
        }

        var keep = maxCharsVal - suffixLen;
        if (keep == 0)
        {
            if (suffixStr.Length == 0)
                return StarlarkString.Empty;
            thread.ChargeAlloc(AllocCost.StringBytes(Encoding.UTF8.GetByteCount(suffixStr)), fnName);
            return StarlarkString.Of(suffixStr);
        }

        var prefixCharLen = TakePrefixRunesLength(str, keep);
        var prefixSpan = str.AsSpan(0, prefixCharLen);
        var totalUtf8 = (long)Encoding.UTF8.GetByteCount(prefixSpan) + Encoding.UTF8.GetByteCount(suffixStr);
        thread.ChargeAlloc(AllocCost.StringBytes(totalUtf8), fnName);
        return StarlarkString.Of(string.Concat(prefixSpan, suffixStr));
    }

    // -----------------------------------------------------------------------
    // keep_chars(s, allowed) & digits_only(s)
    // -----------------------------------------------------------------------
    public static IStarlarkValue KeepChars(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        KeepCharsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue KeepCharsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 2)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 2");

        StarlarkString? sVal = null;
        string? allowedStr = null;
        var hasS = false;
        var hasAllowed = false;

        if (args.Length >= 1)
        {
            hasS = true;
            sVal = ExpectStarlarkString(fnName, "s", args[0]);
            if (args.Length == 2)
            {
                hasAllowed = true;
                allowedStr = ExpectString(fnName, "allowed", args[1]);
            }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, "s", StringComparison.Ordinal))
            {
                if (hasS)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument s");
                hasS = true;
                sVal = ExpectStarlarkString(fnName, "s", v);
            }
            else if (string.Equals(k, "allowed", StringComparison.Ordinal))
            {
                if (hasAllowed)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument allowed");
                hasAllowed = true;
                allowedStr = ExpectString(fnName, "allowed", v);
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, KeepCharsParams);
            }
        }

        if (!hasS)
            throw new StarlarkEvalException($"{fnName}: missing argument for s");
        if (!hasAllowed)
            throw new StarlarkEvalException($"{fnName}: missing argument for allowed");

        var str = sVal!.Value;
        thread.Step(StarlarkThread.BulkStepCost((long)str.Length + allowedStr!.Length));

        if (str.Length == 0 || allowedStr.Length == 0)
            return StarlarkString.Empty;

        Span<bool> asciiAllowed = stackalloc bool[128];
        HashSet<Rune>? nonAsciiAllowed = null;

        foreach (var r in allowedStr.AsSpan().EnumerateRunes())
        {
            if (r.IsAscii)
                asciiAllowed[r.Value] = true;
            else
                (nonAsciiAllowed ??= []).Add(r);
        }

        var sb = new StringBuilder(Math.Min(str.Length, 256));
        Span<char> utf16 = stackalloc char[2];
        var changed = false;
        long keptUtf8Bytes = 0;

        foreach (var r in str.AsSpan().EnumerateRunes())
        {
            var keep = r.IsAscii
                ? asciiAllowed[r.Value]
                : nonAsciiAllowed is not null && nonAsciiAllowed.Contains(r);

            if (keep)
            {
                keptUtf8Bytes += r.Utf8SequenceLength;
                thread.CheckAlloc(AllocCost.StringBytes(keptUtf8Bytes), fnName);
                var written = r.EncodeToUtf16(utf16);
                sb.Append(utf16[..written]);
            }
            else
            {
                changed = true;
            }
        }

        if (!changed)
            return sVal;
        if (sb.Length == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBytes(keptUtf8Bytes), fnName);
        return StarlarkString.Of(sb.ToString());
    }

    /// <summary>
    /// Strips all characters except ASCII digits (<c>'0'</c>–<c>'9'</c>), safe for GTINs, SKUs, and phone numbers.
    /// </summary>
    public static IStarlarkValue DigitsOnly(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DigitsOnlySpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DigitsOnlySpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var s = UnpackSingleStringArgSpan(fnName, args, kwargs);

        var str = s.Value;
        thread.Step(StarlarkThread.BulkStepCost(str.Length));

        if (str.Length == 0)
            return StarlarkString.Empty;

        var firstNonDigit = -1;
        for (var i = 0; i < str.Length; i++)
        {
            if (str[i] is < '0' or > '9')
            {
                firstNonDigit = i;
                break;
            }
        }

        if (firstNonDigit < 0)
            return s;

        var sb = new StringBuilder(Math.Min(str.Length, 256));
        long keptBytes = 0;
        if (firstNonDigit > 0)
        {
            keptBytes = firstNonDigit;
            thread.CheckAlloc(AllocCost.StringBytes(keptBytes), fnName);
            sb.Append(str.AsSpan(0, firstNonDigit));
        }

        for (var i = firstNonDigit + 1; i < str.Length; i++)
        {
            var ch = str[i];
            if (ch is >= '0' and <= '9')
            {
                keptBytes++;
                thread.CheckAlloc(AllocCost.StringBytes(keptBytes), fnName);
                sb.Append(ch);
            }
        }

        if (sb.Length == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBytes(keptBytes), fnName);
        return StarlarkString.Of(sb.ToString());
    }

    /// <summary>
    /// Removes Unicode non-spacing combining marks (<see cref="UnicodeCategory.NonSpacingMark"/>) via
    /// canonical decomposition (NFD) followed by canonical recomposition (NFC).
    /// </summary>
    public static IStarlarkValue StripAccents(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        StripAccentsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue StripAccentsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var s = UnpackSingleStringArgSpan(fnName, args, kwargs);

        if (!IsUnicodeNormalizationSupported)
        {
            throw new StarlarkEvalException(
                $"{fnName}: Unicode normalization is unavailable in the current runtime " +
                "(InvariantGlobalization mode or missing ICU data)",
                StarlarkErrorKind.HostError);
        }

        var str = s.Value;
        thread.Step(StarlarkThread.BulkStepCost(str.Length));

        if (str.Length == 0 || IsAsciiOnly(str))
            return s;

        thread.CheckAlloc(AllocCost.StringBytes(s.Len), fnName);

        var decomposed = str.Normalize(NormalizationForm.FormD);
        if (decomposed.Length >= 64)
            thread.Step((ulong)(decomposed.Length / 64));

        var sb = new StringBuilder(Math.Min(decomposed.Length, 256));
        Span<char> utf16 = stackalloc char[2];
        var strippedAny = false;
        long pendingUtf8Bytes = 0;

        foreach (var rune in decomposed.AsSpan().EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark)
            {
                strippedAny = true;
                continue;
            }

            pendingUtf8Bytes += rune.Utf8SequenceLength;
            thread.CheckAlloc(AllocCost.StringBytes(pendingUtf8Bytes), fnName);
            var written = rune.EncodeToUtf16(utf16);
            sb.Append(utf16[..written]);
        }

        if (!strippedAny)
            return s;

        var normalized = sb.ToString().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBytes(Encoding.UTF8.GetByteCount(normalized)), fnName);
        return StarlarkString.Of(normalized);
    }

    // -----------------------------------------------------------------------
    // wrap_chars(s, max_chars)
    // -----------------------------------------------------------------------
    public static IStarlarkValue WrapChars(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        WrapCharsSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue WrapCharsSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 2)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 2");

        StarlarkString? sVal = null;
        var maxChars = 0;
        var hasS = false;
        var hasMaxChars = false;

        if (args.Length >= 1)
        {
            hasS = true;
            sVal = ExpectStarlarkString(fnName, "s", args[0]);
            if (args.Length == 2)
            {
                hasMaxChars = true;
                maxChars = ExpectInt32(fnName, "max_chars", args[1]);
            }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, "s", StringComparison.Ordinal))
            {
                if (hasS)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument s");
                hasS = true;
                sVal = ExpectStarlarkString(fnName, "s", v);
            }
            else if (string.Equals(k, "max_chars", StringComparison.Ordinal))
            {
                if (hasMaxChars)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument max_chars");
                hasMaxChars = true;
                maxChars = ExpectInt32(fnName, "max_chars", v);
            }
            else
            {
                throw UnexpectedKwarg(fnName, k, WrapCharsParams);
            }
        }

        if (!hasS)
            throw new StarlarkEvalException($"{fnName}: missing argument for s");
        if (!hasMaxChars)
            throw new StarlarkEvalException($"{fnName}: missing argument for max_chars");

        var str = sVal!.Value;
        thread.Step(StarlarkThread.BulkStepCost(str.Length));

        if (maxChars <= 0)
            throw new StarlarkEvalException($"{fnName}: max_chars must be positive (got {maxChars})");

        if (str.Length == 0)
        {
            thread.ChargeAlloc(AllocCost.ListBaseBytes, fnName);
            return new StarlarkList();
        }

        thread.CheckAlloc(AllocCost.StringBytes(sVal.Len), fnName);
        thread.ChargeAlloc(AllocCost.ListBaseBytes, fnName);

        var paragraphs = SplitParagraphs(str);
        var lines = new List<IStarlarkValue>();
        var lineBuf = new StringBuilder();
        var words = new List<(string Text, int RuneCount)>();

        void AddLine(StarlarkString line)
        {
            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.StringBytes(line.Len), fnName);
            lines.Add(line);
        }

        foreach (var para in paragraphs)
        {
            thread.Step();
            words.Clear();
            ExtractWords(para, words);

            if (words.Count == 0)
            {
                if (paragraphs.Count > 1)
                    AddLine(StarlarkString.Empty);
                continue;
            }

            lineBuf.Clear();
            var lineLen = 0;

            foreach (var (word, wordLen) in words)
            {
                thread.Step();

                if (wordLen <= maxChars)
                {
                    if (lineLen == 0)
                    {
                        lineBuf.Append(word);
                        lineLen = wordLen;
                    }
                    else if (lineLen + 1 + wordLen <= maxChars)
                    {
                        lineBuf.Append(' ');
                        lineBuf.Append(word);
                        lineLen += 1 + wordLen;
                    }
                    else
                    {
                        AddLine(StarlarkString.Of(lineBuf.ToString()));
                        lineBuf.Clear();
                        lineBuf.Append(word);
                        lineLen = wordLen;
                    }
                }
                else
                {
                    if (lineLen > 0)
                    {
                        AddLine(StarlarkString.Of(lineBuf.ToString()));
                        lineBuf.Clear();
                        lineLen = 0;
                    }

                    AppendHardWrappedWord(thread, fnName, word, maxChars, lines, lineBuf, out lineLen);
                }
            }

            if (lineLen > 0)
                AddLine(StarlarkString.Of(lineBuf.ToString()));
        }

        return StarlarkList.FromOwned(lines);
    }

    // -----------------------------------------------------------------------
    // Zero-Allocation Direct Unpacking Helpers
    // -----------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static StarlarkString UnpackSingleStringArgSpan(
        string fnName,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (kwargs.IsEmpty && args.Length == 1)
            return ExpectStarlarkString(fnName, "s", args[0]);

        if (args.Length > 1)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 1");

        StarlarkString? sVal = null;
        var hasS = false;

        if (args.Length == 1)
        {
            hasS = true;
            sVal = ExpectStarlarkString(fnName, "s", args[0]);
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (!string.Equals(k, "s", StringComparison.Ordinal))
                throw UnexpectedKwarg(fnName, k, SingleSParam);
            if (hasS)
                throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument s");
            hasS = true;
            sVal = ExpectStarlarkString(fnName, "s", v);
        }

        if (!hasS)
            throw new StarlarkEvalException($"{fnName}: missing argument for s");

        return sVal!;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static StarlarkString ExpectStarlarkString(string fnName, string paramName, IStarlarkValue v) =>
        v is StarlarkString s
            ? s
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: got {v.TypeName}, want string");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string ExpectString(string fnName, string paramName, IStarlarkValue v) =>
        v is StarlarkString s
            ? s.Value
            : throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: got {v.TypeName}, want string");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExpectInt32(string fnName, string paramName, IStarlarkValue v)
    {
        if (v is not StarlarkInt iv)
            throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: got {v.TypeName}, want int");
        if (!iv.TryToInt64(out var i64) || i64 < int.MinValue || i64 > int.MaxValue)
            throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: {iv} out of range (want value in signed 32-bit range)");
        return (int)i64;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int? ExpectNullableInt32(string fnName, string paramName, IStarlarkValue v)
    {
        if (v is StarlarkNone)
            return null;
        try
        {
            return StarlarkInt.AsInt32(v);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"{fnName}: for parameter {paramName}: {ex.Message}", ex);
        }
    }

    private static StarlarkEvalException UnexpectedKwarg(string fnName, string kwName, string[] validNames)
    {
        var hint = Spell.Nearest(kwName, validNames);
        var suffix = hint.Length > 0 ? $" (did you mean {hint}?)" : "";
        return new StarlarkEvalException($"{fnName}: unexpected keyword argument {kwName}{suffix}");
    }

    private static bool IsAsciiOnly(string s)
    {
        foreach (var ch in s)
        {
            if (ch >= 0x80)
                return false;
        }
        return true;
    }

    private static List<string> SplitParagraphs(string s)
    {
        var result = new List<string>();
        var start = 0;
        var i = 0;

        while (i < s.Length)
        {
            var ch = s[i];
            if (ch == '\r' || ch == '\n')
            {
                result.Add(s[start..i]);
                if (ch == '\r' && i + 1 < s.Length && s[i + 1] == '\n')
                    i += 2;
                else
                    i++;
                start = i;
            }
            else
            {
                i++;
            }
        }

        if (start < s.Length)
            result.Add(s[start..]);

        return result;
    }

    private static void ExtractWords(string paragraph, List<(string Text, int RuneCount)> dest)
    {
        var wordStart = -1;
        var wordRunes = 0;
        var charIdx = 0;

        foreach (var rune in paragraph.AsSpan().EnumerateRunes())
        {
            var seqLen = rune.Utf16SequenceLength;
            if (Rune.IsWhiteSpace(rune))
            {
                if (wordStart >= 0)
                {
                    dest.Add((paragraph[wordStart..charIdx], wordRunes));
                    wordStart = -1;
                    wordRunes = 0;
                }
            }
            else
            {
                if (wordStart < 0)
                    wordStart = charIdx;
                wordRunes++;
            }

            charIdx += seqLen;
        }

        if (wordStart >= 0)
            dest.Add((paragraph[wordStart..], wordRunes));
    }

    private static void AppendHardWrappedWord(
        StarlarkThread thread,
        string fnName,
        string word,
        int maxChars,
        List<IStarlarkValue> lines,
        StringBuilder remainderBuf,
        out int remainderLen)
    {
        var chunkStart = 0;
        var chunkRunes = 0;
        var charIdx = 0;

        foreach (var rune in word.AsSpan().EnumerateRunes())
        {
            var seqLen = rune.Utf16SequenceLength;
            charIdx += seqLen;
            chunkRunes++;

            if (chunkRunes == maxChars)
            {
                thread.Step();
                var chunkSpan = word.AsSpan(chunkStart, charIdx - chunkStart);
                thread.ChargeAlloc(
                    AllocCost.RefSlotBytes + AllocCost.StringBytes(Encoding.UTF8.GetByteCount(chunkSpan)),
                    fnName);
                lines.Add(StarlarkString.Of(word[chunkStart..charIdx]));
                chunkStart = charIdx;
                chunkRunes = 0;
            }
        }

        remainderBuf.Clear();
        if (chunkRunes > 0)
            remainderBuf.Append(word.AsSpan(chunkStart));
        remainderLen = chunkRunes;
    }

    // -----------------------------------------------------------------------
    // Internal Rune Helpers
    // -----------------------------------------------------------------------

    internal static int CountRunes(ReadOnlySpan<char> s)
    {
        var count = 0;
        foreach (var _ in s.EnumerateRunes())
            count++;
        return count;
    }

    private static int TakePrefixRunesLength(string s, int count)
    {
        if (count <= 0 || s.Length == 0)
            return 0;

        var runeIdx = 0;
        var charIdx = 0;
        foreach (var r in s.AsSpan().EnumerateRunes())
        {
            charIdx += r.Utf16SequenceLength;
            runeIdx++;
            if (runeIdx == count)
                return charIdx;
        }

        return s.Length;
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