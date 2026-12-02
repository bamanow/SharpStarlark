using SharpStarlark.Internal;
using SharpStarlark.Resolve;
using SharpStarlark.Syntax;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Diagnostics;

namespace SharpStarlark.Runtime;

/// <summary>
/// Centralized, overflow-safe byte-cost estimates for cumulative per-thread memory budgeting.
/// </summary>
internal static class AllocCost
{
    public const long ObjectHeaderBytes = 24;
    public const long IntObjectBytes = 32;
    public const long RefSlotBytes = 8;
    public const long ListBaseBytes = 32;
    public const long TupleBaseBytes = 24;
    public const long HashTableBaseBytes = 64;
    public const long HashEntryBytes = 64; // Entry object + amortized bucket slot
    public const long StructBaseBytes = 56; // StarlarkStruct(32) + sorted array header(24)
    public const long StructFieldBytes = 16;
    public const long StringBaseBytes = 24;
    public const long BytesBaseBytes = 24;
    public const long BigIntBaseBytes = 88; // StarlarkInt(32) + BigPayload(32) + uint[] header(24)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long SaturatingAdd(long a, long b)
    {
        if (a <= 0) return b;
        if (b <= 0) return a;
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long SaturatingMul(long count, long unitSize)
    {
        if (count <= 0 || unitSize <= 0)
            return 0;
        return count > long.MaxValue / unitSize ? long.MaxValue : count * unitSize;
    }

    public static long StringBytes(long utf8ByteCount) =>
        utf8ByteCount <= 0 ? 0 : SaturatingAdd(StringBaseBytes, utf8ByteCount);

    public static long BytesBytes(long byteCount) =>
        byteCount <= 0 ? 0 : SaturatingAdd(BytesBaseBytes, byteCount);

    public static long ListBytes(long elementCount) =>
        SaturatingAdd(ListBaseBytes, SaturatingMul(elementCount, RefSlotBytes));

    public static long TupleBytes(long elementCount) =>
        elementCount <= 0 ? 0 : SaturatingAdd(TupleBaseBytes, SaturatingMul(elementCount, RefSlotBytes));

    public static long StructBytes(long fieldCount) =>
        SaturatingAdd(StructBaseBytes, SaturatingMul(fieldCount, StructFieldBytes));

    public static long BigIntBytes(long bitLength) =>
        bitLength <= 0 ? IntObjectBytes : SaturatingAdd(BigIntBaseBytes, ((bitLength + 31) >> 5) * 4);
}

/// <summary>
/// Internal extension of <see cref="IHasBinary"/> allowing custom Starlark types to receive
/// the active <see cref="StarlarkThread"/> for step and allocation budgeting.
/// </summary>
internal interface IHasBinaryWithThread : IHasBinary
{
    IStarlarkValue? Binary(StarlarkThread? thread, Token op, IStarlarkValue other, Side side);
}

/// <summary>
/// Represents a single active call frame on a <see cref="StarlarkThread"/>.
/// </summary>
public readonly record struct CallFrame(string Name, Position Pos);

/// <summary>
/// Exception thrown when Starlark evaluation fails, carrying the Starlark call stack.
/// </summary>
public sealed class StarlarkRuntimeException : StarlarkEvalException
{
    public IReadOnlyList<CallFrame> CallStack { get; }

    public StarlarkRuntimeException(string message, IReadOnlyList<CallFrame> callStack, Exception? inner = null)
        : base(message, inner)
    {
        CallStack = callStack;
    }

    public StarlarkRuntimeException(
        string message, IReadOnlyList<CallFrame> callStack, StarlarkErrorKind kind, Exception? inner = null)
        : base(message, kind, inner)
    {
        CallStack = callStack;
    }

    public string Backtrace()
    {
        var sb = new StringBuilder();
        var count = CallStack.Count;
        var suffix = "";
        if (count > 0 && CallStack[^1].Pos.Filename() == "<builtin>")
        {
            suffix = " in " + CallStack[^1].Name;
            count--;
        }

        if (count > 0)
        {
            sb.AppendLine("Traceback (most recent call last):");
            for (var i = 0; i < count; i++)
            {
                var fr = CallStack[i];
                sb.AppendLine($"  {fr.Pos}: in {fr.Name}");
            }
        }

        sb.Append($"Error{suffix}: {Message}");
        return sb.ToString();
    }
}

/// <summary>
/// A mutable string-keyed environment (globals or predeclared bindings).
/// </summary>
public sealed class StringDict : Dictionary<string, IStarlarkValue>
{
    public StringDict() : base(StringComparer.Ordinal) { }
    public StringDict(int capacity) : base(capacity, StringComparer.Ordinal) { }
    public StringDict(IDictionary<string, IStarlarkValue> dict) : base(dict, StringComparer.Ordinal) { }

    public IReadOnlyList<string> SortedKeys()
    {
        var keys = new List<string>(Keys);
        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    public void Freeze()
    {
        foreach (var v in Values)
            v.Freeze();
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append('{');
        var first = true;
        foreach (var k in SortedKeys())
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append(k);
            sb.Append(": ");
            StarlarkValueOps.WriteValue(sb, this[k], path: null);
        }
        sb.Append('}');
        return sb.ToString();
    }
}

/// <summary>
/// Shared immutable per-program thread settings attached to <see cref="StarlarkThread"/>
/// so repeated executions avoid allocating a thread-local dictionary and boxing limit values per row.
/// Explicit <see cref="StarlarkThread.SetLocal"/> calls still take precedence over these defaults.
/// </summary>
internal sealed class StarlarkThreadConfig
{
    public int? JsonMaxDepth { get; init; }
    public int? JsonMaxOutputLength { get; init; }
    public int? TextMaxPadWidth { get; init; }
    public int? NumberMaxWidth { get; init; }
    public int? NumberMaxDecimals { get; init; }
    public int? NumberMaxDigits { get; init; }
    public Hosting.StarlarkDecimalMode DecimalMode { get; init; }
    public Func<DateTimeOffset>? Clock { get; init; }
    public bool DisableClock { get; init; }
    public TimeZoneInfo? DefaultTimeZone { get; init; }
    public Func<string, TimeZoneInfo?>? TimeZoneLoader { get; init; }
}

/// <summary>
/// Execution state of a Starlark thread: call stack, step budget, resource caps, cancellation,
/// monotonic deadline, Print/Load hooks, and thread-local host storage (ported from starlark.Thread in eval.go).
/// </summary>
public sealed partial class StarlarkThread
{
    internal const long DefaultMaxAllocBytes = 1L << 30;
    internal const int DefaultMaxCompareDepth = 10;
    internal const int DefaultMaxTraversalDepth = 128;
    internal static readonly int DefaultMaxEvalDepth = OperatingSystem.IsBrowser() || OperatingSystem.IsWasi() ? 256 : 1024;

    private sealed class CancelState(string reason, StarlarkErrorKind kind)
    {
        public string Reason { get; } = reason;
        public StarlarkErrorKind Kind { get; } = kind;
    }

    internal struct Frame
    {
        public ICallable Callable;
        public Position CurrentPos;

        public readonly Position Position =>
            CurrentPos.IsValid
                ? CurrentPos
                : Callable is ICallableWithPosition cwp
                    ? cwp.Pos
                    : Position.Make("<builtin>", 0, 0);

        public readonly CallFrame ToCallFrame() => new(Callable.Name, Position);
    }

    private Frame _frame0;
    private Frame _frame1;
    private Frame[]? _overflowStack;
    private int _stackCount;
    private CancelState? _cancelState;
    private Dictionary<string, object?>? _locals;
    private long _maxAllocBytes = DefaultMaxAllocBytes;
    private long _allocatedBytes;
    private int _maxIntBits;
    private int _maxCompareDepth = DefaultMaxCompareDepth;
    private int _maxTraversalDepth = DefaultMaxTraversalDepth;
    private int _maxEvalDepth = DefaultMaxEvalDepth;
    private int _evalDepth;
    private long _deadlineTimestamp;
    private bool _hasDeadline;
    private uint _deadlinePollCounter;

    internal StarlarkThreadConfig? Config { get; set; }

    public string? Name { get; set; }
    public Action<StarlarkThread, string>? Print { get; set; }
    public Func<StarlarkThread, string, StringDict>? Load { get; set; }
    public Action<StarlarkThread>? OnMaxSteps { get; set; }

    public ulong Steps { get; internal set; }
    public ulong MaxSteps { get; set; } = ulong.MaxValue;
    public int MaxCallStackDepth { get; set; } = 64;

    /// <summary>
    /// Cumulative estimated bytes allocated on this thread so far.
    /// </summary>
    public long AllocatedBytes => _allocatedBytes;

    /// <summary>
    /// Cumulative memory allocation budget (in estimated bytes) for this thread.
    /// Defaults to 1 GiB (<c>1 &lt;&lt; 30</c>).
    /// </summary>
    public long MaxAllocBytes
    {
        get => _maxAllocBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxAllocBytes = value;
        }
    }

    /// <summary>
    /// Maximum allowed bit length for arbitrary-precision integer results on this thread.
    /// Zero (default) disables the cap.
    /// </summary>
    public int MaxIntBits
    {
        get => _maxIntBits;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxIntBits = value;
        }
    }

    /// <summary>
    /// Maximum nesting depth for structural equality and ordering comparisons on this thread.
    /// Defaults to 10 (matching starlark-go).
    /// </summary>
    public int MaxCompareDepth
    {
        get => _maxCompareDepth;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxCompareDepth = value;
        }
    }

    /// <summary>
    /// Maximum nesting depth for recursive value formatting, hashing, and host marshaling on this thread.
    /// Defaults to 128.
    /// </summary>
    public int MaxTraversalDepth
    {
        get => _maxTraversalDepth;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxTraversalDepth = value;
        }
    }

    /// <summary>
    /// Maximum combined statement/expression recursion depth permitted during AST evaluation on this thread.
    /// Defaults to 1024 on desktop runtimes and 256 on browser WebAssembly.
    /// </summary>
    public int MaxEvalDepth
    {
        get => _maxEvalDepth;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxEvalDepth = value;
        }
    }

    internal bool HasDeadline => _hasDeadline;
    internal long DeadlineTimestamp => _deadlineTimestamp;

    internal static long ComputeDeadlineTimestamp(TimeSpan timeout)
    {
        var start = Stopwatch.GetTimestamp();
        if (timeout <= TimeSpan.Zero)
            return start;

        var swTicks = ((Int128)timeout.Ticks * Stopwatch.Frequency + (TimeSpan.TicksPerSecond - 1))
                      / TimeSpan.TicksPerSecond;
        if (swTicks <= 0)
            swTicks = 1;

        var deadline = (Int128)start + swTicks;
        return deadline >= long.MaxValue ? long.MaxValue : (long)deadline;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsDeadlineExceeded(long deadlineTimestamp) =>
        Stopwatch.GetTimestamp() >= deadlineTimestamp;

    internal static void ThrowIfDeadlineExceeded(bool hasDeadline, long deadlineTimestamp)
    {
        if (hasDeadline && Stopwatch.GetTimestamp() >= deadlineTimestamp)
            throw new StarlarkEvalException("Starlark computation cancelled: timeout", StarlarkErrorKind.Cancelled);
    }

    internal void SetDeadline(long deadlineTimestamp)
    {
        _deadlineTimestamp = deadlineTimestamp;
        _deadlinePollCounter = 0;
        _hasDeadline = true;
    }

    internal void ClearDeadline()
    {
        _hasDeadline = false;
        _deadlineTimestamp = 0;
        _deadlinePollCounter = 0;
    }

    internal void CheckDeadlineNow()
    {
        if (_hasDeadline && Stopwatch.GetTimestamp() >= _deadlineTimestamp)
            Cancel("timeout", StarlarkErrorKind.Cancelled);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CheckDeadlineCore()
    {
        if (Stopwatch.GetTimestamp() >= _deadlineTimestamp)
            Cancel("timeout", StarlarkErrorKind.Cancelled);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnterEval()
    {
        if (++_evalDepth > _maxEvalDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            _evalDepth--;
            throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void LeaveEval() => _evalDepth--;

    public void Cancel(string reason) =>
        Cancel(reason, StarlarkErrorKind.Cancelled);

    internal void Cancel(string reason, StarlarkErrorKind kind) =>
        Interlocked.CompareExchange(ref _cancelState, new CancelState(reason, kind), null);

    public void Uncancel() =>
        Volatile.Write(ref _cancelState, null);

    internal string? CancelReason => Volatile.Read(ref _cancelState)?.Reason;

    internal StarlarkErrorKind CancelKind =>
        Volatile.Read(ref _cancelState) is { } cs ? cs.Kind : StarlarkErrorKind.Cancelled;

    /// <summary>
    /// Polls any active monotonic deadline and throws <see cref="StarlarkEvalException"/>
    /// if this thread has been cancelled or timed out.
    /// </summary>
    public void ThrowIfCancelled()
    {
        CheckDeadlineNow();
        var cancel = Volatile.Read(ref _cancelState);
        if (cancel is not null)
            throw new StarlarkEvalException($"Starlark computation cancelled: {cancel.Reason}", cancel.Kind);
    }

    /// <summary>
    /// Charges a single execution step against <see cref="MaxSteps"/> and polls cancellation/deadlines.
    /// </summary>
    public void Step() => Step(1UL);

    /// <summary>
    /// Charges <paramref name="cost"/> execution steps against <see cref="MaxSteps"/> and polls cancellation/deadlines.
    /// </summary>
    public void Step(ulong cost)
    {
        if (cost > 0)
        {
            Steps = Steps > ulong.MaxValue - cost ? ulong.MaxValue : Steps + cost;
            if (Steps >= MaxSteps)
            {
                if (OnMaxSteps is not null)
                    OnMaxSteps(this);
                else
                    Cancel("too many steps", StarlarkErrorKind.StepLimitExceeded);
            }
        }

        if (_hasDeadline && ((++_deadlinePollCounter & 63) == 0 || cost >= 64))
            CheckDeadlineCore();

        var cancel = Volatile.Read(ref _cancelState);
        if (cancel is not null)
            throw new StarlarkEvalException($"Starlark computation cancelled: {cancel.Reason}", cancel.Kind);
    }

    /// <summary>
    /// Computes a proportional step cost (<c>1 + max(0, workUnits) / divisor</c>)
    /// for linear or bulk native operations in custom C# built-ins.
    /// </summary>
    public static ulong BulkStepCost(long workUnits, int divisor = 64)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(divisor);
        if (workUnits <= 0)
            return 1UL;
        return 1UL + (ulong)(workUnits / divisor);
    }

    /// <summary>
    /// Pre-checks whether <paramref name="projectedAdditionalBytes"/> fits within the remaining
    /// thread memory budget without committing the allocation yet.
    /// </summary>
    public void CheckAlloc(long projectedAdditionalBytes, string context = "extension")
    {
        ArgumentNullException.ThrowIfNull(context);
        if (projectedAdditionalBytes <= 0)
            return;

        if (projectedAdditionalBytes > _maxAllocBytes - _allocatedBytes)
        {
            var projectedTotal = (Int128)_allocatedBytes + projectedAdditionalBytes;
            throw new StarlarkEvalException(
                $"excessive allocation in {context} ({projectedTotal} bytes exceeds budget {_maxAllocBytes})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }
    }

    /// <summary>
    /// Charges <paramref name="bytes"/> against this thread's cumulative memory budget,
    /// throwing <see cref="StarlarkEvalException"/> before exceeding <see cref="MaxAllocBytes"/>.
    /// </summary>
    public void ChargeAlloc(long bytes, string context = "extension")
    {
        ArgumentNullException.ThrowIfNull(context);
        if (bytes <= 0)
            return;

        if (bytes > _maxAllocBytes - _allocatedBytes)
        {
            var projectedTotal = (Int128)_allocatedBytes + bytes;
            throw new StarlarkEvalException(
                $"excessive allocation in {context} ({projectedTotal} bytes exceeds budget {_maxAllocBytes})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }

        _allocatedBytes += bytes;
    }

    /// <summary>
    /// Validates <paramref name="value"/> against <see cref="MaxIntBits"/> and charges
    /// non-cached integer heap size against <see cref="MaxAllocBytes"/>.
    /// </summary>
    public StarlarkInt CheckIntLimit(StarlarkInt value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return StarlarkEval.CheckIntLimit(this, value);
    }

    public void SetLocal(string key, object? value)
    {
        _locals ??= new Dictionary<string, object?>(StringComparer.Ordinal);
        _locals[key] = value;
    }

    public object? GetLocal(string key) =>
        _locals is not null && _locals.TryGetValue(key, out var val) ? val : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetLocal(string key, out object? value)
    {
        if (_locals is not null)
            return _locals.TryGetValue(key, out value);
        value = null;
        return false;
    }

    public int CallStackDepth => _stackCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Frame GetFrameAt(int index) =>
        _overflowStack is not null
            ? _overflowStack[index]
            : (index == 0 ? _frame0 : _frame1);

    public CallFrame GetCallFrame(int depth)
    {
        if ((uint)depth >= (uint)_stackCount)
            throw new ArgumentOutOfRangeException(nameof(depth));
        return GetFrameAt(_stackCount - 1 - depth).ToCallFrame();
    }

    public IReadOnlyList<CallFrame> GetCallStack()
    {
        var frames = new CallFrame[_stackCount];
        for (var i = 0; i < frames.Length; i++)
            frames[i] = GetFrameAt(i).ToCallFrame();
        return frames;
    }

    internal int TopFrameIndex => _stackCount - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetFramePos(int frameIndex, Position pos)
    {
        if (_overflowStack is null)
        {
            if (frameIndex == 0)
                _frame0.CurrentPos = pos;
            else
                _frame1.CurrentPos = pos;
        }
        else
        {
            _overflowStack[frameIndex].CurrentPos = pos;
        }
    }

    private CallFrame[]? _capturedErrorStack;

    internal IReadOnlyList<CallFrame> ConsumeCapturedCallStack()
    {
        var captured = _capturedErrorStack;
        _capturedErrorStack = null;
        return captured ?? GetCallStack();
    }

    internal StarlarkRuntimeException WrapRuntimeException(StarlarkEvalException ex)
    {
        if (ex is StarlarkRuntimeException rte)
        {
            _capturedErrorStack = null;
            return rte;
        }

        return new StarlarkRuntimeException(ex.Message, ConsumeCapturedCallStack(), ex.Kind, ex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void PushFrame(ICallable callable)
    {
        _capturedErrorStack = null;
        var idx = _stackCount;
        if (_overflowStack is null)
        {
            if (idx == 0)
            {
                _frame0 = new Frame { Callable = callable };
                _stackCount = 1;
                return;
            }
            if (idx == 1)
            {
                _frame1 = new Frame { Callable = callable };
                _stackCount = 2;
                return;
            }
            GrowStack();
        }
        else if (idx == _overflowStack.Length)
        {
            GrowStack();
        }

        _overflowStack![idx] = new Frame { Callable = callable };
        _stackCount = idx + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowStack()
    {
        if (_overflowStack is null)
        {
            var arr = new Frame[8];
            arr[0] = _frame0;
            arr[1] = _frame1;
            _frame0 = default;
            _frame1 = default;
            _overflowStack = arr;
        }
        else
        {
            Array.Resize(ref _overflowStack, _overflowStack.Length * 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void PopFrame(bool completed = true)
    {
        if (!completed && _capturedErrorStack is null && _stackCount > 0)
            CaptureErrorStackSlow();
        else if (completed)
            _capturedErrorStack = null;

        if (_stackCount > 0)
        {
            var idx = --_stackCount;
            if (_overflowStack is null)
            {
                if (idx == 0)
                    _frame0 = default;
                else
                    _frame1 = default;
            }
            else
            {
                _overflowStack[idx] = default;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CaptureErrorStackSlow()
    {
        var frames = new CallFrame[_stackCount];
        for (var i = 0; i < frames.Length; i++)
            frames[i] = GetFrameAt(i).ToCallFrame();
        _capturedErrorStack = frames;
    }
}

/// <summary>
/// Core Starlark evaluation helpers: Call, Unary, Binary, Slice, Indexing, Attribute access,
/// Argument binding, and String interpolation (ported from starlark/eval.go).
/// </summary>
public static partial class StarlarkEval
{
    private const long MaxAlloc = StarlarkThread.DefaultMaxAllocBytes;

    /// <summary>
    /// Universal predeclared environment populated in Library.cs.
    /// </summary>
    public static FrozenDictionary<string, IStarlarkValue> Universe => StarlarkLibrary.Universe;

    /// <summary>
    /// Calls <paramref name="fn"/> with the given positional and keyword arguments on <paramref name="thread"/>.
    /// </summary>
    public static IStarlarkValue Call(
        StarlarkThread thread,
        IStarlarkValue fn,
        StarlarkTuple? args = null,
        IReadOnlyList<(string Key, IStarlarkValue Value)>? kwargs = null)
    {
        if (fn is not ICallable callable)
            throw new StarlarkEvalException($"invalid call of non-function ({fn.TypeName})", StarlarkErrorKind.TypeError);

        args ??= StarlarkTuple.Empty;
        kwargs ??= [];

        try
        {
            return CallWithFrame(thread, fn, callable, args, kwargs);
        }
        catch (StarlarkEvalException ex)
        {
            throw thread.WrapRuntimeException(ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IStarlarkValue CallWithFrame(
        StarlarkThread thread,
        IStarlarkValue fn,
        ICallable callable,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        var completed = false;
        thread.PushFrame(callable);
        try
        {
            if (callable is not StarlarkFunction && thread.CallStackDepth > thread.MaxCallStackDepth)
                throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new StarlarkEvalException("Starlark stack overflow", StarlarkErrorKind.StackLimitExceeded);

            var result = callable.CallInternal(thread, args, kwargs);
            if (result is null)
                throw new StarlarkEvalException($"internal error: nil (not None) returned from {fn}");
            var checkedResult = result is StarlarkInt ri ? CheckIntBits(thread, ri) : result;
            completed = true;
            return checkedResult;
        }
        finally
        {
            thread.PopFrame(completed);
        }
    }

    /// <summary>
    /// Applies a unary operator (+, -, ~, not) to <paramref name="x"/>, charging steps and enforcing
    /// <see cref="StarlarkThread.MaxIntBits"/> on <paramref name="thread"/>.
    /// </summary>
    public static IStarlarkValue Unary(StarlarkThread? thread, Token op, IStarlarkValue x)
    {
        thread?.Step();

        if (op == Token.NOT)
            return StarlarkBool.Of(!x.Truth);

        if (x is StarlarkInt xi)
        {
            var bits = GetMagnitudeBitLength(xi);
            if (bits > 64)
                thread?.Step(StarlarkThread.BulkStepCost(bits));
        }

        if (x is IHasUnary hasUnary)
        {
            var y = hasUnary.Unary(op);
            if (y is not null)
            {
                if (y is StarlarkInt yi)
                    return ReferenceEquals(yi, x) ? CheckIntBits(thread, yi) : CheckIntLimit(thread, yi);
                if (!ReferenceEquals(y, x) &&
                    y is not (StarlarkNone or StarlarkBool or StarlarkString or StarlarkBytes) &&
                    !ReferenceEquals(y, StarlarkFloat.Zero))
                {
                    ChargeAllocLimit(thread, AllocCost.ObjectHeaderBytes, "unary op");
                }
                return y;
            }
        }

        throw new StarlarkEvalException($"unknown unary op: {op.ToTokenString()} {x.TypeName}", StarlarkErrorKind.TypeError);
    }

    /// <summary>
    /// Applies a strict binary operator to <paramref name="x"/> and <paramref name="y"/>.
    /// </summary>
    public static IStarlarkValue Binary(Token op, IStarlarkValue x, IStarlarkValue y) =>
        Binary(thread: null, op, x, y);

    /// <summary>
    /// Applies a strict binary operator to <paramref name="x"/> and <paramref name="y"/>,
    /// enforcing any per-thread step, allocation, and integer bit-length limits on <paramref name="thread"/>.
    /// </summary>
    public static IStarlarkValue Binary(StarlarkThread? thread, Token op, IStarlarkValue x, IStarlarkValue y)
    {
        thread?.Step();

        switch (op)
        {
            case Token.PLUS:
                switch (x)
                {
                    case StarlarkString sx when y is StarlarkString sy:
                        {
                            var xbLen = sx.Len;
                            var ybLen = sy.Len;
                            if (xbLen == 0) return sy;
                            if (ybLen == 0) return sx;

                            var total = (long)xbLen + ybLen;
                            if (total > Array.MaxLength)
                                throw new StarlarkEvalException("excessive allocation in string concatenation", StarlarkErrorKind.AllocationLimitExceeded);
                            var allocBytes = AllocCost.StringBytes(total);
                            CheckAllocLimit(thread, allocBytes, "string concatenation");
                            thread?.Step(StarlarkThread.BulkStepCost(total));
                            ChargeAllocLimit(thread, allocBytes, "string concatenation");

                            if (sx.TryGetValidUtf16() is { } s1 &&
                                sy.TryGetValidUtf16() is { } s2 &&
                                (long)s1.Length + s2.Length <= int.MaxValue)
                            {
                                return StarlarkString.FromValidUtf16Concat(string.Concat(s1, s2), (int)total);
                            }

                            var xb = sx.Utf8Bytes;
                            var yb = sy.Utf8Bytes;
                            var buf = new byte[(int)total];
                            xb.CopyTo(buf);
                            yb.CopyTo(buf.AsSpan(xb.Length));
                            return StarlarkString.FromOwnedUtf8Bytes(buf);
                        }
                    case StarlarkBytes bx when y is StarlarkBytes by:
                        {
                            var xb = bx.Bytes;
                            var yb = by.Bytes;
                            if (xb.Length == 0) return by;
                            if (yb.Length == 0) return bx;

                            var total = (long)xb.Length + yb.Length;
                            if (total > Array.MaxLength)
                                throw new StarlarkEvalException("excessive allocation in bytes concatenation", StarlarkErrorKind.AllocationLimitExceeded);
                            var allocBytes = AllocCost.BytesBytes(total);
                            CheckAllocLimit(thread, allocBytes, "bytes concatenation");
                            thread?.Step(StarlarkThread.BulkStepCost(total));
                            ChargeAllocLimit(thread, allocBytes, "bytes concatenation");
                            var buf = new byte[(int)total];
                            xb.CopyTo(buf);
                            yb.CopyTo(buf.AsSpan(xb.Length));
                            return StarlarkBytes.FromOwned(buf);
                        }
                    case StarlarkInt ix when y is StarlarkInt iy:
                        ChargeBigIntLinearStep(thread, ix, iy);
                        return CheckIntLimit(thread, ix.Add(iy));
                    case StarlarkInt ix when y is StarlarkFloat fy:
                        return CreateFloat(thread, ix.ToFiniteDouble() + fy.Value);
                    case StarlarkFloat fx when y is StarlarkFloat fy:
                        return CreateFloat(thread, fx.Value + fy.Value);
                    case StarlarkFloat fx when y is StarlarkInt iy:
                        return CreateFloat(thread, fx.Value + iy.ToFiniteDouble());
                    case StarlarkList lx when y is StarlarkList ly:
                        {
                            var total = (long)lx.Len + ly.Len;
                            if (total > Array.MaxLength)
                                throw new StarlarkEvalException("excessive allocation in list concatenation", StarlarkErrorKind.AllocationLimitExceeded);
                            var allocBytes = AllocCost.ListBytes(total);
                            CheckAllocLimit(thread, allocBytes, "list concatenation");
                            thread?.Step(StarlarkThread.BulkStepCost(total));
                            ChargeAllocLimit(thread, allocBytes, "list concatenation");
                            var elems = new List<IStarlarkValue>((int)total);
                            elems.AddRange(lx.Elems);
                            elems.AddRange(ly.Elems);
                            return StarlarkList.FromOwned(elems);
                        }
                    case StarlarkTuple tx when y is StarlarkTuple ty:
                        {
                            var total = (long)tx.Len + ty.Len;
                            if (total == 0)
                                return StarlarkTuple.Empty;
                            if (total > Array.MaxLength)
                                throw new StarlarkEvalException("excessive allocation in tuple concatenation", StarlarkErrorKind.AllocationLimitExceeded);
                            var allocBytes = AllocCost.TupleBytes(total);
                            CheckAllocLimit(thread, allocBytes, "tuple concatenation");
                            thread?.Step(StarlarkThread.BulkStepCost(total));
                            ChargeAllocLimit(thread, allocBytes, "tuple concatenation");
                            var elems = new IStarlarkValue[(int)total];
                            tx.Elems.CopyTo(elems, 0);
                            ty.Elems.CopyTo(elems, tx.Len);
                            return StarlarkTuple.FromOwned(elems);
                        }
                }
                break;

            case Token.MINUS:
                switch (x)
                {
                    case StarlarkInt ix when y is StarlarkInt iy:
                        ChargeBigIntLinearStep(thread, ix, iy);
                        return CheckIntLimit(thread, ix.Sub(iy));
                    case StarlarkInt ix when y is StarlarkFloat fy:
                        return CreateFloat(thread, ix.ToFiniteDouble() - fy.Value);
                    case StarlarkFloat fx when y is StarlarkFloat fy:
                        return CreateFloat(thread, fx.Value - fy.Value);
                    case StarlarkFloat fx when y is StarlarkInt iy:
                        return CreateFloat(thread, fx.Value - iy.ToFiniteDouble());
                    case StarlarkSet sx when y is StarlarkSet sy:
                        using (var it = sy.Iterate())
                            return sx.Difference(it, thread);
                }
                break;

            case Token.STAR:
                switch (x)
                {
                    case StarlarkInt ix when y is StarlarkInt iy:
                        if (ix.Sign != 0 && iy.Sign != 0)
                        {
                            var minProductBits = GetMagnitudeBitLength(ix) + GetMagnitudeBitLength(iy) - 1;
                            if (thread is { MaxIntBits: > 0 } && minProductBits > thread.MaxIntBits)
                                throw new StarlarkEvalException($"integer exceeds maximum bit length ({thread.MaxIntBits})", StarlarkErrorKind.IntegerLimitExceeded);
                            if (minProductBits > 64)
                                CheckAllocLimit(thread, AllocCost.BigIntBytes(minProductBits), "int multiplication");
                            else if (minProductBits > 10)
                                CheckAllocLimit(thread, AllocCost.IntObjectBytes, "int multiplication");
                            ChargeBigIntQuadraticStep(thread, ix, iy);
                        }
                        return CheckIntLimit(thread, ix.Mul(iy));
                    case StarlarkInt ix when y is StarlarkFloat fy:
                        return CreateFloat(thread, ix.ToFiniteDouble() * fy.Value);
                    case StarlarkInt ix when y is StarlarkString sy:
                        return StringRepeat(thread, sy, ix);
                    case StarlarkInt ix when y is StarlarkBytes by:
                        return BytesRepeat(thread, by, ix);
                    case StarlarkInt ix when y is StarlarkList ly:
                        return ListRepeat(thread, ly.Elems, ix);
                    case StarlarkInt ix when y is StarlarkTuple ty:
                        return StarlarkTuple.FromOwned(TupleRepeat(thread, ty.Elems, ix));
                    case StarlarkFloat fx when y is StarlarkFloat fy:
                        return CreateFloat(thread, fx.Value * fy.Value);
                    case StarlarkFloat fx when y is StarlarkInt iy:
                        return CreateFloat(thread, fx.Value * iy.ToFiniteDouble());
                    case StarlarkString sx when y is StarlarkInt iy:
                        return StringRepeat(thread, sx, iy);
                    case StarlarkBytes bx when y is StarlarkInt iy:
                        return BytesRepeat(thread, bx, iy);
                    case StarlarkList lx when y is StarlarkInt iy:
                        return ListRepeat(thread, lx.Elems, iy);
                    case StarlarkTuple tx when y is StarlarkInt iy:
                        return StarlarkTuple.FromOwned(TupleRepeat(thread, tx.Elems, iy));
                }
                break;

            case Token.SLASH:
                switch (x)
                {
                    case StarlarkInt ix:
                        {
                            var xf = ix.ToFiniteDouble();
                            var yf = y switch
                            {
                                StarlarkInt iy => iy.ToFiniteDouble(),
                                StarlarkFloat fy => fy.Value,
                                _ => double.NaN
                            };
                            if (y is StarlarkInt or StarlarkFloat)
                            {
                                if (yf == 0.0)
                                    throw new StarlarkEvalException("floating-point division by zero");
                                return CreateFloat(thread, xf / yf);
                            }
                            break;
                        }
                    case StarlarkFloat fx when y is StarlarkFloat fy:
                        if (fy.Value == 0.0)
                            throw new StarlarkEvalException("floating-point division by zero");
                        return CreateFloat(thread, fx.Value / fy.Value);
                    case StarlarkFloat fx when y is StarlarkInt iy:
                        {
                            var yf = iy.ToFiniteDouble();
                            if (yf == 0.0)
                                throw new StarlarkEvalException("floating-point division by zero");
                            return CreateFloat(thread, fx.Value / yf);
                        }
                }
                break;

            case Token.SLASHSLASH:
                switch (x)
                {
                    case StarlarkInt ix when y is StarlarkInt iy:
                        if (iy.Sign == 0)
                            throw new StarlarkEvalException("floored division by zero");
                        ChargeBigIntQuadraticStep(thread, ix, iy);
                        return CheckIntLimit(thread, ix.Div(iy));
                    case StarlarkInt ix when y is StarlarkFloat fy:
                        {
                            var xf = ix.ToFiniteDouble();
                            if (fy.Value == 0.0)
                                throw new StarlarkEvalException("floored division by zero");
                            return CreateFloat(thread, Math.Floor(xf / fy.Value));
                        }
                    case StarlarkFloat fx when y is StarlarkFloat fy:
                        if (fy.Value == 0.0)
                            throw new StarlarkEvalException("floored division by zero");
                        return CreateFloat(thread, Math.Floor(fx.Value / fy.Value));
                    case StarlarkFloat fx when y is StarlarkInt iy:
                        {
                            var yf = iy.ToFiniteDouble();
                            if (yf == 0.0)
                                throw new StarlarkEvalException("floored division by zero");
                            return CreateFloat(thread, Math.Floor(fx.Value / yf));
                        }
                }
                break;

            case Token.PERCENT:
                switch (x)
                {
                    case StarlarkInt ix when y is StarlarkInt iy:
                        if (iy.Sign == 0)
                            throw new StarlarkEvalException("integer modulo by zero");
                        ChargeBigIntQuadraticStep(thread, ix, iy);
                        return CheckIntLimit(thread, ix.Mod(iy));
                    case StarlarkInt ix when y is StarlarkFloat fy:
                        {
                            var xf = ix.ToFiniteDouble();
                            if (fy.Value == 0.0)
                                throw new StarlarkEvalException("floating-point modulo by zero");
                            return ChargeFloatResult(thread, StarlarkFloat.Of(xf).Mod(fy));
                        }
                    case StarlarkFloat fx when y is StarlarkFloat fy:
                        if (fy.Value == 0.0)
                            throw new StarlarkEvalException("floating-point modulo by zero");
                        return ChargeFloatResult(thread, fx.Mod(fy));
                    case StarlarkFloat fx when y is StarlarkInt iy:
                        {
                            if (iy.Sign == 0)
                                throw new StarlarkEvalException("floating-point modulo by zero");
                            return ChargeFloatResult(thread, fx.Mod(StarlarkFloat.Of(iy.ToFiniteDouble())));
                        }
                    case StarlarkString sx:
                        return Interpolate(thread, sx, y);
                }
                break;

            case Token.NOT_IN:
                return StarlarkBool.Of(!Binary(thread, Token.IN, x, y).Truth);

            // In starlark-go (starlark/eval.go), Dict implements Mapping rather than Container,
            // and Binary(syntax.IN) discards unhashable-key errors from Mapping.Get and returns False.
            // Resource limits and cancellation must still propagate.
            case Token.IN:
                if (y is StarlarkSet set)
                    return StarlarkBool.Of(set.Ht.TryLookup(x, out _, thread));
                if (y is StarlarkList list)
                {
                    foreach (var elem in list.Elems)
                    {
                        thread?.Step();
                        if (StarlarkValueOps.Equal(elem, x, thread))
                            return StarlarkBool.True;
                    }
                    return StarlarkBool.False;
                }
                if (y is StarlarkTuple tuple)
                {
                    foreach (var elem in tuple.Elems)
                    {
                        thread?.Step();
                        if (StarlarkValueOps.Equal(elem, x, thread))
                            return StarlarkBool.True;
                    }
                    return StarlarkBool.False;
                }
                if (y is StarlarkString strContainer)
                {
                    thread?.Step(StarlarkThread.BulkStepCost(strContainer.Len));
                    return StarlarkBool.Of(strContainer.Has(x));
                }
                if (y is StarlarkBytes bytesContainer)
                {
                    thread?.Step(StarlarkThread.BulkStepCost(bytesContainer.Len));
                    return StarlarkBool.Of(bytesContainer.Has(x));
                }
                if (y is IContainer container)
                    return StarlarkBool.Of(container.Has(x));
                if (y is StarlarkDict dict)
                {
                    try
                    {
                        return StarlarkBool.Of(dict.Ht.TryLookup(x, out _, thread));
                    }
                    catch (StarlarkEvalException ex)
                    {
                        if (thread?.CancelReason is null &&
                            ex.Kind is StarlarkErrorKind.Evaluation or StarlarkErrorKind.TypeError)
                        {
                            return StarlarkBool.False;
                        }
                        throw;
                    }
                }
                if (y is IMapping mapping)
                {
                    try
                    {
                        return StarlarkBool.Of(mapping.TryGet(x, out _));
                    }
                    catch (StarlarkEvalException ex)
                    {
                        if (thread?.CancelReason is null &&
                            ex.Kind is StarlarkErrorKind.Evaluation or StarlarkErrorKind.TypeError)
                        {
                            return StarlarkBool.False;
                        }
                        throw;
                    }
                }
                break;

            case Token.PIPE:
                switch (x)
                {
                    case StarlarkInt ix when y is StarlarkInt iy:
                        ChargeBigIntLinearStep(thread, ix, iy);
                        return CheckIntLimit(thread, ix.Or(iy));
                    case StarlarkDict dx when y is StarlarkDict dy:
                        return dx.Union(dy, thread);
                    case StarlarkSet sx when y is StarlarkSet sy:
                        using (var it = sy.Iterate())
                            return sx.Union(it, thread);
                }
                break;

            case Token.AMP:
                switch (x)
                {
                    case StarlarkInt ix when y is StarlarkInt iy:
                        ChargeBigIntLinearStep(thread, ix, iy);
                        return CheckIntLimit(thread, ix.And(iy));
                    case StarlarkSet sx when y is StarlarkSet sy:
                        using (var it = sy.Iterate())
                            return sx.Intersection(it, thread);
                }
                break;

            case Token.CIRCUMFLEX:
                switch (x)
                {
                    case StarlarkInt ix when y is StarlarkInt iy:
                        ChargeBigIntLinearStep(thread, ix, iy);
                        return CheckIntLimit(thread, ix.Xor(iy));
                    case StarlarkSet sx when y is StarlarkSet sy:
                        using (var it = sy.Iterate())
                            return sx.SymmetricDifference(it, thread);
                }
                break;

            case Token.LTLT or Token.GTGT:
                if (x is StarlarkInt shiftX && y is StarlarkInt shiftY)
                {
                    if (shiftY.Sign < 0)
                        throw new StarlarkEvalException($"negative shift count: {shiftY}");

                    if (op == Token.LTLT)
                    {
                        const long maxShift = 512;
                        if (!shiftY.TryToInt64(out var shift64) || shift64 >= maxShift)
                            throw new StarlarkEvalException($"shift count too large: {shiftY}", StarlarkErrorKind.IntegerLimitExceeded);

                        var shift = (int)shift64;
                        if (shiftX.Sign != 0 && shift > 0)
                        {
                            var resultBits = GetMagnitudeBitLength(shiftX) + shift;
                            if (thread is { MaxIntBits: > 0 } && resultBits > thread.MaxIntBits)
                                throw new StarlarkEvalException($"integer exceeds maximum bit length ({thread.MaxIntBits})", StarlarkErrorKind.IntegerLimitExceeded);

                            if (resultBits > 64)
                                CheckAllocLimit(thread, AllocCost.BigIntBytes(resultBits), "int left shift");
                            else if (resultBits > 10)
                                CheckAllocLimit(thread, AllocCost.IntObjectBytes, "int left shift");

                            if (resultBits > 64)
                                thread?.Step(StarlarkThread.BulkStepCost(resultBits));
                        }
                        return CheckIntLimit(thread, shiftX.Lsh(shift));
                    }
                    else
                    {
                        var inBits = GetMagnitudeBitLength(shiftX);
                        if (!shiftY.TryToInt64(out var shift64) || shift64 >= inBits)
                            return shiftX.Sign < 0 ? CheckIntLimit(thread, StarlarkInt.Of(-1)) : StarlarkInt.Zero;

                        while (shift64 > int.MaxValue)
                        {
                            thread?.Step(StarlarkThread.BulkStepCost(inBits));
                            shiftX = shiftX.Rsh(int.MaxValue);
                            shift64 -= int.MaxValue;
                            inBits -= int.MaxValue;
                        }

                        if (inBits > 64)
                            thread?.Step(StarlarkThread.BulkStepCost(inBits));
                        return CheckIntLimit(thread, shiftX.Rsh((int)shift64));
                    }
                }
                break;
        }

        if (x is IHasBinaryWithThread xBinWithThread)
        {
            var z = xBinWithThread.Binary(thread, op, y, Side.Left);
            if (z is not null)
                return z is StarlarkInt zi ? CheckIntLimit(thread, zi) : z;
        }
        else if (x is IHasBinary xBin)
        {
            var z = xBin.Binary(op, y, Side.Left);
            if (z is not null)
                return ChargeCustomBinaryResult(thread, z, x, y);
        }

        if (y is IHasBinaryWithThread yBinWithThread)
        {
            var z = yBinWithThread.Binary(thread, op, x, Side.Right);
            if (z is not null)
                return z is StarlarkInt zi ? CheckIntLimit(thread, zi) : z;
        }
        else if (y is IHasBinary yBin)
        {
            var z = yBin.Binary(op, x, Side.Right);
            if (z is not null)
                return ChargeCustomBinaryResult(thread, z, x, y);
        }

        throw new StarlarkEvalException($"unknown binary op: {x.TypeName} {op.ToTokenString()} {y.TypeName}", StarlarkErrorKind.TypeError);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StarlarkFloat CreateFloat(StarlarkThread? thread, double value) =>
        ChargeFloatResult(thread, StarlarkFloat.Of(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static StarlarkFloat ChargeFloatResult(StarlarkThread? thread, StarlarkFloat result)
    {
        if (!ReferenceEquals(result, StarlarkFloat.Zero))
            ChargeAllocLimit(thread, AllocCost.ObjectHeaderBytes, "float");
        return result;
    }

    private static IStarlarkValue ChargeCustomBinaryResult(
        StarlarkThread? thread, IStarlarkValue z, IStarlarkValue x, IStarlarkValue y)
    {
        if (z is StarlarkInt zi)
            return CheckIntLimit(thread, zi);

        if (!ReferenceEquals(z, x) &&
            !ReferenceEquals(z, y) &&
            z is not (StarlarkNone or StarlarkBool or StarlarkString or StarlarkBytes) &&
            !ReferenceEquals(z, StarlarkFloat.Zero))
        {
            ChargeAllocLimit(thread, AllocCost.ObjectHeaderBytes, "binary op");
        }

        return z;
    }

    internal static void CheckAllocLimit(StarlarkThread? thread, long projectedAdditionalBytes, string context)
    {
        if (thread is not null)
        {
            thread.CheckAlloc(projectedAdditionalBytes, context);
            return;
        }

        if (projectedAdditionalBytes > MaxAlloc)
        {
            throw new StarlarkEvalException(
                $"excessive allocation in {context} ({projectedAdditionalBytes} bytes exceeds budget {MaxAlloc})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }
    }

    internal static void ChargeAllocLimit(StarlarkThread? thread, long bytes, string context)
    {
        if (thread is not null)
        {
            thread.ChargeAlloc(bytes, context);
            return;
        }

        if (bytes > MaxAlloc)
        {
            throw new StarlarkEvalException(
                $"excessive allocation in {context} ({bytes} bytes exceeds budget {MaxAlloc})",
                StarlarkErrorKind.AllocationLimitExceeded);
        }
    }

    private static long GetMagnitudeBitLength(StarlarkInt v)
    {
        if (v.TryToInt64(out var i64))
        {
            if (i64 == 0)
                return 0;
            var mag = i64 < 0 ? unchecked((ulong)-(i64 + 1) + 1UL) : (ulong)i64;
            return 64 - BitOperations.LeadingZeroCount(mag);
        }

        return BigInteger.Abs(v.ToBigInteger()).GetBitLength();
    }

    internal static StarlarkInt CheckIntBits(StarlarkThread? thread, StarlarkInt result)
    {
        if (thread is { MaxIntBits: > 0 })
        {
            var bits = GetMagnitudeBitLength(result);
            if (bits > thread.MaxIntBits)
                throw new StarlarkEvalException($"integer exceeds maximum bit length ({thread.MaxIntBits})", StarlarkErrorKind.IntegerLimitExceeded);
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StarlarkInt CheckIntLimit(StarlarkThread? thread, StarlarkInt result)
    {
        if (result.IsSmallCached && (thread is null || thread.MaxIntBits == 0))
            return result;

        return CheckIntLimitSlow(thread, result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StarlarkInt CheckIntLimitSlow(StarlarkThread? thread, StarlarkInt result)
    {
        if (thread is { MaxIntBits: > 0 })
        {
            var bits = GetMagnitudeBitLength(result);
            if (bits > thread.MaxIntBits)
                throw new StarlarkEvalException($"integer exceeds maximum bit length ({thread.MaxIntBits})", StarlarkErrorKind.IntegerLimitExceeded);
        }

        if (!result.IsSmallCached)
        {
            var allocBytes = result.IsInline64
                ? AllocCost.IntObjectBytes
                : AllocCost.BigIntBytes(GetMagnitudeBitLength(result));
            ChargeAllocLimit(thread, allocBytes, "int");
        }

        return result;
    }

    internal static StarlarkInt CreateInt(StarlarkThread? thread, long value) =>
        CheckIntLimit(thread, StarlarkInt.Of(value));

    internal static StarlarkInt CreateInt(StarlarkThread? thread, BigInteger value) =>
        CheckIntLimit(thread, StarlarkInt.Of(value));

    private static StarlarkList ListRepeat(StarlarkThread? thread, IReadOnlyList<IStarlarkValue> elems, StarlarkInt n)
    {
        var total = ValidateAndChargeSequenceRepeat(thread, elems, n, isList: true);
        if (total == 0)
            return new StarlarkList();

        var list = new List<IStarlarkValue>(total);
        CollectionsMarshal.SetCount(list, total);
        FillRepeatSpan(CollectionsMarshal.AsSpan(list), elems);
        return StarlarkList.FromOwned(list);
    }

    private static IStarlarkValue[] TupleRepeat(StarlarkThread? thread, IReadOnlyList<IStarlarkValue> elems, StarlarkInt n)
    {
        var total = ValidateAndChargeSequenceRepeat(thread, elems, n, isList: false);
        if (total == 0)
            return [];

        var res = new IStarlarkValue[total];
        FillRepeatSpan(res, elems);
        return res;
    }

    private static int ValidateAndChargeSequenceRepeat(
        StarlarkThread? thread, IReadOnlyList<IStarlarkValue> elems, StarlarkInt n, bool isList)
    {
        if (elems.Count == 0)
        {
            if (isList)
                ChargeAllocLimit(thread, AllocCost.ListBaseBytes, "list repeat");
            return 0;
        }

        int count;
        try
        {
            count = StarlarkInt.AsInt32(n);
        }
        catch (StarlarkEvalException)
        {
            throw new StarlarkEvalException($"repeat count {n} too large", StarlarkErrorKind.AllocationLimitExceeded);
        }

        if (count < 1)
        {
            if (isList)
                ChargeAllocLimit(thread, AllocCost.ListBaseBytes, "list repeat");
            return 0;
        }

        var total = (long)elems.Count * count;
        if (total > Array.MaxLength)
            throw new StarlarkEvalException($"excessive repeat ({elems.Count} * {count} elements)", StarlarkErrorKind.AllocationLimitExceeded);

        var bytes = isList ? AllocCost.ListBytes(total) : AllocCost.TupleBytes(total);
        var context = isList ? "list repeat" : "tuple repeat";
        try
        {
            CheckAllocLimit(thread, bytes, context);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"excessive repeat ({elems.Count} * {count} elements): {ex.Message}", ex);
        }

        thread?.Step(StarlarkThread.BulkStepCost(total));

        try
        {
            ChargeAllocLimit(thread, bytes, context);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"excessive repeat ({elems.Count} * {count} elements): {ex.Message}", ex);
        }

        return (int)total;
    }

    private static void FillRepeatSpan(Span<IStarlarkValue> dest, IReadOnlyList<IStarlarkValue> elems)
    {
        for (var i = 0; i < elems.Count; i++)
            dest[i] = elems[i];

        var copied = elems.Count;
        while (copied < dest.Length)
        {
            var chunk = Math.Min(copied, dest.Length - copied);
            dest[..chunk].CopyTo(dest.Slice(copied, chunk));
            copied += chunk;
        }
    }

    private static void ChargeBigIntLinearStep(StarlarkThread? thread, StarlarkInt x, StarlarkInt y)
    {
        if (thread is null)
            return;

        var bits = Math.Max(GetMagnitudeBitLength(x), GetMagnitudeBitLength(y));
        if (bits > 64)
            thread.Step(StarlarkThread.BulkStepCost(bits));
    }

    private static void ChargeBigIntQuadraticStep(StarlarkThread? thread, StarlarkInt x, StarlarkInt y)
    {
        if (thread is null)
            return;

        var bx = GetMagnitudeBitLength(x);
        var by = GetMagnitudeBitLength(y);
        if (bx > 64 || by > 64)
        {
            var words = AllocCost.SaturatingMul((bx + 63) >> 6, (by + 63) >> 6);
            thread.Step(StarlarkThread.BulkStepCost(words, divisor: 16));
        }
    }

    private static StarlarkString StringRepeat(StarlarkThread? thread, StarlarkString s, StarlarkInt n)
    {
        var src = s.Utf8Bytes;
        if (src.Length == 0)
            return StarlarkString.Empty;

        int count;
        try
        {
            count = StarlarkInt.AsInt32(n);
        }
        catch (StarlarkEvalException)
        {
            throw new StarlarkEvalException($"repeat count {n} too large", StarlarkErrorKind.AllocationLimitExceeded);
        }

        if (count < 1)
            return StarlarkString.Empty;
        if (count == 1)
            return s;

        var total = (long)src.Length * count;
        if (total > Array.MaxLength)
            throw new StarlarkEvalException($"excessive repeat ({src.Length} * {count} elements)", StarlarkErrorKind.AllocationLimitExceeded);

        var bytes = AllocCost.StringBytes(total);
        try
        {
            CheckAllocLimit(thread, bytes, "string repeat");
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"excessive repeat ({src.Length} * {count} elements): {ex.Message}", ex);
        }

        thread?.Step(StarlarkThread.BulkStepCost(total));

        try
        {
            ChargeAllocLimit(thread, bytes, "string repeat");
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"excessive repeat ({src.Length} * {count} elements): {ex.Message}", ex);
        }

        var res = new byte[(int)total];
        src.CopyTo(res);
        var copied = src.Length;
        while (copied < res.Length)
        {
            var chunk = Math.Min(copied, res.Length - copied);
            Array.Copy(res, 0, res, copied, chunk);
            copied += chunk;
        }
        return StarlarkString.FromOwnedUtf8Bytes(res);
    }

    private static StarlarkBytes BytesRepeat(StarlarkThread? thread, StarlarkBytes b, StarlarkInt n)
    {
        if (b.Len == 0)
            return StarlarkBytes.Empty;

        int count;
        try
        {
            count = StarlarkInt.AsInt32(n);
        }
        catch (StarlarkEvalException)
        {
            throw new StarlarkEvalException($"repeat count {n} too large", StarlarkErrorKind.AllocationLimitExceeded);
        }

        if (count < 1)
            return StarlarkBytes.Empty;
        if (count == 1)
            return b;

        var total = (long)b.Len * count;
        if (total > Array.MaxLength)
            throw new StarlarkEvalException($"excessive repeat ({b.Len} * {count} elements)", StarlarkErrorKind.AllocationLimitExceeded);

        var bytes = AllocCost.BytesBytes(total);
        try
        {
            CheckAllocLimit(thread, bytes, "bytes repeat");
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"excessive repeat ({b.Len} * {count} elements): {ex.Message}", ex);
        }

        thread?.Step(StarlarkThread.BulkStepCost(total));

        try
        {
            ChargeAllocLimit(thread, bytes, "bytes repeat");
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"excessive repeat ({b.Len} * {count} elements): {ex.Message}", ex);
        }

        var res = new byte[(int)total];
        b.Bytes.CopyTo(res);
        var copied = b.Len;
        while (copied < res.Length)
        {
            var chunk = Math.Min(copied, res.Length - copied);
            Array.Copy(res, 0, res, copied, chunk);
            copied += chunk;
        }
        return StarlarkBytes.FromOwned(res);
    }

    // -----------------------------------------------------------------------
    // Attribute, Index, Slice, and Parameter-Binding Primitives
    // -----------------------------------------------------------------------

    internal static void ListExtend(StarlarkList x, IIterable y)
    {
        if (y is StarlarkList yList)
        {
            x.Extend(yList.Elems);
            return;
        }

        using var iter = y.Iterate();
        while (iter.Next(out var z))
            x.Append(z);
    }

    internal static IStarlarkValue GetAttr(StarlarkThread? thread, IStarlarkValue x, string name)
    {
        if (x is not IHasAttrs hasAttr)
            throw new StarlarkEvalException($"{x.TypeName} has no .{name} field or method");

        string errMsg;
        try
        {
            var v = hasAttr is IHasAttrsWithThread hasAttrWithThread
                ? hasAttrWithThread.Attr(name, thread)
                : hasAttr.Attr(name);
            if (v is not null)
            {
                if (hasAttr is not IHasAttrsWithThread && v is StarlarkBuiltin { Receiver: not null })
                    ChargeAllocLimit(thread, AllocCost.ObjectHeaderBytes, name);
                return v is StarlarkInt vi ? CheckIntBits(thread, vi) : v;
            }
            errMsg = $"{x.TypeName} has no .{name} field or method";
        }
        catch (NoSuchAttrException ex)
        {
            errMsg = ex.Message;
        }

        var hint = Spell.Nearest(name, hasAttr.AttrNames());
        if (hint.Length > 0)
            errMsg = $"{errMsg} (did you mean .{hint}?)";

        throw new StarlarkEvalException(errMsg);
    }

    internal static void SetField(IStarlarkValue x, string name, IStarlarkValue y)
    {
        if (x is IHasSetField hasSet)
        {
            try
            {
                hasSet.SetField(name, y);
                return;
            }
            catch (NoSuchAttrException ex)
            {
                var hint = Spell.Nearest(name, hasSet.AttrNames());
                var suffix = hint.Length > 0 ? $" (did you mean .{hint}?)" : "";
                throw new StarlarkEvalException($"{ex.Message}{suffix}", ex);
            }
        }

        throw new StarlarkEvalException($"can't assign to .{name} field of {x.TypeName}");
    }

    internal static IStarlarkValue GetIndex(IStarlarkValue x, IStarlarkValue y) =>
        GetIndex(thread: null, x, y);

    internal static IStarlarkValue GetIndex(StarlarkThread? thread, IStarlarkValue x, IStarlarkValue y)
    {
        if (x is StarlarkDict dict)
        {
            if (!dict.Ht.TryLookup(y, out var z, thread))
                throw new StarlarkEvalException($"key {StarlarkValueOps.ToString(y, thread)} not in {x.TypeName}");
            return z;
        }

        if (x is IMapping mapping)
        {
            if (!mapping.TryGet(y, out var z))
                throw new StarlarkEvalException($"key {StarlarkValueOps.ToString(y, thread)} not in {x.TypeName}");
            return z;
        }

        if (x is IIndexable indexable)
        {
            var n = indexable.Len;
            int i;
            try
            {
                i = StarlarkInt.AsInt32(y);
            }
            catch (StarlarkEvalException ex)
            {
                throw new StarlarkEvalException($"{x.TypeName} index: {ex.Message}", ex);
            }

            var origI = i;
            if (i < 0)
                i += n;
            if (i < 0 || i >= n)
                throw OutOfRange(origI, n, x);

            var elem = indexable.Index(i);
            return elem is StarlarkInt ei ? CheckIntBits(thread, ei) : elem;
        }

        throw new StarlarkEvalException($"unhandled index operation {x.TypeName}[{y.TypeName}]", StarlarkErrorKind.TypeError);
    }

    private static StarlarkEvalException OutOfRange(int i, int n, IStarlarkValue x) =>
        n == 0
            ? new StarlarkEvalException($"index {i} out of range: empty {x.TypeName}")
            : new StarlarkEvalException($"{x.TypeName} index {i} out of range [{-n}:{n - 1}]");

    internal static void SetIndex(IStarlarkValue x, IStarlarkValue y, IStarlarkValue z) =>
        SetIndex(thread: null, x, y, z);

    internal static void SetIndex(StarlarkThread? thread, IStarlarkValue x, IStarlarkValue y, IStarlarkValue z)
    {
        if (x is StarlarkDict dict)
        {
            dict.SetKey(y, z, thread, "dict item assignment");
            return;
        }

        if (x is IHasSetKey hasSetKey)
        {
            hasSetKey.SetKey(y, z);
            return;
        }

        if (x is IHasSetIndex hasSetIndex)
        {
            var n = hasSetIndex.Len;
            var i = StarlarkInt.AsInt32(y);
            var origI = i;
            if (i < 0)
                i += n;
            if (i < 0 || i >= n)
                throw OutOfRange(origI, n, x);

            hasSetIndex.SetIndex(i, z);
            return;
        }

        throw new StarlarkEvalException($"{x.TypeName} value does not support item assignment", StarlarkErrorKind.TypeError);
    }

    internal static IStarlarkValue Slice(IStarlarkValue x, IStarlarkValue lo, IStarlarkValue hi, IStarlarkValue stepVal) =>
        Slice(thread: null, x, lo, hi, stepVal);

    internal static IStarlarkValue Slice(
        StarlarkThread? thread, IStarlarkValue x, IStarlarkValue lo, IStarlarkValue hi, IStarlarkValue stepVal)
    {
        if (x is not ISliceable sliceable)
            throw new StarlarkEvalException($"invalid slice operand {x.TypeName}", StarlarkErrorKind.TypeError);

        var n = sliceable.Len;
        var step = 1;
        if (stepVal is not StarlarkNone)
        {
            try
            {
                step = StarlarkInt.AsInt32(stepVal);
            }
            catch (StarlarkEvalException ex)
            {
                throw new StarlarkEvalException($"invalid slice step: {ex.Message}", ex);
            }
            if (step == 0)
                throw new StarlarkEvalException("zero is not a valid slice step");
        }

        int start, end;
        long resultLen;
        if (step > 0)
        {
            (start, end) = ComputeIndices(lo, hi, n);
            if (end < start)
                end = start;
            resultLen = end > start ? ((long)(end - start) + step - 1) / step : 0;
        }
        else
        {
            start = n - 1;
            try
            {
                AsIndex(lo, n, ref start);
            }
            catch (StarlarkEvalException ex)
            {
                throw new StarlarkEvalException($"invalid start index: {ex.Message}", ex);
            }
            if (start >= n)
                start = n - 1;

            end = -1;
            try
            {
                AsIndex(hi, n, ref end);
            }
            catch (StarlarkEvalException ex)
            {
                throw new StarlarkEvalException($"invalid end index: {ex.Message}", ex);
            }
            if (end < -1)
                end = -1;

            if (start < end)
                start = end;

            var absStep = -(long)step;
            resultLen = start > end ? ((long)(start - end) + absStep - 1) / absStep : 0;
        }

        if (thread is not null)
        {
            if (sliceable is StarlarkString or StarlarkBytes or StarlarkList or StarlarkTuple)
                thread.Step(StarlarkThread.BulkStepCost(resultLen));
            else
                thread.Step();

            var sliceBytes = sliceable switch
            {
                StarlarkString => AllocCost.StringBytes(resultLen),
                StarlarkBytes => AllocCost.BytesBytes(resultLen),
                StarlarkList => AllocCost.ListBytes(resultLen),
                StarlarkTuple => AllocCost.TupleBytes(resultLen),
                _ => AllocCost.ObjectHeaderBytes, // e.g., StarlarkRange is O(1)
            };
            thread.ChargeAlloc(sliceBytes, "slice");
        }

        return sliceable.Slice(start, end, step);
    }

    internal static (int Start, int End) ComputeIndices(IStarlarkValue? startVal, IStarlarkValue? endVal, int len)
    {
        var start = 0;
        try
        {
            AsIndex(startVal, len, ref start);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"invalid start index: {ex.Message}", ex);
        }
        start = Math.Clamp(start, 0, len);

        var end = len;
        try
        {
            AsIndex(endVal, len, ref end);
        }
        catch (StarlarkEvalException ex)
        {
            throw new StarlarkEvalException($"invalid end index: {ex.Message}", ex);
        }
        end = Math.Clamp(end, 0, len);

        return (start, end);
    }

    private static void AsIndex(IStarlarkValue? v, int len, ref int result)
    {
        if (v is not null && v is not StarlarkNone)
        {
            result = StarlarkInt.AsInt32(v);
            if (result < 0)
                result += len;
        }
    }

    internal static void SetArgs(
        IStarlarkValue?[] locals,
        StarlarkFunction fn,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs) =>
        SetArgs(thread: null, locals, fn, args, kwargs);

    internal static void SetArgs(
        StarlarkThread? thread,
        IStarlarkValue?[] locals,
        StarlarkFunction fn,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (fn.NumParams == 0)
        {
            var nActual = args.Len + kwargs.Count;
            if (nActual > 0)
                throw new StarlarkEvalException($"function {fn.Name} accepts no arguments ({nActual} given)");
            return;
        }

        var nParams = fn.NumParams;
        StarlarkDict? kwDict = null;
        if (fn.HasKwargs)
        {
            nParams--;
            ChargeAllocLimit(thread, AllocCost.HashTableBaseBytes, "kwargs");
            kwDict = new StarlarkDict();
            locals[nParams] = kwDict;
        }
        if (fn.HasVarargs)
        {
            nParams--;
        }

        var nonKwOnly = nParams - fn.NumKwonlyParams;

        var n = args.Len;
        if (args.Len > nonKwOnly)
        {
            if (!fn.HasVarargs)
            {
                var atMost = fn.Defaults.Len > fn.NumKwonlyParams ? "at most " : "";
                var plural = nonKwOnly == 1 ? "" : "s";
                throw new StarlarkEvalException(
                    $"function {fn.Name} accepts {atMost}{nonKwOnly} positional argument{plural} ({args.Len} given)");
            }
            n = nonKwOnly;
        }

        for (var i = 0; i < n; i++)
            locals[i] = args.Index(i);

        if (fn.HasVarargs)
        {
            var varargCount = args.Len - n;
            ChargeAllocLimit(thread, AllocCost.TupleBytes(varargCount), "varargs");
            var varargs = new IStarlarkValue[varargCount];
            for (var i = n; i < args.Len; i++)
                varargs[i - n] = args.Index(i);
            locals[nParams] = StarlarkTuple.FromOwned(varargs);
        }

        var paramBindings = fn.Info.Locals;
        foreach (var (k, v) in kwargs)
        {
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
                    throw new StarlarkEvalException($"function {fn.Name} got multiple values for parameter \"{k}\"");
                locals[idx] = v;
                continue;
            }

            if (kwDict is null)
                throw new StarlarkEvalException($"function {fn.Name} got an unexpected keyword argument {k}");

            var keyStr = StarlarkString.Of(k);
            if (!kwDict.SetKey(keyStr, v, thread, "kwargs"))
                throw new StarlarkEvalException($"function {fn.Name} got multiple values for parameter \"{k}\"");
        }

        if (n < nParams || fn.NumKwonlyParams > 0)
        {
            var m = nParams - fn.Defaults.Len;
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
                    var dflt = fn.Defaults.Index(i - m);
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
                    $"function {fn.Name} missing {missing.Count} argument{plural} ({string.Join(", ", missing)})");
            }
        }
    }

    internal static StarlarkString Interpolate(StarlarkThread? thread, StarlarkString format, IStarlarkValue x)
    {
        var span = format.Utf8Bytes;
        var buf = new List<byte>(Math.Min(span.Length + 16, 4096));
        var index = 0;
        var tuple = x as StarlarkTuple;
        var nArgs = tuple?.Len ?? 1;

        while (true)
        {
            var i = span.IndexOf((byte)'%');
            if (i < 0)
            {
                if (span.Length >= 64)
                    thread?.Step(StarlarkThread.BulkStepCost(span.Length));
                ChargeAllocLimit(thread, span.Length, "string interpolation");
                buf.AddRange(span);
                break;
            }

            thread?.Step(i >= 64 ? StarlarkThread.BulkStepCost(i) : 1UL);
            ChargeAllocLimit(thread, i, "string interpolation");
            buf.AddRange(span[..i]);
            span = span[(i + 1)..];

            if (!span.IsEmpty && span[0] == (byte)'%')
            {
                ChargeAllocLimit(thread, 1, "string interpolation");
                buf.Add((byte)'%');
                span = span[1..];
                continue;
            }

            IStarlarkValue arg;
            if (!span.IsEmpty && span[0] == (byte)'(')
            {
                span = span[1..];
                var j = span.IndexOf((byte)')');
                if (j < 0)
                    throw new StarlarkEvalException("incomplete format key");

                if (x is not IMapping dict)
                    throw new StarlarkEvalException("format requires a mapping");

                var keyVal = StarlarkString.FromUtf8Bytes(span[..j]);
                var found = dict is StarlarkDict starDict
                    ? starDict.Ht.TryLookup(keyVal, out arg, thread)
                    : dict.TryGet(keyVal, out arg);
                if (!found)
                    throw new StarlarkEvalException($"key not found: {keyVal.Value}");

                span = span[(j + 1)..];
            }
            else
            {
                if (index >= nArgs)
                    throw new StarlarkEvalException("not enough arguments for format string");
                arg = tuple is not null ? tuple.Index(index) : x;
            }

            if (span.IsEmpty)
                throw new StarlarkEvalException("incomplete format");

            var conv = span[0];
            switch (conv)
            {
                case (byte)'s':
                case (byte)'r':
                    if (conv == (byte)'s' && arg is StarlarkString sArg)
                    {
                        var argBytes = sArg.Utf8Bytes;
                        if (argBytes.Length >= 64)
                            thread?.Step(StarlarkThread.BulkStepCost(argBytes.Length));
                        ChargeAllocLimit(thread, argBytes.Length, "string interpolation");
                        buf.AddRange(argBytes);
                    }
                    else
                    {
                        AppendUtf8Checked(thread, buf, StarlarkValueOps.ToString(arg, thread));
                    }
                    break;

                case (byte)'d':
                case (byte)'i':
                case (byte)'o':
                case (byte)'x':
                case (byte)'X':
                    {
                        if (arg is StarlarkFloat fv &&
                            double.IsFinite(fv.Value) &&
                            fv.Value != 0.0 &&
                            thread is { MaxIntBits: > 0 })
                        {
                            var bits = Math.ILogB(fv.Value) + 1;
                            if (bits > thread.MaxIntBits)
                            {
                                throw new StarlarkEvalException(
                                    $"integer exceeds maximum bit length ({thread.MaxIntBits})",
                                    StarlarkErrorKind.IntegerLimitExceeded);
                            }
                        }

                        StarlarkInt intVal;
                        try
                        {
                            intVal = StarlarkInt.NumberToInt(arg);
                        }
                        catch (StarlarkEvalException ex)
                        {
                            throw new StarlarkEvalException($"%{(char)conv} format requires integer: {ex.Message}", ex);
                        }

                        intVal = arg is StarlarkInt
                            ? CheckIntBits(thread, intVal)
                            : CheckIntLimit(thread, intVal);

                        AppendUtf8Checked(thread, buf, FormatInt(thread, intVal, (char)conv));
                        break;
                    }

                case (byte)'e':
                case (byte)'f':
                case (byte)'g':
                case (byte)'E':
                case (byte)'F':
                case (byte)'G':
                    {
                        if (!StarlarkFloat.TryAsDouble(arg, out var fVal))
                            throw new StarlarkEvalException($"%{(char)conv} format requires float, not {arg.TypeName}");
                        var numBuf = new StringBuilder();
                        new StarlarkFloat(fVal).Format(numBuf, (char)conv);
                        AppendUtf8Checked(thread, buf, numBuf.ToString());
                        break;
                    }

                case (byte)'c':
                    switch (arg)
                    {
                        case StarlarkInt intChar:
                            {
                                int r;
                                try
                                {
                                    r = StarlarkInt.AsInt32(intChar);
                                }
                                catch (StarlarkEvalException)
                                {
                                    throw new StarlarkEvalException($"%c format requires a valid Unicode code point, got {intChar}");
                                }
                                if (r is < 0 or > 0x10FFFF)
                                    throw new StarlarkEvalException($"%c format requires a valid Unicode code point, got {intChar}");

                                var rune = r is >= 0xD800 and <= 0xDFFF ? Rune.ReplacementChar : new Rune(r);
                                Span<byte> utf8 = stackalloc byte[4];
                                var written = rune.EncodeToUtf8(utf8);
                                ChargeAllocLimit(thread, written, "string interpolation");
                                buf.AddRange(utf8[..written]);
                                break;
                            }
                        case StarlarkString strChar:
                            {
                                var bytes = strChar.Utf8Bytes;
                                var (_, sz) = StarlarkString.DecodeUtf8Rune(bytes);
                                if (bytes.Length == 0 || sz != bytes.Length)
                                    throw new StarlarkEvalException("%c format requires a single-character string");
                                ChargeAllocLimit(thread, bytes.Length, "string interpolation");
                                buf.AddRange(bytes);
                                break;
                            }
                        default:
                            throw new StarlarkEvalException($"%c format requires int or single-character string, not {arg.TypeName}");
                    }
                    break;

                default:
                    {
                        var (badCp, _) = StarlarkString.DecodeUtf8Rune(span);
                        var badChar = new Rune(badCp).ToString();
                        throw new StarlarkEvalException($"unknown conversion %{badChar}");
                    }
            }

            span = span[1..];
            index++;
        }

        if (index < nArgs && x is not IMapping)
            throw new StarlarkEvalException("too many arguments for format string");

        if (buf.Count == 0)
            return StarlarkString.Empty;

        ChargeAllocLimit(thread, AllocCost.StringBaseBytes, "string interpolation");
        return StarlarkString.FromUtf8Bytes(CollectionsMarshal.AsSpan(buf));
    }

    private static void AppendUtf8Checked(StarlarkThread? thread, List<byte> buf, ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
            return;

        var byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount >= 64)
            thread?.Step(StarlarkThread.BulkStepCost(byteCount));
        ChargeAllocLimit(thread, byteCount, "string interpolation");

        if (byteCount <= 256)
        {
            Span<byte> tmp = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(text, tmp);
            buf.AddRange(tmp);
        }
        else
        {
            var tmp = new byte[byteCount];
            Encoding.UTF8.GetBytes(text, tmp);
            buf.AddRange(tmp);
        }
    }

    private static string FormatInt(StarlarkThread? thread, StarlarkInt val, char conv)
    {
        var big = val.ToBigInteger();
        var sign = big.Sign < 0 ? "-" : "";
        var abs = BigInteger.Abs(big);
        var bitLen = abs.GetBitLength();

        if (conv is 'o' or 'x' or 'X')
        {
            var radix = conv == 'o' ? 8 : 16;
            if (bitLen > 64)
            {
                var estDigits = bitLen / (radix == 16 ? 4 : 3) + 2;
                CheckAllocLimit(thread, estDigits, "string interpolation");
            }
            return sign + ToRadix(thread, abs, radix, upper: conv == 'X');
        }

        if (bitLen > 64)
        {
            var estDigits = (long)Math.Ceiling(bitLen * 0.3010299956639812) + 2;
            CheckAllocLimit(thread, estDigits, "string interpolation");
            var words = (bitLen + 63) >> 6;
            thread?.Step(StarlarkThread.BulkStepCost(AllocCost.SaturatingMul(words, words), divisor: 16));
        }

        return big.ToString(CultureInfo.InvariantCulture);
    }

    private static string ToRadix(StarlarkThread? thread, BigInteger value, int radix, bool upper)
    {
        if (value.IsZero)
            return "0";

        var digits = upper ? "0123456789ABCDEF" : "0123456789abcdef";
        var chars = new List<char>(32);
        var cur = value;
        while (cur > 0)
        {
            thread?.Step(StarlarkThread.BulkStepCost(cur.GetBitLength()));
            cur = BigInteger.DivRem(cur, radix, out var rem);
            chars.Add(digits[(int)rem]);
        }
        chars.Reverse();
        return new string(CollectionsMarshal.AsSpan(chars));
    }
}