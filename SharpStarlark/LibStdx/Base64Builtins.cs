using System;
using System.Buffers;
using System.Collections.Generic;
using SharpStarlark.Runtime;

namespace SharpStarlark.Lib;

/// <summary>
/// Pure managed, deterministic, AOT/WASM-ready Base64 helpers:
/// <c>base64_encode</c>, <c>base64_decode</c>, <c>base64_decode_bytes</c>,
/// <c>base64_try_decode</c>, <c>base64_try_decode_bytes</c>, and <c>base64_is_valid</c>.
/// </summary>
public static class Base64Builtins
{
    /// <summary>
    /// Loadable <c>base64</c> module exposing all helpers as attributes (e.g. <c>base64.base64_encode(...)</c>).
    /// </summary>
    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule("base64", CreateDictionary());
        module.Freeze();
        return module;
    }

    /// <summary>
    /// Registers all Base64 helpers directly into a predeclared <see cref="StringDict"/>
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
        ["base64_encode"] = new StarlarkBuiltin("base64_encode", Encode),
        ["base64_decode"] = new StarlarkBuiltin("base64_decode", Decode),
        ["base64_decode_bytes"] = new StarlarkBuiltin("base64_decode_bytes", DecodeBytes),
        ["base64_try_decode"] = new StarlarkBuiltin("base64_try_decode", TryDecode),
        ["base64_try_decode_bytes"] = new StarlarkBuiltin("base64_try_decode_bytes", TryDecodeBytes),
        ["base64_is_valid"] = new StarlarkBuiltin("base64_is_valid", IsValid),
    };

    // -----------------------------------------------------------------------
    // base64_encode(src, encoding="standard")
    // -----------------------------------------------------------------------

    public static IStarlarkValue Encode(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var src = new ArgBox<IStarlarkValue>();
        var encoding = new ArgBox<string>("standard");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("src", src),
            ("encoding?", encoding));

        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(b.Name, src.Value, scratch);
        var input = lease.Span;
        var (urlSafe, rawMode) = ParseEncodingMode(b.Name, encoding.Value);

        thread.Step(StarlarkThread.BulkStepCost(input.Length));

        if (input.IsEmpty)
            return StarlarkString.Empty;

        return StarlarkString.Of(EncodeToString(thread, b.Name, input, urlSafe, rawMode));
    }

    // -----------------------------------------------------------------------
    // base64_decode(src, encoding="standard") -> string
    // -----------------------------------------------------------------------

    public static IStarlarkValue Decode(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var src = new ArgBox<IStarlarkValue>();
        var encoding = new ArgBox<string>("standard");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("src", src),
            ("encoding?", encoding));

        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(b.Name, src.Value, scratch);
        var input = lease.Span;
        var (urlSafe, rawMode) = ParseEncodingMode(b.Name, encoding.Value);

        thread.Step(StarlarkThread.BulkStepCost(input.Length));

        if (!TryDecodeCore(thread, b.Name, input, urlSafe, rawMode, forBytes: false, out var decoded, out var error))
            throw new StarlarkEvalException(error!);

        return StarlarkString.FromOwnedUtf8Bytes(decoded);
    }

    // -----------------------------------------------------------------------
    // base64_decode_bytes(src, encoding="standard") -> bytes
    // -----------------------------------------------------------------------

    public static IStarlarkValue DecodeBytes(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var src = new ArgBox<IStarlarkValue>();
        var encoding = new ArgBox<string>("standard");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("src", src),
            ("encoding?", encoding));

        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(b.Name, src.Value, scratch);
        var input = lease.Span;
        var (urlSafe, rawMode) = ParseEncodingMode(b.Name, encoding.Value);

        thread.Step(StarlarkThread.BulkStepCost(input.Length));

        if (!TryDecodeCore(thread, b.Name, input, urlSafe, rawMode, forBytes: true, out var decoded, out var error))
            throw new StarlarkEvalException(error!);

        return StarlarkBytes.FromOwned(decoded);
    }

    // -----------------------------------------------------------------------
    // base64_try_decode(src, default=None, encoding="standard") -> string | default
    // -----------------------------------------------------------------------

    public static IStarlarkValue TryDecode(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var src = new ArgBox<IStarlarkValue>();
        var dflt = new ArgBox<IStarlarkValue>(StarlarkNone.Instance);
        var encoding = new ArgBox<string>("standard");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("src", src),
            ("default?", dflt),
            ("encoding?", encoding));

        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(b.Name, src.Value, scratch);
        var input = lease.Span;
        var (urlSafe, rawMode) = ParseEncodingMode(b.Name, encoding.Value);

        thread.Step(StarlarkThread.BulkStepCost(input.Length));

        if (!TryDecodeCore(thread, b.Name, input, urlSafe, rawMode, forBytes: false, out var decoded, out _))
            return dflt.Value;

        return StarlarkString.FromOwnedUtf8Bytes(decoded);
    }

    // -----------------------------------------------------------------------
    // base64_try_decode_bytes(src, default=None, encoding="standard") -> bytes | default
    // -----------------------------------------------------------------------

    public static IStarlarkValue TryDecodeBytes(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var src = new ArgBox<IStarlarkValue>();
        var dflt = new ArgBox<IStarlarkValue>(StarlarkNone.Instance);
        var encoding = new ArgBox<string>("standard");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("src", src),
            ("default?", dflt),
            ("encoding?", encoding));

        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(b.Name, src.Value, scratch);
        var input = lease.Span;
        var (urlSafe, rawMode) = ParseEncodingMode(b.Name, encoding.Value);

        thread.Step(StarlarkThread.BulkStepCost(input.Length));

        if (!TryDecodeCore(thread, b.Name, input, urlSafe, rawMode, forBytes: true, out var decoded, out _))
            return dflt.Value;

        return StarlarkBytes.FromOwned(decoded);
    }

    // -----------------------------------------------------------------------
    // base64_is_valid(src, encoding="standard") -> bool
    // Zero-allocation single-pass validator matching decode semantics.
    // -----------------------------------------------------------------------

    public static IStarlarkValue IsValid(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var src = new ArgBox<IStarlarkValue>();
        var encoding = new ArgBox<string>("standard");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("src", src),
            ("encoding?", encoding));

        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(b.Name, src.Value, scratch);
        var input = lease.Span;
        var (urlSafe, rawMode) = ParseEncodingMode(b.Name, encoding.Value);

        thread.Step(StarlarkThread.BulkStepCost(input.Length));

        return StarlarkBool.Of(IsValidCore(input, urlSafe, rawMode));
    }

    // -----------------------------------------------------------------------
    // Helpers (RFC 4648 alphabets, padding, and \r/\n line-break rules)
    // -----------------------------------------------------------------------

    private static Utf8Lease BorrowBytes(string fnName, IStarlarkValue value, Span<byte> scratch) => value switch
    {
        StarlarkString s => s.BorrowUtf8(scratch),
        StarlarkBytes raw => new Utf8Lease(raw.Bytes, null),
        _ => throw new StarlarkEvalException(
            $"{fnName}: for parameter src: got {value.TypeName}, want string or bytes"),
    };

    private static (bool UrlSafe, bool Raw) ParseEncodingMode(string fnName, string encoding) => encoding switch
    {
        "standard" => (false, false),
        "standard_raw" => (false, true),
        "url" => (true, false),
        "url_raw" => (true, true),
        _ => throw new StarlarkEvalException(
            $"{fnName}: unsupported encoding: {encoding} (want standard, standard_raw, url, or url_raw)"),
    };

    private static string EncodeToString(
        StarlarkThread thread, string fnName, ReadOnlySpan<byte> input, bool urlSafe, bool rawMode)
    {
        var paddedLenLong = ((long)input.Length + 2) / 3 * 4;
        var exactLenLong = rawMode
            ? ((long)input.Length * 4 + 2) / 3
            : paddedLenLong;

        if (paddedLenLong > Array.MaxLength)
            throw new StarlarkEvalException($"{fnName}: input too large");

        thread.ChargeAlloc(AllocCost.StringBytes(exactLenLong), fnName);

        var paddedLen = (int)paddedLenLong;
        char[]? rented = null;
        Span<char> buf = paddedLen <= 512
            ? stackalloc char[paddedLen]
            : (rented = ArrayPool<char>.Shared.Rent(paddedLen)).AsSpan(0, paddedLen);

        try
        {
            Convert.TryToBase64Chars(input, buf, out var written);

            var finalLen = written;
            if (rawMode)
            {
                while (finalLen > 0 && buf[finalLen - 1] == '=')
                    finalLen--;
            }

            if (urlSafe)
            {
                for (var i = 0; i < finalLen; i++)
                {
                    if (buf[i] == '+')
                        buf[i] = '-';
                    else if (buf[i] == '/')
                        buf[i] = '_';
                }
            }

            return new string(buf[..finalLen]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool TryDecodeCore(
        StarlarkThread thread,
        string fnName,
        ReadOnlySpan<byte> input,
        bool urlSafe,
        bool rawMode,
        bool forBytes,
        out byte[] decoded,
        out string? error)
    {
        decoded = [];
        error = null;

        if (input.IsEmpty)
            return true;

        var dataBytes = 0;
        var hasNonNewline = false;
        for (var i = 0; i < input.Length; i++)
        {
            var b = input[i];
            if (b is (byte)'\r' or (byte)'\n')
                continue;

            hasNonNewline = true;
            if (b != (byte)'=')
                dataBytes++;
        }

        if (!hasNonNewline)
            return true;

        var estDecoded = (long)dataBytes * 3 / 4;
        var estCost = forBytes ? AllocCost.BytesBytes(estDecoded) : AllocCost.StringBytes(estDecoded);
        thread.CheckAlloc(estCost, fnName);

        var maxCharsLong = (long)dataBytes + 2;
        if (maxCharsLong > Array.MaxLength)
            throw new StarlarkEvalException($"{fnName}: input too large");

        var maxChars = (int)maxCharsLong;
        char[]? rented = null;
        Span<char> chars = maxChars <= 512
            ? stackalloc char[maxChars]
            : (rented = ArrayPool<char>.Shared.Rent(maxChars)).AsSpan(0, maxChars);

        try
        {
            var written = 0;
            var quantumStart = 0;
            var seenPad = false;

            for (var i = 0; i < input.Length; i++)
            {
                var b = input[i];

                // Ignore '\r' and '\n' in input (other whitespace is illegal).
                if (b is (byte)'\r' or (byte)'\n')
                    continue;

                var q = written & 3;
                if (q == 0)
                    quantumStart = i;

                if (b == (byte)'=')
                {
                    if (rawMode || q < 2)
                    {
                        error = $"illegal base64 data at input byte {i}";
                        return false;
                    }
                    seenPad = true;
                    chars[written++] = '=';
                    continue;
                }

                if (seenPad)
                {
                    error = $"illegal base64 data at input byte {i}";
                    return false;
                }

                if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9'))
                {
                    chars[written++] = (char)b;
                }
                else if (urlSafe && b == (byte)'-')
                {
                    chars[written++] = '+';
                }
                else if (urlSafe && b == (byte)'_')
                {
                    chars[written++] = '/';
                }
                else if (!urlSafe && b is (byte)'+' or (byte)'/')
                {
                    chars[written++] = (char)b;
                }
                else
                {
                    error = $"illegal base64 data at input byte {i}";
                    return false;
                }
            }

            if (written == 0)
                return true;

            var rem = written & 3;
            if (rem != 0)
            {
                if (!rawMode || rem == 1)
                {
                    error = $"illegal base64 data at input byte {quantumStart}";
                    return false;
                }

                var padNeeded = 4 - rem;
                for (var p = 0; p < padNeeded; p++)
                    chars[written++] = '=';
            }

            var padCount = (chars[written - 1] == '=' ? 1 : 0) + (chars[written - 2] == '=' ? 1 : 0);
            var decodedLen = (written / 4) * 3 - padCount;
            if (decodedLen == 0)
                return true;

            var allocCost = forBytes ? AllocCost.BytesBytes(decodedLen) : AllocCost.StringBytes(decodedLen);
            thread.ChargeAlloc(allocCost, fnName);

            var result = new byte[decodedLen];
            if (!Convert.TryFromBase64Chars(chars[..written], result, out var bytesWritten) || bytesWritten != decodedLen)
            {
                error = "illegal base64 data";
                return false;
            }

            decoded = result;
            return true;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool IsValidCore(ReadOnlySpan<byte> input, bool urlSafe, bool rawMode)
    {
        var written = 0;
        var seenPad = false;

        for (var i = 0; i < input.Length; i++)
        {
            var b = input[i];
            if (b is (byte)'\r' or (byte)'\n')
                continue;

            var q = written & 3;
            if (b == (byte)'=')
            {
                if (rawMode || q < 2)
                    return false;
                seenPad = true;
                written++;
                continue;
            }

            if (seenPad)
                return false;

            if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9'))
            {
                written++;
            }
            else if (urlSafe && b is (byte)'-' or (byte)'_')
            {
                written++;
            }
            else if (!urlSafe && b is (byte)'+' or (byte)'/')
            {
                written++;
            }
            else
            {
                return false;
            }
        }

        if (written == 0)
            return true;

        var rem = written & 3;
        return rem == 0 || (rawMode && rem != 1);
    }
}