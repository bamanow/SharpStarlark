using System.Collections.Generic;

namespace SharpStarlark.Syntax;

/// <summary>
/// A single # comment without its trailing newline.
/// </summary>
public readonly record struct Comment(Position Start, string Text);

/// <summary>
/// Comments associated with a syntax node.
/// </summary>
public sealed class Comments
{
    public List<Comment> Before { get; } = [];
    public List<Comment> Suffix { get; } = [];

    /// <summary>
    /// For top-level nodes only: whole-line comments following the node.
    /// </summary>
    public List<Comment> After { get; } = [];
}

/// <summary>
/// Base class for all nodes in a Starlark abstract syntax tree.
/// </summary>
public abstract class Node
{
    public Comments? Comments { get; private set; }

    public void AllocComments() => Comments ??= new();

    public virtual (Position Start, Position End) Span() => (Start, End);

    public Position Start => ComputeStart(this);
    public Position End => ComputeEnd(this);

    private static Position ComputeStart(Node node)
    {
        var cur = node;
        while (true)
        {
            switch (cur)
            {
                case FileNode file:
                    if (file.Stmts.Count == 0)
                        return default;
                    cur = file.Stmts[0];
                    continue;
                case ForClause fc:
                    return fc.For;
                case IfClause ic:
                    return ic.If;
                case AssignStmt assign:
                    cur = assign.LHS;
                    continue;
                case DefStmt def:
                    return def.Def;
                case ExprStmt exprStmt:
                    cur = exprStmt.X;
                    continue;
                case IfStmt ifStmt:
                    return ifStmt.If;
                case LoadStmt load:
                    return load.Load;
                case BranchStmt branch:
                    return branch.TokenPos;
                case ReturnStmt ret:
                    return ret.Return;
                case ForStmt forStmt:
                    return forStmt.For;
                case WhileStmt whileStmt:
                    return whileStmt.While;
                case Ident id:
                    return id.NamePos;
                case Literal lit:
                    return lit.TokenPos;
                case ParenExpr paren:
                    return paren.Lparen;
                case CallExpr call:
                    cur = call.Fn;
                    continue;
                case DotExpr dot:
                    cur = dot.X;
                    continue;
                case Comprehension comp:
                    return comp.Lbrack;
                case DictExpr dict:
                    return dict.Lbrace;
                case DictEntry entry:
                    cur = entry.Key;
                    continue;
                case LambdaExpr lambda:
                    return lambda.Lambda;
                case ListExpr list:
                    return list.Lbrack;
                case CondExpr cond:
                    cur = cond.True;
                    continue;
                case TupleExpr tuple:
                    if (tuple.Lparen.IsValid)
                        return tuple.Lparen;
                    cur = tuple.List[0];
                    continue;
                case UnaryExpr unary:
                    return unary.OpPos;
                case BinaryExpr binary:
                    cur = binary.X;
                    continue;
                case SliceExpr slice:
                    cur = slice.X;
                    continue;
                case IndexExpr index:
                    cur = index.X;
                    continue;
                default:
                    return cur.Span().Start;
            }
        }
    }

    private static Position ComputeEnd(Node node)
    {
        var cur = node;
        while (true)
        {
            switch (cur)
            {
                case FileNode file:
                    if (file.Stmts.Count == 0)
                        return default;
                    cur = file.Stmts[^1];
                    continue;
                case ForClause fc:
                    cur = fc.X;
                    continue;
                case IfClause ic:
                    cur = ic.Cond;
                    continue;
                case AssignStmt assign:
                    cur = assign.RHS;
                    continue;
                case DefStmt def:
                    cur = def.Body[^1];
                    continue;
                case ExprStmt exprStmt:
                    cur = exprStmt.X;
                    continue;
                case IfStmt ifStmt:
                    var body = ifStmt.False is { Count: > 0 } ? ifStmt.False : ifStmt.True;
                    cur = body[^1];
                    continue;
                case LoadStmt load:
                    return load.Rparen.Add(")");
                case BranchStmt branch:
                    return branch.TokenPos.Add(branch.Token.ToTokenString());
                case ReturnStmt ret:
                    if (ret.Result is null)
                        return ret.Return.Add("return");
                    cur = ret.Result;
                    continue;
                case ForStmt forStmt:
                    cur = forStmt.Body[^1];
                    continue;
                case WhileStmt whileStmt:
                    cur = whileStmt.Body[^1];
                    continue;
                case Ident id:
                    return id.NamePos.Add(id.Name);
                case Literal lit:
                    return lit.TokenPos.Add(lit.Raw);
                case ParenExpr paren:
                    return paren.Rparen.Add(")");
                case CallExpr call:
                    return call.Rparen.Add(")");
                case DotExpr dot:
                    return dot.Name.NamePos.Add(dot.Name.Name);
                case Comprehension comp:
                    return comp.Rbrack.Add("]");
                case DictExpr dict:
                    return dict.Rbrace.Add("}");
                case DictEntry entry:
                    cur = entry.Value;
                    continue;
                case LambdaExpr lambda:
                    cur = lambda.Body;
                    continue;
                case ListExpr list:
                    return list.Rbrack.Add("]");
                case CondExpr cond:
                    cur = cond.False;
                    continue;
                case TupleExpr tuple:
                    if (tuple.Lparen.IsValid)
                        return tuple.Rparen.Add(")");
                    cur = tuple.List[^1];
                    continue;
                case UnaryExpr unary:
                    if (unary.X is null)
                        return unary.OpPos.Add("*");
                    cur = unary.X;
                    continue;
                case BinaryExpr binary:
                    cur = binary.Y;
                    continue;
                case SliceExpr slice:
                    return slice.Rbrack.Add("]");
                case IndexExpr index:
                    return index.Rbrack.Add("]");
                default:
                    return cur.Span().End;
            }
        }
    }
}

/// <summary>
/// A Starlark statement.
/// </summary>
public abstract class Stmt : Node;

/// <summary>
/// A Starlark expression.
/// </summary>
public abstract class Expr : Node;

// ---------------------------------------------------------------------------
// File & Comprehension Clauses (Nodes that are neither Stmt nor Expr)
// ---------------------------------------------------------------------------

/// <summary>
/// Represents a parsed Starlark file (renamed from File to avoid colliding with System.IO.File).
/// </summary>
public sealed class FileNode : Node
{
    public string Path { get; set; } = "";
    public List<Stmt> Stmts { get; set; } = [];

    /// <summary>Set by the resolver to a Resolve.Module instance.</summary>
    public object? Module { get; set; }

    public FileOptions Options { get; set; } = FileOptions.Default;
}

/// <summary>
/// A for clause in a comprehension: for Vars in X.
/// </summary>
public sealed class ForClause : Node
{
    public Position For { get; set; }
    public required Expr Vars { get; set; } // name, or tuple of names
    public Position In { get; set; }
    public required Expr X { get; set; }
}

/// <summary>
/// An if clause in a comprehension: if Cond.
/// </summary>
public sealed class IfClause : Node
{
    public Position If { get; set; }
    public required Expr Cond { get; set; }
}

// ---------------------------------------------------------------------------
// Statements
// ---------------------------------------------------------------------------

/// <summary>
/// Assignment: x = 0, x, y = y, x, or x += 1.
/// </summary>
public sealed class AssignStmt : Stmt
{
    public Position OpPos { get; set; }
    public Token Op { get; set; } // EQ | augmented assignment tokens
    public required Expr LHS { get; set; }
    public required Expr RHS { get; set; }
}

/// <summary>
/// Function definition: def Name(Params): Body.
/// </summary>
public sealed class DefStmt : Stmt
{
    public Position Def { get; set; }
    public required Ident Name { get; set; }
    public Position Lparen { get; set; }
    public List<Expr> Params { get; set; } = []; // ident | ident=expr | * | *ident | **ident
    public Position Rparen { get; set; }
    public List<Stmt> Body { get; set; } = [];

    /// <summary>Set by the resolver to a Resolve.Function instance.</summary>
    public object? Function { get; set; }
}

/// <summary>
/// Expression evaluated for side effects.
/// </summary>
public sealed class ExprStmt : Stmt
{
    public required Expr X { get; set; }
}

/// <summary>
/// Conditional statement: if Cond: True; else: False (elif is desugared into nested IfStmts).
/// </summary>
public sealed class IfStmt : Stmt
{
    public Position If { get; set; } // IF or ELIF
    public required Expr Cond { get; set; }
    public List<Stmt> True { get; set; } = [];
    public Position ElsePos { get; set; } // ELSE or ELIF
    public List<Stmt>? False { get; set; }
}

/// <summary>
/// Module import statement: load(Module, "x", y="foo").
/// </summary>
public sealed class LoadStmt : Stmt
{
    public Position Load { get; set; }
    public required Literal Module { get; set; } // string literal
    public List<Ident> From { get; set; } = [];  // name in loaded module
    public List<Ident> To { get; set; } = [];    // name defined in loading module
    public Position Rparen { get; set; }

    public string ModuleName() => (string)Module.Value!;
}

/// <summary>
/// Control-flow statement: break, continue, or pass.
/// </summary>
public sealed class BranchStmt : Stmt
{
    public Token Token { get; set; } // BREAK | CONTINUE | PASS
    public Position TokenPos { get; set; }
}

/// <summary>
/// Return statement: return Result?.
/// </summary>
public sealed class ReturnStmt : Stmt
{
    public Position Return { get; set; }
    public Expr? Result { get; set; }
}

/// <summary>
/// For loop: for Vars in X: Body.
/// </summary>
public sealed class ForStmt : Stmt
{
    public Position For { get; set; }
    public required Expr Vars { get; set; } // name, or tuple of names
    public required Expr X { get; set; }
    public List<Stmt> Body { get; set; } = [];
}

/// <summary>
/// While loop: while Cond: Body.
/// </summary>
public sealed class WhileStmt : Stmt
{
    public Position While { get; set; }
    public required Expr Cond { get; set; }
    public List<Stmt> Body { get; set; } = [];
}

// ---------------------------------------------------------------------------
// Expressions
// ---------------------------------------------------------------------------

/// <summary>
/// An identifier reference or definition.
/// </summary>
public sealed class Ident : Expr
{
    public Position NamePos { get; set; }
    public required string Name { get; set; }

    /// <summary>Set by the resolver to a Resolve.Binding instance.</summary>
    public object? Binding { get; set; }
}

/// <summary>
/// A literal string, bytes, integer, or float.
/// </summary>
public sealed class Literal : Expr
{
    public Token Token { get; set; } // STRING | BYTES | INT | FLOAT
    public Position TokenPos { get; set; }
    public required string Raw { get; set; }
    public object? Value { get; set; } // string | long | BigInteger | double

    /// <summary>
    /// Lazily populated frozen Starlark runtime value cached across evaluations.
    /// </summary>
    internal SharpStarlark.Runtime.IStarlarkValue? CachedValue;

    /// <summary>
    /// Cached magnitude bit length for <see cref="System.Numerics.BigInteger"/> literals
    /// (0 for non-BigInteger literals) so per-thread MaxIntBits checks avoid recomputation.
    /// </summary>
    internal long CachedBigIntBitLength;
}

/// <summary>
/// Parenthesized expression: (X).
/// </summary>
public sealed class ParenExpr : Expr
{
    public Position Lparen { get; set; }
    public required Expr X { get; set; }
    public Position Rparen { get; set; }
}

/// <summary>
/// Function call expression: Fn(Args).
/// </summary>
public sealed class CallExpr : Expr
{
    public required Expr Fn { get; set; }
    public Position Lparen { get; set; }
    public List<Expr> Args { get; set; } = []; // expr | ident=expr | *expr | **expr
    public Position Rparen { get; set; }
}

/// <summary>
/// Field or method selector: X.Name.
/// </summary>
public sealed class DotExpr : Expr
{
    public required Expr X { get; set; }
    public Position Dot { get; set; }
    public Position NamePos { get; set; }
    public required Ident Name { get; set; }
}

/// <summary>
/// List or dict comprehension: [Body for ... if ...] or {Body for ... if ...}.
/// </summary>
public sealed class Comprehension : Expr
{
    public bool Curly { get; set; }
    public Position Lbrack { get; set; }
    public required Expr Body { get; set; }
    public List<Node> Clauses { get; set; } = []; // ForClause | IfClause
    public Position Rbrack { get; set; }
}

/// <summary>
/// Dictionary literal: { List }.
/// </summary>
public sealed class DictExpr : Expr
{
    public Position Lbrace { get; set; }
    public List<Expr> List { get; set; } = []; // all DictEntry
    public Position Rbrace { get; set; }
}

/// <summary>
/// Dictionary entry: Key: Value.
/// </summary>
public sealed class DictEntry : Expr
{
    public required Expr Key { get; set; }
    public Position Colon { get; set; }
    public required Expr Value { get; set; }
}

/// <summary>
/// Inline function abstraction: lambda Params: Body.
/// </summary>
public sealed class LambdaExpr : Expr
{
    public Position Lambda { get; set; }
    public List<Expr> Params { get; set; } = []; // ident | ident=expr | * | *ident | **ident
    public required Expr Body { get; set; }

    /// <summary>Set by the resolver to a Resolve.Function instance.</summary>
    public object? Function { get; set; }
}

/// <summary>
/// List literal: [ List ].
/// </summary>
public sealed class ListExpr : Expr
{
    public Position Lbrack { get; set; }
    public List<Expr> List { get; set; } = [];
    public Position Rbrack { get; set; }
}

/// <summary>
/// Conditional expression: True if Cond else False.
/// </summary>
public sealed class CondExpr : Expr
{
    public Position If { get; set; }
    public required Expr Cond { get; set; }
    public required Expr True { get; set; }
    public Position ElsePos { get; set; }
    public required Expr False { get; set; }
}

/// <summary>
/// Tuple literal: (List) or unparenthesized a, b.
/// </summary>
public sealed class TupleExpr : Expr
{
    public Position Lparen { get; set; } // optional unless List is empty
    public List<Expr> List { get; set; } = [];
    public Position Rparen { get; set; }
}

/// <summary>
/// Unary expression: Op X (also represents * / *args / **kwargs params/args).
/// </summary>
public sealed class UnaryExpr : Expr
{
    public Position OpPos { get; set; }
    public Token Op { get; set; }
    public Expr? X { get; set; } // may be null if Op == Token.STAR
}

/// <summary>
/// Binary expression: X Op Y (also represents name=value keyword args/defaults when Op == Token.EQ).
/// </summary>
public sealed class BinaryExpr : Expr
{
    public required Expr X { get; set; }
    public Position OpPos { get; set; }
    public Token Op { get; set; }
    public required Expr Y { get; set; }
}

/// <summary>
/// Slice or substring expression: X[Lo:Hi:Step].
/// </summary>
public sealed class SliceExpr : Expr
{
    public required Expr X { get; set; }
    public Position Lbrack { get; set; }
    public Expr? Lo { get; set; }
    public Expr? Hi { get; set; }
    public Expr? Step { get; set; }
    public Position Rbrack { get; set; }
}

/// <summary>
/// Index expression: X[Y].
/// </summary>
public sealed class IndexExpr : Expr
{
    public required Expr X { get; set; }
    public Position Lbrack { get; set; }
    public required Expr Y { get; set; }
    public Position Rbrack { get; set; }
}