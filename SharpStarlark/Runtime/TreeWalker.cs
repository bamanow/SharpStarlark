using SharpStarlark.Hosting;
using SharpStarlark.Internal;
using SharpStarlark.Resolve;
using SharpStarlark.Syntax;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SharpStarlark.Runtime;

/// <summary>
/// Monotonic wall-clock deadline backed by <see cref="Stopwatch.GetTimestamp"/> for cooperative timeout
/// enforcement across desktop, Native AOT, and single-threaded browser WebAssembly runtimes.
/// </summary>
internal readonly struct StarlarkDeadline
{
    public long Timestamp { get; }

    private StarlarkDeadline(long timestamp) => Timestamp = timestamp;

    public bool IsExceeded => Stopwatch.GetTimestamp() >= Timestamp;

    public static StarlarkDeadline FromTimeout(TimeSpan timeout) =>
        new(StarlarkThread.ComputeDeadlineTimestamp(timeout));

    public static StarlarkDeadline FromTimestamp(long timestamp) => new(timestamp);

    public void ThrowIfExceeded()
    {
        if (IsExceeded)
            throw new StarlarkEvalException("Starlark computation cancelled: timeout", StarlarkErrorKind.Cancelled);
    }
}

/// <summary>
/// Reusable, allocation-free <see cref="ICallableWithPosition"/> descriptor for compiled
/// <c>&lt;toplevel&gt;</c> and <c>&lt;expr&gt;</c> entry frames.
/// </summary>
internal sealed class EntryPointCallable(string name, Position pos) : ICallableWithPosition
{
    public string Name { get; } = name;
    public Position Pos { get; } = pos;
    public string TypeName => "function";
    public bool Truth => true;
    public void Freeze() { }
    public uint Hash() => StarlarkHashTable.HashString(Name);
    public override string ToString() => $"<function {Name}>";

    public IStarlarkValue CallInternal(
        StarlarkThread thread,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs) =>
        throw new InvalidOperationException("EntryPointCallable is invoked directly via TreeWalkerBackend.");
}

/// <summary>
/// Immutable, pre-parsed and pre-resolved Starlark script ready for repeated or concurrent execution.
/// </summary>
internal sealed class CompiledFile
{
    private const int LinearScanGlobalThreshold = 16;

    private Dictionary<string, int>? _globalSlotMap;

    public string Filename { get; }
    internal FileNode File { get; }
    internal ModuleInfo ModuleInfo { get; }
    internal FunctionInfo TopLevelFunction { get; }
    internal EntryPointCallable EntryPoint { get; }
    internal bool AllowRecursion { get; }

    internal CompiledFile(
        FileNode file,
        ModuleInfo moduleInfo,
        FunctionInfo topLevelFunction,
        bool allowRecursion)
    {
        File = file;
        Filename = file.Path;
        ModuleInfo = moduleInfo;
        TopLevelFunction = topLevelFunction;
        EntryPoint = new EntryPointCallable(topLevelFunction.Name, topLevelFunction.Pos);
        AllowRecursion = allowRecursion;
    }

    internal IStarlarkValue? LookupGlobal(IStarlarkValue?[] globalSlots, string name)
    {
        var globals = ModuleInfo.Globals;
        var count = Math.Min(globals.Count, globalSlots.Length);
        if (count <= LinearScanGlobalThreshold)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                if (string.Equals(globals[i].First!.Name, name, StringComparison.Ordinal))
                    return globalSlots[i];
            }
            return null;
        }

        var map = Volatile.Read(ref _globalSlotMap) ?? EnsureGlobalSlotMap();
        return map.TryGetValue(name, out var slot) && (uint)slot < (uint)globalSlots.Length
            ? globalSlots[slot]
            : null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Dictionary<string, int> EnsureGlobalSlotMap()
    {
        var globals = ModuleInfo.Globals;
        var map = new Dictionary<string, int>(globals.Count, StringComparer.Ordinal);
        for (var i = 0; i < globals.Count; i++)
            map[globals[i].First!.Name] = i;
        return Interlocked.CompareExchange(ref _globalSlotMap, map, null) ?? map;
    }
}

/// <summary>
/// Immutable, pre-parsed and pre-resolved Starlark expression ready for repeated or concurrent evaluation.
/// </summary>
internal sealed class CompiledExpr
{
    public string Filename { get; }
    internal Expr Expression { get; }
    internal ModuleInfo ModuleInfo { get; }
    internal FunctionInfo ExprFunction { get; }
    internal EntryPointCallable EntryPoint { get; }
    internal StarlarkModule? StatelessModule { get; }
    internal bool AllowRecursion { get; }

    internal CompiledExpr(
        string filename,
        Expr expression,
        ModuleInfo moduleInfo,
        FunctionInfo exprFunction,
        bool allowRecursion)
    {
        Filename = filename;
        Expression = expression;
        ModuleInfo = moduleInfo;
        ExprFunction = exprFunction;
        EntryPoint = new EntryPointCallable(exprFunction.Name, exprFunction.Pos);
        AllowRecursion = allowRecursion;
        if (moduleInfo.Globals.Count == 0 && moduleInfo.Predeclared.Count == 0)
            StatelessModule = new StarlarkModule(moduleInfo, [], FrozenDictionary<string, IStarlarkValue>.Empty);
    }
}

/// <summary>
/// Pluggable internal execution backend seam allowing a tree-walking interpreter or bytecode VM
/// to execute resolved Starlark ASTs without altering the parser or resolver.
/// Implementations must honor <see cref="StarlarkCompilationLimits"/>, <see cref="CancellationToken"/>,
/// and <see cref="StarlarkDeadline"/> (as well as <see cref="StarlarkThread.Deadline"/>).
/// </summary>
internal interface IStarlarkBackend
{
    CompiledFile CompileFile(
        FileOptions opts,
        string filename,
        object? src,
        Func<string, bool> isPredeclared,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default,
        StarlarkDeadline? deadline = null);

    StringDict ExecCompiledFile(
        CompiledFile compiled,
        StarlarkThread thread,
        IReadOnlyDictionary<string, IStarlarkValue> predeclared);

    CompiledExpr CompileExpr(
        FileOptions opts,
        string filename,
        object? src,
        Func<string, bool> isPredeclared,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default,
        StarlarkDeadline? deadline = null);

    IStarlarkValue EvalCompiledExpr(
        CompiledExpr compiled,
        StarlarkThread thread,
        IReadOnlyDictionary<string, IStarlarkValue> env);

    StringDict ExecFile(
        FileOptions opts,
        StarlarkThread thread,
        string filename,
        object? src,
        StringDict predeclared,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default);

    IStarlarkValue Eval(
        FileOptions opts,
        StarlarkThread thread,
        string filename,
        object? src,
        StringDict env,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default);

    void ExecReplChunk(
        FileNode file,
        StarlarkThread thread,
        StringDict globals,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default);
}

public static partial class StarlarkEval
{
    internal static IStarlarkBackend DefaultBackend => TreeWalkerBackend.Instance;

    internal static IStarlarkValue CallFunctionSpan(
        StarlarkThread thread,
        StarlarkFunction fn,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        var completed = false;
        IStarlarkValue checkedResult;
        thread.PushFrame(fn);
        try
        {
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);

            var result = fn.CallSpan(thread, args, kwargs);
            if (result is null)
                throw new StarlarkEvalException($"internal error: nil (not None) returned from {fn}");
            checkedResult = result is StarlarkInt ri ? CheckIntBits(thread, ri) : result;
            completed = true;
        }
        finally
        {
            thread.PopFrame(completed);
        }
        return checkedResult;
    }

    internal static IStarlarkValue CallBuiltinSpan(
        StarlarkThread thread,
        StarlarkBuiltin builtin,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        try
        {
            return CallBuiltinSpanWithFrame(thread, builtin, args, kwargs);
        }
        catch (StarlarkEvalException ex)
        {
            throw thread.WrapRuntimeException(ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IStarlarkValue CallBuiltinSpanWithFrame(
        StarlarkThread thread,
        StarlarkBuiltin builtin,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        var completed = false;
        IStarlarkValue checkedResult;
        thread.PushFrame(builtin);
        try
        {
            if (thread.CallStackDepth > thread.MaxCallStackDepth ||
                !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);
            }

            var result = builtin.CallSpan(thread, args, kwargs);
            if (result is null)
                throw new StarlarkEvalException($"internal error: nil (not None) returned from {builtin}");
            checkedResult = result is StarlarkInt ri ? CheckIntBits(thread, ri) : result;
            completed = true;
        }
        finally
        {
            thread.PopFrame(completed);
        }
        return checkedResult;
    }

    internal static IStarlarkValue CallFusedMethodSpan(
        StarlarkThread thread,
        LightweightBuiltinCallable frameCallable,
        StarlarkBuiltinSpanFunc spanFn,
        IStarlarkValue receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        try
        {
            return CallFusedMethodSpanWithFrame(thread, frameCallable, spanFn, receiver, args, kwargs);
        }
        catch (StarlarkEvalException ex)
        {
            throw thread.WrapRuntimeException(ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IStarlarkValue CallFusedMethodSpanWithFrame(
        StarlarkThread thread,
        LightweightBuiltinCallable frameCallable,
        StarlarkBuiltinSpanFunc spanFn,
        IStarlarkValue receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        var completed = false;
        IStarlarkValue checkedResult;
        thread.PushFrame(frameCallable);
        try
        {
            if (thread.CallStackDepth > thread.MaxCallStackDepth ||
                !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);
            }

            var result = spanFn(thread, frameCallable.Name, receiver, args, kwargs);
            if (result is null)
                throw new StarlarkEvalException($"internal error: nil (not None) returned from {frameCallable}");
            checkedResult = result is StarlarkInt ri ? CheckIntBits(thread, ri) : result;
            completed = true;
        }
        finally
        {
            thread.PopFrame(completed);
        }
        return checkedResult;
    }

    internal static CompiledFile CompileFile(
        string filename,
        object? src,
        Func<string, bool> isPredeclared,
        FileOptions? opts = null,
        IStarlarkBackend? backend = null,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default,
        StarlarkDeadline? deadline = null) =>
        CompileFileInternal(
            filename,
            src,
            isPredeclared,
            opts,
            backend,
            compilationLimits,
            cancellationToken,
            deadline?.Timestamp);

    internal static CompiledFile CompileFileInternal(
        string filename,
        object? src,
        Func<string, bool> isPredeclared,
        FileOptions? opts,
        IStarlarkBackend? backend,
        StarlarkCompilationLimits? compilationLimits,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        var effectiveBackend = backend ?? DefaultBackend;
        StarlarkDeadline? deadline = deadlineTimestamp.HasValue
            ? StarlarkDeadline.FromTimestamp(deadlineTimestamp.Value)
            : null;
        Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);
        return effectiveBackend.CompileFile(
            opts ?? FileOptions.Default,
            filename,
            src,
            isPredeclared,
            compilationLimits,
            cancellationToken,
            deadline);
    }

    internal static StringDict ExecCompiledFile(
        StarlarkThread thread,
        CompiledFile compiled,
        IReadOnlyDictionary<string, IStarlarkValue>? predeclared = null,
        IStarlarkBackend? backend = null) =>
        (backend ?? DefaultBackend).ExecCompiledFile(
            compiled,
            thread,
            predeclared ?? FrozenDictionary<string, IStarlarkValue>.Empty);

    internal static CompiledExpr CompileExpr(
        string filename,
        object? src,
        Func<string, bool> isPredeclared,
        FileOptions? opts = null,
        IStarlarkBackend? backend = null,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default,
        StarlarkDeadline? deadline = null) =>
        CompileExprInternal(
            filename,
            src,
            isPredeclared,
            opts,
            backend,
            compilationLimits,
            cancellationToken,
            deadline?.Timestamp);

    internal static CompiledExpr CompileExprInternal(
        string filename,
        object? src,
        Func<string, bool> isPredeclared,
        FileOptions? opts,
        IStarlarkBackend? backend,
        StarlarkCompilationLimits? compilationLimits,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        var effectiveBackend = backend ?? DefaultBackend;
        StarlarkDeadline? deadline = deadlineTimestamp.HasValue
            ? StarlarkDeadline.FromTimestamp(deadlineTimestamp.Value)
            : null;
        Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);
        return effectiveBackend.CompileExpr(
            opts ?? FileOptions.Default,
            filename,
            src,
            isPredeclared,
            compilationLimits,
            cancellationToken,
            deadline);
    }

    internal static IStarlarkValue EvalCompiledExpr(
        StarlarkThread thread,
        CompiledExpr compiled,
        IReadOnlyDictionary<string, IStarlarkValue>? env = null,
        IStarlarkBackend? backend = null) =>
        (backend ?? DefaultBackend).EvalCompiledExpr(
            compiled,
            thread,
            env ?? FrozenDictionary<string, IStarlarkValue>.Empty);

    public static StringDict ExecFile(
        StarlarkThread thread,
        string filename,
        object? src = null,
        StringDict? predeclared = null,
        FileOptions? opts = null,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default) =>
        ExecFileInternal(thread, filename, src, predeclared, opts, DefaultBackend, compilationLimits, cancellationToken);

    internal static StringDict ExecFileInternal(
        StarlarkThread thread,
        string filename,
        object? src,
        StringDict? predeclared,
        FileOptions? opts,
        IStarlarkBackend? backend,
        StarlarkCompilationLimits? compilationLimits,
        CancellationToken cancellationToken) =>
        (backend ?? DefaultBackend).ExecFile(
            opts ?? FileOptions.Default,
            thread,
            filename,
            src,
            predeclared ?? [],
            compilationLimits,
            cancellationToken);

    public static IStarlarkValue Eval(
        StarlarkThread thread,
        string filename,
        object? src = null,
        StringDict? env = null,
        FileOptions? opts = null,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default) =>
        DefaultBackend.Eval(
            opts ?? FileOptions.Default,
            thread,
            filename,
            src,
            env ?? [],
            compilationLimits,
            cancellationToken);

    public static void ExecReplChunk(
        FileNode file,
        StarlarkThread thread,
        StringDict globals,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default) =>
        DefaultBackend.ExecReplChunk(file, thread, globals, compilationLimits, cancellationToken);
}

public sealed partial class StarlarkFunction
{
    internal bool AllowRecursion { get; init; }

    public IStarlarkValue CallInternal(
        StarlarkThread thread,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (!AllowRecursion && thread.IsFunctionActiveExcludingTop(Info))
            throw new StarlarkEvalException($"function {Name} called recursively");

        if (thread.CallStackDepth > thread.MaxCallStackDepth)
            throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);

        var frameIndex = thread.TopFrameIndex;
        IStarlarkValue?[] locals;
        if (Info.Locals.Count == 0)
        {
            locals = [];
        }
        else
        {
            thread.ChargeAlloc(AllocCost.SaturatingMul(Info.Locals.Count, AllocCost.RefSlotBytes), "call frame");
            locals = new IStarlarkValue?[Info.Locals.Count];
        }

        StarlarkEval.SetArgs(thread, locals, this, args, kwargs);
        return ExecuteBody(thread, frameIndex, locals);
    }

    internal IStarlarkValue CallSpan(
        StarlarkThread thread,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (!AllowRecursion && thread.IsFunctionActiveExcludingTop(Info))
            throw new StarlarkEvalException($"function {Name} called recursively");

        if (thread.CallStackDepth > thread.MaxCallStackDepth)
            throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);

        var frameIndex = thread.TopFrameIndex;
        IStarlarkValue?[] locals;
        if (Info.Locals.Count == 0)
        {
            locals = [];
        }
        else
        {
            thread.ChargeAlloc(AllocCost.SaturatingMul(Info.Locals.Count, AllocCost.RefSlotBytes), "call frame");
            locals = new IStarlarkValue?[Info.Locals.Count];
        }

        SetArgsSpan(thread, locals, args, kwargs);
        return ExecuteBody(thread, frameIndex, locals);
    }

    private IStarlarkValue ExecuteBody(StarlarkThread thread, int frameIndex, IStarlarkValue?[] locals)
    {
        thread.Step();

        // Spill captured locals into StarlarkCell boxes.
        for (var i = 0; i < Info.Locals.Count; i++)
        {
            if (Info.Locals[i].Scope == Scope.Cell)
            {
                thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "closure cell");
                locals[i] = new StarlarkCell(locals[i]);
            }
        }

        var ctx = new TreeWalkerContext(thread, frameIndex, Module, locals, FreeVars, AllowRecursion);
        var sig = ctx.ExecStmts(Info.Body);
        return sig.Kind == SignalKind.Return ? sig.Value! : StarlarkNone.Instance;
    }

    private void SetArgsSpan(
        StarlarkThread thread,
        IStarlarkValue?[] locals,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (NumParams == 0)
        {
            var nActual = args.Length + kwargs.Length;
            if (nActual > 0)
                throw new StarlarkEvalException($"function {Name} accepts no arguments ({nActual} given)");
            return;
        }

        var nParams = NumParams;
        StarlarkDict? kwDict = null;
        if (HasKwargs)
        {
            nParams--;
            thread.ChargeAlloc(AllocCost.HashTableBaseBytes, "kwargs");
            kwDict = new StarlarkDict();
            locals[nParams] = kwDict;
        }
        if (HasVarargs)
        {
            nParams--;
        }

        var nonKwOnly = nParams - NumKwonlyParams;

        var n = args.Length;
        if (args.Length > nonKwOnly)
        {
            if (!HasVarargs)
            {
                var atMost = Defaults.Len > NumKwonlyParams ? "at most " : "";
                var plural = nonKwOnly == 1 ? "" : "s";
                throw new StarlarkEvalException(
                    $"function {Name} accepts {atMost}{nonKwOnly} positional argument{plural} ({args.Length} given)");
            }
            n = nonKwOnly;
        }

        for (var i = 0; i < n; i++)
            locals[i] = args[i];

        if (HasVarargs)
        {
            var varargCount = args.Length - n;
            thread.ChargeAlloc(AllocCost.TupleBytes(varargCount), "varargs");
            IStarlarkValue[] varargs = varargCount == 0 ? [] : args[n..].ToArray();
            locals[nParams] = StarlarkTuple.FromOwned(varargs);
        }

        var paramBindings = Info.Locals;
        for (var kIdx = 0; kIdx < kwargs.Length; kIdx++)
        {
            var (k, v) = kwargs[kIdx];
            var idx = -1;
            for (var i = 0; i < nParams; i++)
            {
                if (paramBindings[i].First!.Name == k)
                {
                    idx = i;
                    break;
                }
            }

            if (idx >= 0)
            {
                if (locals[idx] is not null)
                    throw new StarlarkEvalException($"function {Name} got multiple values for parameter \"{k}\"");
                locals[idx] = v;
                continue;
            }

            if (kwDict is null)
                throw new StarlarkEvalException($"function {Name} got an unexpected keyword argument {k}");

            var keyStr = StarlarkString.Of(k);
            if (!kwDict.SetKey(keyStr, v, thread, "kwargs"))
                throw new StarlarkEvalException($"function {Name} got multiple values for parameter \"{k}\"");
        }

        if (n < nParams || NumKwonlyParams > 0)
        {
            var m = nParams - Defaults.Len;
            List<string>? missing = null;
            var i = n;
            for (; i < m; i++)
            {
                if (locals[i] is null)
                {
                    missing ??= [];
                    missing.Add(paramBindings[i].First!.Name);
                }
            }

            for (; i < nParams; i++)
            {
                if (locals[i] is null)
                {
                    var dflt = Defaults.Index(i - m);
                    if (dflt is StarlarkMandatory)
                    {
                        missing ??= [];
                        missing.Add(paramBindings[i].First!.Name);
                        continue;
                    }
                    locals[i] = dflt;
                }
            }

            if (missing is not null)
            {
                var plural = missing.Count > 1 ? "s" : "";
                throw new StarlarkEvalException(
                    $"function {Name} missing {missing.Count} argument{plural} ({string.Join(", ", missing)})");
            }
        }
    }
}

public sealed partial class StarlarkThread
{
    /// <summary>Active monotonic deadline for this thread, if a timeout scope is active.</summary>
    internal StarlarkDeadline? Deadline =>
        _hasDeadline ? StarlarkDeadline.FromTimestamp(_deadlineTimestamp) : null;

    internal bool IsFunctionActiveExcludingTop(FunctionInfo info)
    {
        for (var i = 0; i < _stackCount - 1; i++)
        {
            if (GetFrameAt(i).Callable is StarlarkFunction fn && ReferenceEquals(fn.Info, info))
                return true;
        }
        return false;
    }
}

internal enum SignalKind : byte
{
    Normal = 0,
    Break,
    Continue,
    Return,
}

internal readonly record struct ExecSignal(SignalKind Kind, IStarlarkValue? Value = null)
{
    public static readonly ExecSignal Normal = new(SignalKind.Normal);
    public static readonly ExecSignal Break = new(SignalKind.Break);
    public static readonly ExecSignal Continue = new(SignalKind.Continue);
    public static ExecSignal Return(IStarlarkValue val) => new(SignalKind.Return, val);
}

/// <summary>
/// Tree-walking interpreter backend over resolved Starlark ASTs.
/// </summary>
internal sealed class TreeWalkerBackend : IStarlarkBackend
{
    public static readonly TreeWalkerBackend Instance = new();
    private TreeWalkerBackend() { }

    public CompiledFile CompileFile(
        FileOptions opts,
        string filename,
        object? src,
        Func<string, bool> isPredeclared,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default,
        StarlarkDeadline? deadline = null)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentNullException.ThrowIfNull(isPredeclared);

        var lim = compilationLimits ?? StarlarkCompilationLimits.DefaultMode;
        long? deadlineTimestamp = deadline?.Timestamp;
        var file = opts.ParseInternal(
            filename,
            src,
            ParseMode.None,
            lim.MaxSourceBytes,
            lim.MaxTokens,
            lim.MaxAstNodes,
            lim.MaxLiteralBytes,
            lim.EffectiveIntLiteralDigits(opts.MaxIntLiteralDigits),
            cancellationToken,
            deadlineTimestamp,
            lim.EffectiveParseDepth);
        Resolver.ResolveFileInternal(
            file,
            isPredeclared,
            StarlarkEval.Universe.ContainsKey,
            lim.EffectiveResolveDepth,
            lim.MaxBindings,
            cancellationToken,
            deadlineTimestamp);

        var modInfo = (ModuleInfo)file.Module!;
        var topFnInfo = new FunctionInfo
        {
            Name = "<toplevel>",
            Pos = file.Stmts.Count > 0 ? file.Stmts[0].Start : Position.Make(filename, 1, 1),
            Body = file.Stmts,
        };
        topFnInfo.Locals.AddRange(modInfo.Locals);

        return new CompiledFile(file, modInfo, topFnInfo, opts.Recursion);
    }

    public StringDict ExecCompiledFile(
        CompiledFile compiled,
        StarlarkThread thread,
        IReadOnlyDictionary<string, IStarlarkValue> predeclared)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(predeclared);

        var globals = ExecModuleSlotsCore(compiled, thread, new StarlarkModule(compiled.ModuleInfo, predeclared));
        var infoGlobals = compiled.ModuleInfo.Globals;
        var result = new StringDict(infoGlobals.Count);
        for (var i = 0; i < infoGlobals.Count; i++)
        {
            if (globals[i] is { } v)
                result[infoGlobals[i].First!.Name] = v;
        }
        return result;
    }

    internal IStarlarkValue?[] ExecCompiledFileSlots(
        CompiledFile compiled,
        StarlarkThread thread,
        IStarlarkValue?[] predeclaredSlots,
        IReadOnlyDictionary<string, IStarlarkValue> basePredeclared) =>
        ExecModuleSlotsCore(compiled, thread, new StarlarkModule(compiled.ModuleInfo, predeclaredSlots, basePredeclared));

    private static IStarlarkValue?[] ExecModuleSlotsCore(
        CompiledFile compiled,
        StarlarkThread thread,
        StarlarkModule module)
    {
        var succeeded = false;
        try
        {
            _ = RunEntryPoint(thread, compiled.EntryPoint, compiled.TopLevelFunction, module, compiled.AllowRecursion);
            succeeded = true;
        }
        finally
        {
            FreezeModuleGlobals(module.Globals, succeeded);
        }

        return module.Globals;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FreezeModuleGlobals(IStarlarkValue?[] globals, bool succeeded)
    {
        if (succeeded)
        {
            for (var i = 0; i < globals.Length; i++)
                globals[i]?.Freeze();
            return;
        }

        for (var i = 0; i < globals.Length; i++)
        {
            if (globals[i] is { } v)
                FreezeQuietly(v);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FreezeQuietly(IStarlarkValue value)
    {
        try
        {
            value.Freeze();
        }
        catch
        {
            // Do not mask primary execution or cancellation exceptions.
        }
    }

    private static IStarlarkValue RunEntryPoint(
        StarlarkThread thread,
        EntryPointCallable entryPoint,
        FunctionInfo fnInfo,
        StarlarkModule module,
        bool allowRecursion)
    {
        try
        {
            return RunEntryPointWithFrame(thread, entryPoint, fnInfo, module, allowRecursion);
        }
        catch (StarlarkEvalException ex)
        {
            throw thread.WrapRuntimeException(ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IStarlarkValue RunEntryPointWithFrame(
        StarlarkThread thread,
        EntryPointCallable entryPoint,
        FunctionInfo fnInfo,
        StarlarkModule module,
        bool allowRecursion)
    {
        var completed = false;
        IStarlarkValue checkedResult;
        thread.PushFrame(entryPoint);
        try
        {
            if (thread.CallStackDepth > thread.MaxCallStackDepth ||
                !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);
            }

            var frameIndex = thread.TopFrameIndex;
            IStarlarkValue?[] locals;
            var localCount = fnInfo.Locals.Count;
            if (localCount == 0)
            {
                locals = [];
            }
            else
            {
                thread.ChargeAlloc(AllocCost.SaturatingMul(localCount, AllocCost.RefSlotBytes), "call frame");
                locals = new IStarlarkValue?[localCount];
            }

            thread.Step();

            for (var i = 0; i < localCount; i++)
            {
                if (fnInfo.Locals[i].Scope == Scope.Cell)
                {
                    thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "closure cell");
                    locals[i] = new StarlarkCell(locals[i]);
                }
            }

            var ctx = new TreeWalkerContext(thread, frameIndex, module, locals, [], allowRecursion);
            var sig = ctx.ExecStmts(fnInfo.Body);
            var result = sig.Kind == SignalKind.Return ? sig.Value! : StarlarkNone.Instance;
            checkedResult = result is StarlarkInt ri ? StarlarkEval.CheckIntBits(thread, ri) : result;
            completed = true;
        }
        finally
        {
            thread.PopFrame(completed);
        }
        return checkedResult;
    }

    public CompiledExpr CompileExpr(
        FileOptions opts,
        string filename,
        object? src,
        Func<string, bool> isPredeclared,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default,
        StarlarkDeadline? deadline = null)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentNullException.ThrowIfNull(isPredeclared);

        var lim = compilationLimits ?? StarlarkCompilationLimits.DefaultMode;
        long? deadlineTimestamp = deadline?.Timestamp;
        var expr = opts.ParseExprInternal(
            filename,
            src,
            ParseMode.None,
            lim.MaxSourceBytes,
            lim.MaxTokens,
            lim.MaxAstNodes,
            lim.MaxLiteralBytes,
            lim.EffectiveIntLiteralDigits(opts.MaxIntLiteralDigits),
            cancellationToken,
            deadlineTimestamp,
            lim.EffectiveParseDepth);
        var locals = Resolver.ResolveExprInternal(
            opts,
            expr,
            isPredeclared,
            StarlarkEval.Universe.ContainsKey,
            out var predeclaredNames,
            lim.EffectiveResolveDepth,
            lim.MaxBindings,
            cancellationToken,
            deadlineTimestamp);

        var modInfo = new ModuleInfo();
        modInfo.Locals.AddRange(locals);
        modInfo.Predeclared.AddRange(predeclaredNames);

        var exprFnInfo = new FunctionInfo
        {
            Name = "<expr>",
            Pos = expr.Start,
            Body = [new ReturnStmt { Return = expr.Start, Result = expr }],
        };
        exprFnInfo.Locals.AddRange(locals);

        return new CompiledExpr(filename, expr, modInfo, exprFnInfo, opts.Recursion);
    }

    public IStarlarkValue EvalCompiledExpr(
        CompiledExpr compiled,
        StarlarkThread thread,
        IReadOnlyDictionary<string, IStarlarkValue> env)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(env);

        var module = compiled.StatelessModule ?? new StarlarkModule(compiled.ModuleInfo, env);
        return RunEntryPoint(thread, compiled.EntryPoint, compiled.ExprFunction, module, compiled.AllowRecursion);
    }

    internal IStarlarkValue EvalCompiledExprWithSlots(
        CompiledExpr compiled,
        StarlarkThread thread,
        IStarlarkValue?[] predeclaredSlots,
        IReadOnlyDictionary<string, IStarlarkValue> basePredeclared)
    {
        var module = predeclaredSlots.Length == 0 && compiled.StatelessModule is { } stateless
            ? stateless
            : new StarlarkModule(compiled.ModuleInfo, predeclaredSlots, basePredeclared);
        return RunEntryPoint(thread, compiled.EntryPoint, compiled.ExprFunction, module, compiled.AllowRecursion);
    }

    public StringDict ExecFile(
        FileOptions opts,
        StarlarkThread thread,
        string filename,
        object? src,
        StringDict predeclared,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(predeclared);
        var compiled = CompileFile(
            opts,
            filename,
            src,
            predeclared.ContainsKey,
            compilationLimits,
            cancellationToken,
            thread.Deadline);
        return ExecCompiledFile(compiled, thread, predeclared);
    }

    public IStarlarkValue Eval(
        FileOptions opts,
        StarlarkThread thread,
        string filename,
        object? src,
        StringDict env,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(env);
        var compiled = CompileExpr(
            opts,
            filename,
            src,
            env.ContainsKey,
            compilationLimits,
            cancellationToken,
            thread.Deadline);
        return EvalCompiledExpr(compiled, thread, env);
    }

    public void ExecReplChunk(
        FileNode file,
        StarlarkThread thread,
        StringDict globals,
        StarlarkCompilationLimits? compilationLimits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(globals);

        var lim = compilationLimits ?? StarlarkCompilationLimits.DefaultMode;
        var predeclared = new StringDict();
        Resolver.ResolveReplChunkInternal(
            file,
            globals.ContainsKey,
            predeclared.ContainsKey,
            StarlarkEval.Universe.ContainsKey,
            lim.EffectiveResolveDepth ?? Resolver.EffectiveDefaultMaxDepth,
            lim.MaxBindings,
            cancellationToken,
            thread.Deadline?.Timestamp);

        var modInfo = (ModuleInfo)file.Module!;
        var module = new StarlarkModule(modInfo, predeclared, globals);

        var topFnInfo = new FunctionInfo
        {
            Name = "<toplevel>",
            Pos = file.Stmts.Count > 0 ? file.Stmts[0].Start : Position.Make(file.Path, 1, 1),
            Body = file.Stmts,
        };
        topFnInfo.Locals.AddRange(modInfo.Locals);
        var entry = new EntryPointCallable(topFnInfo.Name, topFnInfo.Pos);

        _ = RunEntryPoint(thread, entry, topFnInfo, module, file.Options.Recursion);
    }
}

internal readonly struct TreeWalkerContext
{
    private const int InlineBinarySpineCapacity = 16;
    private const int InlineCallArgCapacity = 8;

    [InlineArray(InlineBinarySpineCapacity)]
    private struct InlineBinarySpine
    {
        private BinaryExpr _element0;
    }

    [InlineArray(InlineCallArgCapacity)]
    private struct InlineCallArgs
    {
        private IStarlarkValue _element0;
    }

    [InlineArray(InlineCallArgCapacity)]
    private struct InlineCallKwargs
    {
        private (string Key, IStarlarkValue Value) _element0;
    }

    private readonly StarlarkThread _thread;
    private readonly int _frameIndex;
    private readonly StarlarkModule _module;
    private readonly IStarlarkValue?[] _locals;
    private readonly StarlarkCell[] _freeVars;
    private readonly bool _allowRecursion;

    public TreeWalkerContext(
        StarlarkThread thread,
        int frameIndex,
        StarlarkModule module,
        IStarlarkValue?[] locals,
        StarlarkCell[] freeVars,
        bool allowRecursion)
    {
        _thread = thread;
        _frameIndex = frameIndex;
        _module = module;
        _locals = locals;
        _freeVars = freeVars;
        _allowRecursion = allowRecursion;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckIteratedInt(IStarlarkValue item, bool syntheticInts, string context)
    {
        if (item is StarlarkInt itemInt)
        {
            if (_thread.MaxIntBits > 0)
                StarlarkEval.CheckIntBits(_thread, itemInt);
            if (syntheticInts && !itemInt.IsSmallCached)
                _thread.ChargeAlloc(AllocCost.IntObjectBytes, context);
        }
    }

    public ExecSignal ExecStmts(List<Stmt>? stmts)
    {
        if (stmts is null)
            return ExecSignal.Normal;

        for (var i = 0; i < stmts.Count; i++)
        {
            var sig = ExecStmt(stmts[i]);
            if (sig.Kind != SignalKind.Normal)
                return sig;
        }
        return ExecSignal.Normal;
    }

    private ExecSignal ExecStmt(Stmt stmt)
    {
        _thread.EnterEval();
        try
        {
            _thread.SetFramePos(_frameIndex, stmt.Start);
            _thread.Step();

            switch (stmt)
            {
                case ExprStmt exprStmt:
                    _ = EvalExpr(exprStmt.X);
                    return ExecSignal.Normal;

                case BranchStmt branch:
                    return branch.Token switch
                    {
                        Token.BREAK => ExecSignal.Break,
                        Token.CONTINUE => ExecSignal.Continue,
                        _ => ExecSignal.Normal,
                    };

                case ReturnStmt ret:
                    {
                        var val = ret.Result is not null ? EvalExpr(ret.Result) : StarlarkNone.Instance;
                        return ExecSignal.Return(val);
                    }

                case IfStmt ifStmt:
                    {
                        var cond = EvalExpr(ifStmt.Cond);
                        return cond.Truth
                            ? ExecStmts(ifStmt.True)
                            : ExecStmts(ifStmt.False);
                    }

                case AssignStmt assign:
                    ExecAssignStmt(assign);
                    return ExecSignal.Normal;

                case DefStmt def:
                    {
                        var fn = CreateFunction((FunctionInfo)def.Function!);
                        AssignIdent(def.Name, fn);
                        return ExecSignal.Normal;
                    }

                case ForStmt forStmt:
                    {
                        var collection = EvalExpr(forStmt.X);
                        var iter = StarlarkValueOps.Iterate(collection)
                            ?? throw new StarlarkEvalException($"{collection.TypeName} value is not iterable");

                        var syntheticInts = collection is ISyntheticIntIterable;
                        using (iter)
                        {
                            while (iter.Next(out var item))
                            {
                                _thread.Step();
                                CheckIteratedInt(item, syntheticInts, "for loop");
                                AssignTarget(forStmt.Vars, item);
                                var sig = ExecStmts(forStmt.Body);
                                if (sig.Kind == SignalKind.Break)
                                    break;
                                if (sig.Kind == SignalKind.Return)
                                    return sig;
                            }
                        }
                        return ExecSignal.Normal;
                    }

                case WhileStmt whileStmt:
                    {
                        while (true)
                        {
                            _thread.Step();
                            if (!EvalExpr(whileStmt.Cond).Truth)
                                break;

                            var sig = ExecStmts(whileStmt.Body);
                            if (sig.Kind == SignalKind.Break)
                                break;
                            if (sig.Kind == SignalKind.Return)
                                return sig;
                        }
                        return ExecSignal.Normal;
                    }

                case LoadStmt load:
                    ExecLoadStmt(load);
                    return ExecSignal.Normal;

                default:
                    throw new InvalidOperationException($"Unexpected statement: {stmt.GetType()}");
            }
        }
        finally
        {
            _thread.LeaveEval();
        }
    }

    private void ExecLoadStmt(LoadStmt load)
    {
        if (_thread.Load is null)
            throw new StarlarkEvalException("load not implemented by this application");

        var moduleName = load.ModuleName();
        StringDict loaded;
        try
        {
            loaded = _thread.Load(_thread, moduleName);
        }
        catch (StarlarkEvalException ex)
        {
            if (_thread.CancelReason is not null)
                throw;
            throw new StarlarkEvalException($"cannot load {moduleName}: {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            throw new StarlarkEvalException($"cannot load {moduleName}: {ex.Message}", StarlarkErrorKind.HostError, ex);
        }

        for (var i = 0; i < load.From.Count; i++)
        {
            var fromName = load.From[i].Name;
            if (!loaded.TryGetValue(fromName, out var val))
            {
                var hint = Spell.Nearest(fromName, loaded.SortedKeys());
                var suffix = hint.Length > 0 ? $" (did you mean {hint}?)" : "";
                throw new StarlarkEvalException($"load: name {fromName} not found in module {moduleName}{suffix}");
            }

            AssignIdent(load.To[i], val);
        }

        _thread.Step();
    }

    private void ExecAssignStmt(AssignStmt assign)
    {
        if (assign.Op == Token.EQ)
        {
            var rhs = EvalExpr(assign.RHS);
            AssignTarget(assign.LHS, rhs);
            return;
        }

        var baseOp = assign.Op switch
        {
            Token.PLUS_EQ => Token.PLUS,
            Token.MINUS_EQ => Token.MINUS,
            Token.STAR_EQ => Token.STAR,
            Token.SLASH_EQ => Token.SLASH,
            Token.SLASHSLASH_EQ => Token.SLASHSLASH,
            Token.PERCENT_EQ => Token.PERCENT,
            Token.AMP_EQ => Token.AMP,
            Token.PIPE_EQ => Token.PIPE,
            Token.CIRCUMFLEX_EQ => Token.CIRCUMFLEX,
            Token.LTLT_EQ => Token.LTLT,
            Token.GTGT_EQ => Token.GTGT,
            _ => throw new InvalidOperationException($"Unexpected augmented operator: {assign.Op}"),
        };

        var lhs = assign.LHS;
        while (lhs is ParenExpr p)
            lhs = p.X;

        switch (lhs)
        {
            case Ident id:
                {
                    var oldVal = ReadIdent(id);
                    var rhs = EvalExpr(assign.RHS);
                    var newVal = EvalInplaceOrBinary(assign.Op, baseOp, oldVal, rhs);
                    AssignIdent(id, newVal);
                    break;
                }

            case IndexExpr idx:
                {
                    var target = EvalExpr(idx.X);
                    var key = EvalExpr(idx.Y);
                    var oldVal = StarlarkEval.GetIndex(_thread, target, key);
                    var rhs = EvalExpr(assign.RHS);
                    var newVal = EvalInplaceOrBinary(assign.Op, baseOp, oldVal, rhs);
                    StarlarkEval.SetIndex(_thread, target, key, newVal);
                    break;
                }

            case DotExpr dot:
                {
                    var target = EvalExpr(dot.X);
                    var oldVal = StarlarkEval.GetAttr(_thread, target, dot.Name.Name);
                    var rhs = EvalExpr(assign.RHS);
                    var newVal = EvalInplaceOrBinary(assign.Op, baseOp, oldVal, rhs);
                    StarlarkEval.SetField(target, dot.Name.Name, newVal);
                    break;
                }

            default:
                throw new InvalidOperationException($"Unexpected augmented LHS: {lhs.GetType()}");
        }
    }

    private IStarlarkValue EvalInplaceOrBinary(
        Token augOp,
        Token baseOp,
        IStarlarkValue x,
        IStarlarkValue y)
    {
        if (augOp == Token.PLUS_EQ && x is StarlarkList list && y is IIterable iterable)
        {
            list.CheckMutable("apply += to");
            if (iterable is StarlarkList yList)
            {
                _thread.Step(StarlarkThread.BulkStepCost(yList.Len));
                _thread.ChargeAlloc(AllocCost.SaturatingMul(yList.Len, AllocCost.RefSlotBytes), "list extend");
                list.Extend(yList.Elems);
            }
            else
            {
                var knownLen = StarlarkValueOps.Len(iterable);
                if (knownLen > 0)
                    _thread.CheckAlloc(AllocCost.SaturatingMul(knownLen, AllocCost.RefSlotBytes), "list extend");

                var syntheticInts = iterable is ISyntheticIntIterable;
                using var iter = iterable.Iterate();
                while (iter.Next(out var item))
                {
                    _thread.Step();
                    CheckIteratedInt(item, syntheticInts, "list extend");
                    _thread.ChargeAlloc(AllocCost.RefSlotBytes, "list extend");
                    list.Append(item);
                }
            }
            return list;
        }

        if (augOp == Token.PIPE_EQ && x is StarlarkDict dict && y is StarlarkDict otherDict)
        {
            dict.Ht.CheckMutable("apply |= to");
            if (!ReferenceEquals(dict, otherDict))
            {
                for (var e = otherDict.Ht.Head; e is not null; e = e.Next)
                {
                    _thread.Step();
                    dict.SetKey(e.Key, e.Value, _thread, "dict update");
                }
            }
            return dict;
        }

        return StarlarkEval.Binary(_thread, baseOp, x, y);
    }

    private void AssignTarget(Expr lhs, IStarlarkValue value)
    {
        while (lhs is ParenExpr p)
            lhs = p.X;

        switch (lhs)
        {
            case Ident id:
                AssignIdent(id, value);
                break;

            case IndexExpr idx:
                {
                    var target = EvalExpr(idx.X);
                    var key = EvalExpr(idx.Y);
                    StarlarkEval.SetIndex(_thread, target, key, value);
                    break;
                }

            case DotExpr dot:
                {
                    var target = EvalExpr(dot.X);
                    StarlarkEval.SetField(target, dot.Name.Name, value);
                    break;
                }

            case TupleExpr tuple:
                UnpackSequence(tuple.List, value);
                break;

            case ListExpr list:
                UnpackSequence(list.List, value);
                break;

            default:
                throw new InvalidOperationException($"Unexpected assignment target: {lhs.GetType()}");
        }
    }

    private void UnpackSequence(List<Expr> targets, IStarlarkValue iterable)
    {
        _thread.EnterEval();
        try
        {
            var iter = StarlarkValueOps.Iterate(iterable)
                ?? throw new StarlarkEvalException($"got {iterable.TypeName} in sequence assignment");

            _thread.CheckAlloc(AllocCost.ListBytes(targets.Count), "sequence unpack");
            _thread.ChargeAlloc(AllocCost.ListBaseBytes, "sequence unpack");

            var syntheticInts = iterable is ISyntheticIntIterable;
            var items = new List<IStarlarkValue>(Math.Min(targets.Count, 256));
            var tooMany = false;
            using (iter)
            {
                while (items.Count < targets.Count && iter.Next(out var item))
                {
                    _thread.Step();
                    CheckIteratedInt(item, syntheticInts, "sequence unpack");
                    _thread.ChargeAlloc(AllocCost.RefSlotBytes, "sequence unpack");
                    items.Add(item);
                }

                if (items.Count == targets.Count && iter.Next(out _))
                    tooMany = true;
            }

            if (tooMany)
            {
                var len = StarlarkValueOps.Len(iterable);
                throw len >= 0
                    ? new StarlarkEvalException($"too many values to unpack (got {len}, want {targets.Count})")
                    : new StarlarkEvalException($"too many values to unpack (want {targets.Count})");
            }

            if (items.Count < targets.Count)
                throw new StarlarkEvalException($"too few values to unpack (got {items.Count}, want {targets.Count})");

            for (var i = 0; i < targets.Count; i++)
                AssignTarget(targets[i], items[i]);
        }
        finally
        {
            _thread.LeaveEval();
        }
    }

    private IStarlarkValue EvalExpr(Expr expr)
    {
        _thread.EnterEval();
        try
        {
            _thread.SetFramePos(_frameIndex, expr.Start);
            _thread.Step();

            switch (expr)
            {
                case Ident id:
                    return ReadIdent(id);

                case Literal lit:
                    return EvalLiteral(lit);

                case ParenExpr paren:
                    return EvalExpr(paren.X);

                case ListExpr listExpr:
                    {
                        _thread.ChargeAlloc(AllocCost.ListBytes(listExpr.List.Count), "list literal");
                        if (listExpr.List.Count == 0)
                            return new StarlarkList();

                        var elems = new List<IStarlarkValue>(listExpr.List.Count);
                        for (var i = 0; i < listExpr.List.Count; i++)
                            elems.Add(EvalExpr(listExpr.List[i]));
                        return StarlarkList.FromOwned(elems);
                    }

                case TupleExpr tupleExpr:
                    {
                        if (tupleExpr.List.Count == 0)
                            return StarlarkTuple.Empty;

                        _thread.ChargeAlloc(AllocCost.TupleBytes(tupleExpr.List.Count), "tuple literal");
                        var elems = new IStarlarkValue[tupleExpr.List.Count];
                        for (var i = 0; i < tupleExpr.List.Count; i++)
                            elems[i] = EvalExpr(tupleExpr.List[i]);
                        return StarlarkTuple.FromOwned(elems);
                    }

                case DictExpr dictExpr:
                    {
                        _thread.ChargeAlloc(AllocCost.HashTableBaseBytes, "dict literal");
                        if (dictExpr.List.Count > 0)
                            _thread.CheckAlloc(AllocCost.SaturatingMul(dictExpr.List.Count, AllocCost.HashEntryBytes), "dict literal");

                        var dict = new StarlarkDict(dictExpr.List.Count);
                        for (var i = 0; i < dictExpr.List.Count; i++)
                        {
                            var entry = (DictEntry)dictExpr.List[i];
                            var k = EvalExpr(entry.Key);
                            var v = EvalExpr(entry.Value);
                            if (!dict.SetKey(k, v, _thread, "dict literal"))
                                throw new StarlarkEvalException($"duplicate key: {StarlarkValueOps.ToString(k, _thread)}");
                        }
                        return dict;
                    }

                case UnaryExpr unary:
                    {
                        var x = EvalExpr(unary.X!);
                        return StarlarkEval.Unary(_thread, unary.Op, x);
                    }

                case BinaryExpr binary:
                    return binary.X is BinaryExpr
                        ? EvalBinaryChain(binary)
                        : EvalSingleBinary(binary);

                case CondExpr cond:
                    return EvalExpr(cond.Cond).Truth
                        ? EvalExpr(cond.True)
                        : EvalExpr(cond.False);

                case DotExpr dot:
                    {
                        var target = EvalExpr(dot.X);
                        return StarlarkEval.GetAttr(_thread, target, dot.Name.Name);
                    }

                case IndexExpr idx:
                    {
                        var target = EvalExpr(idx.X);
                        var key = EvalExpr(idx.Y);
                        return StarlarkEval.GetIndex(_thread, target, key);
                    }

                case SliceExpr slice:
                    {
                        var target = EvalExpr(slice.X);
                        var lo = slice.Lo is not null ? EvalExpr(slice.Lo) : StarlarkNone.Instance;
                        var hi = slice.Hi is not null ? EvalExpr(slice.Hi) : StarlarkNone.Instance;
                        var step = slice.Step is not null ? EvalExpr(slice.Step) : StarlarkNone.Instance;
                        return StarlarkEval.Slice(_thread, target, lo, hi, step);
                    }

                case CallExpr call:
                    return EvalCallExpr(call);

                case LambdaExpr lambda:
                    return CreateFunction((FunctionInfo)lambda.Function!);

                case Comprehension comp:
                    return EvalComprehension(comp);

                default:
                    throw new InvalidOperationException($"Unexpected expression: {expr.GetType()}");
            }
        }
        finally
        {
            _thread.LeaveEval();
        }
    }

    private IStarlarkValue EvalSingleBinary(BinaryExpr binary)
    {
        if (binary.Op == Token.AND)
        {
            var x = EvalExpr(binary.X);
            return !x.Truth ? x : EvalExpr(binary.Y);
        }
        if (binary.Op == Token.OR)
        {
            var x = EvalExpr(binary.X);
            return x.Truth ? x : EvalExpr(binary.Y);
        }

        var left = EvalExpr(binary.X);
        var right = EvalExpr(binary.Y);

        if (binary.Op is Token.EQL or Token.NEQ or Token.LT or Token.LE or Token.GT or Token.GE)
            return StarlarkBool.Of(StarlarkValueOps.Compare(binary.Op, left, right, _thread));

        return StarlarkEval.Binary(_thread, binary.Op, left, right);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IStarlarkValue EvalBinaryChain(BinaryExpr root)
    {
        InlineBinarySpine inlineBuf = default;
        scoped Span<BinaryExpr> inlineSpan = inlineBuf;
        List<BinaryExpr>? overflow = null;

        inlineSpan[0] = root;
        var count = 1;
        var cur = root.X;

        while (cur is BinaryExpr bin)
        {
            _thread.Step();
            if (overflow is not null)
            {
                _thread.ChargeAlloc(AllocCost.RefSlotBytes, "binary expression chain");
                overflow.Add(bin);
            }
            else if (count < InlineBinarySpineCapacity)
            {
                inlineSpan[count] = bin;
            }
            else
            {
                _thread.ChargeAlloc(
                    AllocCost.ListBytes(InlineBinarySpineCapacity + 1),
                    "binary expression chain");
                overflow = new List<BinaryExpr>(InlineBinarySpineCapacity * 2);
                for (var k = 0; k < InlineBinarySpineCapacity; k++)
                    overflow.Add(inlineSpan[k]);
                overflow.Add(bin);
            }

            count++;
            cur = bin.X;
        }

        var acc = EvalExpr(cur);

        for (var i = count - 1; i >= 0; i--)
        {
            var opNode = overflow is not null ? overflow[i] : inlineSpan[i];
            if (opNode.Op == Token.AND)
            {
                if (acc.Truth)
                    acc = EvalExpr(opNode.Y);
                continue;
            }

            if (opNode.Op == Token.OR)
            {
                if (!acc.Truth)
                    acc = EvalExpr(opNode.Y);
                continue;
            }

            var right = EvalExpr(opNode.Y);
            if (opNode.Op is Token.EQL or Token.NEQ or Token.LT or Token.LE or Token.GT or Token.GE)
                acc = StarlarkBool.Of(StarlarkValueOps.Compare(opNode.Op, acc, right, _thread));
            else
                acc = StarlarkEval.Binary(_thread, opNode.Op, acc, right);
        }

        return acc;
    }

    private IStarlarkValue EvalLiteral(Literal lit)
    {
        var cached = Volatile.Read(ref lit.CachedValue) ?? InitLiteralCache(lit);

        if (_thread.MaxIntBits > 0 && lit.Token == Token.INT)
        {
            var bigBits = Volatile.Read(ref lit.CachedBigIntBitLength);
            if (bigBits > _thread.MaxIntBits)
            {
                throw new StarlarkEvalException(
                    $"integer exceeds maximum bit length ({_thread.MaxIntBits})",
                    StarlarkErrorKind.IntegerLimitExceeded);
            }
        }

        return cached;
    }

    private static IStarlarkValue InitLiteralCache(Literal lit)
    {
        IStarlarkValue val;
        switch (lit.Token)
        {
            case Token.INT:
                if (lit.Value is BigInteger bi)
                {
                    Volatile.Write(ref lit.CachedBigIntBitLength, BigInteger.Abs(bi).GetBitLength());
                    val = StarlarkInt.Of(bi);
                }
                else
                {
                    var i64 = (long)lit.Value!;
                    if (i64 != 0)
                    {
                        var mag = i64 < 0 ? unchecked((ulong)-(i64 + 1) + 1UL) : (ulong)i64;
                        Volatile.Write(ref lit.CachedBigIntBitLength, 64 - BitOperations.LeadingZeroCount(mag));
                    }
                    val = StarlarkInt.Of(i64);
                }
                break;

            case Token.FLOAT:
                val = StarlarkFloat.Of((double)lit.Value!);
                break;

            case Token.STRING:
                val = StarlarkString.Of((string)lit.Value!);
                break;

            case Token.BYTES:
                val = StarlarkBytes.Of((byte[])lit.Value!);
                break;

            default:
                throw new InvalidOperationException($"Unexpected literal token: {lit.Token}");
        }

        val.Freeze();
        return Interlocked.CompareExchange(ref lit.CachedValue, val, null) ?? val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IStarlarkValue ReadIdent(Ident id)
    {
        var bind = (Binding)id.Binding!;
        switch (bind.Scope)
        {
            case Scope.Local:
                return _locals[bind.Index]
                    ?? throw new StarlarkEvalException($"local variable {id.Name} referenced before assignment");

            case Scope.Cell:
                return ((StarlarkCell)_locals[bind.Index]!).Value
                    ?? throw new StarlarkEvalException($"local variable {id.Name} referenced before assignment");

            case Scope.Free:
                return _freeVars[bind.Index].Value
                    ?? throw new StarlarkEvalException($"local variable {id.Name} referenced before assignment");

            case Scope.Global:
                if (_module.ReplGlobals is { } replRead)
                {
                    return replRead.TryGetValue(id.Name, out var rv)
                        ? rv
                        : throw new StarlarkEvalException($"global variable {id.Name} referenced before assignment");
                }
                return _module.Globals[bind.Index]
                    ?? throw new StarlarkEvalException($"global variable {id.Name} referenced before assignment");

            case Scope.Predeclared:
                return _module.PredeclaredSlots[bind.Index]
                    ?? throw new StarlarkEvalException($"predeclared variable '{id.Name}' was not provided");

            case Scope.Universal:
                var uniValues = StarlarkLibrary.UniverseValues;
                return (uint)bind.Index < (uint)uniValues.Length
                    ? uniValues[bind.Index]
                    : StarlarkEval.Universe[id.Name];

            default:
                throw new StarlarkEvalException($"undefined: {id.Name}");
        }
    }

    private void AssignIdent(Ident id, IStarlarkValue value)
    {
        var bind = (Binding)id.Binding!;
        switch (bind.Scope)
        {
            case Scope.Local:
                _locals[bind.Index] = value;
                break;

            case Scope.Cell:
                ((StarlarkCell)_locals[bind.Index]!).Value = value;
                break;

            case Scope.Free:
                _freeVars[bind.Index].Value = value;
                break;

            case Scope.Global:
                if (_module.ReplGlobals is { } replWrite)
                    replWrite[id.Name] = value;
                else
                    _module.Globals[bind.Index] = value;
                break;

            default:
                throw new InvalidOperationException($"Cannot assign to scope {bind.Scope}");
        }
    }

    private IStarlarkValue EvalCallExpr(CallExpr call)
    {
        var argCount = call.Args.Count;
        var hasSplat = false;
        var kwCount = 0;

        for (var i = 0; i < argCount; i++)
        {
            var arg = call.Args[i];
            if (arg is UnaryExpr { Op: Token.STAR or Token.STARSTAR })
            {
                hasSplat = true;
                break;
            }
            if (arg is BinaryExpr { Op: Token.EQ })
                kwCount++;
        }

        var fitsInline = !hasSplat &&
                         argCount - kwCount <= InlineCallArgCapacity &&
                         kwCount <= InlineCallArgCapacity;

        IStarlarkValue? callee = null;
        IStarlarkValue? fusedReceiver = null;
        StarlarkBuiltinSpanFunc? fusedSpanFn = null;
        LightweightBuiltinCallable? fusedFrame = null;

        if (call.Fn is DotExpr dotFn)
        {
            _thread.EnterEval();
            IStarlarkValue target;
            try
            {
                _thread.SetFramePos(_frameIndex, dotFn.Start);
                _thread.Step();
                target = EvalExpr(dotFn.X);
            }
            finally
            {
                _thread.LeaveEval();
            }

            if (fitsInline &&
                StarlarkLibrary.TryResolveReceiverSpanMethod(target, dotFn.Name.Name, out fusedSpanFn, out fusedFrame))
            {
                fusedReceiver = target;
            }
            else
            {
                callee = StarlarkEval.GetAttr(_thread, target, dotFn.Name.Name);
            }
        }
        else
        {
            callee = EvalExpr(call.Fn);
        }

        if (argCount == 0)
        {
            _thread.SetFramePos(_frameIndex, call.Lparen);
            IStarlarkValue res0;
            if (fusedSpanFn is not null)
            {
                res0 = StarlarkEval.CallFusedMethodSpan(
                    _thread,
                    fusedFrame!,
                    fusedSpanFn,
                    fusedReceiver!,
                    ReadOnlySpan<IStarlarkValue>.Empty,
                    ReadOnlySpan<(string, IStarlarkValue)>.Empty);
            }
            else
            {
                res0 = callee switch
                {
                    StarlarkFunction sf0 => StarlarkEval.CallFunctionSpan(
                        _thread, sf0, ReadOnlySpan<IStarlarkValue>.Empty, ReadOnlySpan<(string, IStarlarkValue)>.Empty),
                    StarlarkBuiltin sb0 => StarlarkEval.CallBuiltinSpan(
                        _thread, sb0, ReadOnlySpan<IStarlarkValue>.Empty, ReadOnlySpan<(string, IStarlarkValue)>.Empty),
                    _ => StarlarkEval.Call(_thread, callee!, StarlarkTuple.Empty, []),
                };
            }
            _thread.Step();
            return res0;
        }

        if (fitsInline &&
            (fusedSpanFn is not null ||
             callee is StarlarkFunction ||
             callee is StarlarkBuiltin { HasSpanFastPath: true }))
        {
            InlineCallArgs inlinePos = default;
            InlineCallKwargs inlineKw = default;
            scoped Span<IStarlarkValue> posSpan = inlinePos;
            scoped Span<(string Key, IStarlarkValue Value)> kwSpan = inlineKw;
            var pIdx = 0;
            var kIdx = 0;

            for (var i = 0; i < argCount; i++)
            {
                var arg = call.Args[i];
                if (arg is BinaryExpr { Op: Token.EQ } kwArg)
                    kwSpan[kIdx++] = (((Ident)kwArg.X).Name, EvalExpr(kwArg.Y));
                else
                    posSpan[pIdx++] = EvalExpr(arg);
            }

            _thread.SetFramePos(_frameIndex, call.Lparen);
            IStarlarkValue resFast;
            if (fusedSpanFn is not null)
            {
                resFast = StarlarkEval.CallFusedMethodSpan(
                    _thread, fusedFrame!, fusedSpanFn, fusedReceiver!, posSpan[..pIdx], kwSpan[..kIdx]);
            }
            else if (callee is StarlarkFunction sf)
            {
                resFast = StarlarkEval.CallFunctionSpan(_thread, sf, posSpan[..pIdx], kwSpan[..kIdx]);
            }
            else
            {
                resFast = StarlarkEval.CallBuiltinSpan(_thread, (StarlarkBuiltin)callee!, posSpan[..pIdx], kwSpan[..kIdx]);
            }
            _thread.Step();
            return resFast;
        }

        StarlarkTuple posTuple;
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs;

        if (!hasSplat)
        {
            if (kwCount == 0)
            {
                _thread.ChargeAlloc(AllocCost.TupleBytes(argCount), "call arguments");
                var posArr = new IStarlarkValue[argCount];
                for (var i = 0; i < argCount; i++)
                    posArr[i] = EvalExpr(call.Args[i]);
                posTuple = StarlarkTuple.FromOwned(posArr);
                kwargs = [];
            }
            else
            {
                var posCount = argCount - kwCount;
                var argAllocBytes = AllocCost.SaturatingAdd(
                    posCount > 0 ? AllocCost.TupleBytes(posCount) : 0,
                    AllocCost.SaturatingAdd(
                        AllocCost.ObjectHeaderBytes,
                        AllocCost.SaturatingMul(kwCount, AllocCost.StructFieldBytes)));
                _thread.ChargeAlloc(argAllocBytes, "call arguments");

                IStarlarkValue[] posArr = posCount == 0 ? [] : new IStarlarkValue[posCount];
                var kwArr = new (string Key, IStarlarkValue Value)[kwCount];
                var pIdx = 0;
                var kIdx = 0;

                for (var i = 0; i < argCount; i++)
                {
                    var arg = call.Args[i];
                    if (arg is BinaryExpr { Op: Token.EQ } kwArg)
                        kwArr[kIdx++] = (((Ident)kwArg.X).Name, EvalExpr(kwArg.Y));
                    else
                        posArr[pIdx++] = EvalExpr(arg);
                }

                posTuple = posCount == 0 ? StarlarkTuple.Empty : StarlarkTuple.FromOwned(posArr);
                kwargs = kwArr;
            }
        }
        else
        {
            List<IStarlarkValue>? positional = null;
            List<(string Key, IStarlarkValue Value)>? kwList = null;

            for (var i = 0; i < argCount; i++)
            {
                var arg = call.Args[i];
                if (arg is UnaryExpr { Op: Token.STAR } starArg)
                {
                    var seq = EvalExpr(starArg.X!);
                    var iter = StarlarkValueOps.Iterate(seq)
                        ?? throw new StarlarkEvalException($"argument after * must be iterable, not {seq.TypeName}");
                    var syntheticInts = seq is ISyntheticIntIterable;
                    if (positional is null)
                    {
                        _thread.ChargeAlloc(AllocCost.ListBaseBytes, "call arguments");
                        positional = new List<IStarlarkValue>(argCount);
                    }
                    using (iter)
                    {
                        while (iter.Next(out var item))
                        {
                            _thread.Step();
                            CheckIteratedInt(item, syntheticInts, "call arguments");
                            _thread.ChargeAlloc(AllocCost.RefSlotBytes, "call arguments");
                            positional.Add(item);
                        }
                    }
                }
                else if (arg is UnaryExpr { Op: Token.STARSTAR } kwStarArg)
                {
                    var mappingVal = EvalExpr(kwStarArg.X!);
                    if (mappingVal is StarlarkDict starDict)
                    {
                        if (kwList is null)
                        {
                            _thread.ChargeAlloc(AllocCost.ListBaseBytes, "call keyword arguments");
                            kwList = new List<(string Key, IStarlarkValue Value)>(Math.Min(starDict.Len, 256));
                        }
                        for (var e = starDict.Ht.Head; e is not null; e = e.Next)
                        {
                            _thread.Step();
                            if (e.Key is not StarlarkString keyStr)
                                throw new StarlarkEvalException($"keywords must be strings, not {e.Key.TypeName}");
                            _thread.ChargeAlloc(AllocCost.StructFieldBytes, "call keyword arguments");
                            kwList.Add((keyStr.Value, e.Value));
                        }
                    }
                    else if (mappingVal is IIterableMapping mapping)
                    {
                        var knownLen = StarlarkValueOps.Len(mapping);
                        if (knownLen > 0)
                        {
                            _thread.CheckAlloc(
                                AllocCost.SaturatingAdd(
                                    AllocCost.ListBaseBytes,
                                    AllocCost.SaturatingMul(
                                        knownLen,
                                        AllocCost.RefSlotBytes + AllocCost.TupleBytes(2) + AllocCost.StructFieldBytes)),
                                "call keyword arguments");
                        }

                        if (kwList is null)
                        {
                            _thread.ChargeAlloc(AllocCost.ListBaseBytes, "call keyword arguments");
                            kwList = [];
                        }
                        foreach (var pair in mapping.Items())
                        {
                            _thread.Step();
                            var keyObj = pair.Index(0);
                            if (keyObj is not StarlarkString keyStr)
                                throw new StarlarkEvalException($"keywords must be strings, not {keyObj.TypeName}");
                            _thread.ChargeAlloc(AllocCost.StructFieldBytes, "call keyword arguments");
                            kwList.Add((keyStr.Value, pair.Index(1)));
                        }
                    }
                    else
                    {
                        throw new StarlarkEvalException($"argument after ** must be a mapping, not {mappingVal.TypeName}");
                    }
                }
                else if (arg is BinaryExpr { Op: Token.EQ } kwArg)
                {
                    var key = ((Ident)kwArg.X).Name;
                    var val = EvalExpr(kwArg.Y);
                    if (kwList is null)
                    {
                        _thread.ChargeAlloc(AllocCost.ListBaseBytes, "call keyword arguments");
                        kwList = [];
                    }
                    _thread.ChargeAlloc(AllocCost.StructFieldBytes, "call keyword arguments");
                    kwList.Add((key, val));
                }
                else
                {
                    if (positional is null)
                    {
                        _thread.ChargeAlloc(AllocCost.ListBaseBytes, "call arguments");
                        positional = new List<IStarlarkValue>(argCount);
                    }
                    _thread.ChargeAlloc(AllocCost.RefSlotBytes, "call arguments");
                    positional.Add(EvalExpr(arg));
                }
            }

            if (positional is { Count: > 0 })
            {
                _thread.ChargeAlloc(AllocCost.TupleBytes(positional.Count), "call arguments");
                posTuple = StarlarkTuple.FromOwned([.. positional]);
            }
            else
            {
                posTuple = StarlarkTuple.Empty;
            }
            kwargs = kwList is not null ? kwList : [];
        }

        _thread.SetFramePos(_frameIndex, call.Lparen);
        var res = StarlarkEval.Call(_thread, callee!, posTuple, kwargs);
        _thread.Step();
        return res;
    }

    private IStarlarkValue EvalComprehension(Comprehension comp)
    {
        var firstFor = (ForClause)comp.Clauses[0];
        var firstSeq = EvalExpr(firstFor.X);

        StarlarkList? listResult = null;
        StarlarkDict? dictResult = null;
        if (comp.Curly)
        {
            _thread.ChargeAlloc(AllocCost.HashTableBaseBytes, "dict comprehension");
            dictResult = new StarlarkDict();
        }
        else
        {
            _thread.ChargeAlloc(AllocCost.ListBaseBytes, "list comprehension");
            listResult = new StarlarkList();
        }

        RunComprehensionClauses(comp, 0, firstSeq, listResult, dictResult);
        return comp.Curly ? dictResult! : listResult!;
    }

    private void RunComprehensionClauses(
        Comprehension comp,
        int clauseIdx,
        IStarlarkValue? preEvaluatedSeq,
        StarlarkList? listResult,
        StarlarkDict? dictResult)
    {
        _thread.EnterEval();
        try
        {
            if (clauseIdx == comp.Clauses.Count)
            {
                if (comp.Curly)
                {
                    var entry = (DictEntry)comp.Body;
                    var k = EvalExpr(entry.Key);
                    var v = EvalExpr(entry.Value);
                    dictResult!.SetKey(k, v, _thread, "dict comprehension");
                }
                else
                {
                    var elem = EvalExpr(comp.Body);
                    _thread.ChargeAlloc(AllocCost.RefSlotBytes, "list comprehension");
                    listResult!.Append(elem);
                }
                return;
            }

            switch (comp.Clauses[clauseIdx])
            {
                case ForClause fc:
                    {
                        var seq = preEvaluatedSeq ?? EvalExpr(fc.X);
                        var iter = StarlarkValueOps.Iterate(seq)
                            ?? throw new StarlarkEvalException($"{seq.TypeName} value is not iterable");

                        var syntheticInts = seq is ISyntheticIntIterable;
                        using (iter)
                        {
                            while (iter.Next(out var item))
                            {
                                _thread.Step();
                                CheckIteratedInt(item, syntheticInts, "comprehension");
                                AssignTarget(fc.Vars, item);
                                RunComprehensionClauses(comp, clauseIdx + 1, null, listResult, dictResult);
                            }
                        }
                        break;
                    }

                case IfClause ic:
                    {
                        if (EvalExpr(ic.Cond).Truth)
                            RunComprehensionClauses(comp, clauseIdx + 1, null, listResult, dictResult);
                        break;
                    }
            }
        }
        finally
        {
            _thread.LeaveEval();
        }
    }

    private StarlarkFunction CreateFunction(FunctionInfo fnInfo)
    {
        List<IStarlarkValue>? defaultValues = null;
        var seenOptional = false;
        var afterStar = false;

        for (var i = 0; i < fnInfo.Params.Count; i++)
        {
            switch (fnInfo.Params[i])
            {
                case Ident:
                    if (seenOptional || afterStar)
                    {
                        defaultValues ??= [];
                        defaultValues.Add(StarlarkMandatory.Instance);
                    }
                    break;

                case BinaryExpr bin:
                    defaultValues ??= [];
                    defaultValues.Add(EvalExpr(bin.Y));
                    seenOptional = true;
                    break;

                case UnaryExpr { Op: Token.STAR }:
                    afterStar = true;
                    break;
            }
        }

        var captured = fnInfo.FreeVars.Count == 0
            ? []
            : new StarlarkCell[fnInfo.FreeVars.Count];

        for (var i = 0; i < fnInfo.FreeVars.Count; i++)
        {
            var fv = fnInfo.FreeVars[i];
            captured[i] = fv.Scope == Scope.Cell
                ? (StarlarkCell)_locals[fv.Index]!
                : _freeVars[fv.Index];
        }

        var doc = "";
        if (fnInfo.Body.Count > 0 &&
            fnInfo.Body[0] is ExprStmt { X: Literal { Token: Token.STRING, Value: string docStr } })
        {
            doc = docStr;
        }

        var defaultsTuple = defaultValues is { Count: > 0 }
            ? StarlarkTuple.FromOwned([.. defaultValues])
            : StarlarkTuple.Empty;

        var closureBytes = AllocCost.SaturatingAdd(
            AllocCost.ObjectHeaderBytes,
            AllocCost.SaturatingAdd(
                AllocCost.TupleBytes(defaultsTuple.Len),
                AllocCost.SaturatingMul(captured.Length, AllocCost.RefSlotBytes)));
        _thread.ChargeAlloc(closureBytes, "function");

        return new StarlarkFunction(
            fnInfo,
            _module,
            defaultsTuple,
            captured,
            doc)
        {
            AllowRecursion = _allowRecursion,
        };
    }
}