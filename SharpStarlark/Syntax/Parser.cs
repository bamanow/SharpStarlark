using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace SharpStarlark.Syntax;

/// <summary>
/// Flags controlling optional parser functionality (ported from syntax.Mode).
/// </summary>
[Flags]
public enum ParseMode : uint
{
    None = 0,
    RetainComments = 1 << 0, // retain comments in AST; see Node.Comments
}

public sealed partial class FileOptions
{
    /// <summary>
    /// Parses Starlark source input and returns the corresponding syntax tree.
    /// <paramref name="src"/> may be <see cref="string"/>, <see cref="byte"/>[],
    /// <see cref="System.IO.Stream"/>, <see cref="FilePortion"/>, or <c>null</c> (reads <paramref name="filename"/>).
    /// </summary>
    public FileNode Parse(string filename, object? src = null, ParseMode mode = ParseMode.None) =>
        ParseInternal(
            filename,
            src,
            mode,
            maxSourceBytes: 0,
            maxTokens: 0,
            maxAstNodes: 0,
            maxLiteralBytes: 0,
            maxIntLiteralDigits: null,
            cancellationToken: default,
            deadlineTimestamp: null,
            maxDepth: null);

    internal FileNode ParseInternal(
        string filename,
        object? src,
        ParseMode mode,
        int maxSourceBytes,
        int maxTokens,
        int maxAstNodes,
        int maxLiteralBytes,
        int? maxIntLiteralDigits,
        CancellationToken cancellationToken,
        long? deadlineTimestamp = null,
        int? maxDepth = null)
    {
        var scanner = new Scanner(
            filename,
            src,
            (mode & ParseMode.RetainComments) != 0,
            maxIntLiteralDigits ?? MaxIntLiteralDigits,
            maxSourceBytes,
            maxTokens,
            maxLiteralBytes,
            cancellationToken,
            deadlineTimestamp);
        var parser = new Parser(this, scanner, maxDepth, maxAstNodes, cancellationToken, deadlineTimestamp);

        parser.NextToken(); // read first lookahead token
        var file = parser.ParseFile();
        file.Path = filename;
        parser.AssignComments(file);
        return file;
    }

    /// <summary>
    /// Parses a single REPL compound statement using <paramref name="readLine"/> to fetch lines on demand.
    /// </summary>
    public FileNode ParseCompoundStmt(string filename, Func<byte[]?> readLine)
    {
        var scanner = new Scanner(filename, readLine, keepComments: false, MaxIntLiteralDigits);
        var parser = new Parser(this, scanner);

        parser.NextToken(); // read first lookahead token

        var stmts = new List<Stmt>();
        switch (parser.CurrentToken)
        {
            case Token.DEF:
            case Token.IF:
            case Token.FOR:
            case Token.WHILE:
                parser.ParseStmt(stmts);
                break;

            case Token.NEWLINE:
            case Token.EOF:
                // blank line or immediate EOF
                break;

            default:
                parser.ParseSimpleStmt(stmts, consumeNewline: false);
                // Require but don't consume newline (or accept EOF), to avoid blocking again.
                if (parser.CurrentToken is not (Token.NEWLINE or Token.EOF))
                    Scanner.Error(scanner.CurrentPos, "invalid syntax");
                break;
        }

        return new FileNode
        {
            Options = this,
            Path = filename,
            Stmts = stmts,
        };
    }

    /// <summary>
    /// Parses a single Starlark expression (comma-separated expressions parse as a tuple).
    /// </summary>
    public Expr ParseExpr(string filename, object? src = null, ParseMode mode = ParseMode.None) =>
        ParseExprInternal(
            filename,
            src,
            mode,
            maxSourceBytes: 0,
            maxTokens: 0,
            maxAstNodes: 0,
            maxLiteralBytes: 0,
            maxIntLiteralDigits: null,
            cancellationToken: default,
            deadlineTimestamp: null,
            maxDepth: null);

    internal Expr ParseExprInternal(
        string filename,
        object? src,
        ParseMode mode,
        int maxSourceBytes,
        int maxTokens,
        int maxAstNodes,
        int maxLiteralBytes,
        int? maxIntLiteralDigits,
        CancellationToken cancellationToken,
        long? deadlineTimestamp = null,
        int? maxDepth = null)
    {
        var scanner = new Scanner(
            filename,
            src,
            (mode & ParseMode.RetainComments) != 0,
            maxIntLiteralDigits ?? MaxIntLiteralDigits,
            maxSourceBytes,
            maxTokens,
            maxLiteralBytes,
            cancellationToken,
            deadlineTimestamp);
        var parser = new Parser(this, scanner, maxDepth, maxAstNodes, cancellationToken, deadlineTimestamp);

        parser.NextToken(); // read first lookahead token

        // Use ParseExpr, not ParseTest, to permit an unparenthesized tuple.
        var expr = parser.ParseExpr(inParens: false);

        // A following newline (e.g. "f()\n") appears outside any brackets,
        // on a non-blank line, and thus results in a NEWLINE token.
        if (parser.CurrentToken == Token.NEWLINE)
            parser.NextToken();

        if (parser.CurrentToken != Token.EOF)
            Scanner.Error(scanner.CurrentPos, $"got {parser.CurrentToken.ToQuotedString()} after expression, want EOF");

        parser.AssignComments(expr);
        return expr;
    }
}

/// <summary>
/// Recursive-descent parser for Starlark (ported from syntax/parse.go).
/// </summary>
internal sealed class Parser
{
    private const int DesktopMaxDepth = 1000;
    // Each nested expression increments _depth ~2x and pushes ~5 C# frames; 200 stays well within
    // browser WASM call-stack limits (including Safari/WebKit under Mono interpreter).
    private const int BrowserMaxDepth = 200;
    private static readonly int EffectiveMaxDepth = OperatingSystem.IsBrowser() || OperatingSystem.IsWasi() ? BrowserMaxDepth : DesktopMaxDepth;

    private static readonly sbyte[] Precedence = BuildPrecedenceTable();

    private static sbyte[] BuildPrecedenceTable()
    {
        var table = new sbyte[(int)Token.MaxToken];
        Array.Fill(table, (sbyte)-1);

        Token[][] levels =
        [
            [Token.OR],
            [Token.AND],
            [Token.NOT],
            [Token.EQL, Token.NEQ, Token.LT, Token.GT, Token.LE, Token.GE, Token.IN, Token.NOT_IN],
            [Token.PIPE],
            [Token.CIRCUMFLEX],
            [Token.AMP],
            [Token.LTLT, Token.GTGT],
            [Token.MINUS, Token.PLUS],
            [Token.STAR, Token.PERCENT, Token.SLASH, Token.SLASHSLASH],
        ];

        for (var level = 0; level < levels.Length; level++)
        {
            foreach (var tok in levels[level])
                table[(int)tok] = (sbyte)level;
        }

        return table;
    }

    private readonly FileOptions _options;
    private readonly Scanner _in;
    private readonly int _maxDepth;
    private readonly int _maxAstNodes;
    private readonly CancellationToken _cancellationToken;
    private readonly long? _deadlineTimestamp;
    private Token _tok;
    private TokenValue _tokVal;
    private int _depth;
    private int _astNodeCount;

    internal Token CurrentToken => _tok;

    internal Parser(
        FileOptions options,
        Scanner scanner,
        int? maxDepth = null,
        int maxAstNodes = 0,
        CancellationToken cancellationToken = default,
        long? deadlineTimestamp = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxAstNodes);
        _options = options;
        _in = scanner;
        _maxDepth = maxDepth ?? EffectiveMaxDepth;
        _maxAstNodes = maxAstNodes;
        _cancellationToken = cancellationToken;
        _deadlineTimestamp = deadlineTimestamp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T Track<T>(T node) where T : Node
    {
        _astNodeCount++;
        if ((_astNodeCount & 255) == 0)
            Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);
        if (_maxAstNodes > 0 && _astNodeCount > _maxAstNodes)
            Scanner.Error(_in.CurrentPos, $"AST exceeds maximum node count ({_maxAstNodes})");
        return node;
    }

    private void Enter()
    {
        _depth++;
        if (_depth > _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            Scanner.Error(_in.CurrentPos, "excessive nesting");
    }

    private void Leave() => _depth--;

    internal Position NextToken()
    {
        var oldPos = _tokVal.Pos;
        _tok = _in.NextToken(ref _tokVal);
        return oldPos;
    }

    // file_input = (NEWLINE | stmt)* EOF
    internal FileNode ParseFile()
    {
        var stmts = new List<Stmt>();
        while (_tok != Token.EOF)
        {
            if (_tok == Token.NEWLINE)
            {
                NextToken();
                continue;
            }
            ParseStmt(stmts);
        }

        return Track(new FileNode
        {
            Options = _options,
            Stmts = stmts,
        });
    }

    internal void ParseStmt(List<Stmt> stmts)
    {
        switch (_tok)
        {
            case Token.DEF:
                stmts.Add(ParseDefStmt());
                break;
            case Token.IF:
                stmts.Add(ParseIfStmt());
                break;
            case Token.FOR:
                stmts.Add(ParseForStmt());
                break;
            case Token.WHILE:
                stmts.Add(ParseWhileStmt());
                break;
            default:
                ParseSimpleStmt(stmts, consumeNewline: true);
                break;
        }
    }

    private DefStmt ParseDefStmt()
    {
        var defPos = NextToken(); // consume DEF
        var id = ParseIdent();
        var lparen = Consume(Token.LPAREN);
        var pars = ParseParams();
        var rparen = Consume(Token.RPAREN);
        Consume(Token.COLON);
        var body = ParseSuite();

        return Track(new DefStmt
        {
            Def = defPos,
            Name = id,
            Lparen = lparen,
            Params = pars,
            Rparen = rparen,
            Body = body,
        });
    }

    private IfStmt ParseIfStmt()
    {
        var ifPos = NextToken(); // consume IF
        var cond = ParseTest();
        Consume(Token.COLON);
        var body = ParseSuite();

        var ifStmt = Track(new IfStmt
        {
            If = ifPos,
            Cond = cond,
            True = body,
        });

        var tail = ifStmt;
        while (_tok == Token.ELIF)
        {
            var elifPos = NextToken(); // consume ELIF
            var elifCond = ParseTest();
            Consume(Token.COLON);
            var elifBody = ParseSuite();

            var elif = Track(new IfStmt
            {
                If = elifPos,
                Cond = elifCond,
                True = elifBody,
            });
            tail.ElsePos = elifPos;
            tail.False = [elif];
            tail = elif;
        }

        if (_tok == Token.ELSE)
        {
            tail.ElsePos = NextToken(); // consume ELSE
            Consume(Token.COLON);
            tail.False = ParseSuite();
        }

        return ifStmt;
    }

    private ForStmt ParseForStmt()
    {
        var forPos = NextToken(); // consume FOR
        var vars = ParseForLoopVariables();
        Consume(Token.IN);
        var x = ParseExpr(inParens: false);
        Consume(Token.COLON);
        var body = ParseSuite();

        return Track(new ForStmt
        {
            For = forPos,
            Vars = vars,
            X = x,
            Body = body,
        });
    }

    private WhileStmt ParseWhileStmt()
    {
        var whilePos = NextToken(); // consume WHILE
        var cond = ParseTest();
        Consume(Token.COLON);
        var body = ParseSuite();

        return Track(new WhileStmt
        {
            While = whilePos,
            Cond = cond,
            Body = body,
        });
    }

    // loop_variables = primary_with_suffix (COMMA primary_with_suffix)* COMMA?
    private Expr ParseForLoopVariables()
    {
        // Avoid ParseExpr because it would consume the IN token following x in "for x in y: ...".
        var v = ParsePrimaryWithSuffix();
        if (_tok != Token.COMMA)
            return v;

        var list = new List<Expr> { v };
        while (_tok == Token.COMMA)
        {
            NextToken();
            if (TerminatesExprList(_tok))
                break;
            list.Add(ParsePrimaryWithSuffix());
        }

        return Track(new TupleExpr { List = list });
    }

    // simple_stmt = small_stmt (SEMI small_stmt)* SEMI? NEWLINE
    internal void ParseSimpleStmt(List<Stmt> stmts, bool consumeNewline)
    {
        while (true)
        {
            stmts.Add(ParseSmallStmt());
            if (_tok != Token.SEMI)
                break;
            NextToken(); // consume SEMI
            if (_tok is Token.NEWLINE or Token.EOF)
                break;
        }

        // EOF without NEWLINE occurs in `if x: pass`, for example.
        if (_tok != Token.EOF && consumeNewline)
            Consume(Token.NEWLINE);
    }

    private Stmt ParseSmallStmt()
    {
        switch (_tok)
        {
            case Token.RETURN:
                {
                    var pos = NextToken(); // consume RETURN
                    Expr? result = null;
                    if (_tok is not (Token.EOF or Token.NEWLINE or Token.SEMI))
                        result = ParseExpr(inParens: false);
                    return Track(new ReturnStmt { Return = pos, Result = result });
                }

            case Token.BREAK:
            case Token.CONTINUE:
            case Token.PASS:
                {
                    var tok = _tok;
                    var pos = NextToken();
                    return Track(new BranchStmt { Token = tok, TokenPos = pos });
                }

            case Token.LOAD:
                return ParseLoadStmt();
        }

        var x = ParseExpr(inParens: false);
        switch (_tok)
        {
            case Token.EQ:
            case Token.PLUS_EQ:
            case Token.MINUS_EQ:
            case Token.STAR_EQ:
            case Token.SLASH_EQ:
            case Token.SLASHSLASH_EQ:
            case Token.PERCENT_EQ:
            case Token.AMP_EQ:
            case Token.PIPE_EQ:
            case Token.CIRCUMFLEX_EQ:
            case Token.LTLT_EQ:
            case Token.GTGT_EQ:
                {
                    var op = _tok;
                    var pos = NextToken(); // consume op
                    var rhs = ParseExpr(inParens: false);
                    return Track(new AssignStmt { OpPos = pos, Op = op, LHS = x, RHS = rhs });
                }
        }

        return Track(new ExprStmt { X = x });
    }

    // stmt = LOAD '(' STRING {',' (IDENT '=')? STRING} [','] ')'
    private LoadStmt ParseLoadStmt()
    {
        var loadPos = NextToken(); // consume LOAD
        var lparen = Consume(Token.LPAREN);

        if (_tok != Token.STRING)
            Scanner.Error(_in.CurrentPos, "first operand of load statement must be a string literal");

        var module = (Literal)ParsePrimary();

        var from = new List<Ident>();
        var to = new List<Ident>();

        while (_tok != Token.RPAREN && _tok != Token.EOF)
        {
            Consume(Token.COMMA);
            if (_tok == Token.RPAREN)
                break; // allow trailing comma

            switch (_tok)
            {
                case Token.STRING:
                    {
                        // load("module", "id") -> To name is same as original.
                        var lit = (Literal)ParsePrimary();
                        var id = Track(new Ident
                        {
                            NamePos = lit.TokenPos.Add("\""),
                            Name = (string)lit.Value!,
                        });
                        to.Add(id);
                        from.Add(id);
                        break;
                    }

                case Token.IDENT:
                    {
                        // load("module", to="from")
                        var id = ParseIdent();
                        to.Add(id);
                        if (_tok != Token.EQ)
                            Scanner.Error(_in.CurrentPos, $"load operand must be \"{id.Name}\" or {id.Name}=\"originalname\" (want '=' after {id.Name})");
                        Consume(Token.EQ);
                        if (_tok != Token.STRING)
                            Scanner.Error(_in.CurrentPos, $"original name of loaded symbol must be quoted: {id.Name}=\"originalname\"");
                        var lit = (Literal)ParsePrimary();
                        from.Add(Track(new Ident
                        {
                            NamePos = lit.TokenPos.Add("\""),
                            Name = (string)lit.Value!,
                        }));
                        break;
                    }

                default:
                    Scanner.Error(_in.CurrentPos, $"load operand must be \"name\" or localname=\"name\" (got {_tok.ToQuotedString()})");
                    break;
            }
        }

        var rparen = Consume(Token.RPAREN);

        if (to.Count == 0)
            Scanner.Error(lparen, "load statement must import at least 1 symbol");

        return Track(new LoadStmt
        {
            Load = loadPos,
            Module = module,
            To = to,
            From = from,
            Rparen = rparen,
        });
    }

    // suite = simple_stmt | NEWLINE INDENT stmt+ OUTDENT
    private List<Stmt> ParseSuite()
    {
        Enter();
        try
        {
            if (_tok == Token.NEWLINE)
            {
                NextToken(); // consume NEWLINE
                Consume(Token.INDENT);
                var stmts = new List<Stmt>();
                while (_tok != Token.OUTDENT && _tok != Token.EOF)
                    ParseStmt(stmts);
                Consume(Token.OUTDENT);
                return stmts;
            }

            var simple = new List<Stmt>();
            ParseSimpleStmt(simple, consumeNewline: true);
            return simple;
        }
        finally
        {
            Leave();
        }
    }

    private Ident ParseIdent()
    {
        if (_tok != Token.IDENT)
            Scanner.Error(_in.CurrentPos, "not an identifier");

        var id = Track(new Ident
        {
            NamePos = _tokVal.Pos,
            Name = _tokVal.Raw,
        });
        NextToken();
        return id;
    }

    private Position Consume(Token expected)
    {
        if (_tok != expected)
            Scanner.Error(_in.CurrentPos, $"got {_tok.ToQuotedString()}, want {expected.ToQuotedString()}");
        return NextToken();
    }

    // params = (param COMMA)* param COMMA? |
    private List<Expr> ParseParams()
    {
        var pars = new List<Expr>();
        while (_tok is not (Token.RPAREN or Token.COLON or Token.EOF))
        {
            if (pars.Count > 0)
                Consume(Token.COMMA);
            if (_tok == Token.RPAREN)
                break;

            // * or *args or **kwargs
            if (_tok is Token.STAR or Token.STARSTAR)
            {
                var op = _tok;
                var pos = NextToken();
                Expr? x = null;
                if (op == Token.STARSTAR || _tok == Token.IDENT)
                    x = ParseIdent();
                pars.Add(Track(new UnaryExpr
                {
                    OpPos = pos,
                    Op = op,
                    X = x,
                }));
                continue;
            }

            // IDENT or IDENT = test
            var id = ParseIdent();
            if (_tok == Token.EQ)
            {
                var eq = NextToken();
                var dflt = ParseTest();
                pars.Add(Track(new BinaryExpr
                {
                    X = id,
                    OpPos = eq,
                    Op = Token.EQ,
                    Y = dflt,
                }));
                continue;
            }

            pars.Add(id);
        }

        return pars;
    }

    internal Expr ParseExpr(bool inParens)
    {
        var x = ParseTest();
        if (_tok != Token.COMMA)
            return x;

        var exprs = ParseExprs([x], inParens);
        return Track(new TupleExpr { List = exprs });
    }

    private List<Expr> ParseExprs(List<Expr> exprs, bool allowTrailingComma)
    {
        while (_tok == Token.COMMA)
        {
            var pos = NextToken();
            if (TerminatesExprList(_tok))
            {
                if (!allowTrailingComma)
                    Scanner.Error(pos, "unparenthesized tuple with trailing comma");
                break;
            }
            exprs.Add(ParseTest());
        }

        return exprs;
    }

    private Expr ParseTest()
    {
        Enter();
        try
        {
            if (_tok == Token.LAMBDA)
                return ParseLambda(allowCond: true);

            var x = ParseTestPrec(0);

            // conditional expression (t IF cond ELSE f)
            if (_tok == Token.IF)
            {
                var ifPos = NextToken();
                var cond = ParseTestPrec(0);
                if (_tok != Token.ELSE)
                    Scanner.Error(ifPos, "conditional expression without else clause");
                var elsePos = NextToken();
                var elseExpr = ParseTest();
                return Track(new CondExpr
                {
                    If = ifPos,
                    Cond = cond,
                    True = x,
                    ElsePos = elsePos,
                    False = elseExpr,
                });
            }

            return x;
        }
        finally
        {
            Leave();
        }
    }

    private Expr ParseTestNoCond()
    {
        if (_tok == Token.LAMBDA)
            return ParseLambda(allowCond: false);
        return ParseTestPrec(0);
    }

    private LambdaExpr ParseLambda(bool allowCond)
    {
        Enter();
        try
        {
            var lambda = NextToken();
            var pars = _tok != Token.COLON ? ParseParams() : [];
            Consume(Token.COLON);

            var body = allowCond ? ParseTest() : ParseTestNoCond();

            return Track(new LambdaExpr
            {
                Lambda = lambda,
                Params = pars,
                Body = body,
            });
        }
        finally
        {
            Leave();
        }
    }

    private Expr ParseTestPrec(int minPrec)
    {
        Expr x;
        var notPrec = Precedence[(int)Token.NOT];

        // expr = NOT expr (only valid at or below NOT's precedence)
        if (_tok == Token.NOT && minPrec <= notPrec)
        {
            Enter();
            try
            {
                var pos = NextToken();
                var operand = ParseTestPrec(notPrec);
                x = Track(new UnaryExpr
                {
                    OpPos = pos,
                    Op = Token.NOT,
                    X = operand,
                });
            }
            finally
            {
                Leave();
            }
        }
        else
        {
            x = ParsePrimaryWithSuffix();
        }

        var cmpPrec = Precedence[(int)Token.EQL];
        while (true)
        {
            if (_tok == Token.NOT)
            {
                NextToken(); // consume NOT
                if (_tok != Token.IN)
                    Scanner.Error(_in.CurrentPos, $"got {_tok.ToQuotedString()}, want in");
                _tok = Token.NOT_IN;
            }

            int opPrec = Precedence[(int)_tok];
            if (opPrec < minPrec)
                return x;

            // Comparisons are non-associative (parenthesized comparisons are ParenExpr, not BinaryExpr).
            if (opPrec == cmpPrec && x is BinaryExpr prevBin && Precedence[(int)prevBin.Op] == cmpPrec)
            {
                Scanner.Error(_in.CurrentPos,
                    $"{prevBin.Op.ToTokenString()} does not associate with {_tok.ToTokenString()} (use parens)");
            }

            var op = _tok;
            var pos = NextToken();
            var y = ParseTestPrec(opPrec + 1);
            x = Track(new BinaryExpr { OpPos = pos, Op = op, X = x, Y = y });
        }
    }

    private Expr ParsePrimaryWithSuffix()
    {
        var x = ParsePrimary();
        while (true)
        {
            switch (_tok)
            {
                case Token.DOT:
                    {
                        var dot = NextToken();
                        var id = ParseIdent();
                        x = Track(new DotExpr { Dot = dot, X = x, NamePos = id.NamePos, Name = id });
                        break;
                    }
                case Token.LBRACK:
                    x = ParseSliceSuffix(x);
                    break;
                case Token.LPAREN:
                    x = ParseCallSuffix(x);
                    break;
                default:
                    return x;
            }
        }
    }

    // slice_suffix = '[' expr? ':' expr? ':' expr? ']'
    private Expr ParseSliceSuffix(Expr x)
    {
        var lbrack = NextToken();
        Expr? lo = null, hi = null, step = null;

        if (_tok != Token.COLON)
        {
            var y = ParseExpr(inParens: false);

            // index x[y]
            if (_tok == Token.RBRACK)
            {
                var rbrackIdx = NextToken();
                return Track(new IndexExpr { X = x, Lbrack = lbrack, Y = y, Rbrack = rbrackIdx });
            }

            lo = y;
        }

        // slice or substring x[lo:hi:step]
        if (_tok == Token.COLON)
        {
            NextToken();
            if (_tok is not (Token.COLON or Token.RBRACK))
                hi = ParseTest();
        }
        if (_tok == Token.COLON)
        {
            NextToken();
            if (_tok != Token.RBRACK)
                step = ParseTest();
        }

        var rbrack = Consume(Token.RBRACK);
        return Track(new SliceExpr { X = x, Lbrack = lbrack, Lo = lo, Hi = hi, Step = step, Rbrack = rbrack });
    }

    private CallExpr ParseCallSuffix(Expr fn)
    {
        var lparen = Consume(Token.LPAREN);
        Position rparen;
        List<Expr> args;

        if (_tok == Token.RPAREN)
        {
            rparen = NextToken();
            args = [];
        }
        else
        {
            args = ParseArgs();
            rparen = Consume(Token.RPAREN);
        }

        return Track(new CallExpr { Fn = fn, Lparen = lparen, Args = args, Rparen = rparen });
    }

    private List<Expr> ParseArgs()
    {
        var args = new List<Expr>();
        while (_tok is not (Token.RPAREN or Token.EOF))
        {
            if (args.Count > 0)
                Consume(Token.COMMA);
            if (_tok == Token.RPAREN)
                break;

            // *args or **kwargs
            if (_tok is Token.STAR or Token.STARSTAR)
            {
                var op = _tok;
                var pos = NextToken();
                var x = ParseTest();
                args.Add(Track(new UnaryExpr
                {
                    OpPos = pos,
                    Op = op,
                    X = x,
                }));
                continue;
            }

            // Parse 'test = test' within LL(1), then verify LHS is an Ident.
            var arg = ParseTest();
            if (_tok == Token.EQ)
            {
                if (arg is not Ident)
                    Scanner.Error(_in.CurrentPos, "keyword argument must have form name=expr");
                var eq = NextToken();
                var y = ParseTest();
                arg = Track(new BinaryExpr
                {
                    X = arg,
                    OpPos = eq,
                    Op = Token.EQ,
                    Y = y,
                });
            }

            args.Add(arg);
        }

        return args;
    }

    private Expr ParsePrimary()
    {
        Enter();
        try
        {
            switch (_tok)
            {
                case Token.IDENT:
                    return ParseIdent();

                case Token.INT:
                case Token.FLOAT:
                case Token.STRING:
                case Token.BYTES:
                    {
                        var tok = _tok;
                        object? val = tok switch
                        {
                            Token.INT => _tokVal.BigInt.HasValue ? (object)_tokVal.BigInt.Value : _tokVal.Int,
                            Token.FLOAT => _tokVal.Float,
                            Token.STRING => _tokVal.String,
                            Token.BYTES => _tokVal.Bytes,
                            _ => null,
                        };
                        var raw = _tokVal.Raw;
                        var pos = NextToken();
                        return Track(new Literal { Token = tok, TokenPos = pos, Raw = raw, Value = val });
                    }

                case Token.LBRACK:
                    return ParseList();

                case Token.LBRACE:
                    return ParseDict();

                case Token.LPAREN:
                    {
                        var lparen = NextToken();
                        if (_tok == Token.RPAREN)
                        {
                            var rparenEmpty = NextToken();
                            return Track(new TupleExpr { Lparen = lparen, Rparen = rparenEmpty });
                        }
                        var e = ParseExpr(inParens: true); // allow trailing comma
                        var rparen = Consume(Token.RPAREN);
                        return Track(new ParenExpr
                        {
                            Lparen = lparen,
                            X = e,
                            Rparen = rparen,
                        });
                    }

                case Token.MINUS:
                case Token.PLUS:
                case Token.TILDE:
                    {
                        var tok = _tok;
                        var pos = NextToken();
                        var x = ParsePrimaryWithSuffix();
                        return Track(new UnaryExpr
                        {
                            OpPos = pos,
                            Op = tok,
                            X = x,
                        });
                    }
            }

            Scanner.Error(_tokVal.Pos, $"got {_tok.ToQuotedString()}, want primary expression");
            return null!; // unreachable
        }
        finally
        {
            Leave();
        }
    }

    private Expr ParseList()
    {
        var lbrack = NextToken();
        if (_tok == Token.RBRACK)
        {
            var rbrackEmpty = NextToken();
            return Track(new ListExpr { Lbrack = lbrack, Rbrack = rbrackEmpty });
        }

        var x = ParseTest();

        if (_tok == Token.FOR)
            return ParseComprehensionSuffix(lbrack, x, Token.RBRACK);

        var exprs = new List<Expr> { x };
        if (_tok == Token.COMMA)
            exprs = ParseExprs(exprs, allowTrailingComma: true);

        var rbrack = Consume(Token.RBRACK);
        return Track(new ListExpr { Lbrack = lbrack, List = exprs, Rbrack = rbrack });
    }

    private Expr ParseDict()
    {
        var lbrace = NextToken();
        if (_tok == Token.RBRACE)
        {
            var rbraceEmpty = NextToken();
            return Track(new DictExpr { Lbrace = lbrace, Rbrace = rbraceEmpty });
        }

        var x = ParseDictEntry();

        if (_tok == Token.FOR)
            return ParseComprehensionSuffix(lbrace, x, Token.RBRACE);

        var entries = new List<Expr> { x };
        while (_tok == Token.COMMA)
        {
            NextToken();
            if (_tok == Token.RBRACE)
                break;
            entries.Add(ParseDictEntry());
        }

        var rbrace = Consume(Token.RBRACE);
        return Track(new DictExpr { Lbrace = lbrace, List = entries, Rbrace = rbrace });
    }

    private DictEntry ParseDictEntry()
    {
        var k = ParseTest();
        var colon = Consume(Token.COLON);
        var v = ParseTest();
        return Track(new DictEntry { Key = k, Colon = colon, Value = v });
    }

    private Comprehension ParseComprehensionSuffix(Position lbrace, Expr body, Token endBrace)
    {
        var clauses = new List<Node>();
        while (_tok != endBrace)
        {
            if (_tok == Token.FOR)
            {
                var pos = NextToken();
                var vars = ParseForLoopVariables();
                var inPos = Consume(Token.IN);
                var x = ParseTestPrec(0);
                clauses.Add(Track(new ForClause { For = pos, Vars = vars, In = inPos, X = x }));
            }
            else if (_tok == Token.IF)
            {
                var pos = NextToken();
                var cond = ParseTestNoCond();
                clauses.Add(Track(new IfClause { If = pos, Cond = cond }));
            }
            else
            {
                Scanner.Error(_in.CurrentPos,
                    $"got {_tok.ToQuotedString()}, want '{endBrace.ToTokenString()}', for, or if");
            }
        }

        var rbrace = NextToken();
        return Track(new Comprehension
        {
            Curly = endBrace == Token.RBRACE,
            Lbrack = lbrace,
            Body = body,
            Clauses = clauses,
            Rbrack = rbrace,
        });
    }

    private static bool TerminatesExprList(Token tok) =>
        tok is Token.EOF or Token.NEWLINE or Token.EQ or Token.RBRACE or Token.RBRACK or Token.RPAREN or Token.SEMI;

    // -----------------------------------------------------------------------
    // Comment assignment
    // -----------------------------------------------------------------------

    private struct SpanFrame
    {
        public Node Node;
        public int PreIndex;
        public int ChildCount;
        public Position FirstChildStart;
        public Position SecondChildStart;
        public Position LastChildEnd;
    }

    private (List<(Node Node, Position Start)> Pre, List<(Node Node, Position End)> Post) FlattenAstWithSpans(Node root)
    {
        var capacity = Math.Max(4, _astNodeCount);
        var pre = new List<(Node Node, Position Start)>(capacity);
        var post = new List<(Node Node, Position End)>(capacity);
        var frames = new List<SpanFrame>(32);
        var visited = 0;

        SyntaxWalker.Walk(root, n =>
        {
            if ((++visited & 511) == 0)
                Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);

            if (n is not null)
            {
                var preIdx = pre.Count;
                pre.Add((n, default));
                frames.Add(new SpanFrame { Node = n, PreIndex = preIdx });
            }
            else
            {
                var topIdx = frames.Count - 1;
                var frame = frames[topIdx];
                frames.RemoveAt(topIdx);

                var (start, end) = ComputeNodeSpanBottomUp(in frame);
                pre[frame.PreIndex] = (frame.Node, start);
                post.Add((frame.Node, end));

                if (frames.Count > 0)
                {
                    ref var parent = ref CollectionsMarshal.AsSpan(frames)[^1];
                    parent.ChildCount++;
                    if (parent.ChildCount == 1)
                        parent.FirstChildStart = start;
                    else if (parent.ChildCount == 2)
                        parent.SecondChildStart = start;
                    parent.LastChildEnd = end;
                }
            }
            return true;
        });

        return (pre, post);
    }

    private static (Position Start, Position End) ComputeNodeSpanBottomUp(in SpanFrame frame) =>
        frame.Node switch
        {
            FileNode file => file.Stmts.Count == 0
                ? (default, default)
                : (frame.FirstChildStart, frame.LastChildEnd),
            ForClause fc => (fc.For, frame.LastChildEnd),
            IfClause ic => (ic.If, frame.LastChildEnd),
            AssignStmt => (frame.FirstChildStart, frame.LastChildEnd),
            DefStmt def => (def.Def, frame.LastChildEnd),
            ExprStmt => (frame.FirstChildStart, frame.LastChildEnd),
            IfStmt ifStmt => (ifStmt.If, frame.LastChildEnd),
            LoadStmt load => (load.Load, load.Rparen.Add(")")),
            BranchStmt branch => (branch.TokenPos, branch.TokenPos.Add(branch.Token.ToTokenString())),
            ReturnStmt ret => (ret.Return, ret.Result is null ? ret.Return.Add("return") : frame.LastChildEnd),
            ForStmt forStmt => (forStmt.For, frame.LastChildEnd),
            WhileStmt whileStmt => (whileStmt.While, frame.LastChildEnd),
            Ident id => (id.NamePos, id.NamePos.Add(id.Name)),
            Literal lit => (lit.TokenPos, lit.TokenPos.Add(lit.Raw)),
            ParenExpr paren => (paren.Lparen, paren.Rparen.Add(")")),
            CallExpr call => (frame.FirstChildStart, call.Rparen.Add(")")),
            DotExpr dot => (frame.FirstChildStart, dot.Name.NamePos.Add(dot.Name.Name)),
            Comprehension comp => (comp.Lbrack, comp.Rbrack.Add("]")),
            DictExpr dict => (dict.Lbrace, dict.Rbrace.Add("}")),
            DictEntry => (frame.FirstChildStart, frame.LastChildEnd),
            LambdaExpr lambda => (lambda.Lambda, frame.LastChildEnd),
            ListExpr list => (list.Lbrack, list.Rbrack.Add("]")),
            CondExpr => (frame.SecondChildStart, frame.LastChildEnd),
            TupleExpr tuple => tuple.Lparen.IsValid
                ? (tuple.Lparen, tuple.Rparen.Add(")"))
                : (frame.FirstChildStart, frame.LastChildEnd),
            UnaryExpr unary => (unary.OpPos, unary.X is null ? unary.OpPos.Add("*") : frame.LastChildEnd),
            BinaryExpr => (frame.FirstChildStart, frame.LastChildEnd),
            SliceExpr slice => (frame.FirstChildStart, slice.Rbrack.Add("]")),
            IndexExpr index => (frame.FirstChildStart, index.Rbrack.Add("]")),
            _ => frame.Node.Span(),
        };

    internal void AssignComments(Node? root)
    {
        if (root is null)
            return;

        if (_in.LineComments.Count + _in.SuffixComments.Count == 0)
            return;

        Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);
        var (pre, post) = FlattenAstWithSpans(root);

        // Assign whole-line comments to syntax immediately following.
        var lineComments = _in.LineComments;
        var lineIdx = 0;
        if (lineComments.Count > 0)
        {
            for (var i = 0; i < pre.Count && lineIdx < lineComments.Count; i++)
            {
                if ((i & 511) == 0)
                    Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);

                var (x, start) = pre[i];
                if (x is FileNode)
                    continue;

                while (lineIdx < lineComments.Count && !start.IsBefore(lineComments[lineIdx].Start))
                {
                    x.AllocComments();
                    x.Comments!.Before.Add(lineComments[lineIdx]);
                    lineIdx++;
                }
            }

            // Remaining line comments go at end of root node.
            if (lineIdx < lineComments.Count)
            {
                root.AllocComments();
                for (var i = lineIdx; i < lineComments.Count; i++)
                    root.Comments!.After.Add(lineComments[i]);
            }
        }

        // Assign suffix comments to syntax immediately preceding (End is exclusive, so comment.Start >= End).
        var suffixComments = _in.SuffixComments;
        var suffixEnd = suffixComments.Count - 1;
        for (var i = post.Count - 1; i >= 0 && suffixEnd >= 0; i--)
        {
            if ((i & 511) == 0)
                Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);

            var (x, end) = post[i];
            if (x is FileNode)
                continue;

            if (!suffixComments[suffixEnd].Start.IsBefore(end))
            {
                x.AllocComments();
                x.Comments!.Suffix.Add(suffixComments[suffixEnd]);
                suffixEnd--;
            }
        }
    }
}