using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using SharpStarlark.Internal;
using SharpStarlark.Syntax;
using SharpStarlark.Runtime;

namespace SharpStarlark.Resolve;

/// <summary>
/// A single static name-resolution error with source position.
/// </summary>
public readonly record struct ResolveError(Position Pos, string Msg)
{
    public override string ToString() => $"{Pos}: {Msg}";
}

/// <summary>
/// Thrown when static name resolution fails with one or more errors.
/// </summary>
public sealed class ResolveException(IReadOnlyList<ResolveError> errors)
    : Exception(errors[0].ToString())
{
    public IReadOnlyList<ResolveError> Errors { get; } = errors;
}

/// <summary>
/// Static name-resolution pass for Starlark abstract syntax trees (ported from resolve/resolve.go).
/// </summary>
public sealed class Resolver
{
    private const string DoesNotSupport = "this Starlark dialect does not ";

    /// <summary>
    /// Default maximum AST nesting depth permitted during name resolution on desktop runtimes.
    /// </summary>
    public const int DefaultMaxDepth = 512;

    internal const int BrowserMaxDepth = 200;
    internal static readonly int EffectiveDefaultMaxDepth = OperatingSystem.IsBrowser() || OperatingSystem.IsWasi() ? BrowserMaxDepth : DefaultMaxDepth;

    private sealed class ResolveAbortException : Exception;

    private readonly FileOptions _options;
    private readonly int _maxDepth;
    private readonly int _maxBindings;
    private readonly CancellationToken _cancellationToken;
    private readonly long? _deadlineTimestamp;
    private int _depth;
    private int _bindingCount;
    private int _visitOps;

    private Block _env;
    private readonly Block _file;

    private readonly List<Binding> _moduleLocals = [];
    private readonly List<Binding> _moduleGlobals = [];
    private readonly List<string> _modulePredeclared = [];

    private readonly Dictionary<string, Binding> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Binding> _predeclared = new(StringComparer.Ordinal);

    private readonly Func<string, bool>? _isGlobal;
    private readonly Func<string, bool> _isPredeclared;
    private readonly Func<string, bool> _isUniversal;

    private int _loops;
    private int _ifStmts;
    private const int MaxSpellcheckErrors = 32;

    private readonly List<ResolveError> _errors = [];
    private string[]? _sortedGlobalNames;
    private int _spellcheckCount;

    private Resolver(
        FileOptions options,
        Func<string, bool>? isGlobal,
        Func<string, bool> isPredeclared,
        Func<string, bool> isUniversal,
        int maxDepth,
        int maxBindings,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBindings);
        Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);

        _options = options;
        _maxDepth = maxDepth;
        _maxBindings = maxBindings;
        _cancellationToken = cancellationToken;
        _deadlineTimestamp = deadlineTimestamp;
        _file = new Block();
        _env = _file;
        _isGlobal = isGlobal;
        _isPredeclared = isPredeclared;
        _isUniversal = isUniversal;
    }

    /// <summary>
    /// Resolves <paramref name="file"/> and attaches a <see cref="ModuleInfo"/> to <see cref="FileNode.Module"/>.
    /// Throws <see cref="ResolveException"/> if any static errors are found.
    /// </summary>
    public static void ResolveFile(
        FileNode file,
        Func<string, bool> isPredeclared,
        Func<string, bool> isUniversal,
        int maxDepth = DefaultMaxDepth,
        int maxBindings = 0,
        CancellationToken cancellationToken = default)
    {
        ResolveReplChunkInternal(
            file,
            isGlobal: null,
            isPredeclared,
            isUniversal,
            maxDepth,
            maxBindings,
            cancellationToken,
            deadlineTimestamp: null);
    }

    internal static void ResolveFileInternal(
        FileNode file,
        Func<string, bool> isPredeclared,
        Func<string, bool> isUniversal,
        int? maxDepth = null,
        int maxBindings = 0,
        CancellationToken cancellationToken = default,
        long? deadlineTimestamp = null)
    {
        ResolveReplChunkInternal(
            file,
            isGlobal: null,
            isPredeclared,
            isUniversal,
            maxDepth ?? EffectiveDefaultMaxDepth,
            maxBindings,
            cancellationToken,
            deadlineTimestamp);
    }

    /// <summary>
    /// Resolves a REPL chunk with an optional predicate for globals from prior chunks.
    /// </summary>
    public static void ResolveReplChunk(
        FileNode file,
        Func<string, bool>? isGlobal,
        Func<string, bool> isPredeclared,
        Func<string, bool> isUniversal,
        int maxDepth = DefaultMaxDepth,
        int maxBindings = 0,
        CancellationToken cancellationToken = default)
    {
        ResolveReplChunkInternal(
            file,
            isGlobal,
            isPredeclared,
            isUniversal,
            maxDepth,
            maxBindings,
            cancellationToken,
            deadlineTimestamp: null);
    }

    internal static void ResolveReplChunkInternal(
        FileNode file,
        Func<string, bool>? isGlobal,
        Func<string, bool> isPredeclared,
        Func<string, bool> isUniversal,
        int maxDepth,
        int maxBindings,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        var r = new Resolver(
            file.Options,
            isGlobal,
            isPredeclared,
            isUniversal,
            maxDepth,
            maxBindings,
            cancellationToken,
            deadlineTimestamp);
        try
        {
            r.VisitStmts(file.Stmts);
            r._env.ResolveLocalUses(cancellationToken, deadlineTimestamp);
            r.ResolveNonLocalUses(r._env);
        }
        catch (ResolveAbortException)
        {
            // Error already recorded in r._errors.
        }

        var mod = new ModuleInfo();
        mod.Locals.AddRange(r._moduleLocals);
        mod.Globals.AddRange(r._moduleGlobals);
        mod.Predeclared.AddRange(r._modulePredeclared);
        file.Module = mod;

        if (r._errors.Count > 0)
            throw new ResolveException(r._errors);
    }

    /// <summary>
    /// Resolves a standalone expression and returns its module-level local bindings.
    /// </summary>
    public static List<Binding> ResolveExpr(
        FileOptions options,
        Expr expr,
        Func<string, bool> isPredeclared,
        Func<string, bool> isUniversal,
        int maxDepth = DefaultMaxDepth,
        int maxBindings = 0,
        CancellationToken cancellationToken = default)
    {
        return ResolveExprInternal(
            options,
            expr,
            isPredeclared,
            isUniversal,
            out _,
            maxDepth,
            maxBindings,
            cancellationToken,
            deadlineTimestamp: null);
    }

    internal static List<Binding> ResolveExprInternal(
        FileOptions options,
        Expr expr,
        Func<string, bool> isPredeclared,
        Func<string, bool> isUniversal,
        out List<string> predeclaredNames,
        int? maxDepth = null,
        int maxBindings = 0,
        CancellationToken cancellationToken = default,
        long? deadlineTimestamp = null)
    {
        var r = new Resolver(
            options,
            isGlobal: null,
            isPredeclared,
            isUniversal,
            maxDepth ?? EffectiveDefaultMaxDepth,
            maxBindings,
            cancellationToken,
            deadlineTimestamp);
        try
        {
            r.VisitExpr(expr);
            r._env.ResolveLocalUses(cancellationToken, deadlineTimestamp);
            r.ResolveNonLocalUses(r._env);
        }
        catch (ResolveAbortException)
        {
            // Error already recorded in r._errors.
        }

        if (r._errors.Count > 0)
            throw new ResolveException(r._errors);

        predeclaredNames = r._modulePredeclared;
        return r._moduleLocals;
    }

    private sealed class Block
    {
        public Block? Parent { get; set; }
        public FunctionInfo? Function { get; init; }
        public Comprehension? Comp { get; init; }
        public Dictionary<string, Binding>? Bindings { get; private set; }
        public List<Block> Children { get; } = [];
        public List<Use> Uses { get; } = [];

        public void Bind(string name, Binding bind)
        {
            Bindings ??= new Dictionary<string, Binding>(StringComparer.Ordinal);
            Bindings[name] = bind;
        }

        public void ResolveLocalUses(CancellationToken cancellationToken, long? deadlineTimestamp)
        {
            var write = 0;
            for (var i = 0; i < Uses.Count; i++)
            {
                if ((i & 255) == 0)
                    Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);

                var u = Uses[i];
                var bind = LookupLocal(u);
                if (bind is not null && (bind.Scope == Scope.Local || bind.Scope == Scope.Cell))
                    u.Id.Binding = bind;
                else
                    Uses[write++] = u;
            }
            if (write < Uses.Count)
                Uses.RemoveRange(write, Uses.Count - write);
        }
    }

    private readonly record struct Use(Ident Id, Block Env);

    private Binding TrackBinding(Position pos, Binding bind)
    {
        _bindingCount++;
        if (_maxBindings > 0 && _bindingCount > _maxBindings)
        {
            Error(pos, $"exceeded maximum binding count ({_maxBindings})");
            throw new ResolveAbortException();
        }
        return bind;
    }

    private void Enter(Position pos)
    {
        if ((++_visitOps & 255) == 0)
            Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);

        _depth++;
        if (_depth > _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            Error(pos, "excessive nesting");
            throw new ResolveAbortException();
        }
    }

    private void Leave() => _depth--;

    private Block Container()
    {
        for (var b = _env; ; b = b.Parent!)
        {
            if (b.Function is not null || b == _file)
                return b;
        }
    }

    private void Push(Block b)
    {
        _env.Children.Add(b);
        b.Parent = _env;
        _env = b;
    }

    private void Pop() => _env = _env.Parent!;

    private void Error(Position pos, string msg) => _errors.Add(new ResolveError(pos, msg));

    private bool Bind(Ident id)
    {
        if (_env == _file)
        {
            var exists = false;
            Binding? bind = null;
            if (_file.Bindings is not null && _file.Bindings.TryGetValue(id.Name, out bind))
            {
                exists = true;
            }
            else if (_globals.TryGetValue(id.Name, out bind))
            {
                exists = true;
            }
            else
            {
                bind = TrackBinding(
                    id.NamePos,
                    new Binding
                    {
                        First = id,
                        Scope = Scope.Global,
                        Index = _moduleGlobals.Count,
                    });
                _globals[id.Name] = bind;
                _moduleGlobals.Add(bind);
                _sortedGlobalNames = null;
            }

            if (exists && !_options.GlobalReassign)
            {
                Error(id.NamePos,
                    $"cannot reassign {bind.Scope.ToScopeString()} {id.Name} declared at {bind.First!.NamePos}");
            }

            id.Binding = bind;
            return exists;
        }

        return BindLocal(id);
    }

    private bool BindLocal(Ident id)
    {
        var exists = _env.Bindings is not null && _env.Bindings.ContainsKey(id.Name);
        if (!exists)
        {
            var fn = Container().Function;
            var locals = fn is not null ? fn.Locals : _moduleLocals;
            var bind = TrackBinding(
                id.NamePos,
                new Binding
                {
                    First = id,
                    Scope = Scope.Local,
                    Index = locals.Count,
                });
            _env.Bind(id.Name, bind);
            locals.Add(bind);
        }

        RecordUse(id);
        return exists;
    }

    private void RecordUse(Ident id)
    {
        var u = new Use(id, _env);

        if (_options.GlobalReassign && _env == _file)
        {
            UseToplevel(u);
            return;
        }

        Container().Uses.Add(u);
    }

    private Binding UseToplevel(Use u)
    {
        var id = u.Id;
        Binding bind;

        if (_file.Bindings is not null && _file.Bindings.TryGetValue(id.Name, out var fileBind))
        {
            bind = fileBind;
        }
        else if (_globals.TryGetValue(id.Name, out var globalBind))
        {
            bind = globalBind;
        }
        else if (_isGlobal is not null && _isGlobal(id.Name))
        {
            bind = TrackBinding(
                id.NamePos,
                new Binding
                {
                    First = id,
                    Scope = Scope.Global,
                    Index = _moduleGlobals.Count,
                });
            _globals[id.Name] = bind;
            _moduleGlobals.Add(bind);
            _sortedGlobalNames = null;
        }
        else if (_predeclared.TryGetValue(id.Name, out var preBind))
        {
            bind = preBind;
        }
        else if (_isPredeclared(id.Name))
        {
            var preIdx = _modulePredeclared.Count;
            _modulePredeclared.Add(id.Name);
            bind = TrackBinding(id.NamePos, new Binding { Scope = Scope.Predeclared, Index = preIdx });
            _predeclared[id.Name] = bind;
        }
        else if (_isUniversal(id.Name))
        {
            if (!_options.Set && id.Name == "set")
                Error(id.NamePos, DoesNotSupport + "support sets");

            var uniIdx = StarlarkLibrary.TryGetUniverseIndex(id.Name, out var idx) ? idx : -1;
            bind = TrackBinding(id.NamePos, new Binding { Scope = Scope.Universal, Index = uniIdx });
            _predeclared[id.Name] = bind;
        }
        else
        {
            bind = TrackBinding(id.NamePos, new Binding { Scope = Scope.Undefined });
            var suggestion = _spellcheckCount < MaxSpellcheckErrors ? Spellcheck(u) : "";
            var hint = suggestion.Length > 0 ? $" (did you mean {suggestion}?)" : "";
            Error(id.NamePos, $"undefined: {id.Name}{hint}");
        }

        id.Binding = bind;
        return bind;
    }

    private string Spellcheck(Use u)
    {
        _spellcheckCount++;
        Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);

        var hasLocalBindings = false;
        for (var b = u.Env; b is not null; b = b.Parent)
        {
            if (b.Bindings is { Count: > 0 })
            {
                hasLocalBindings = true;
                break;
            }
        }

        var sortedGlobals = GetOrBuildSortedGlobalNames();
        if (!hasLocalBindings)
            return Spell.Nearest(u.Id.Name, sortedGlobals);

        var localNames = new List<string>();
        for (var b = u.Env; b is not null && localNames.Count < Spell.MaxCandidates; b = b.Parent)
        {
            if (b.Bindings is not null)
            {
                foreach (var name in b.Bindings.Keys)
                {
                    localNames.Add(name);
                    if (localNames.Count >= Spell.MaxCandidates)
                        break;
                }
            }
        }

        localNames.Sort(StringComparer.Ordinal);

        for (var i = 0; i < sortedGlobals.Length && localNames.Count < Spell.MaxCandidates; i++)
            localNames.Add(sortedGlobals[i]);

        return Spell.Nearest(u.Id.Name, localNames);
    }

    private string[] GetOrBuildSortedGlobalNames()
    {
        if (_sortedGlobalNames is { } cached && cached.Length == _moduleGlobals.Count)
            return cached;

        if (_moduleGlobals.Count == 0)
        {
            _sortedGlobalNames = [];
            return _sortedGlobalNames;
        }

        var arr = new string[_moduleGlobals.Count];
        for (var i = 0; i < _moduleGlobals.Count; i++)
            arr[i] = _moduleGlobals[i].First!.Name;

        Array.Sort(arr, StringComparer.Ordinal);
        _sortedGlobalNames = arr;
        return arr;
    }

    private void VisitStmts(List<Stmt>? stmts)
    {
        if (stmts is null)
            return;

        foreach (var stmt in stmts)
            VisitStmt(stmt);
    }

    private void VisitStmt(Stmt stmt)
    {
        Enter(stmt.Start);
        try
        {
            switch (stmt)
            {
                case ExprStmt exprStmt:
                    VisitExpr(exprStmt.X);
                    break;

                case BranchStmt branch:
                    if (_loops == 0 && branch.Token is Token.BREAK or Token.CONTINUE)
                        Error(branch.TokenPos, $"{branch.Token.ToTokenString()} not in a loop");
                    break;

                case IfStmt ifStmt:
                    if (!_options.TopLevelControl && Container().Function is null)
                        Error(ifStmt.If, "if statement not within a function");

                    VisitExpr(ifStmt.Cond);
                    _ifStmts++;
                    VisitStmts(ifStmt.True);
                    VisitStmts(ifStmt.False);
                    _ifStmts--;
                    break;

                case AssignStmt assign:
                    VisitExpr(assign.RHS);
                    VisitAssign(assign.LHS, isAugmented: assign.Op != Token.EQ);
                    break;

                case DefStmt def:
                    {
                        Bind(def.Name);
                        var fn = new FunctionInfo
                        {
                            Name = def.Name.Name,
                            Pos = def.Def,
                            Params = def.Params,
                            Body = def.Body,
                        };
                        def.Function = fn;
                        VisitFunction(fn);
                        break;
                    }

                case ForStmt forStmt:
                    if (!_options.TopLevelControl && Container().Function is null)
                        Error(forStmt.For, "for loop not within a function");

                    VisitExpr(forStmt.X);
                    VisitAssign(forStmt.Vars, isAugmented: false);
                    _loops++;
                    VisitStmts(forStmt.Body);
                    _loops--;
                    break;

                case WhileStmt whileStmt:
                    if (!_options.While)
                        Error(whileStmt.While, DoesNotSupport + "support while loops");
                    if (!_options.TopLevelControl && Container().Function is null)
                        Error(whileStmt.While, "while loop not within a function");

                    VisitExpr(whileStmt.Cond);
                    _loops++;
                    VisitStmts(whileStmt.Body);
                    _loops--;
                    break;

                case ReturnStmt ret:
                    if (Container().Function is null)
                        Error(ret.Return, "return statement not within a function");
                    if (ret.Result is not null)
                        VisitExpr(ret.Result);
                    break;

                case LoadStmt load:
                    {
                        if (!_options.ModuleLoading)
                            Error(load.Load, DoesNotSupport + "support module loading");

                        if (Container().Function is not null)
                            Error(load.Load, "load statement within a function");
                        else if (_loops > 0)
                            Error(load.Load, "load statement within a loop");
                        else if (_ifStmts > 0)
                            Error(load.Load, "load statement within a conditional");

                        for (var i = 0; i < load.From.Count; i++)
                        {
                            var from = load.From[i];
                            if (from.Name.Length == 0)
                            {
                                Error(from.NamePos, "load: empty identifier");
                                continue;
                            }
                            if (from.Name[0] == '_')
                                Error(from.NamePos, $"load: names with leading underscores are not exported: {from.Name}");

                            var id = load.To[i];
                            if (_options.LoadBindsGlobally)
                                Bind(id);
                            else if (BindLocal(id) && !_options.GlobalReassign)
                                Error(id.NamePos, $"cannot reassign top-level {id.Name}");
                        }
                        break;
                    }

                default:
                    throw new InvalidOperationException($"unexpected stmt {stmt.GetType()}");
            }
        }
        finally
        {
            Leave();
        }
    }

    private void VisitAssign(Expr lhs, bool isAugmented)
    {
        Enter(lhs.Start);
        try
        {
            switch (lhs)
            {
                case Ident id:
                    Bind(id);
                    break;

                case IndexExpr idx:
                    VisitExpr(idx.X);
                    VisitExpr(idx.Y);
                    break;

                case DotExpr dot:
                    VisitExpr(dot.X);
                    break;

                case TupleExpr tuple:
                    if (isAugmented)
                        Error(tuple.Start, "can't use tuple expression in augmented assignment");
                    foreach (var elem in tuple.List)
                        VisitAssign(elem, isAugmented);
                    break;

                case ListExpr list:
                    if (isAugmented)
                        Error(list.Start, "can't use list expression in augmented assignment");
                    foreach (var elem in list.List)
                        VisitAssign(elem, isAugmented);
                    break;

                case ParenExpr paren:
                    VisitAssign(paren.X, isAugmented);
                    break;

                default:
                    {
                        var name = lhs.GetType().Name.ToLowerInvariant();
                        Error(lhs.Start, $"can't assign to {name}");
                        break;
                    }
            }
        }
        finally
        {
            Leave();
        }
    }

    private void VisitExpr(Expr e)
    {
        Enter(e.Start);
        try
        {
            switch (e)
            {
                case Ident id:
                    RecordUse(id);
                    break;

                case Literal:
                    break;

                case ListExpr list:
                    foreach (var x in list.List)
                        VisitExpr(x);
                    break;

                case CondExpr cond:
                    VisitExpr(cond.Cond);
                    VisitExpr(cond.True);
                    VisitExpr(cond.False);
                    break;

                case IndexExpr idx:
                    VisitExpr(idx.X);
                    VisitExpr(idx.Y);
                    break;

                case DictEntry entry:
                    VisitExpr(entry.Key);
                    VisitExpr(entry.Value);
                    break;

                case SliceExpr slice:
                    VisitExpr(slice.X);
                    if (slice.Lo is not null) VisitExpr(slice.Lo);
                    if (slice.Hi is not null) VisitExpr(slice.Hi);
                    if (slice.Step is not null) VisitExpr(slice.Step);
                    break;

                case Comprehension comp:
                    {
                        // The 'in' operand of the first clause is resolved in the outer block: [x for x in x].
                        var firstFor = (ForClause)comp.Clauses[0];
                        VisitExpr(firstFor.X);

                        Push(new Block { Comp = comp });
                        VisitAssign(firstFor.Vars, isAugmented: false);

                        for (var i = 1; i < comp.Clauses.Count; i++)
                        {
                            switch (comp.Clauses[i])
                            {
                                case IfClause ifClause:
                                    VisitExpr(ifClause.Cond);
                                    break;
                                case ForClause forClause:
                                    VisitAssign(forClause.Vars, isAugmented: false);
                                    VisitExpr(forClause.X);
                                    break;
                            }
                        }

                        VisitExpr(comp.Body);
                        Pop();
                        break;
                    }

                case TupleExpr tuple:
                    foreach (var x in tuple.List)
                        VisitExpr(x);
                    break;

                case DictExpr dict:
                    foreach (var item in dict.List)
                    {
                        var entry = (DictEntry)item;
                        VisitExpr(entry.Key);
                        VisitExpr(entry.Value);
                    }
                    break;

                case UnaryExpr unary:
                    if (unary.X is not null)
                        VisitExpr(unary.X);
                    break;

                case BinaryExpr binary:
                    if (binary.X is BinaryExpr)
                    {
                        VisitBinaryChain(binary);
                    }
                    else
                    {
                        VisitExpr(binary.X);
                        VisitExpr(binary.Y);
                    }
                    break;

                case DotExpr dot:
                    VisitExpr(dot.X);
                    break;

                case CallExpr call:
                    {
                        VisitExpr(call.Fn);
                        var seenVarargs = false;
                        var seenKwargs = false;
                        HashSet<string>? seenNames = null;
                        int n = 0, p = 0;

                        foreach (var arg in call.Args)
                        {
                            var pos = arg.Start;
                            if (arg is UnaryExpr { Op: Token.STARSTAR })
                            {
                                if (seenKwargs)
                                    Error(pos, "multiple **kwargs not allowed");
                                seenKwargs = true;
                                VisitExpr(arg);
                            }
                            else if (arg is UnaryExpr { Op: Token.STAR })
                            {
                                if (seenKwargs)
                                    Error(pos, "*args may not follow **kwargs");
                                else if (seenVarargs)
                                    Error(pos, "multiple *args not allowed");
                                seenVarargs = true;
                                VisitExpr(arg);
                            }
                            else if (arg is BinaryExpr { Op: Token.EQ } binop)
                            {
                                n++;
                                if (seenKwargs)
                                    Error(pos, "keyword argument may not follow **kwargs");
                                else if (seenVarargs)
                                    Error(pos, "keyword argument may not follow *args");

                                var kw = (Ident)binop.X;
                                seenNames ??= new HashSet<string>(StringComparer.Ordinal);
                                if (!seenNames.Add(kw.Name))
                                    Error(kw.NamePos, $"keyword argument \"{kw.Name}\" is repeated");

                                VisitExpr(binop.Y);
                            }
                            else
                            {
                                p++;
                                if (seenVarargs)
                                    Error(pos, "positional argument may not follow *args");
                                else if (seenKwargs)
                                    Error(pos, "positional argument may not follow **kwargs");
                                else if (seenNames is { Count: > 0 })
                                    Error(pos, "positional argument may not follow named");

                                VisitExpr(arg);
                            }
                        }

                        if (p >= 256)
                            Error(call.Start, $"{p} positional arguments in call, limit is 255");
                        if (n >= 256)
                            Error(call.Start, $"{n} keyword arguments in call, limit is 255");
                        break;
                    }

                case LambdaExpr lambda:
                    {
                        var fn = new FunctionInfo
                        {
                            Name = "lambda",
                            Pos = lambda.Lambda,
                            Params = lambda.Params,
                            Body = [new ReturnStmt { Result = lambda.Body }],
                        };
                        lambda.Function = fn;
                        VisitFunction(fn);
                        break;
                    }

                case ParenExpr paren:
                    VisitExpr(paren.X);
                    break;

                default:
                    throw new InvalidOperationException($"unexpected expr {e.GetType()}");
            }
        }
        finally
        {
            Leave();
        }
    }

    private void VisitBinaryChain(BinaryExpr root)
    {
        var spine = new List<BinaryExpr>(8);
        Expr cur = root;
        while (cur is BinaryExpr bin)
        {
            if ((++_visitOps & 255) == 0)
                Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);
            spine.Add(bin);
            cur = bin.X;
        }

        VisitExpr(cur);
        for (var i = spine.Count - 1; i >= 0; i--)
        {
            if ((++_visitOps & 255) == 0)
                Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);
            VisitExpr(spine[i].Y);
        }
    }

    private void VisitFunction(FunctionInfo function)
    {
        // Resolve defaults in enclosing environment.
        foreach (var param in function.Params)
        {
            if (param is BinaryExpr binary)
                VisitExpr(binary.Y);
        }

        var b = new Block { Function = function };
        Push(b);

        var outerLoops = _loops;
        _loops = 0;

        var seenOptional = false;
        UnaryExpr? star = null;
        Ident? starStar = null;
        var numKwonlyParams = 0;

        foreach (var param in function.Params)
        {
            switch (param)
            {
                case Ident id:
                    if (starStar is not null)
                        Error(id.NamePos, $"required parameter may not follow **{starStar.Name}");
                    else if (star is not null)
                        numKwonlyParams++;
                    else if (seenOptional)
                        Error(id.NamePos, "required parameter may not follow optional");

                    if (Bind(id))
                        Error(id.NamePos, $"duplicate parameter: {id.Name}");
                    break;

                case BinaryExpr bin:
                    {
                        if (starStar is not null)
                            Error(bin.OpPos, $"optional parameter may not follow **{starStar.Name}");
                        else if (star is not null)
                            numKwonlyParams++;

                        var id = (Ident)bin.X;
                        if (Bind(id))
                            Error(bin.OpPos, $"duplicate parameter: {id.Name}");
                        seenOptional = true;
                        break;
                    }

                case UnaryExpr un:
                    if (un.Op == Token.STAR)
                    {
                        if (starStar is not null)
                            Error(un.OpPos, $"* parameter may not follow **{starStar.Name}");
                        else if (star is not null)
                            Error(un.OpPos, "multiple * parameters not allowed");
                        else
                            star = un;
                    }
                    else
                    {
                        if (starStar is not null)
                            Error(un.OpPos, "multiple ** parameters not allowed");
                        starStar = (Ident)un.X!;
                    }
                    break;
            }
        }

        // Bind *args and **kwargs at the end so regular parameters remain contiguous.
        if (star is not null)
        {
            if (star.X is Ident argsId)
            {
                if (Bind(argsId))
                    Error(argsId.NamePos, $"duplicate parameter: {argsId.Name}");
                function.HasVarargs = true;
            }
            else if (numKwonlyParams == 0)
            {
                Error(star.OpPos, "bare * must be followed by keyword-only parameters");
            }
        }

        if (starStar is not null)
        {
            if (Bind(starStar))
                Error(starStar.NamePos, $"duplicate parameter: {starStar.Name}");
            function.HasKwargs = true;
        }

        function.NumParams = function.Locals.Count;
        function.NumKwonlyParams = numKwonlyParams;
        VisitStmts(function.Body);

        b.ResolveLocalUses(_cancellationToken, _deadlineTimestamp);
        Pop();
        _loops = outerLoops;
    }

    private void ResolveNonLocalUses(Block root)
    {
        var stack = new Stack<(Block Block, bool Expanded)>();
        stack.Push((root, false));
        var ops = 0;

        while (stack.Count > 0)
        {
            if ((++ops & 255) == 0)
                Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);

            var (b, expanded) = stack.Pop();
            if (!expanded)
            {
                stack.Push((b, true));
                for (var i = b.Children.Count - 1; i >= 0; i--)
                    stack.Push((b.Children[i], false));
                continue;
            }

            foreach (var u in b.Uses)
            {
                if ((++ops & 255) == 0)
                    Scanner.CheckCancellationAndDeadline(_cancellationToken, _deadlineTimestamp);
                u.Id.Binding = LookupLexical(u, u.Env);
            }
        }
    }

    private static Binding? LookupLocal(Use u)
    {
        for (var env = u.Env; env is not null; env = env.Parent)
        {
            if (env.Bindings is not null && env.Bindings.TryGetValue(u.Id.Name, out var bind))
            {
                if (bind.Scope == Scope.Free)
                    throw new InvalidOperationException($"{u.Id.NamePos}: internal error: {u.Id.Name}, {bind.Scope}");
                return bind;
            }
            if (env.Function is not null)
                break;
        }
        return null;
    }

    private Binding LookupLexical(Use u, Block env)
    {
        List<Block>? chain = null;
        var cur = env;
        Binding bind;

        while (true)
        {
            if (cur == _file)
            {
                bind = UseToplevel(u);
                break;
            }

            if (cur.Bindings is not null && cur.Bindings.TryGetValue(u.Id.Name, out var found))
            {
                bind = found;
                break;
            }

            chain ??= [];
            chain.Add(cur);
            cur = cur.Parent!;
        }

        if (chain is not null)
        {
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                var block = chain[i];
                if (block.Function is not null && bind.Scope is Scope.Local or Scope.Free or Scope.Cell)
                {
                    if (bind.Scope == Scope.Local)
                        bind.Scope = Scope.Cell;

                    var index = block.Function.FreeVars.Count;
                    block.Function.FreeVars.Add(bind);
                    bind = TrackBinding(
                        u.Id.NamePos,
                        new Binding
                        {
                            First = bind.First,
                            Scope = Scope.Free,
                            Index = index,
                        });
                }

                block.Bind(u.Id.Name, bind);
            }
        }

        return bind;
    }
}