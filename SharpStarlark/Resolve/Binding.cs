using System.Collections.Generic;
using SharpStarlark.Syntax;

namespace SharpStarlark.Resolve;

/// <summary>
/// Indicates the lexical scope classification of a resolved identifier.
/// </summary>
public enum Scope : byte
{
    Undefined = 0, // name is not defined
    Local,         // name is local to its function or file
    Cell,          // name is function-local but shared with a nested function
    Free,          // name is cell of some enclosing function
    Global,        // name is global to module
    Predeclared,   // name is predeclared for this module (e.g. glob)
    Universal,     // name is universal (e.g. len)
}

public static class ScopeExtensions
{
    private static readonly string[] ScopeNames =
    [
        "undefined",
        "local",
        "cell",
        "free",
        "global",
        "predeclared",
        "universal",
    ];

    public static string ToScopeString(this Scope scope) => ScopeNames[(int)scope];
}

/// <summary>
/// Contains resolver information attached to each <see cref="Ident"/>.
/// Ties together all identifiers that denote the same variable.
/// </summary>
public sealed class Binding
{
    public Scope Scope { get; set; }

    /// <summary>
    /// Slot index into the enclosing:
    /// - {Function,Module}.Locals, if Scope is Local or Cell
    /// - Function.FreeVars, if Scope is Free
    /// - Module.Globals, if Scope is Global
    /// Zero if Scope is Predeclared, Universal, or Undefined.
    /// </summary>
    public int Index { get; set; }

    /// <summary>
    /// First binding use (when Scope is Local, Cell, Free, or Global).
    /// </summary>
    public Ident? First { get; set; }
}

/// <summary>
/// Resolver metadata attached to <see cref="FileNode.Module"/>.
/// </summary>
public sealed class ModuleInfo
{
    public List<Binding> Locals { get; } = [];       // comprehension/load locals at file level
    public List<Binding> Globals { get; } = [];      // module global variables
    internal List<string> Predeclared { get; } = []; // predeclared names referenced by module
}

/// <summary>
/// Resolver metadata attached to <see cref="DefStmt.Function"/> and <see cref="LambdaExpr.Function"/>.
/// </summary>
public sealed class FunctionInfo
{
    public Position Pos { get; init; }
    public required string Name { get; init; }
    public List<Expr> Params { get; init; } = [];
    public List<Stmt> Body { get; init; } = [];

    public bool HasVarargs { get; set; }
    public bool HasKwargs { get; set; }
    public int NumParams { get; set; }
    public int NumKwonlyParams { get; set; }
    public List<Binding> Locals { get; } = [];   // parameters first, then body locals/cells
    public List<Binding> FreeVars { get; } = []; // enclosing cells captured in closure
}