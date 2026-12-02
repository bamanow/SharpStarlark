using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SharpStarlark.Syntax;

/// <summary>
/// Starlark string and bytes literal quoting and unquoting utilities (ported from syntax/quote.go).
/// </summary>
public static class QuoteUtil
{
    private const string HexDigits = "0123456789abcdef";

    private static readonly byte[] Unesc = BuildUnescTable();

    private static byte[] BuildUnescTable()
    {
        var t = new byte[256];
        t['a'] = (byte)'\a';
        t['b'] = (byte)'\b';
        t['f'] = (byte)'\f';
        t['n'] = (byte)'\n';
        t['r'] = (byte)'\r';
        t['t'] = (byte)'\t';
        t['v'] = (byte)'\v';
        t['\\'] = (byte)'\\';
        t['\''] = (byte)'\'';
        t['"'] = (byte)'"';
        return t;
    }

    /// <summary>
    /// Unquotes a raw UTF-8/byte Starlark string or bytes literal directly from source bytes.
    /// Returns <see cref="string"/> when <paramref name="isByte"/> is false,
    /// or <see cref="byte"/>[] when <paramref name="isByte"/> is true (preserving raw non-UTF-8 bytes).
    /// </summary>
    internal static bool TryUnquoteBytes(
        ReadOnlySpan<byte> quoted,
        out object? value,
        out bool triple,
        out bool isByte,
        out string? error)
    {
        value = null;
        triple = false;
        isByte = false;
        error = null;

        var span = quoted;

        // Check for raw and/or bytes prefixes: r"...", b"...", rb"...", or br"...".
        var raw = false;
        if (span.StartsWith("rb"u8) || span.StartsWith("br"u8))
        {
            raw = true;
            isByte = true;
            span = span[2..];
        }
        else if (span.StartsWith("r"u8))
        {
            raw = true;
            span = span[1..];
        }
        else if (span.StartsWith("b"u8))
        {
            isByte = true;
            span = span[1..];
        }

        if (span.Length < 2)
        {
            error = "string literal too short";
            return false;
        }

        var quote = span[0];
        if ((quote != (byte)'"' && quote != (byte)'\'') || quote != span[^1])
        {
            error = "string literal has invalid quotes";
            return false;
        }

        // Check for triple-quoted string.
        if (span.Length >= 6 &&
            span[1] == quote && span[2] == quote &&
            span[^3] == quote && span[^2] == quote && span[^1] == quote)
        {
            triple = true;
            span = span[3..^3];
        }
        else
        {
            span = span[1..^1];
        }

        // Fast path: raw mode without '\r', or standard mode without '\' or '\r'.
        var firstSpecial = raw
            ? span.IndexOf((byte)'\r')
            : span.IndexOfAny((byte)'\\', (byte)'\r');
        if (firstSpecial < 0)
        {
            value = isByte
                ? span.ToArray()
                : SharpStarlark.Runtime.StarlarkString.Utf8Transcode(span);
            return true;
        }

        // Every Starlark escape sequence and CRLF normalization produces <= consumed bytes.
        byte[]? rented = null;
        Span<byte> outBuf = span.Length <= 256
            ? stackalloc byte[span.Length]
            : (rented = ArrayPool<byte>.Shared.Rent(span.Length)).AsSpan(0, span.Length);

        try
        {
            var outPos = 0;

            while (true)
            {
                var i = raw
                    ? span.IndexOf((byte)'\r')
                    : span.IndexOfAny((byte)'\\', (byte)'\r');
                if (i < 0)
                    i = span.Length;

                if (i > 0)
                {
                    span[..i].CopyTo(outBuf[outPos..]);
                    outPos += i;
                    span = span[i..];
                }

                if (span.IsEmpty)
                    break;

                // Process carriage return (normalize \r\n and \r to \n).
                if (span[0] == (byte)'\r')
                {
                    outBuf[outPos++] = (byte)'\n';
                    span = span.Length > 1 && span[1] == (byte)'\n' ? span[2..] : span[1..];
                    continue;
                }

                // Process escape sequence.
                if (span.Length == 1)
                {
                    error = @"truncated escape sequence \";
                    return false;
                }

                var esc = span[1];
                switch (esc)
                {
                    default:
                        {
                            var (cp, _) = SharpStarlark.Runtime.StarlarkString.DecodeUtf8Rune(span[1..]);
                            var bad = cp <= 0xFFFF ? ((char)cp).ToString() : new Rune(cp).ToString();
                            error = $"invalid escape sequence \\{bad}";
                            return false;
                        }

                    case (byte)'\n':
                        // Ignore the escape and the line break.
                        span = span[2..];
                        break;

                    case (byte)'\r':
                        // Ignore the escape and CRLF or CR line break.
                        span = span.Length > 2 && span[2] == (byte)'\n' ? span[3..] : span[2..];
                        break;

                    case (byte)'a':
                    case (byte)'b':
                    case (byte)'f':
                    case (byte)'n':
                    case (byte)'r':
                    case (byte)'t':
                    case (byte)'v':
                    case (byte)'\\':
                    case (byte)'\'':
                    case (byte)'"':
                        outBuf[outPos++] = Unesc[esc];
                        span = span[2..];
                        break;

                    case >= (byte)'0' and <= (byte)'7':
                        {
                            int n = esc - '0';
                            span = span[2..];
                            for (var k = 1; k < 3; k++)
                            {
                                if (span.IsEmpty || span[0] < (byte)'0' || span[0] > (byte)'7')
                                    break;
                                n = n * 8 + (span[0] - '0');
                                span = span[1..];
                            }

                            if (!isByte && n > 127)
                            {
                                var oct = Convert.ToString(n, 8);
                                error = $@"non-ASCII octal escape \{oct} (use \u{n:X4} for the UTF-8 encoding of U+{n:X4})";
                                return false;
                            }

                            if (n >= 256)
                            {
                                var oct = Convert.ToString(n, 8).PadLeft(3, '0');
                                error = $@"invalid escape sequence \{oct}";
                                return false;
                            }

                            outBuf[outPos++] = (byte)n;
                            break;
                        }

                    case (byte)'x':
                        {
                            if (span.Length < 4)
                            {
                                error = $"truncated escape sequence {SharpStarlark.Runtime.StarlarkString.Utf8Transcode(span)}";
                                return false;
                            }

                            if (!TryParseHexBytes(span[2..4], out var n))
                            {
                                error = $"invalid escape sequence {SharpStarlark.Runtime.StarlarkString.Utf8Transcode(span[..4])}";
                                return false;
                            }

                            if (!isByte && n > 127)
                            {
                                error = $@"non-ASCII hex escape {SharpStarlark.Runtime.StarlarkString.Utf8Transcode(span[..4])} (use \u{n:X4} for the UTF-8 encoding of U+{n:X4})";
                                return false;
                            }

                            outBuf[outPos++] = (byte)n;
                            span = span[4..];
                            break;
                        }

                    case (byte)'u':
                    case (byte)'U':
                        {
                            var sz = esc == (byte)'U' ? 10 : 6;
                            if (span.Length < sz)
                            {
                                error = $"truncated escape sequence {SharpStarlark.Runtime.StarlarkString.Utf8Transcode(span)}";
                                return false;
                            }

                            if (!TryParseHexBytes(span[2..sz], out var n))
                            {
                                error = $"invalid escape sequence {SharpStarlark.Runtime.StarlarkString.Utf8Transcode(span[..sz])}";
                                return false;
                            }

                            if (n > 0x10FFFF)
                            {
                                error = $@"code point out of range: {SharpStarlark.Runtime.StarlarkString.Utf8Transcode(span[..sz])} (max \U0010ffff)";
                                return false;
                            }

                            if (n is >= 0xD800 and < 0xE000)
                            {
                                error = $"invalid Unicode code point U+{n:X4}";
                                return false;
                            }

                            var written = new Rune((int)n).EncodeToUtf8(outBuf[outPos..]);
                            outPos += written;
                            span = span[sz..];
                            break;
                        }
                }
            }

            var decodedSlice = outBuf[..outPos];
            value = isByte
                ? decodedSlice.ToArray()
                : SharpStarlark.Runtime.StarlarkString.Utf8Transcode(decodedSlice);
            return true;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Unquotes a Starlark string or bytes literal.
    /// Returns <see cref="string"/> when <paramref name="isByte"/> is false,
    /// or <see cref="byte"/>[] when <paramref name="isByte"/> is true.
    /// </summary>
    internal static bool TryUnquote(string quoted, out object? value, out bool triple, out bool isByte, out string? error)
    {
        value = null;
        triple = false;
        isByte = false;
        error = null;

        var span = quoted.AsSpan();

        // Check for raw and/or bytes prefixes: r"...", b"...", rb"...", or br"...".
        var raw = false;
        if (span.StartsWith("rb") || span.StartsWith("br"))
        {
            raw = true;
            isByte = true;
            span = span[2..];
        }
        else if (span.StartsWith("r"))
        {
            raw = true;
            span = span[1..];
        }
        else if (span.StartsWith("b"))
        {
            isByte = true;
            span = span[1..];
        }

        if (span.Length < 2)
        {
            error = "string literal too short";
            return false;
        }

        if ((span[0] != '"' && span[0] != '\'') || span[0] != span[^1])
        {
            error = "string literal has invalid quotes";
            return false;
        }

        // Check for triple-quoted string.
        var quote = span[0];
        if (span.Length >= 6 &&
            span[1] == quote && span[2] == quote &&
            span[^3] == quote && span[^2] == quote && span[^1] == quote)
        {
            triple = true;
            span = span[3..^3];
        }
        else
        {
            span = span[1..^1];
        }

        // Fast path: raw mode or no escapes/carriage returns.
        ReadOnlySpan<char> unquoteChars = raw ? "\r" : "\\\r";
        if (span.IndexOfAny(unquoteChars) < 0)
        {
            value = isByte ? Encoding.UTF8.GetBytes(span.ToString()) : span.ToString();
            return true;
        }

        StringBuilder? strBuf = isByte ? null : new StringBuilder(span.Length);
        List<byte>? byteBuf = isByte ? new List<byte>(span.Length) : null;

        while (true)
        {
            var i = span.IndexOfAny(unquoteChars);
            if (i < 0)
                i = span.Length;

            if (i > 0)
            {
                AppendChars(span[..i], strBuf, byteBuf);
                span = span[i..];
            }

            if (span.IsEmpty)
                break;

            // Process carriage return (normalize \r\n and \r to \n).
            if (span[0] == '\r')
            {
                AppendByte((byte)'\n', strBuf, byteBuf);
                span = span.Length > 1 && span[1] == '\n' ? span[2..] : span[1..];
                continue;
            }

            // Process escape sequence.
            if (span.Length == 1)
            {
                error = @"truncated escape sequence \";
                return false;
            }

            switch (span[1])
            {
                default:
                    error = $"invalid escape sequence \\{span[1]}";
                    return false;

                case '\n':
                    // Ignore the escape and the line break.
                    span = span[2..];
                    break;

                case '\r':
                    // Ignore the escape and CRLF or CR line break.
                    span = span.Length > 2 && span[2] == '\n' ? span[3..] : span[2..];
                    break;

                case 'a':
                case 'b':
                case 'f':
                case 'n':
                case 'r':
                case 't':
                case 'v':
                case '\\':
                case '\'':
                case '"':
                    AppendByte(Unesc[span[1]], strBuf, byteBuf);
                    span = span[2..];
                    break;

                case >= '0' and <= '7':
                    {
                        int n = span[1] - '0';
                        span = span[2..];
                        for (var k = 1; k < 3; k++)
                        {
                            if (span.IsEmpty || span[0] < '0' || span[0] > '7')
                                break;
                            n = n * 8 + (span[0] - '0');
                            span = span[1..];
                        }

                        if (!isByte && n > 127)
                        {
                            var oct = Convert.ToString(n, 8);
                            error = $@"non-ASCII octal escape \{oct} (use \u{n:X4} for the UTF-8 encoding of U+{n:X4})";
                            return false;
                        }

                        if (n >= 256)
                        {
                            var oct = Convert.ToString(n, 8).PadLeft(3, '0');
                            error = $@"invalid escape sequence \{oct}";
                            return false;
                        }

                        AppendByte((byte)n, strBuf, byteBuf);
                        break;
                    }

                case 'x':
                    {
                        if (span.Length < 4)
                        {
                            error = $"truncated escape sequence {span.ToString()}";
                            return false;
                        }

                        if (!TryParseHex(span[2..4], out var n))
                        {
                            error = $"invalid escape sequence {span[..4].ToString()}";
                            return false;
                        }

                        if (!isByte && n > 127)
                        {
                            error = $@"non-ASCII hex escape {span[..4].ToString()} (use \u{n:X4} for the UTF-8 encoding of U+{n:X4})";
                            return false;
                        }

                        AppendByte((byte)n, strBuf, byteBuf);
                        span = span[4..];
                        break;
                    }

                case 'u':
                case 'U':
                    {
                        var sz = span[1] == 'U' ? 10 : 6;
                        if (span.Length < sz)
                        {
                            error = $"truncated escape sequence {span.ToString()}";
                            return false;
                        }

                        if (!TryParseHex(span[2..sz], out var n))
                        {
                            error = $"invalid escape sequence {span[..sz].ToString()}";
                            return false;
                        }

                        if (n > 0x10FFFF)
                        {
                            error = $@"code point out of range: {span[..sz].ToString()} (max \U0010ffff)";
                            return false;
                        }

                        if (n is >= 0xD800 and < 0xE000)
                        {
                            error = $"invalid Unicode code point U+{n:X4}";
                            return false;
                        }

                        AppendRune(new Rune((int)n), strBuf, byteBuf);
                        span = span[sz..];
                        break;
                    }
            }
        }

        value = isByte ? byteBuf!.ToArray() : strBuf!.ToString();
        return true;
    }

    /// <summary>
    /// Returns a double-quoted Starlark string literal denoting <paramref name="s"/>.
    /// </summary>
    public static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');

        foreach (var rune in s.EnumerateRunes())
            AppendEscapedRune(sb, rune);

        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// Returns a double-quoted Starlark bytes literal (b"...") denoting <paramref name="bytes"/>.
    /// </summary>
    public static string QuoteBytes(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length + 3);
        sb.Append("b\"");

        var remaining = bytes;
        while (!remaining.IsEmpty)
        {
            var status = Rune.DecodeFromUtf8(remaining, out var rune, out var consumed);
            if (status != OperationStatus.Done)
            {
                AppendHexByte(sb, remaining[0]);
                remaining = remaining[1..];
                continue;
            }

            AppendEscapedRune(sb, rune);
            remaining = remaining[consumed..];
        }

        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// Returns a double-quoted Starlark string literal denoting raw UTF-8/byte storage,
    /// escaping invalid UTF-8 bytes as <c>\xNN</c>.
    /// </summary>
    public static string QuoteBytesAsString(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length + 2);
        sb.Append('"');

        var i = 0;
        while (i < bytes.Length)
        {
            var b = bytes[i];
            if (b < 0x80)
            {
                AppendEscapedRune(sb, new Rune(b));
                i++;
                continue;
            }

            var (cp, sz) = SharpStarlark.Runtime.StarlarkString.DecodeUtf8Rune(bytes[i..]);
            if (cp == 0xFFFD && sz == 1)
            {
                AppendHexByte(sb, b);
                i++;
                continue;
            }

            AppendEscapedRune(sb, new Rune(cp));
            i += sz;
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static void AppendHexByte(StringBuilder sb, byte b)
    {
        sb.Append(@"\x");
        sb.Append(HexDigits[b >> 4]);
        sb.Append(HexDigits[b & 0xF]);
    }

    private static void AppendEscapedRune(StringBuilder sb, Rune r)
    {
        switch (r.Value)
        {
            case '"':
                sb.Append("\\\"");
                return;
            case '\\':
                sb.Append(@"\\");
                return;
            case '\a':
                sb.Append(@"\a");
                return;
            case '\b':
                sb.Append(@"\b");
                return;
            case '\f':
                sb.Append(@"\f");
                return;
            case '\n':
                sb.Append(@"\n");
                return;
            case '\r':
                sb.Append(@"\r");
                return;
            case '\t':
                sb.Append(@"\t");
                return;
            case '\v':
                sb.Append(@"\v");
                return;
        }

        if (IsPrint(r))
        {
            if (r.IsAscii)
            {
                sb.Append((char)r.Value);
            }
            else
            {
                Span<char> utf16 = stackalloc char[2];
                var written = r.EncodeToUtf16(utf16);
                sb.Append(utf16[..written]);
            }
            return;
        }

        var v = (uint)r.Value;
        if (v < ' ' || v == 0x7F)
        {
            AppendHexByte(sb, (byte)v);
        }
        else if (v < 0x10000)
        {
            sb.Append(@"\u");
            for (var shift = 12; shift >= 0; shift -= 4)
                sb.Append(HexDigits[(int)((v >> shift) & 0xF)]);
        }
        else
        {
            sb.Append(@"\U");
            for (var shift = 28; shift >= 0; shift -= 4)
                sb.Append(HexDigits[(int)((v >> shift) & 0xF)]);
        }
    }

    // Matches Go's strconv.IsPrint: space or Unicode L, M, N, P, S categories.
    private static bool IsPrint(Rune r)
    {
        if (r.Value == ' ')
            return true;

        return Rune.GetUnicodeCategory(r) is not (
            UnicodeCategory.Control or
            UnicodeCategory.Format or
            UnicodeCategory.Surrogate or
            UnicodeCategory.PrivateUse or
            UnicodeCategory.OtherNotAssigned or
            UnicodeCategory.SpaceSeparator or
            UnicodeCategory.LineSeparator or
            UnicodeCategory.ParagraphSeparator);
    }

    private static bool TryParseHex(ReadOnlySpan<char> digits, out uint result)
    {
        result = 0;
        foreach (var ch in digits)
        {
            uint d;
            if (ch is >= '0' and <= '9') d = (uint)(ch - '0');
            else if (ch is >= 'a' and <= 'f') d = (uint)(ch - 'a' + 10);
            else if (ch is >= 'A' and <= 'F') d = (uint)(ch - 'A' + 10);
            else return false;

            result = (result << 4) | d;
        }
        return true;
    }

    private static bool TryParseHexBytes(ReadOnlySpan<byte> digits, out uint result)
    {
        result = 0;
        foreach (var ch in digits)
        {
            uint d;
            if (ch is >= (byte)'0' and <= (byte)'9') d = (uint)(ch - '0');
            else if (ch is >= (byte)'a' and <= (byte)'f') d = (uint)(ch - 'a' + 10);
            else if (ch is >= (byte)'A' and <= (byte)'F') d = (uint)(ch - 'A' + 10);
            else return false;

            result = (result << 4) | d;
        }
        return true;
    }

    private static void AppendChars(ReadOnlySpan<char> chars, StringBuilder? strBuf, List<byte>? byteBuf)
    {
        if (strBuf is not null)
        {
            strBuf.Append(chars);
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(chars);
        Span<byte> buf = byteCount <= 256 ? stackalloc byte[byteCount] : new byte[byteCount];
        Encoding.UTF8.GetBytes(chars, buf);
        byteBuf!.AddRange(buf);
    }

    private static void AppendByte(byte b, StringBuilder? strBuf, List<byte>? byteBuf)
    {
        if (strBuf is not null)
            strBuf.Append((char)b);
        else
            byteBuf!.Add(b);
    }

    private static void AppendRune(Rune r, StringBuilder? strBuf, List<byte>? byteBuf)
    {
        if (strBuf is not null)
        {
            Span<char> utf16 = stackalloc char[2];
            var written = r.EncodeToUtf16(utf16);
            strBuf.Append(utf16[..written]);
            return;
        }

        Span<byte> utf8 = stackalloc byte[4];
        var bytesWritten = r.EncodeToUtf8(utf8);
        byteBuf!.AddRange(utf8[..bytesWritten]);
    }
}