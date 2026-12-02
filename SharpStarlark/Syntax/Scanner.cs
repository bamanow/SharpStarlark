using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using SharpStarlark.Runtime;

namespace SharpStarlark.Syntax;

/// <summary>
/// Records the position and decoded value associated with each scanned token.
/// </summary>
public struct TokenValue
{
    public string Raw;
    public long Int;
    public BigInteger? BigInt;
    public double Float;
    public string? String;
    public byte[]? Bytes;
    public Position Pos;
}

/// <summary>
/// Lexical scanner for Starlark (ported from syntax/scan.go).
/// </summary>
public sealed class Scanner
{
    private const int EofRune = -1;

    private static readonly Dictionary<string, Token> Keywords = new(StringComparer.Ordinal)
    {
        ["and"] = Token.AND,
        ["break"] = Token.BREAK,
        ["continue"] = Token.CONTINUE,
        ["def"] = Token.DEF,
        ["elif"] = Token.ELIF,
        ["else"] = Token.ELSE,
        ["for"] = Token.FOR,
        ["if"] = Token.IF,
        ["in"] = Token.IN,
        ["lambda"] = Token.LAMBDA,
        ["load"] = Token.LOAD,
        ["not"] = Token.NOT,
        ["or"] = Token.OR,
        ["pass"] = Token.PASS,
        ["return"] = Token.RETURN,
        ["while"] = Token.WHILE,

        // Reserved words (unused in Starlark)
        ["as"] = Token.AS,
        ["async"] = Token.ASYNC,
        ["await"] = Token.AWAIT,
        ["class"] = Token.CLASS,
        ["del"] = Token.DEL,
        ["except"] = Token.EXCEPT,
        ["finally"] = Token.FINALLY,
        ["from"] = Token.FROM,
        ["global"] = Token.GLOBAL,
        ["import"] = Token.IMPORT,
        ["is"] = Token.IS,
        ["nonlocal"] = Token.NONLOCAL,
        ["raise"] = Token.RAISE,
        ["try"] = Token.TRY,
        ["with"] = Token.WITH,
        ["yield"] = Token.YIELD,
    };

    private byte[] _rest;
    private int _offset;
    private int _tokenStart;
    private bool _tokenInProgress;
    private bool _eofReached;
    private Position _pos;
    private int _depth;
    private readonly List<int> _indentStk = new(10) { 0 };
    private int _dents;
    private bool _lineStart = true;
    private readonly bool _keepComments;
    private readonly int _maxIntLiteralDigits;
    private readonly int _maxSourceBytes;
    private readonly int _maxTokens;
    private readonly int _maxLiteralBytes;
    private readonly CancellationToken _cancellationToken;
    private readonly long? _deadlineTimestamp;
    private readonly Func<byte[]?>? _readLineFunc;
    private long _totalSourceBytes;
    private int _tokenCount;
    private int _readOps;

    public List<Comment> LineComments { get; } = [];
    public List<Comment> SuffixComments { get; } = [];
    public Position CurrentPos => _pos;

    public Scanner(
        string filename,
        object? src,
        bool keepComments,
        int maxIntLiteralDigits = FileOptions.DefaultMaxIntLiteralDigits,
        int maxSourceBytes = 0,
        int maxTokens = 0,
        int maxLiteralBytes = 0,
        CancellationToken cancellationToken = default)
        : this(
            filename,
            src,
            keepComments,
            maxIntLiteralDigits,
            maxSourceBytes,
            maxTokens,
            maxLiteralBytes,
            cancellationToken,
            deadlineTimestamp: null)
    {
    }

    internal Scanner(
        string filename,
        object? src,
        bool keepComments,
        int maxIntLiteralDigits,
        int maxSourceBytes,
        int maxTokens,
        int maxLiteralBytes,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxIntLiteralDigits);
        ArgumentOutOfRangeException.ThrowIfNegative(maxSourceBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(maxLiteralBytes);

        CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);

        var firstLine = 1;
        var firstCol = 1;
        if (src is FilePortion portion)
        {
            firstLine = portion.FirstLine;
            firstCol = portion.FirstCol;
        }

        _pos = Position.Make(filename, firstLine, firstCol);
        _keepComments = keepComments;
        _maxIntLiteralDigits = maxIntLiteralDigits;
        _maxSourceBytes = maxSourceBytes;
        _maxTokens = maxTokens;
        _maxLiteralBytes = maxLiteralBytes;
        _cancellationToken = cancellationToken;
        _deadlineTimestamp = deadlineTimestamp;

        if (src is Func<byte[]?> readLine)
        {
            _readLineFunc = readLine;
            _rest = [];
        }
        else
        {
            _rest = ReadSource(filename, src, _maxSourceBytes, _pos, _cancellationToken, _deadlineTimestamp);
            _totalSourceBytes = _rest.Length;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CheckCancellationAndDeadline(CancellationToken cancellationToken, long? deadlineTimestamp)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (deadlineTimestamp.HasValue && Stopwatch.GetTimestamp() >= deadlineTimestamp.Value)
            throw new StarlarkEvalException("Starlark computation cancelled: timeout", StarlarkErrorKind.Cancelled);
    }

    private static byte[] ReadSource(
        string filename,
        object? src,
        int maxSourceBytes,
        Position startPos,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        switch (src)
        {
            case string s:
                if (maxSourceBytes > 0 &&
                    (s.Length > maxSourceBytes || Encoding.UTF8.GetByteCount(s) > maxSourceBytes))
                {
                    Error(startPos, $"source exceeds maximum size ({maxSourceBytes} bytes)");
                }
                return Encoding.UTF8.GetBytes(s);

            case byte[] bytes:
                if (maxSourceBytes > 0 && bytes.Length > maxSourceBytes)
                    Error(startPos, $"source exceeds maximum size ({maxSourceBytes} bytes)");
                return bytes;

            case FilePortion portion:
                if (maxSourceBytes > 0 && portion.Content.Length > maxSourceBytes)
                    Error(startPos, $"source exceeds maximum size ({maxSourceBytes} bytes)");
                return portion.Content;

            case Stream stream:
                return ReadStream(stream, maxSourceBytes, startPos, cancellationToken, deadlineTimestamp);

            case null:
                if (maxSourceBytes <= 0 && !cancellationToken.CanBeCanceled && !deadlineTimestamp.HasValue)
                    return File.ReadAllBytes(filename);

                using (var fs = File.OpenRead(filename))
                {
                    if (maxSourceBytes > 0 && fs.CanSeek && fs.Length > maxSourceBytes)
                        Error(startPos, $"source exceeds maximum size ({maxSourceBytes} bytes)");
                    return ReadStream(fs, maxSourceBytes, startPos, cancellationToken, deadlineTimestamp);
                }

            default:
                throw new ArgumentException($"invalid source: {src.GetType()}", nameof(src));
        }
    }

    private static byte[] ReadStream(
        Stream stream,
        int maxSourceBytes,
        Position startPos,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        if (maxSourceBytes <= 0 && !cancellationToken.CanBeCanceled && !deadlineTimestamp.HasValue)
        {
            using var msFast = new MemoryStream();
            stream.CopyTo(msFast);
            return msFast.ToArray();
        }

        var initialCap = 0;
        if (stream.CanSeek)
        {
            var remaining = Math.Max(0L, stream.Length - stream.Position);
            if (maxSourceBytes > 0 && remaining > maxSourceBytes)
                Error(startPos, $"source exceeds maximum size ({maxSourceBytes} bytes)");
            initialCap = (int)Math.Min(remaining, 64 * 1024);
        }

        using var ms = new MemoryStream(initialCap);
        var buf = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            long total = 0;
            while (true)
            {
                CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);
                var read = stream.Read(buf, 0, buf.Length);
                if (read == 0)
                    break;

                total += read;
                if (maxSourceBytes > 0 && total > maxSourceBytes)
                    Error(startPos, $"source exceeds maximum size ({maxSourceBytes} bytes)");

                ms.Write(buf, 0, read);
            }
            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private int Remaining => _rest.Length - _offset;

    internal static void Error(Position pos, string msg) => throw new SyntaxException(pos, msg);

    private bool IsEof() => Remaining == 0 && !ReadNextLine();

    private bool ReadNextLine()
    {
        if (_readLineFunc is null || _eofReached)
            return false;

        CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);
        var line = _readLineFunc();
        if (line is null || line.Length == 0)
        {
            _eofReached = true;
            return false;
        }

        if (_maxSourceBytes > 0)
        {
            _totalSourceBytes += line.Length;
            if (_totalSourceBytes > _maxSourceBytes)
                Error(_pos, $"source exceeds maximum size ({_maxSourceBytes} bytes)");
        }

        // Preserve any active token bytes from the previous chunk so EndToken() / ScanString() can slice _rest intact.
        if (_tokenInProgress && _offset > _tokenStart)
        {
            var prefixLen = _offset - _tokenStart;
            var combined = new byte[prefixLen + line.Length];
            _rest.AsSpan(_tokenStart, prefixLen).CopyTo(combined);
            line.CopyTo(combined.AsSpan(prefixLen));
            _rest = combined;
            _tokenStart = 0;
            _offset = prefixLen;
        }
        else
        {
            _rest = line;
            _offset = 0;
            _tokenStart = 0;
        }

        return true;
    }

    private int PeekRune()
    {
        if (IsEof())
            return EofRune;

        var b = _rest[_offset];
        if (b < 0x80)
            return b == '\r' ? '\n' : b;

        var (cp, _) = StarlarkString.DecodeUtf8Rune(_rest.AsSpan(_offset));
        return cp;
    }

    private int ReadRune()
    {
        if ((++_readOps & 4095) == 0)
            CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);

        if (Remaining == 0)
        {
            if (!ReadNextLine())
                Error(_pos, "internal scanner error: ReadRune at EOF");
        }

        var b = _rest[_offset];
        if (b < 0x80)
        {
            int r = b;
            _offset++;
            if (r == '\r')
            {
                if (Remaining > 0 && _rest[_offset] == '\n')
                    _offset++;
                r = '\n';
            }

            if (r == '\n')
                _pos = new Position(_pos.File, _pos.Line + 1, 1);
            else
                _pos = new Position(_pos.File, _pos.Line, _pos.Col + 1);

            return r;
        }

        var (cp, size) = StarlarkString.DecodeUtf8Rune(_rest.AsSpan(_offset));
        _offset += size;
        _pos = new Position(_pos.File, _pos.Line, _pos.Col + 1);
        return cp;
    }

    private void StartToken(ref TokenValue val)
    {
        _tokenStart = _offset;
        _tokenInProgress = true;
        val.Raw = "";
        val.Int = 0;
        val.BigInt = null;
        val.Float = 0;
        val.String = null;
        val.Bytes = null;
        val.Pos = _pos;
    }

    private void EndToken(ref TokenValue val)
    {
        _tokenInProgress = false;
        if (val.Raw.Length == 0 && _offset > _tokenStart)
            val.Raw = DecodeRawTokenText(_rest.AsSpan(_tokenStart, _offset - _tokenStart));
    }

    public Token NextToken(ref TokenValue val)
    {
        if ((_tokenCount & 255) == 0)
            CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);

        var tok = NextTokenCore(ref val);
        if (tok != Token.EOF)
        {
            _tokenCount++;
            if (_maxTokens > 0 && _tokenCount > _maxTokens)
                Error(val.Pos, $"source exceeds maximum token count ({_maxTokens})");
        }
        return tok;
    }

    private Token NextTokenCore(ref TokenValue val)
    {
    start:
        int c;
        var blank = false;
        var savedLineStart = _lineStart;

        if (_lineStart)
        {
            _lineStart = false;
            var col = 0;
            while (true)
            {
                c = PeekRune();
                if (c == ' ')
                {
                    col++;
                    ReadRune();
                }
                else if (c == '\t')
                {
                    const int tab = 8;
                    col += tab - (_pos.Col - 1) % tab;
                    ReadRune();
                }
                else
                {
                    break;
                }
            }

            if (c is '#' or '\n' or EofRune)
                blank = true;

            if (!blank && _depth == 0)
            {
                var cur = _indentStk[^1];
                if (col > cur)
                {
                    _dents++;
                    _indentStk.Add(col);
                }
                else if (col < cur)
                {
                    while (_indentStk.Count > 0 && col < _indentStk[^1])
                    {
                        _dents--;
                        _indentStk.RemoveAt(_indentStk.Count - 1);
                    }
                    if (col != _indentStk[^1])
                        Error(_pos, "unindent does not match any outer indentation level");
                }
            }
        }

        if (_dents != 0)
        {
            StartToken(ref val);
            EndToken(ref val);
            if (_dents < 0)
            {
                _dents++;
                return Token.OUTDENT;
            }
            else
            {
                _dents--;
                return Token.INDENT;
            }
        }

        c = PeekRune();

        while (c is ' ' or '\t')
        {
            ReadRune();
            c = PeekRune();
        }

        // Comment
        if (c == '#')
        {
            if (_keepComments)
                StartToken(ref val);

            while (c is not EofRune and not '\n')
            {
                ReadRune();
                c = PeekRune();
            }

            if (_keepComments)
            {
                EndToken(ref val);
                var comment = new Comment(val.Pos, val.Raw);
                if (blank)
                    LineComments.Add(comment);
                else
                    SuffixComments.Add(comment);
            }
        }

        // Newline
        if (c == '\n')
        {
            _lineStart = true;

            if (_depth > 0)
            {
                ReadRune();
                goto start;
            }

            if (blank)
            {
                if (_readLineFunc is null)
                {
                    ReadRune();
                    goto start;
                }
                if (_indentStk.Count > 1)
                {
                    _dents = 1 - _indentStk.Count;
                    _indentStk.RemoveRange(1, _indentStk.Count - 1);
                    goto start;
                }
            }

            StartToken(ref val);
            ReadRune();
            val.Raw = "\n";
            _tokenInProgress = false;
            return Token.NEWLINE;
        }

        // End of file
        if (c == EofRune)
        {
            if (_indentStk.Count > 1)
            {
                if (savedLineStart)
                {
                    _dents = 1 - _indentStk.Count;
                    _indentStk.RemoveRange(1, _indentStk.Count - 1);
                    goto start;
                }

                _lineStart = true;
                StartToken(ref val);
                val.Raw = "\n";
                _tokenInProgress = false;
                return Token.NEWLINE;
            }

            StartToken(ref val);
            EndToken(ref val);
            return Token.EOF;
        }

        // Line continuation
        if (c == '\\')
        {
            ReadRune();
            if (PeekRune() != '\n')
                Error(_pos, "stray backslash in program");
            ReadRune();
            goto start;
        }

        StartToken(ref val);

        // Comma (common case)
        if (c == ',')
        {
            ReadRune();
            EndToken(ref val);
            return Token.COMMA;
        }

        // String literal
        if (c is '"' or '\'')
            return ScanString(ref val, c);

        // Identifier, keyword, or prefixed string literal (r"...", b"...", rb"...", br"...")
        if (IsIdentStart(c))
        {
            if (c is 'r' or 'b' && Remaining > 1 && _rest[_offset + 1] is (byte)'"' or (byte)'\'')
            {
                ReadRune();
                c = PeekRune();
                return ScanString(ref val, c);
            }
            if ((c is 'r' or 'b') && Remaining > 2 &&
                ((c == 'r' && _rest[_offset + 1] == (byte)'b') ||
                 (c == 'b' && _rest[_offset + 1] == (byte)'r')) &&
                _rest[_offset + 2] is (byte)'"' or (byte)'\'')
            {
                ReadRune();
                ReadRune();
                c = PeekRune();
                return ScanString(ref val, c);
            }

            while (IsIdent(c))
            {
                ReadRune();
                c = PeekRune();
            }

            EndToken(ref val);
            return Keywords.TryGetValue(val.Raw, out var kw) ? kw : Token.IDENT;
        }

        // Brackets
        switch (c)
        {
            case '[':
            case '(':
            case '{':
                _depth++;
                if (_depth > 1000)
                    Error(_pos, "excessive nesting");
                ReadRune();
                EndToken(ref val);
                return c switch
                {
                    '[' => Token.LBRACK,
                    '(' => Token.LPAREN,
                    _ => Token.LBRACE
                };

            case ']':
            case ')':
            case '}':
                if (_depth == 0)
                    Error(_pos, $"unexpected '{(char)c}'");
                _depth--;
                ReadRune();
                EndToken(ref val);
                return c switch
                {
                    ']' => Token.RBRACK,
                    ')' => Token.RPAREN,
                    _ => Token.RBRACE
                };
        }

        // Number literal or '.'
        if (IsDigit(c) || c == '.')
            return ScanNumber(ref val, c);

        // Other punctuation
        Token tok;
        switch (c)
        {
            case '=':
            case '<':
            case '>':
            case '!':
            case '+':
            case '-':
            case '%':
            case '/':
            case '&':
            case '|':
            case '^':
                {
                    var start = _pos;
                    ReadRune();
                    if (PeekRune() == '=')
                    {
                        ReadRune();
                        tok = c switch
                        {
                            '<' => Token.LE,
                            '>' => Token.GE,
                            '=' => Token.EQL,
                            '!' => Token.NEQ,
                            '+' => Token.PLUS_EQ,
                            '-' => Token.MINUS_EQ,
                            '/' => Token.SLASH_EQ,
                            '%' => Token.PERCENT_EQ,
                            '&' => Token.AMP_EQ,
                            '|' => Token.PIPE_EQ,
                            _ => Token.CIRCUMFLEX_EQ
                        };
                        break;
                    }

                    switch (c)
                    {
                        case '=': tok = Token.EQ; break;
                        case '<':
                            if (PeekRune() == '<')
                            {
                                ReadRune();
                                if (PeekRune() == '=') { ReadRune(); tok = Token.LTLT_EQ; }
                                else tok = Token.LTLT;
                            }
                            else tok = Token.LT;
                            break;
                        case '>':
                            if (PeekRune() == '>')
                            {
                                ReadRune();
                                if (PeekRune() == '=') { ReadRune(); tok = Token.GTGT_EQ; }
                                else tok = Token.GTGT;
                            }
                            else tok = Token.GT;
                            break;
                        case '!':
                            Error(start, "unexpected input character '!'");
                            tok = Token.ILLEGAL;
                            break;
                        case '+': tok = Token.PLUS; break;
                        case '-': tok = Token.MINUS; break;
                        case '/':
                            if (PeekRune() == '/')
                            {
                                ReadRune();
                                if (PeekRune() == '=') { ReadRune(); tok = Token.SLASHSLASH_EQ; }
                                else tok = Token.SLASHSLASH;
                            }
                            else tok = Token.SLASH;
                            break;
                        case '%': tok = Token.PERCENT; break;
                        case '&': tok = Token.AMP; break;
                        case '|': tok = Token.PIPE; break;
                        default: tok = Token.CIRCUMFLEX; break;
                    }
                    break;
                }

            case ':':
                ReadRune();
                tok = Token.COLON;
                break;

            case ';':
                ReadRune();
                tok = Token.SEMI;
                break;

            case '~':
                ReadRune();
                tok = Token.TILDE;
                break;

            case '*':
                ReadRune();
                switch (PeekRune())
                {
                    case '*':
                        ReadRune();
                        tok = Token.STARSTAR;
                        break;
                    case '=':
                        ReadRune();
                        tok = Token.STAR_EQ;
                        break;
                    default:
                        tok = Token.STAR;
                        break;
                }
                break;

            default:
                Error(_pos, $"unexpected input character {FormatCharLiteral(c)}");
                return Token.ILLEGAL;
        }

        EndToken(ref val);
        return tok;
    }

    private Token ScanString(ref TokenValue val, int quote)
    {
        var start = _pos;
        var qByte = (byte)quote;
        var triple = Remaining >= 3 &&
                     _rest[_offset] == qByte &&
                     _rest[_offset + 1] == qByte &&
                     _rest[_offset + 2] == qByte;

        // Generous upper bound on raw literal bytes during scanning to fail fast on oversized
        // literals (including escape/line-continuation expansion) before buffering unbounded memory.
        var rawByteCap = _maxLiteralBytes > 0
            ? (int)Math.Min(int.MaxValue, (long)_maxLiteralBytes * 10 + 64)
            : 0;

        ReadRune();

        if (!triple)
        {
            while (true)
            {
                if (IsEof())
                    Error(val.Pos, "unexpected EOF in string");

                var c = ReadRune();
                if (rawByteCap > 0 && _offset - _tokenStart > rawByteCap)
                    Error(start, $"string literal exceeds maximum length ({_maxLiteralBytes} bytes)");

                if (c == quote)
                    break;
                if (c == '\n')
                    Error(val.Pos, "unexpected newline in string");
                if (c == '\\')
                {
                    if (IsEof())
                        Error(val.Pos, "unexpected EOF in string");
                    ReadRune();
                    if (rawByteCap > 0 && _offset - _tokenStart > rawByteCap)
                        Error(start, $"string literal exceeds maximum length ({_maxLiteralBytes} bytes)");
                }
            }
        }
        else
        {
            ReadRune();
            ReadRune();

            var quoteCount = 0;
            while (true)
            {
                if (IsEof())
                    Error(val.Pos, "unexpected EOF in string");

                var c = ReadRune();
                if (rawByteCap > 0 && _offset - _tokenStart > rawByteCap)
                    Error(start, $"string literal exceeds maximum length ({_maxLiteralBytes} bytes)");

                if (c == quote)
                {
                    quoteCount++;
                    if (quoteCount == 3)
                        break;
                }
                else
                {
                    quoteCount = 0;
                }

                if (c == '\\')
                {
                    if (IsEof())
                        Error(val.Pos, "unexpected EOF in string");
                    ReadRune();
                    if (rawByteCap > 0 && _offset - _tokenStart > rawByteCap)
                        Error(start, $"string literal exceeds maximum length ({_maxLiteralBytes} bytes)");
                }
            }
        }

        var rawBytes = _rest.AsSpan(_tokenStart, _offset - _tokenStart);
        _tokenInProgress = false;
        val.Raw = DecodeRawTokenText(rawBytes);

        if (!QuoteUtil.TryUnquoteBytes(rawBytes, out var unquoted, out _, out var isByte, out var err))
            Error(start, err!);

        if (isByte)
        {
            var bytes = (byte[])unquoted!;
            if (_maxLiteralBytes > 0 && bytes.Length > _maxLiteralBytes)
                Error(start, $"bytes literal exceeds maximum length ({_maxLiteralBytes} bytes)");
            val.Bytes = bytes;
            return Token.BYTES;
        }

        var str = (string)unquoted!;
        if (_maxLiteralBytes > 0 &&
            (str.Length > _maxLiteralBytes || Encoding.UTF8.GetByteCount(str) > _maxLiteralBytes))
        {
            Error(start, $"string literal exceeds maximum length ({_maxLiteralBytes} bytes)");
        }
        val.String = str;
        return Token.STRING;
    }

    private static string DecodeRawTokenText(ReadOnlySpan<byte> rawBytes)
    {
        if (rawBytes.IsEmpty)
            return "";

        if (rawBytes.IndexOf((byte)'\r') < 0 && Utf8.IsValid(rawBytes))
            return Encoding.UTF8.GetString(rawBytes);

        var sb = new StringBuilder(rawBytes.Length);
        Span<char> utf16 = stackalloc char[2];
        var i = 0;
        while (i < rawBytes.Length)
        {
            var b = rawBytes[i];
            if (b < 0x80)
            {
                if (b == (byte)'\r')
                {
                    if (i + 1 < rawBytes.Length && rawBytes[i + 1] == (byte)'\n')
                        i += 2;
                    else
                        i++;
                    sb.Append('\n');
                }
                else
                {
                    sb.Append((char)b);
                    i++;
                }
                continue;
            }

            var (cp, sz) = StarlarkString.DecodeUtf8Rune(rawBytes[i..]);
            if (cp <= 0xFFFF)
            {
                sb.Append((char)cp);
            }
            else
            {
                var written = new Rune(cp).EncodeToUtf16(utf16);
                sb.Append(utf16[..written]);
            }
            i += sz;
        }

        return sb.ToString();
    }

    private Token ScanNumber(ref TokenValue val, int c)
    {
        var start = _pos;
        var fraction = false;
        var exponent = false;

        if (c == '.')
        {
            ReadRune();
            c = PeekRune();
            if (!IsDigit(c))
            {
                EndToken(ref val);
                return Token.DOT;
            }
            fraction = true;
        }
        else if (c == '0')
        {
            ReadRune();
            c = PeekRune();

            if (c == '.')
            {
                fraction = true;
            }
            else if (c is 'x' or 'X')
            {
                ReadRune();
                c = PeekRune();
                if (!IsHexDigit(c))
                    Error(start, "invalid hex literal");
                while (IsHexDigit(c))
                {
                    ReadRune();
                    c = PeekRune();
                }
            }
            else if (c is 'o' or 'O')
            {
                ReadRune();
                c = PeekRune();
                if (!IsOctalDigit(c))
                    Error(_pos, "invalid octal literal");
                while (IsOctalDigit(c))
                {
                    ReadRune();
                    c = PeekRune();
                }
            }
            else if (c is 'b' or 'B')
            {
                ReadRune();
                c = PeekRune();
                if (!IsBinaryDigit(c))
                    Error(_pos, "invalid binary literal");
                while (IsBinaryDigit(c))
                {
                    ReadRune();
                    c = PeekRune();
                }
            }
            else
            {
                // Float or obsolete octal "0755"
                var allZeros = true;
                var octal = true;
                while (IsDigit(c))
                {
                    if (c != '0') allZeros = false;
                    if (c > '7') octal = false;
                    ReadRune();
                    c = PeekRune();
                }

                if (c == '.')
                {
                    fraction = true;
                }
                else if (c is 'e' or 'E')
                {
                    exponent = true;
                }
                else if (octal && !allZeros)
                {
                    EndToken(ref val);
                    Error(_pos, $"obsolete form of octal literal; use 0o{val.Raw[1..]}");
                }
            }
        }
        else
        {
            while (IsDigit(c))
            {
                ReadRune();
                c = PeekRune();
            }

            if (c == '.')
                fraction = true;
            else if (c is 'e' or 'E')
                exponent = true;
        }

        if (fraction)
        {
            ReadRune(); // consume '.'
            c = PeekRune();
            while (IsDigit(c))
            {
                ReadRune();
                c = PeekRune();
            }

            if (c is 'e' or 'E')
                exponent = true;
        }

        if (exponent)
        {
            ReadRune(); // consume [eE]
            c = PeekRune();
            if (c is '+' or '-')
            {
                ReadRune();
                c = PeekRune();
                if (!IsDigit(c))
                    Error(_pos, "invalid float literal");
            }
            while (IsDigit(c))
            {
                ReadRune();
                c = PeekRune();
            }
        }

        EndToken(ref val);

        if (fraction || exponent)
        {
            if (!double.TryParse(val.Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out val.Float) ||
                double.IsInfinity(val.Float))
            {
                Error(_pos, "invalid float literal");
            }
            return Token.FLOAT;
        }

        ParseInteger(val.Raw, start, _maxIntLiteralDigits, out val.Int, out val.BigInt);
        return Token.INT;
    }

    private static void ParseInteger(
        string raw,
        Position start,
        int maxIntLiteralDigits,
        out long intVal,
        out BigInteger? bigIntVal)
    {
        intVal = 0;
        bigIntVal = null;

        if (raw.Length > 2 && raw[0] == '0' && raw[1] is 'x' or 'X')
        {
            ParseRadix(raw.AsSpan(2), 16, start, maxIntLiteralDigits, out intVal, out bigIntVal);
            return;
        }

        if (raw.Length > 2 && raw[0] == '0' && raw[1] is 'o' or 'O')
        {
            ParseRadix(raw.AsSpan(2), 8, start, maxIntLiteralDigits, out intVal, out bigIntVal);
            return;
        }

        if (raw.Length > 2 && raw[0] == '0' && raw[1] is 'b' or 'B')
        {
            ParseRadix(raw.AsSpan(2), 2, start, maxIntLiteralDigits, out intVal, out bigIntVal);
            return;
        }

        // Decimal: reject leading zeros unless all digits are '0' (matches Go ParseInt base 0)
        if (raw.Length > 1 && raw[0] == '0')
        {
            foreach (var ch in raw)
            {
                if (ch != '0')
                    Error(start, "invalid int literal");
            }
            intVal = 0;
            return;
        }

        if (maxIntLiteralDigits > 0 && raw.Length > maxIntLiteralDigits)
            Error(start, $"int literal exceeds maximum length ({maxIntLiteralDigits} digits)");

        if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out intVal))
            return;

        if (BigInteger.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var big))
        {
            bigIntVal = big;
            return;
        }

        Error(start, "invalid int literal");
    }

    private static void ParseRadix(
        ReadOnlySpan<char> digits,
        int radix,
        Position start,
        int maxIntLiteralDigits,
        out long intVal,
        out BigInteger? bigIntVal)
    {
        intVal = 0;
        bigIntVal = null;

        if (digits.IsEmpty)
            Error(start, "invalid int literal");

        var bitsPerDigit = radix switch
        {
            16 => 4,
            8 => 3,
            2 => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(radix)),
        };

        var firstNonZero = -1;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = RadixDigitValue(digits[i]);
            if (d >= (uint)radix)
                Error(start, "invalid int literal");
            if (firstNonZero < 0 && d != 0)
                firstNonZero = i;
        }

        if (firstNonZero < 0)
        {
            intVal = 0;
            return;
        }

        var significant = digits[firstNonZero..];
        var leadDigit = RadixDigitValue(significant[0]);
        var exactBits = (long)(significant.Length - 1) * bitsPerDigit + (32 - BitOperations.LeadingZeroCount(leadDigit));

        if (maxIntLiteralDigits > 0)
        {
            var maxBits = (long)Math.Ceiling(maxIntLiteralDigits * 3.3219280948873626);
            if (exactBits > maxBits)
                Error(start, $"int literal exceeds maximum length ({maxIntLiteralDigits} digits)");
        }

        // Fast path into non-negative signed 64-bit integer
        if (exactBits <= 63)
        {
            long acc = 0;
            for (var i = 0; i < significant.Length; i++)
                acc = (acc << bitsPerDigit) | (long)RadixDigitValue(significant[i]);
            intVal = acc;
            return;
        }

        // O(N) linear-time bit packing into little-endian unsigned byte array
        var byteCountLong = (exactBits + 7) >> 3;
        if (byteCountLong > Array.MaxLength)
            Error(start, "int literal too large");

        var bytes = new byte[(int)byteCountLong];
        ulong bitBuf = 0;
        var bitCount = 0;
        var byteIdx = 0;

        for (var i = significant.Length - 1; i >= 0; i--)
        {
            bitBuf |= (ulong)RadixDigitValue(significant[i]) << bitCount;
            bitCount += bitsPerDigit;
            if (bitCount >= 8)
            {
                bytes[byteIdx++] = (byte)bitBuf;
                bitBuf >>= 8;
                bitCount -= 8;
            }
        }

        if (bitBuf != 0)
            bytes[byteIdx] = (byte)bitBuf;

        bigIntVal = new BigInteger(bytes, isUnsigned: true, isBigEndian: false);
    }

    private static uint RadixDigitValue(char ch) => ch switch
    {
        >= '0' and <= '9' => (uint)(ch - '0'),
        >= 'a' and <= 'f' => (uint)(ch - 'a' + 10),
        >= 'A' and <= 'F' => (uint)(ch - 'A' + 10),
        _ => uint.MaxValue,
    };

    private static bool IsIdent(int c) => IsDigit(c) || IsIdentStart(c);

    private static bool IsIdentStart(int c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_' ||
        (c >= 0x80 && Rune.IsValid(c) && Rune.IsLetter(new Rune(c)));

    private static bool IsDigit(int c) => c is >= '0' and <= '9';
    private static bool IsOctalDigit(int c) => c is >= '0' and <= '7';
    private static bool IsHexDigit(int c) => IsDigit(c) || c is (>= 'A' and <= 'F') or (>= 'a' and <= 'f');
    private static bool IsBinaryDigit(int c) => c is '0' or '1';

    private static string FormatCharLiteral(int c) => c switch
    {
        '\'' => @"'\''",
        '\\' => @"'\\'",
        >= ' ' and <= '~' => $"'{(char)c}'",
        >= 0 and <= 0xFF => $@"'\x{c:x2}'",
        >= 0 and <= 0xFFFF => $@"'\u{c:x4}'",
        _ => $@"'\U{c:x8}'"
    };
}