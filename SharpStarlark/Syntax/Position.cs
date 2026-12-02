using System;
using System.Text;

namespace SharpStarlark.Syntax;

/// <summary>
/// A Starlark lexical token (ported from syntax/scan.go).
/// Keep PLUS_EQ..GTGT_EQ in the same relative order as PLUS..GTGT.
/// </summary>
public enum Token : sbyte
{
    ILLEGAL = 0,
    EOF,

    NEWLINE,
    INDENT,
    OUTDENT,

    // Tokens with values
    IDENT,  // x
    INT,    // 123
    FLOAT,  // 1.23e45
    STRING, // "foo" or 'foo' or '''foo''' or r'foo'
    BYTES,  // b"foo", etc.

    // Punctuation
    PLUS,          // +
    MINUS,         // -
    STAR,          // *
    SLASH,         // /
    SLASHSLASH,    // //
    PERCENT,       // %
    AMP,           // &
    PIPE,          // |
    CIRCUMFLEX,    // ^
    LTLT,          // <<
    GTGT,          // >>
    TILDE,         // ~
    DOT,           // .
    COMMA,         // ,
    EQ,            // =
    SEMI,          // ;
    COLON,         // :
    LPAREN,        // (
    RPAREN,        // )
    LBRACK,        // [
    RBRACK,        // ]
    LBRACE,        // {
    RBRACE,        // }
    LT,            // <
    GT,            // >
    GE,            // >=
    LE,            // <=
    EQL,           // ==
    NEQ,           // !=
    PLUS_EQ,       // +=
    MINUS_EQ,      // -=
    STAR_EQ,       // *=
    SLASH_EQ,      // /=
    SLASHSLASH_EQ, // //=
    PERCENT_EQ,    // %=
    AMP_EQ,        // &=
    PIPE_EQ,       // |=
    CIRCUMFLEX_EQ, // ^=
    LTLT_EQ,       // <<=
    GTGT_EQ,       // >>=
    STARSTAR,      // **

    // Keywords
    AND,
    BREAK,
    CONTINUE,
    DEF,
    ELIF,
    ELSE,
    FOR,
    IF,
    IN,
    LAMBDA,
    LOAD,
    NOT,
    NOT_IN, // synthesized by parser from NOT IN
    OR,
    PASS,
    RETURN,
    WHILE,

    // Reserved words (following Python); unused in Starlark
    AS,
    ASYNC,
    AWAIT,
    CLASS,
    DEL,
    EXCEPT,
    FINALLY,
    FROM,
    GLOBAL,
    IMPORT,
    IS,
    NONLOCAL,
    RAISE,
    TRY,
    WITH,
    YIELD,

    MaxToken
}

public static class TokenExtensions
{
    private static readonly string[] TokenNames = BuildTokenNames();

    private static string[] BuildTokenNames()
    {
        var names = new string[(int)Token.MaxToken];
        names[(int)Token.ILLEGAL] = "illegal token";
        names[(int)Token.EOF] = "end of file";
        names[(int)Token.NEWLINE] = "newline";
        names[(int)Token.INDENT] = "indent";
        names[(int)Token.OUTDENT] = "outdent";
        names[(int)Token.IDENT] = "identifier";
        names[(int)Token.INT] = "int literal";
        names[(int)Token.FLOAT] = "float literal";
        names[(int)Token.STRING] = "string literal";
        names[(int)Token.BYTES] = "bytes literal";
        names[(int)Token.PLUS] = "+";
        names[(int)Token.MINUS] = "-";
        names[(int)Token.STAR] = "*";
        names[(int)Token.SLASH] = "/";
        names[(int)Token.SLASHSLASH] = "//";
        names[(int)Token.PERCENT] = "%";
        names[(int)Token.AMP] = "&";
        names[(int)Token.PIPE] = "|";
        names[(int)Token.CIRCUMFLEX] = "^";
        names[(int)Token.LTLT] = "<<";
        names[(int)Token.GTGT] = ">>";
        names[(int)Token.TILDE] = "~";
        names[(int)Token.DOT] = ".";
        names[(int)Token.COMMA] = ",";
        names[(int)Token.EQ] = "=";
        names[(int)Token.SEMI] = ";";
        names[(int)Token.COLON] = ":";
        names[(int)Token.LPAREN] = "(";
        names[(int)Token.RPAREN] = ")";
        names[(int)Token.LBRACK] = "[";
        names[(int)Token.RBRACK] = "]";
        names[(int)Token.LBRACE] = "{";
        names[(int)Token.RBRACE] = "}";
        names[(int)Token.LT] = "<";
        names[(int)Token.GT] = ">";
        names[(int)Token.GE] = ">=";
        names[(int)Token.LE] = "<=";
        names[(int)Token.EQL] = "==";
        names[(int)Token.NEQ] = "!=";
        names[(int)Token.PLUS_EQ] = "+=";
        names[(int)Token.MINUS_EQ] = "-=";
        names[(int)Token.STAR_EQ] = "*=";
        names[(int)Token.SLASH_EQ] = "/=";
        names[(int)Token.SLASHSLASH_EQ] = "//=";
        names[(int)Token.PERCENT_EQ] = "%=";
        names[(int)Token.AMP_EQ] = "&=";
        names[(int)Token.PIPE_EQ] = "|=";
        names[(int)Token.CIRCUMFLEX_EQ] = "^=";
        names[(int)Token.LTLT_EQ] = "<<=";
        names[(int)Token.GTGT_EQ] = ">>=";
        names[(int)Token.STARSTAR] = "**";
        names[(int)Token.AND] = "and";
        names[(int)Token.BREAK] = "break";
        names[(int)Token.CONTINUE] = "continue";
        names[(int)Token.DEF] = "def";
        names[(int)Token.ELIF] = "elif";
        names[(int)Token.ELSE] = "else";
        names[(int)Token.FOR] = "for";
        names[(int)Token.IF] = "if";
        names[(int)Token.IN] = "in";
        names[(int)Token.LAMBDA] = "lambda";
        names[(int)Token.LOAD] = "load";
        names[(int)Token.NOT] = "not";
        names[(int)Token.NOT_IN] = "not in";
        names[(int)Token.OR] = "or";
        names[(int)Token.PASS] = "pass";
        names[(int)Token.RETURN] = "return";
        names[(int)Token.WHILE] = "while";
        names[(int)Token.AS] = "as";
        names[(int)Token.ASYNC] = "async";
        names[(int)Token.AWAIT] = "await";
        names[(int)Token.CLASS] = "class";
        names[(int)Token.DEL] = "del";
        names[(int)Token.EXCEPT] = "except";
        names[(int)Token.FINALLY] = "finally";
        names[(int)Token.FROM] = "from";
        names[(int)Token.GLOBAL] = "global";
        names[(int)Token.IMPORT] = "import";
        names[(int)Token.IS] = "is";
        names[(int)Token.NONLOCAL] = "nonlocal";
        names[(int)Token.RAISE] = "raise";
        names[(int)Token.TRY] = "try";
        names[(int)Token.WITH] = "with";
        names[(int)Token.YIELD] = "yield";
        return names;
    }

    /// <summary>Matches Go's Token.String().</summary>
    public static string ToTokenString(this Token tok) => TokenNames[(int)tok];

    /// <summary>
    /// Matches Go's Token.GoString() (%#v): quotes punctuation tokens for error messages.
    /// </summary>
    public static string ToQuotedString(this Token tok) =>
        tok is >= Token.PLUS and <= Token.STARSTAR
            ? $"'{TokenNames[(int)tok]}'"
            : TokenNames[(int)tok];
}

/// <summary>
/// Describes a slice of a file whose starting line/column are not (1, 1).
/// </summary>
public readonly record struct FilePortion(byte[] Content, int FirstLine, int FirstCol);

/// <summary>
/// Describes the location of a Unicode scalar (rune) in source input.
/// </summary>
public readonly record struct Position(string? File, int Line, int Col)
{
    public bool IsValid => File is not null;

    public string Filename() => File ?? "<invalid>";

    public static Position Make(string file, int line, int col) => new(file, line, col);

    internal Position Add(string s)
    {
        var line = Line;
        var col = Col;
        var span = s.AsSpan();

        var lastNewline = span.LastIndexOf('\n');
        if (lastNewline >= 0)
        {
            line += span.Count('\n');
            span = span[(lastNewline + 1)..];
            col = 1;
        }

        // Count Unicode scalar values (runes) to match Go's utf8.RuneCountInString.
        foreach (var _ in span.EnumerateRunes())
            col++;

        return new Position(File, line, col);
    }

    internal bool IsBefore(Position other) =>
        Line != other.Line ? Line < other.Line : Col < other.Col;

    public override string ToString()
    {
        var file = Filename();
        if (Line > 0)
            return Col > 0 ? $"{file}:{Line}:{Col}" : $"{file}:{Line}";
        return file;
    }
}

/// <summary>
/// Describes a scanner or parser error with its source position (ported from syntax.Error).
/// </summary>
public sealed class SyntaxException(Position pos, string msg)
    : Exception($"{pos}: {msg}")
{
    public Position Pos { get; } = pos;
    public string Msg { get; } = msg;
}