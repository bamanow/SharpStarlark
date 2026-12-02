using System;
using System.Threading;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Hosting;

/// <summary>
/// Immutable resource limits applied during lexing, parsing, name resolution, and dynamic module loading.
/// A value of <c>0</c> disables the corresponding cap (or uses the platform default for parse/resolve depth).
/// </summary>
public sealed record StarlarkCompilationLimits
{
    /// <summary>
    /// Permissive defaults for trusted embedding (matches historical <see cref="FileOptions.Default"/> behavior).
    /// </summary>
    public static StarlarkCompilationLimits DefaultMode { get; } = new();

    /// <summary>
    /// Tight finite compilation limits suitable for deterministic, cross-platform formula evaluation.
    /// <c>CreateStrictFormula</c> disables <c>FileOptions.ModuleLoading</c> completely; finite module-loading
    /// caps are still set as defense-in-depth if a host explicitly re-enables <c>ModuleLoading</c>.
    /// </summary>
    public static StarlarkCompilationLimits StrictFormulaMode { get; } = new()
    {
        MaxSourceBytes = 64 * 1024,
        MaxTokens = 16_384,
        MaxAstNodes = 8_192,
        MaxBindings = 1_024,
        MaxLiteralBytes = 32 * 1024,
        MaxIntLiteralDigits = 1_000,
        MaxParseDepth = 128,
        MaxResolveDepth = 128,
        MaxLoadedModules = 1,
        MaxLoadDepth = 1,
        MaxAggregateModuleSourceBytes = 64 * 1024,
    };

    /// <summary>
    /// Strict compilation and module-loading caps suitable for multi-tenant cloud execution.
    /// </summary>
    public static StarlarkCompilationLimits CloudMode { get; } = new()
    {
        MaxSourceBytes = 256 * 1024,
        MaxTokens = 50_000,
        MaxAstNodes = 25_000,
        MaxBindings = 4_096,
        MaxLiteralBytes = 64 * 1024,
        MaxIntLiteralDigits = 1_000,
        MaxParseDepth = 160,
        MaxResolveDepth = 160,
        MaxLoadedModules = 16,
        MaxLoadDepth = 8,
        MaxAggregateModuleSourceBytes = 1 * 1024 * 1024,
    };

    private int _maxSourceBytes;
    private int _maxTokens;
    private int _maxAstNodes;
    private int _maxBindings;
    private int _maxLiteralBytes;
    private int _maxIntLiteralDigits = FileOptions.DefaultMaxIntLiteralDigits;
    private int _maxParseDepth;
    private int _maxResolveDepth;
    private int _maxLoadedModules;
    private int _maxLoadDepth;
    private int _maxAggregateModuleSourceBytes;

    /// <summary>Maximum UTF-8 source byte length per compiled script or expression (<c>0</c> = unlimited).</summary>
    public int MaxSourceBytes
    {
        get => _maxSourceBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxSourceBytes = value;
        }
    }

    /// <summary>Maximum lexical tokens scanned per compilation unit (<c>0</c> = unlimited).</summary>
    public int MaxTokens
    {
        get => _maxTokens;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxTokens = value;
        }
    }

    /// <summary>Maximum AST nodes allocated per compilation unit (<c>0</c> = unlimited).</summary>
    public int MaxAstNodes
    {
        get => _maxAstNodes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxAstNodes = value;
        }
    }

    /// <summary>Maximum lexical bindings created during name resolution (<c>0</c> = unlimited).</summary>
    public int MaxBindings
    {
        get => _maxBindings;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxBindings = value;
        }
    }

    /// <summary>Maximum byte length of a single string or bytes literal (<c>0</c> = unlimited).</summary>
    public int MaxLiteralBytes
    {
        get => _maxLiteralBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxLiteralBytes = value;
        }
    }

    /// <summary>Maximum significant decimal digits (or equivalent bit length) in an integer literal (<c>0</c> = unlimited).</summary>
    public int MaxIntLiteralDigits
    {
        get => _maxIntLiteralDigits;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxIntLiteralDigits = value;
        }
    }

    /// <summary>
    /// Maximum parser recursion depth per compilation unit (<c>0</c> = platform default: 1000 desktop, 200 browser WASM).
    /// Set explicitly (or use <see cref="StrictFormulaMode"/> / <see cref="CloudMode"/>) for identical limits across server and browser.
    /// </summary>
    public int MaxParseDepth
    {
        get => _maxParseDepth;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxParseDepth = value;
        }
    }

    /// <summary>
    /// Maximum AST nesting depth during name resolution (<c>0</c> = platform default: 512 desktop, 200 browser WASM).
    /// Set explicitly (or use <see cref="StrictFormulaMode"/> / <see cref="CloudMode"/>) for identical limits across server and browser.
    /// </summary>
    public int MaxResolveDepth
    {
        get => _maxResolveDepth;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxResolveDepth = value;
        }
    }

    /// <summary>Maximum dynamic source modules loaded via <c>load()</c> per execution (<c>0</c> = unlimited).</summary>
    public int MaxLoadedModules
    {
        get => _maxLoadedModules;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxLoadedModules = value;
        }
    }

    /// <summary>Maximum transitive <c>load()</c> nesting depth per execution (<c>0</c> = unlimited).</summary>
    public int MaxLoadDepth
    {
        get => _maxLoadDepth;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxLoadDepth = value;
        }
    }

    /// <summary>Maximum total source bytes compiled across all dynamic <c>load()</c> calls in one execution (<c>0</c> = unlimited).</summary>
    public int MaxAggregateModuleSourceBytes
    {
        get => _maxAggregateModuleSourceBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxAggregateModuleSourceBytes = value;
        }
    }

    internal int? EffectiveParseDepth => _maxParseDepth > 0 ? _maxParseDepth : null;
    internal int? EffectiveResolveDepth => _maxResolveDepth > 0 ? _maxResolveDepth : null;

    internal int EffectiveIntLiteralDigits(int fileOptionLimit)
    {
        if (fileOptionLimit <= 0)
            return _maxIntLiteralDigits;
        if (_maxIntLiteralDigits <= 0)
            return fileOptionLimit;
        return Math.Min(fileOptionLimit, _maxIntLiteralDigits);
    }
}

/// <summary>
/// Immutable per-thread runtime resource limits snapshotted into each compiled <see cref="StarlarkProgram"/>.
/// </summary>
public sealed record StarlarkResourceLimits
{
    /// <summary>
    /// General-purpose defaults for trusted embedding.
    /// </summary>
    public static StarlarkResourceLimits DefaultMode { get; } = new();

    /// <summary>
    /// Bounded defaults tailored for deterministic per-row variable-data label evaluation.
    /// </summary>
    public static StarlarkResourceLimits StrictFormulaMode { get; } = new()
    {
        MaxSteps = 100_000,
        MaxAllocBytes = 4L * 1024 * 1024,
        MaxIntBits = 1_024,
        MaxCallStackDepth = 32,
        MaxCompareDepth = 10,
        MaxTraversalDepth = 64,
        MaxEvalDepth = 128,
    };

    /// <summary>
    /// Restrictive defaults intended for externally supplied scripts (pair with external worker/container memory limits).
    /// </summary>
    public static StarlarkResourceLimits CloudMode { get; } = new()
    {
        MaxSteps = 500_000,
        MaxAllocBytes = 16L * 1024 * 1024,
        MaxIntBits = 2_048,
        MaxCallStackDepth = 32,
        MaxCompareDepth = 10,
        MaxTraversalDepth = 64,
        MaxEvalDepth = 160,
    };

    private ulong _maxSteps = ulong.MaxValue;
    private long _maxAllocBytes = StarlarkThread.DefaultMaxAllocBytes;
    private int _maxIntBits;
    private int _maxCallStackDepth = 64;
    private int _maxCompareDepth = StarlarkThread.DefaultMaxCompareDepth;
    private int _maxTraversalDepth = StarlarkThread.DefaultMaxTraversalDepth;
    private int _maxEvalDepth = StarlarkThread.DefaultMaxEvalDepth;

    public ulong MaxSteps
    {
        get => _maxSteps;
        init => _maxSteps = value;
    }

    public long MaxAllocBytes
    {
        get => _maxAllocBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxAllocBytes = value;
        }
    }

    public int MaxIntBits
    {
        get => _maxIntBits;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxIntBits = value;
        }
    }

    public int MaxCallStackDepth
    {
        get => _maxCallStackDepth;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxCallStackDepth = value;
        }
    }

    public int MaxCompareDepth
    {
        get => _maxCompareDepth;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxCompareDepth = value;
        }
    }

    public int MaxTraversalDepth
    {
        get => _maxTraversalDepth;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxTraversalDepth = value;
        }
    }

    public int MaxEvalDepth
    {
        get => _maxEvalDepth;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxEvalDepth = value;
        }
    }

    /// <summary>
    /// Returns limits tightened by any per-execution overrides in <paramref name="options"/>.
    /// Per-execution options can only tighten the compiled program's policy, never silently relax it.
    /// </summary>
    internal StarlarkResourceLimits TightenWith(StarlarkExecutionOptions? options)
    {
        if (options is null)
            return this;

        var steps = options.MaxSteps.HasValue
            ? Math.Min(_maxSteps, options.MaxSteps.Value)
            : _maxSteps;

        var alloc = options.MaxAllocBytes.HasValue
            ? Math.Min(_maxAllocBytes, options.MaxAllocBytes.Value)
            : _maxAllocBytes;

        var intBits = _maxIntBits;
        if (options.MaxIntBits is { } optBits and > 0)
            intBits = _maxIntBits == 0 ? optBits : Math.Min(_maxIntBits, optBits);

        var callStack = options.MaxCallStackDepth.HasValue
            ? Math.Min(_maxCallStackDepth, options.MaxCallStackDepth.Value)
            : _maxCallStackDepth;

        var traversal = options.MaxTraversalDepth.HasValue
            ? Math.Min(_maxTraversalDepth, options.MaxTraversalDepth.Value)
            : _maxTraversalDepth;

        var evalDepth = options.MaxEvalDepth.HasValue
            ? Math.Min(_maxEvalDepth, options.MaxEvalDepth.Value)
            : _maxEvalDepth;

        if (steps == _maxSteps &&
            alloc == _maxAllocBytes &&
            intBits == _maxIntBits &&
            callStack == _maxCallStackDepth &&
            traversal == _maxTraversalDepth &&
            evalDepth == _maxEvalDepth)
        {
            return this;
        }

        return this with
        {
            MaxSteps = steps,
            MaxAllocBytes = alloc,
            MaxIntBits = intBits,
            MaxCallStackDepth = callStack,
            MaxTraversalDepth = traversal,
            MaxEvalDepth = evalDepth,
        };
    }
}

/// <summary>
/// Immutable per-thread library limits for <c>json</c>, <c>text</c>, and <c>number</c> built-ins.
/// </summary>
public sealed record StarlarkLibraryLimits
{
    public static StarlarkLibraryLimits DefaultMode { get; } = new();

    public static StarlarkLibraryLimits StrictFormulaMode { get; } = new()
    {
        JsonMaxDepth = 32,
        JsonMaxOutputLength = 256 * 1024,
        TextMaxPadWidth = 1_024,
        NumberMaxWidth = 1_024,
        NumberMaxDecimals = 28,
        NumberMaxDigits = 128,
    };

    public static StarlarkLibraryLimits CloudMode { get; } = new()
    {
        JsonMaxDepth = 32,
        JsonMaxOutputLength = 1 * 1024 * 1024,
        TextMaxPadWidth = 2_048,
        NumberMaxWidth = 2_048,
        NumberMaxDecimals = 50,
        NumberMaxDigits = 256,
    };

    private int? _jsonMaxDepth;
    private int? _jsonMaxOutputLength;
    private int? _textMaxPadWidth;
    private int? _numberMaxWidth;
    private int? _numberMaxDecimals;
    private int? _numberMaxDigits;

    public int? JsonMaxDepth
    {
        get => _jsonMaxDepth;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.Value);
            _jsonMaxDepth = value;
        }
    }

    public int? JsonMaxOutputLength
    {
        get => _jsonMaxOutputLength;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.Value);
            _jsonMaxOutputLength = value;
        }
    }

    public int? TextMaxPadWidth
    {
        get => _textMaxPadWidth;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegative(value.Value);
            _textMaxPadWidth = value;
        }
    }

    public int? NumberMaxWidth
    {
        get => _numberMaxWidth;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegative(value.Value);
            _numberMaxWidth = value;
        }
    }

    public int? NumberMaxDecimals
    {
        get => _numberMaxDecimals;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegative(value.Value);
            _numberMaxDecimals = value;
        }
    }

    public int? NumberMaxDigits
    {
        get => _numberMaxDigits;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.Value);
            _numberMaxDigits = value;
        }
    }
}

/// <summary>
/// Per-execution cancellation, cooperative timeout, and tightening-only limit overrides passed to
/// <see cref="StarlarkProgram"/> and <see cref="StarlarkEnvironment"/> execution methods.
/// </summary>
public sealed record StarlarkExecutionOptions
{
    public static StarlarkExecutionOptions Default { get; } = new();

    private TimeSpan? _timeout;
    private long? _maxAllocBytes;
    private int? _maxIntBits;
    private int? _maxCallStackDepth;
    private int? _maxTraversalDepth;
    private int? _maxEvalDepth;

    /// <summary>Cooperative cancellation token checked via zero-overhead registration on <see cref="StarlarkThread"/>.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Optional cooperative execution timeout. Enforced via monotonic deadline polling in addition to
    /// timer cancellation so timeouts remain effective on single-threaded browser WebAssembly.
    /// Cannot forcibly interrupt arbitrary blocking CLR host methods; pair with process/container isolation
    /// for untrusted multi-tenant workloads.
    /// </summary>
    public TimeSpan? Timeout
    {
        get => _timeout;
        init
        {
            if (value.HasValue && value.Value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(Timeout), value, "Timeout must be positive.");
            _timeout = value;
        }
    }

    /// <summary>Optional tighter execution step limit for this call.</summary>
    public ulong? MaxSteps { get; init; }

    /// <summary>Optional tighter estimated cumulative allocation budget (bytes) for this call.</summary>
    public long? MaxAllocBytes
    {
        get => _maxAllocBytes;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.Value);
            _maxAllocBytes = value;
        }
    }

    /// <summary>Optional tighter arbitrary-precision integer bit-length cap for this call.</summary>
    public int? MaxIntBits
    {
        get => _maxIntBits;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegative(value.Value);
            _maxIntBits = value;
        }
    }

    /// <summary>Optional tighter call-stack depth cap for this call.</summary>
    public int? MaxCallStackDepth
    {
        get => _maxCallStackDepth;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.Value);
            _maxCallStackDepth = value;
        }
    }

    /// <summary>Optional tighter traversal/marshaling nesting depth cap for this call.</summary>
    public int? MaxTraversalDepth
    {
        get => _maxTraversalDepth;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.Value);
            _maxTraversalDepth = value;
        }
    }

    /// <summary>Optional tighter AST evaluation recursion depth cap for this call.</summary>
    public int? MaxEvalDepth
    {
        get => _maxEvalDepth;
        init
        {
            if (value.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.Value);
            _maxEvalDepth = value;
        }
    }
}