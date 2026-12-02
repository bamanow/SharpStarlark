using SharpStarlark.Lib;
using SharpStarlark.Resolve;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text;
using System.Threading;

namespace SharpStarlark.Hosting;

/// <summary>
/// Fluent host configuration and execution entry point for embedding Starlark in C# applications.
/// <para>
/// <b>Thread-safety &amp; ownership contract:</b> <see cref="StarlarkEnvironment"/> is a mutable builder
/// and must not be modified concurrently. Mutable <see cref="IStarlarkValue"/> graphs belong to a single
/// thread until <see cref="IStarlarkValue.Freeze"/> completes. Registering values via <see cref="WithGlobalRaw"/>
/// or <see cref="WithModule(string, StringDict)"/> freezes the supplied value graphs in place.
/// Compiled <see cref="StarlarkProgram"/> instances snapshot configuration and frozen globals and may be
/// executed concurrently across threads provided all host delegates, providers, shared
/// <see cref="StarlarkHostObject"/> instances are thread-safe, and any raw per-execution overrides shared
/// across concurrent calls have already completed <see cref="IStarlarkValue.Freeze"/> beforehand.
/// </para>
/// </summary>
public sealed class StarlarkEnvironment
{
    private readonly StringDict _predeclared = new();
    private readonly Dictionary<string, Func<StarlarkHostObject>> _hostFactories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StringDict> _modules = new(StringComparer.Ordinal);
    private readonly List<string> _extensionIdentifiers = [];
    private Func<string, int, CancellationToken, long?, (string Path, string Source)?>? _fileResolver;
    private Func<DateTimeOffset>? _clock;
    private bool _disableClock;
    private TimeZoneInfo? _defaultTimeZone;
    private Func<string, TimeZoneInfo?>? _timeZoneLoader;
    private Action<StarlarkThread, string>? _print;
    private FileOptions _fileOptions = FileOptions.Default;
    private IStarlarkBackend _backend = StarlarkEval.DefaultBackend;
    private bool _exportOnly = true;
    private bool _validateRawOverrides;
    private StarlarkDecimalMode _decimalMode = StarlarkDecimalMode.Float;
    private string _profileIdentifier = StarlarkEngineInfo.DefaultProfileIdentifier;
    private bool _presetManagedProfile;
    private bool _stdxRegistered;
    private StdxModules _stdxModules;
    private bool _stdxPredeclared;
    private bool _stdlibRegistered;
    private bool? _stdlibPredeclare;
    private bool _stdlibTimeEligible;
    private bool _stdlibMathEligible;
    private bool _stdlibJsonEligible;

    private StarlarkCompilationLimits _compilationLimits = StarlarkCompilationLimits.DefaultMode;
    private StarlarkResourceLimits _resourceLimits = StarlarkResourceLimits.DefaultMode;
    private StarlarkLibraryLimits _libraryLimits = StarlarkLibraryLimits.DefaultMode;

    /// <summary>
    /// Creates an environment preconfigured for deterministic, paranoidal uses cases
    /// label expressions: lossless <see cref="StarlarkDecimalMode.String"/>, strict Starlark syntax
    /// (no <c>load()</c>, <c>while</c>, recursion, or top-level control flow), UTC default timezone,
    /// disabled wall clock until explicitly supplied via <see cref="WithClock"/>, deep raw-override validation,
    /// and tight compilation/execution/library caps (<see cref="StarlarkEngineInfo.StrictFormulaProfileIdentifier"/>).
    /// </summary>
    public static StarlarkEnvironment CreateStrictFormula()
    {
        var env = new StarlarkEnvironment()
            .WithExportOnly(true)
            .WithValidateRawOverrides(true)
            .WithDecimalMode(StarlarkDecimalMode.String)
            .WithDefaultTimeZone(TimeZoneInfo.Utc)
            .WithoutClock()
            .WithFileOptions(new FileOptions
            {
                Set = false,
                While = false,
                TopLevelControl = false,
                GlobalReassign = false,
                LoadBindsGlobally = false,
                ModuleLoading = false,
                Recursion = false,
                MaxIntLiteralDigits = StarlarkCompilationLimits.StrictFormulaMode.MaxIntLiteralDigits,
            })
            .WithCompilationLimits(StarlarkCompilationLimits.StrictFormulaMode)
            .WithResourceLimits(StarlarkResourceLimits.StrictFormulaMode)
            .WithLibraryLimits(StarlarkLibraryLimits.StrictFormulaMode)
            .WithProfileIdentifier(StarlarkEngineInfo.StrictFormulaProfileIdentifier);
        env._presetManagedProfile = true;
        return env;
    }

    /// <summary>
    /// Creates an environment preconfigured with strict compilation, execution, and library limits,
    /// UTC default timezone, disabled wall clock, and deep raw-override validation for multi-tenant cloud workloads
    /// (<see cref="StarlarkEngineInfo.RestrictedCloudProfileIdentifier"/>).
    /// Pair with external worker/container memory and CPU isolation for arbitrary untrusted scripts.
    /// </summary>
    public static StarlarkEnvironment CreateRestrictedCloud()
    {
        var env = new StarlarkEnvironment()
            .WithExportOnly(true)
            .WithValidateRawOverrides(true)
            .WithDefaultTimeZone(TimeZoneInfo.Utc)
            .WithoutClock()
            .WithFileOptions(new FileOptions
            {
                Set = true,
                While = false,
                TopLevelControl = false,
                GlobalReassign = false,
                LoadBindsGlobally = false,
                ModuleLoading = true,
                Recursion = false,
                MaxIntLiteralDigits = StarlarkCompilationLimits.CloudMode.MaxIntLiteralDigits,
            })
            .WithCompilationLimits(StarlarkCompilationLimits.CloudMode)
            .WithResourceLimits(StarlarkResourceLimits.CloudMode)
            .WithLibraryLimits(StarlarkLibraryLimits.CloudMode)
            .WithProfileIdentifier(StarlarkEngineInfo.RestrictedCloudProfileIdentifier);
        env._presetManagedProfile = true;
        return env;
    }

    private sealed record EnvironmentSnapshot(
        FrozenDictionary<string, IStarlarkValue> Predeclared,
        FrozenDictionary<string, Func<StarlarkHostObject>> HostFactories,
        FrozenDictionary<string, StringDict> Modules,
        IReadOnlyList<string> ExtensionIdentifiers,
        string? UnverifiedHostError);

    private EnvironmentSnapshot? _cachedSnapshot;

    private void InvalidateSnapshot() => _cachedSnapshot = null;

    private void ClearStdlibEligibility(string name)
    {
        switch (name)
        {
            case "time": _stdlibTimeEligible = false; break;
            case "math": _stdlibMathEligible = false; break;
            case "json": _stdlibJsonEligible = false; break;
        }
    }

    private void SetPredeclared(string name, IStarlarkValue value)
    {
        InvalidateSnapshot();
        ClearStdlibEligibility(name);
        _hostFactories.Remove(name);
        _predeclared[name] = value;
    }

    /// <summary>
    /// Sets an explicit semantic execution profile identifier (e.g. <c>"strict-formula/1.0"</c>) recorded in
    /// <see cref="GetExecutionContract"/> and <see cref="StarlarkProgram.ExecutionContract"/>.
    /// </summary>
    public StarlarkEnvironment WithProfileIdentifier(string profileIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileIdentifier);
        _profileIdentifier = profileIdentifier;
        _presetManagedProfile = false;
        return this;
    }

    /// <summary>
    /// Records a domain extension semantic identifier (for example, <c>"varlabel/1.0"</c>) in
    /// <see cref="GetExecutionContract"/> and <see cref="StarlarkProgram.ExecutionContract"/>.
    /// </summary>
    public StarlarkEnvironment WithExtensionIdentifier(string extensionIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionIdentifier);
        for (var i = 0; i < _extensionIdentifiers.Count; i++)
        {
            if (string.Equals(_extensionIdentifiers[i], extensionIdentifier, StringComparison.Ordinal))
                return this;
        }

        InvalidateSnapshot();
        _extensionIdentifiers.Add(extensionIdentifier);
        return this;
    }

    /// <summary>
    /// Returns an immutable <see cref="StarlarkExecutionContract"/> describing this environment's
    /// current semantic engine, extension, profile, decimal, timezone, and clock configuration.
    /// </summary>
    public StarlarkExecutionContract GetExecutionContract()
    {
        var snap = GetOrCreateSnapshot();
        return BuildExecutionContract(
            _profileIdentifier,
            _stdxRegistered,
            _stdxModules,
            _stdxPredeclared,
            snap.ExtensionIdentifiers,
            _decimalMode,
            _defaultTimeZone,
            _disableClock,
            _clock);
    }

    internal static IReadOnlyList<string> FormatStdxModuleList(bool stdxRegistered, StdxModules modules)
    {
        if (!stdxRegistered || modules == StdxModules.None)
            return [];
        if (modules == StdxModules.All)
            return StarlarkExecutionContract.AllStdxModuleNames;

        var list = new List<string>(6);
        if ((modules & StdxModules.Text) != 0) list.Add("text");
        if ((modules & StdxModules.Number) != 0) list.Add("number");
        if ((modules & StdxModules.Date) != 0) list.Add("date");
        if ((modules & StdxModules.Checksum) != 0) list.Add("checksum");
        if ((modules & StdxModules.Base64) != 0) list.Add("base64");
        if ((modules & StdxModules.Csv) != 0) list.Add("csv");
        return Array.AsReadOnly(list.ToArray());
    }

    internal static StarlarkExecutionContract BuildExecutionContract(
        string profileIdentifier,
        bool stdxRegistered,
        StdxModules stdxModules,
        bool stdxPredeclared,
        IReadOnlyList<string> domainExtensions,
        StarlarkDecimalMode decimalMode,
        TimeZoneInfo? defaultTimeZone,
        bool disableClock,
        Func<DateTimeOffset>? clock) =>
        new()
        {
            ExpressionEngine = StarlarkEngineInfo.EngineIdentifier,
            StandardExtensions = stdxRegistered ? StarlarkEngineInfo.StdxIdentifier : null,
            StandardExtensionModules = FormatStdxModuleList(stdxRegistered, stdxModules),
            StandardExtensionsPredeclared = stdxRegistered && stdxPredeclared,
            DomainExtensions = domainExtensions,
            ExecutionProfile = profileIdentifier,
            DecimalMode = decimalMode == StarlarkDecimalMode.String ? "string" : "float",
            TimeZone = defaultTimeZone is null
                ? "local"
                : (defaultTimeZone == TimeZoneInfo.Utc ? "UTC" : defaultTimeZone.Id),
            ClockPolicy = disableClock ? "disabled" : (clock is not null ? "custom" : "system"),
        };

    /// <summary>
    /// Registers the standard Starlark library modules (<c>time</c>, <c>math</c>, <c>json</c>)
    /// for <c>load()</c> and adds <c>struct</c> and <c>module</c> constructors to predeclared globals.
    /// <para>
    /// When <paramref name="predeclareModules"/> is <c>null</c> (default), <c>time</c>, <c>math</c>, and <c>json</c>
    /// are automatically predeclared as globals whenever <see cref="FileOptions.ModuleLoading"/> is <c>false</c>
    /// at compilation/execution time (independent of whether <see cref="WithFileOptions"/> is called before or after
    /// this method).
    /// </para>
    /// </summary>
    public StarlarkEnvironment WithStandardLibraries(bool? predeclareModules = null)
    {
        InvalidateSnapshot();
        SetPredeclared("struct", new StarlarkBuiltin("struct", StructModule.Make));
        SetPredeclared("module", new StarlarkBuiltin("module", StructModule.MakeModule));

        RegisterModuleAliases("time", TimeModule.Module);
        RegisterModuleAliases("math", MathModule.Module);
        RegisterModuleAliases("json", JsonModule.Module);

        _predeclared.Remove("time");
        _predeclared.Remove("math");
        _predeclared.Remove("json");
        _hostFactories.Remove("time");
        _hostFactories.Remove("math");
        _hostFactories.Remove("json");

        _stdlibRegistered = true;
        _stdlibPredeclare = predeclareModules;
        _stdlibTimeEligible = true;
        _stdlibMathEligible = true;
        _stdlibJsonEligible = true;

        return this;
    }

    private static readonly FileOptions TrustedStarFileDefaultOptions = new()
    {
        Set = true,
        While = true,
        TopLevelControl = true,
        GlobalReassign = false,
        LoadBindsGlobally = false,
        ModuleLoading = true,
        Recursion = false,
    };

    /// <summary>
    /// Registers the unified flat <c>stdx</c> extension module containing the selected
    /// <paramref name="modules"/> (defaulting to <see cref="StdxModules.All"/>) for <c>load("stdx", "stdx")</c>
    /// / <c>load("stdx.star", "stdx")</c>, and optionally predeclares <c>stdx</c> as a global
    /// (default <c>true</c>) so expressions can call <c>stdx.*</c> without <c>load()</c>.
    /// </summary>
    public StarlarkEnvironment WithStdx(StdxModules modules = StdxModules.All, bool predeclare = true)
    {
        var stdx = StdxBuiltins.CreateModule(modules);
        _stdxRegistered = true;
        _stdxModules = modules;
        _stdxPredeclared = predeclare;
        RegisterNamespaceModuleCore("stdx", stdx, predeclare);
        return this;
    }

    /// <summary>
    /// Applies a reusable <see cref="IStarlarkExtension"/> (C# built-ins, namespace modules,
    /// host types, or trusted <c>.star</c> libraries) to this environment, recording any
    /// <see cref="IStarlarkExtension.SemanticIdentifier"/> in <see cref="GetExecutionContract"/>.
    /// </summary>
    public StarlarkEnvironment WithExtension(IStarlarkExtension extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        extension.Register(this);
        if (!string.IsNullOrWhiteSpace(extension.SemanticIdentifier))
            WithExtensionIdentifier(extension.SemanticIdentifier);
        return this;
    }

    /// <summary>
    /// Instantiates <typeparamref name="TExtension"/> and applies its registrations to this environment.
    /// </summary>
    public StarlarkEnvironment WithExtension<TExtension>()
        where TExtension : IStarlarkExtension, new() =>
        WithExtension(new TExtension());

    /// <summary>
    /// Registers a frozen namespace module under <paramref name="prefix"/> for <c>load("<paramref name="prefix"/>", "<paramref name="prefix"/>")</c>
    /// and <c>load("<paramref name="prefix"/>.star", "<paramref name="prefix"/>")</c>, and optionally predeclares
    /// <paramref name="prefix"/> as a global (default <c>true</c>) so scripts can call <c><paramref name="prefix"/>.*</c> directly.
    /// When <paramref name="merge"/> is <c>true</c>, merges exported attributes with any existing namespace module registered under <paramref name="prefix"/>.
    /// </summary>
    public StarlarkEnvironment WithNamespaceModule(string prefix, IHasAttrs module, bool predeclare = true, bool merge = false)
    {
        StarlarkModuleBuilder.ValidateIdentifier(prefix, nameof(prefix));
        ArgumentNullException.ThrowIfNull(module);

        if (_exportOnly)
            ValidateNoPermissiveHostObjects(module, $"WithNamespaceModule('{prefix}')");

        IHasAttrs effectiveModule;
        if (merge)
        {
            var members = ExtractExistingNamespaceMembers(prefix);
            if (module is StarlarkLibModule libMod)
            {
                foreach (var (k, v) in libMod.Members)
                {
                    v.Freeze();
                    members[k] = v;
                }
            }
            else
            {
                foreach (var attr in module.AttrNames())
                {
                    var val = module.Attr(attr);
                    if (val is not null)
                    {
                        val.Freeze();
                        members[attr] = val;
                    }
                }
            }

            var merged = new StarlarkLibModule(prefix, members);
            merged.Freeze();
            effectiveModule = merged;
        }
        else
        {
            module.Freeze();
            effectiveModule = module;
        }

        RegisterNamespaceModuleCore(prefix, effectiveModule, predeclare);
        return this;
    }

    /// <summary>
    /// Builds a frozen C# namespace module via <see cref="StarlarkModuleBuilder"/> and registers it under
    /// <paramref name="prefix"/> for both <c><paramref name="prefix"/>.*</c> access (when <paramref name="predeclare"/> is <c>true</c>)
    /// and <c>load("<paramref name="prefix"/>", "<paramref name="prefix"/>")</c>.
    /// </summary>
    public StarlarkEnvironment WithNamespaceModule(string prefix, Action<StarlarkModuleBuilder> configure, bool predeclare = true, bool merge = false)
    {
        StarlarkModuleBuilder.ValidateIdentifier(prefix, nameof(prefix));
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new StarlarkModuleBuilder(prefix);
        configure(builder);
        return WithNamespaceModule(prefix, builder.Build(), predeclare, merge);
    }

    /// <summary>
    /// Compiles, executes, and freezes a trusted Starlark library source string once at configuration time,
    /// exposing all public top-level symbols (names not starting with <c>'_'</c>) under <paramref name="prefix"/>
    /// (e.g. <c><paramref name="prefix"/>.my_func(...)</c> and <c>load("<paramref name="prefix"/>", "<paramref name="prefix"/>")</c>).
    /// <para>
    /// Can be chained across distinct prefixes (later files can call earlier predeclared/loadable prefixes)
    /// and chained multiple times with the same <paramref name="prefix"/> (merging public symbols when
    /// <paramref name="merge"/> is <c>true</c>, the default). At runtime, functions defined in the trusted
    /// <c>.star</c> file execute on the caller's <see cref="StarlarkThread"/> and honor all caller step,
    /// memory, stack, integer, and timeout budgets. Because trusted <c>.star</c> files execute once at
    /// configuration time, per-execution <see cref="WithHostObjectFactory"/> bindings are not in scope here
    /// (pass per-row/per-request host objects as function parameters instead).
    /// </para>
    /// </summary>
    public StarlarkEnvironment WithTrustedStarFile(string prefix, string starFileContents, bool predeclare = true, bool merge = true, FileOptions? fileOptions = null, string? filename = null)
    {
        StarlarkModuleBuilder.ValidateIdentifier(prefix, nameof(prefix));
        ArgumentNullException.ThrowIfNull(starFileContents);

        var envSnap = GetOrCreateSnapshot();
        var predeclaredSnapshot = envSnap.Predeclared;
        var factoriesSnapshot = envSnap.HostFactories;
        var modulesSnapshot = envSnap.Modules;
        var effectiveOptions = fileOptions ?? TrustedStarFileDefaultOptions;
        var effectiveFilename = string.IsNullOrWhiteSpace(filename) ? $"{prefix}.star" : filename;
        var backendSnapshot = _backend;

        CompiledFile compiled;
        try
        {
            compiled = StarlarkEval.CompileFileInternal(
                effectiveFilename,
                starFileContents,
                predeclaredSnapshot.ContainsKey,
                effectiveOptions,
                backendSnapshot,
                StarlarkCompilationLimits.DefaultMode,
                cancellationToken: default,
                deadlineTimestamp: null);
        }
        catch (ResolveException ex) when (factoriesSnapshot.Count > 0)
        {
            foreach (var err in ex.Errors)
            {
                const string UndefinedPrefix = "undefined: ";
                if (!err.Msg.StartsWith(UndefinedPrefix, StringComparison.Ordinal))
                    continue;

                var rest = err.Msg.AsSpan(UndefinedPrefix.Length);
                var spaceIdx = rest.IndexOf(' ');
                var identName = (spaceIdx >= 0 ? rest[..spaceIdx] : rest).ToString();
                if (factoriesSnapshot.ContainsKey(identName))
                {
                    throw new InvalidOperationException(
                        $"WithTrustedStarFile('{prefix}') in '{effectiveFilename}' ({err.Pos}) cannot reference " +
                        $"per-execution WithHostObjectFactory binding '{identName}' directly because trusted .star files " +
                        $"are evaluated and frozen once at configuration time. Pass '{identName}' as a function argument " +
                        $"from caller scripts, or register a thread-safe host instance via WithHostObject(..., threadSafe: true).",
                        ex);
                }
            }
            throw;
        }

        var initThread = new StarlarkThread
        {
            Name = effectiveFilename,
            Print = _print,
            Config = new StarlarkThreadConfig
            {
                JsonMaxDepth = _libraryLimits.JsonMaxDepth,
                JsonMaxOutputLength = _libraryLimits.JsonMaxOutputLength,
                TextMaxPadWidth = _libraryLimits.TextMaxPadWidth,
                NumberMaxWidth = _libraryLimits.NumberMaxWidth,
                NumberMaxDecimals = _libraryLimits.NumberMaxDecimals,
                NumberMaxDigits = _libraryLimits.NumberMaxDigits,
                DecimalMode = _decimalMode,
                Clock = _disableClock ? null : _clock,
                DisableClock = _disableClock,
                DefaultTimeZone = _defaultTimeZone,
                TimeZoneLoader = _timeZoneLoader,
            },
        };

        var hasLoads = false;
        foreach (var stmt in compiled.File.Stmts)
        {
            if (stmt is LoadStmt)
            {
                hasLoads = true;
                break;
            }
        }

        if (hasLoads)
        {
            var loadedCache = new Dictionary<string, StringDict>(modulesSnapshot.Count, StringComparer.Ordinal);
            foreach (var (modName, modExports) in modulesSnapshot)
                loadedCache[modName] = modExports;

            var inProgress = new HashSet<string>(StringComparer.Ordinal);
            initThread.Load = (t, moduleName) =>
            {
                if (loadedCache.TryGetValue(moduleName, out var cached))
                    return cached;

                if (!inProgress.Add(moduleName))
                    throw new StarlarkEvalException($"cycle in load graph involving {moduleName}");

                try
                {
                    var resolved = _fileResolver?.Invoke(moduleName, 0, default, null)
                                   ?? throw new StarlarkEvalException($"cannot load {moduleName}");

                    var childPredeclared = new StringDict(predeclaredSnapshot.Count);
                    foreach (var (k, v) in predeclaredSnapshot)
                        childPredeclared[k] = v;

                    var loaded = StarlarkEval.ExecFileInternal(
                        t,
                        resolved.Path,
                        resolved.Source,
                        childPredeclared,
                        effectiveOptions,
                        backendSnapshot,
                        StarlarkCompilationLimits.DefaultMode,
                        cancellationToken: default);
                    loaded.Freeze();
                    loadedCache[moduleName] = loaded;
                    return loaded;
                }
                finally
                {
                    inProgress.Remove(moduleName);
                }
            };
        }

        var globals = StarlarkEval.ExecCompiledFile(initThread, compiled, predeclaredSnapshot, backendSnapshot);

        var members = merge
            ? ExtractExistingNamespaceMembers(prefix)
            : new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal);

        foreach (var (name, val) in globals)
        {
            if (name.Length == 0 || name[0] == '_')
                continue;

            if (_exportOnly)
                ValidateNoPermissiveHostObjects(val, $"WithTrustedStarFile('{prefix}').{name}");

            val.Freeze();
            members[name] = val;
        }

        var builtModule = new StarlarkLibModule(prefix, members);
        builtModule.Freeze();
        RegisterNamespaceModuleCore(prefix, builtModule, predeclare);
        return this;
    }

    /// <summary>
    /// Configures the default <c>exportOnly</c> policy for subsequent host registrations
    /// (<see cref="WithGlobal"/>, <see cref="WithGlobalRaw"/>, <see cref="WithFunction"/>,
    /// <see cref="WithHostObject"/>, <see cref="WithHostObjectFactory"/>, <see cref="WithStruct"/>)
    /// and for <see cref="StarlarkProgram"/> instances compiled afterward.
    /// Defaults to <c>true</c> so only members marked with <see cref="StarlarkExportAttribute"/> are exposed.
    /// </summary>
    public StarlarkEnvironment WithExportOnly(bool exportOnly = true)
    {
        if (_presetManagedProfile && !exportOnly)
        {
            _profileIdentifier = StarlarkEngineInfo.CustomProfileIdentifier;
            _presetManagedProfile = false;
        }
        _exportOnly = exportOnly;
        return this;
    }

    /// <summary>
    /// Configures whether per-execution raw overrides passed to <see cref="StarlarkProgram.ExecuteRaw"/>,
    /// <see cref="StarlarkProgram.EvalRaw(IReadOnlyDictionary{string, IStarlarkValue}, StarlarkExecutionOptions?)"/>,
    /// <see cref="StarlarkProgram.Execute(StarlarkRowBuffer, StarlarkExecutionOptions?)"/>, and
    /// <see cref="StarlarkProgram.EvalWithRaw{T}"/> recursively validate nested containers for
    /// <c>MaxIntBits</c> and <c>exportOnly</c> host-object policy.
    /// Defaults to <c>false</c> for zero-overhead trusted AOT embedding; enabled automatically in
    /// <see cref="CreateStrictFormula"/> and <see cref="CreateRestrictedCloud"/>.
    /// </summary>
    public StarlarkEnvironment WithValidateRawOverrides(bool validate = true)
    {
        if (_presetManagedProfile && !validate)
        {
            _profileIdentifier = StarlarkEngineInfo.CustomProfileIdentifier;
            _presetManagedProfile = false;
        }
        _validateRawOverrides = validate;
        return this;
    }

    /// <summary>
    /// Configures how .NET <see cref="decimal"/> values are marshaled into Starlark for subsequent
    /// registrations (<see cref="WithGlobal"/>, <see cref="WithStruct"/>) and for <see cref="StarlarkProgram"/>
    /// instances compiled afterward (including per-execution overrides, <see cref="StarlarkRowBuffer"/>,
    /// host object members, and delegate returns).
    /// Defaults to <see cref="StarlarkDecimalMode.Float"/>.
    /// </summary>
    public StarlarkEnvironment WithDecimalMode(StarlarkDecimalMode decimalMode)
    {
        if (!Enum.IsDefined(decimalMode))
            throw new ArgumentOutOfRangeException(nameof(decimalMode));
        if (_presetManagedProfile && _decimalMode != decimalMode)
        {
            _profileIdentifier = StarlarkEngineInfo.CustomProfileIdentifier;
            _presetManagedProfile = false;
        }
        _decimalMode = decimalMode;
        return this;
    }

    /// <summary>
    /// Registers a predeclared <see cref="IStarlarkValue"/> global without reflection.
    /// This overload is completely trim- and AOT-compatible.
    /// <para>
    /// <b>Ownership:</b> <paramref name="value"/> must not be mutated or frozen concurrently by another thread
    /// while this method runs. Calling this method transitively calls <see cref="IStarlarkValue.Freeze"/> on
    /// <paramref name="value"/> in place, permanently making any mutable Starlark containers immutable.
    /// While <c>exportOnly</c> is enabled, any permissive <see cref="StarlarkHostObject"/> anywhere in
    /// <paramref name="value"/>'s object graph is rejected.
    /// </para>
    /// </summary>
    public StarlarkEnvironment WithGlobalRaw(string name, IStarlarkValue value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);

        if (_exportOnly)
            ValidateNoPermissiveHostObjects(value, $"WithGlobalRaw('{name}')");

        value.Freeze();
        SetPredeclared(name, value);
        return this;
    }

    /// <summary>
    /// Registers a frozen immutable Starlark <c>struct</c> constructed from raw <see cref="IStarlarkValue"/>
    /// fields as a predeclared global without reflection (trim- and NativeAOT-compatible).
    /// </summary>
    public StarlarkEnvironment WithStructRaw(
        string name,
        IReadOnlyDictionary<string, IStarlarkValue> fields,
        string constructorName = "struct")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(fields);
        var st = StarlarkValues.Struct(fields, constructorName, freeze: false);
        return WithGlobalRaw(name, st);
    }

    /// <summary>
    /// Registers a native <see cref="StarlarkBuiltinFunc"/> as a predeclared built-in function without reflection.
    /// This overload is completely trim- and AOT-compatible.
    /// The host is responsible for ensuring <paramref name="fn"/> is thread-safe if the compiled program
    /// will be executed concurrently.
    /// </summary>
    public StarlarkEnvironment WithBuiltin(string name, StarlarkBuiltinFunc fn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(fn);
        var builtin = new StarlarkBuiltin(name, fn);
        builtin.Freeze();
        SetPredeclared(name, builtin);
        return this;
    }

    /// <summary>
    /// Registers a frozen predeclared global variable, automatically marshaling .NET values into Starlark values.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits this environment's <see cref="WithExportOnly"/> setting (default <c>true</c>).
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkEnvironment WithGlobal(string name, object? value, bool? exportOnly = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var starlarkVal = StarlarkMarshal.ToStarlark(
            value, exportOnly ?? _exportOnly, _resourceLimits.MaxTraversalDepth, _decimalMode);
        starlarkVal.Freeze();
        SetPredeclared(name, starlarkVal);
        return this;
    }

    /// <summary>
    /// Registers a C# delegate as a predeclared Starlark built-in function.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits this environment's <see cref="WithExportOnly"/> setting (default <c>true</c>).
    /// The host is responsible for ensuring <paramref name="fn"/> and any captured state are thread-safe
    /// when a compiled <see cref="StarlarkProgram"/> is executed concurrently.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkEnvironment WithFunction(string name, Delegate fn, bool? exportOnly = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        SetPredeclared(name, StarlarkMarshal.WrapDelegate(name, fn, exportOnly ?? _exportOnly));
        return this;
    }

    /// <summary>
    /// Exposes a .NET object's properties, fields, and methods as a predeclared Starlark object.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits this environment's <see cref="WithExportOnly"/> setting (default <c>true</c>).
    /// When <paramref name="threadSafe"/> is <c>true</c> (or the target type carries <see cref="StarlarkThreadSafeAttribute"/>
    /// or implements <see cref="IStarlarkFreezable"/>), the host object may be shared across concurrent executions
    /// of a compiled <see cref="StarlarkProgram"/>; otherwise use <see cref="WithHostObjectFactory"/> for mutable hosts.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkEnvironment WithHostObject(
        string name,
        object instance,
        string? typeName = null,
        bool? exportOnly = null,
        bool threadSafe = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        SetPredeclared(name, new StarlarkHostObject(instance, typeName, exportOnly ?? _exportOnly, threadSafe));
        return this;
    }

    /// <summary>
    /// Registers a per-execution host object factory that creates a fresh, isolated <see cref="StarlarkHostObject"/>
    /// for each <see cref="StarlarkProgram.Execute(StarlarkExecutionOptions?)"/> or
    /// <see cref="StarlarkProgram.Eval(StarlarkExecutionOptions?)"/> call without sharing mutable host state across threads.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits this environment's <see cref="WithExportOnly"/> setting (default <c>true</c>).
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkEnvironment WithHostObjectFactory(
        string name,
        Func<object> factory,
        string? typeName = null,
        bool? exportOnly = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(factory);
        InvalidateSnapshot();
        ClearStdlibEligibility(name);
        var effectiveExportOnly = exportOnly ?? _exportOnly;
        _predeclared.Remove(name);
        _hostFactories[name] = () => InvokeHostFactory(name, factory, typeName, effectiveExportOnly);
        return this;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reachable via delegates constructed in WithHostObjectFactory, which is annotated with RequiresUnreferencedCode.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Only reachable via delegates constructed in WithHostObjectFactory, which is annotated with RequiresDynamicCode.")]
    private static StarlarkHostObject InvokeHostFactory(
        string name, Func<object> factory, string? typeName, bool exportOnly)
    {
        var instance = factory()
            ?? throw new InvalidOperationException($"Host object factory '{name}' returned null.");

        return instance is StarlarkHostObject existingHost
            ? (exportOnly ? existingHost.AsExportOnly() : existingHost)
            : new StarlarkHostObject(instance, typeName, exportOnly);
    }

    /// <summary>
    /// Registers a frozen immutable Starlark <c>struct</c> as a predeclared global.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits this environment's <see cref="WithExportOnly"/> setting (default <c>true</c>).
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkEnvironment WithStruct(
        string name,
        IReadOnlyDictionary<string, object?> fields,
        string constructorName = "struct",
        bool? exportOnly = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var effectiveExportOnly = exportOnly ?? _exportOnly;
        var maxDepth = _resourceLimits.MaxTraversalDepth;
        var entries = new Dictionary<string, IStarlarkValue>(fields.Count, StringComparer.Ordinal);
        foreach (var (k, v) in fields)
            entries[k] = StarlarkMarshal.ToStarlark(v, effectiveExportOnly, maxDepth, _decimalMode);

        var ctor = constructorName == "struct"
            ? StructModule.DefaultConstructor
            : StarlarkString.Of(constructorName);
        var st = StarlarkStruct.FromDictionary(ctor, entries);
        st.Freeze();
        SetPredeclared(name, st);
        return this;
    }

    /// <summary>
    /// Registers a frozen virtual module that scripts can import via <c>load("<paramref name="moduleName"/>", ...)</c>.
    /// </summary>
    public StarlarkEnvironment WithModule(string moduleName, IHasAttrs module)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleName);
        ArgumentNullException.ThrowIfNull(module);
        InvalidateSnapshot();
        module.Freeze();

        var exports = new StringDict();
        foreach (var attr in module.AttrNames())
        {
            var val = module.Attr(attr);
            if (val is not null)
            {
                if (_exportOnly)
                    ValidateNoPermissiveHostObjects(val, $"WithModule('{moduleName}').{attr}");
                val.Freeze();
                exports[attr] = val;
            }
        }
        _modules[moduleName] = exports;
        return this;
    }

    /// <summary>
    /// Registers a frozen dictionary of exported symbols as a loadable module.
    /// Freezes all values reachable from <paramref name="exports"/> in place; callers must not mutate or
    /// concurrently freeze the supplied graphs while this method executes.
    /// </summary>
    public StarlarkEnvironment WithModule(string moduleName, StringDict exports)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleName);
        ArgumentNullException.ThrowIfNull(exports);
        InvalidateSnapshot();
        if (_exportOnly)
        {
            foreach (var (k, v) in exports)
                ValidateNoPermissiveHostObjects(v, $"WithModule('{moduleName}').{k}");
        }
        var copy = new StringDict(exports);
        copy.Freeze();
        _modules[moduleName] = copy;
        return this;
    }

    /// <summary>
    /// Enables <c>load()</c> resolution from <paramref name="rootDirectory"/>,
    /// blocking path traversal and symlinks pointing outside the root directory.
    /// Intended for trusted local development or controlled deployments (not a strong filesystem sandbox
    /// against concurrent host filesystem mutation); prefer <see cref="WithModule(string, IHasAttrs)"/> or
    /// <see cref="WithSourceLoader(Func{string, CancellationToken, string?})"/> for cloud execution.
    /// </summary>
    public StarlarkEnvironment WithDirectoryLoader(string rootDirectory, bool allowSubdirectories = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        var fullRoot = CanonicalizeDirectoryPath(System.IO.Path.GetFullPath(rootDirectory));
        var resolvedRoot = ResolveDirectoryTarget(fullRoot) is { } targetRoot
            ? CanonicalizeDirectoryPath(targetRoot)
            : fullRoot;

        _fileResolver = (moduleName, maxSourceBytes, cancellationToken, deadlineTimestamp) =>
        {
            Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);

            if (string.IsNullOrEmpty(moduleName) || moduleName.Contains('\0'))
                return null;
            if (System.IO.Path.IsPathRooted(moduleName))
                return null;
            if (!allowSubdirectories && (moduleName.Contains('/') || moduleName.Contains('\\')))
                return null;

            var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(fullRoot, moduleName));
            if (!candidate.StartsWith(fullRoot, StringComparison.Ordinal))
                return null;
            if (!System.IO.File.Exists(candidate))
                return null;
            if (!IsTargetWithinRoot(candidate, fullRoot, resolvedRoot, StringComparison.Ordinal))
                return null;

            var canonicalCandidate = CanonicalizeExistingFilePath(candidate);
            if (!canonicalCandidate.StartsWith(fullRoot, StringComparison.Ordinal) &&
                !canonicalCandidate.StartsWith(resolvedRoot, StringComparison.Ordinal))
            {
                return null;
            }

            var source = ReadBoundedFileText(
                canonicalCandidate, maxSourceBytes, throwSyntaxError: false, cancellationToken, deadlineTimestamp);
            return (canonicalCandidate, source);
        };
        return this;
    }

    /// <summary>
    /// Enables custom <c>load()</c> resolution from an in-memory or virtual source provider.
    /// </summary>
    public StarlarkEnvironment WithSourceLoader(Func<string, string?> sourceProvider)
    {
        ArgumentNullException.ThrowIfNull(sourceProvider);
        return WithSourceLoader((moduleName, _) => sourceProvider(moduleName));
    }

    /// <summary>
    /// Enables custom <c>load()</c> resolution from a cancellation-aware source provider.
    /// </summary>
    public StarlarkEnvironment WithSourceLoader(Func<string, CancellationToken, string?> sourceProvider)
    {
        ArgumentNullException.ThrowIfNull(sourceProvider);
        _fileResolver = (moduleName, _, cancellationToken, deadlineTimestamp) =>
        {
            Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);
            var src = sourceProvider(moduleName, cancellationToken);
            Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);
            return src is null ? null : (moduleName, src);
        };
        return this;
    }

    /// <summary>
    /// Sets a deterministic clock function for <c>time.now()</c> and <c>date.date_now()</c> on threads created by this environment.
    /// </summary>
    public StarlarkEnvironment WithClock(Func<DateTimeOffset> clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _disableClock = false;
        return this;
    }

    /// <summary>
    /// Disables <c>time.now()</c> and <c>date.date_now()</c> on threads created by this environment
    /// so scripts cannot observe wall-clock time.
    /// </summary>
    public StarlarkEnvironment WithoutClock()
    {
        _clock = null;
        _disableClock = true;
        return this;
    }

    /// <summary>
    /// Sets an explicit default <see cref="TimeZoneInfo"/> used in place of <see cref="TimeZoneInfo.Local"/>
    /// by <c>time.from_timestamp()</c>, <c>time.now()</c>, and <c>"Local"</c> location lookups.
    /// Prevents host-OS timezone drift across Windows, Linux containers, and browser WASM.
    /// </summary>
    public StarlarkEnvironment WithDefaultTimeZone(TimeZoneInfo timeZone)
    {
        _defaultTimeZone = timeZone ?? throw new ArgumentNullException(nameof(timeZone));
        return this;
    }

    /// <summary>
    /// Sets a custom timezone resolver for <c>time.time()</c>, <c>time.parse_time()</c>,
    /// <c>time.is_valid_timezone()</c>, and <c>time.in_location()</c> on threads created by this environment.
    /// Useful for browser WASM or deterministic sandboxes without bundled OS tzdata/ICU.
    /// </summary>
    public StarlarkEnvironment WithTimeZoneLoader(Func<string, TimeZoneInfo?> loader)
    {
        _timeZoneLoader = loader ?? throw new ArgumentNullException(nameof(loader));
        return this;
    }

    /// <summary>
    /// Sets the <see cref="StarlarkCompilationLimits"/> applied to subsequent parse, compile, and <c>load()</c> operations.
    /// </summary>
    public StarlarkEnvironment WithCompilationLimits(StarlarkCompilationLimits limits)
    {
        _compilationLimits = limits ?? throw new ArgumentNullException(nameof(limits));
        return this;
    }

    /// <summary>
    /// Sets the <see cref="StarlarkResourceLimits"/> snapshotted into subsequent compiled programs and threads.
    /// </summary>
    public StarlarkEnvironment WithResourceLimits(StarlarkResourceLimits limits)
    {
        _resourceLimits = limits ?? throw new ArgumentNullException(nameof(limits));
        return this;
    }

    /// <summary>
    /// Sets the <see cref="StarlarkLibraryLimits"/> snapshotted into subsequent compiled programs and threads.
    /// </summary>
    public StarlarkEnvironment WithLibraryLimits(StarlarkLibraryLimits limits)
    {
        _libraryLimits = limits ?? throw new ArgumentNullException(nameof(limits));
        return this;
    }

    /// <summary>
    /// Sets the maximum combined AST statement/expression recursion depth for each thread created by this environment.
    /// </summary>
    public StarlarkEnvironment WithMaxEvalDepth(int maxEvalDepth)
    {
        _resourceLimits = _resourceLimits with { MaxEvalDepth = maxEvalDepth };
        return this;
    }

    /// <summary>
    /// Sets the <c>print()</c> output handler for threads created by this environment.
    /// </summary>
    public StarlarkEnvironment WithPrint(Action<StarlarkThread, string> print)
    {
        _print = print ?? throw new ArgumentNullException(nameof(print));
        return this;
    }

    /// <summary>
    /// Sets the Starlark syntax/resolver <see cref="FileOptions"/> used during compilation and execution.
    /// </summary>
    public StarlarkEnvironment WithFileOptions(FileOptions options)
    {
        _fileOptions = options ?? throw new ArgumentNullException(nameof(options));
        if (_presetManagedProfile)
        {
            _profileIdentifier = StarlarkEngineInfo.CustomProfileIdentifier;
            _presetManagedProfile = false;
        }
        InvalidateSnapshot();
        return this;
    }

    /// <summary>
    /// Sets the execution <see cref="IStarlarkBackend"/> used during compilation and execution.
    /// </summary>
    internal StarlarkEnvironment WithBackend(IStarlarkBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        return this;
    }

    /// <summary>
    /// Sets the execution step budget for each thread created by this environment.
    /// </summary>
    public StarlarkEnvironment WithMaxSteps(ulong maxSteps)
    {
        _resourceLimits = _resourceLimits with { MaxSteps = maxSteps };
        return this;
    }

    /// <summary>
    /// Sets the maximum call-stack depth for each thread created by this environment.
    /// </summary>
    public StarlarkEnvironment WithMaxCallStackDepth(int maxDepth)
    {
        _resourceLimits = _resourceLimits with { MaxCallStackDepth = maxDepth };
        return this;
    }

    /// <summary>
    /// Sets the cumulative memory allocation budget (in estimated bytes) for each thread created by this environment.
    /// </summary>
    public StarlarkEnvironment WithMaxAllocBytes(long maxAllocBytes)
    {
        _resourceLimits = _resourceLimits with { MaxAllocBytes = maxAllocBytes };
        return this;
    }

    /// <summary>
    /// Sets the maximum arbitrary-precision integer bit length (0 disables the cap) for each thread created by this environment.
    /// </summary>
    public StarlarkEnvironment WithMaxIntBits(int maxIntBits)
    {
        _resourceLimits = _resourceLimits with { MaxIntBits = maxIntBits };
        return this;
    }

    /// <summary>
    /// Sets the maximum structural comparison nesting depth for each thread created by this environment.
    /// </summary>
    public StarlarkEnvironment WithMaxCompareDepth(int maxCompareDepth)
    {
        _resourceLimits = _resourceLimits with { MaxCompareDepth = maxCompareDepth };
        return this;
    }

    /// <summary>
    /// Sets the maximum nesting depth for recursive value formatting, hashing, and host marshaling
    /// on threads created by this environment.
    /// </summary>
    public StarlarkEnvironment WithMaxTraversalDepth(int maxTraversalDepth)
    {
        _resourceLimits = _resourceLimits with { MaxTraversalDepth = maxTraversalDepth };
        return this;
    }

    /// <summary>
    /// Sets per-thread JSON nesting depth and/or output length limits for <c>json</c> operations.
    /// </summary>
    public StarlarkEnvironment WithJsonLimits(int? maxDepth = null, int? maxOutputLength = null)
    {
        _libraryLimits = _libraryLimits with
        {
            JsonMaxDepth = maxDepth,
            JsonMaxOutputLength = maxOutputLength,
        };
        return this;
    }

    /// <summary>
    /// Sets per-thread limits for <c>TextBuiltins</c> (<c>pad_left</c>, <c>pad_right</c>).
    /// </summary>
    public StarlarkEnvironment WithTextLimits(int? maxPadWidth = null)
    {
        _libraryLimits = _libraryLimits with { TextMaxPadWidth = maxPadWidth };
        return this;
    }

    /// <summary>
    /// Sets per-thread limits for <c>NumberBuiltins</c> (<c>format_int</c>, <c>format_number</c>, <c>try_decimal</c>, and <c>dec_*</c>).
    /// </summary>
    public StarlarkEnvironment WithNumberLimits(int? maxWidth = null, int? maxDecimals = null, int? maxDigits = null)
    {
        _libraryLimits = _libraryLimits with
        {
            NumberMaxWidth = maxWidth,
            NumberMaxDecimals = maxDecimals,
            NumberMaxDigits = maxDigits,
        };
        return this;
    }

    /// <summary>
    /// Parses a Starlark script into a fresh, caller-owned <see cref="FileNode"/> for AST inspection
    /// using this environment's configured <see cref="FileOptions"/> and <see cref="StarlarkCompilationLimits"/>.
    /// </summary>
    public FileNode Parse(
        string source,
        string filename = "<input>",
        ParseMode mode = ParseMode.None,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return _fileOptions.ParseInternal(
            filename,
            source,
            mode,
            _compilationLimits.MaxSourceBytes,
            _compilationLimits.MaxTokens,
            _compilationLimits.MaxAstNodes,
            _compilationLimits.MaxLiteralBytes,
            _compilationLimits.EffectiveIntLiteralDigits(_fileOptions.MaxIntLiteralDigits),
            cancellationToken,
            deadlineTimestamp: null,
            maxDepth: _compilationLimits.EffectiveParseDepth);
    }

    /// <summary>
    /// Parses a standalone Starlark expression into a fresh, caller-owned <see cref="Expr"/> for AST inspection
    /// using this environment's configured <see cref="FileOptions"/> and <see cref="StarlarkCompilationLimits"/>.
    /// </summary>
    public Expr ParseExpr(
        string expression,
        string filename = "<expr>",
        ParseMode mode = ParseMode.None,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return _fileOptions.ParseExprInternal(
            filename,
            expression,
            mode,
            _compilationLimits.MaxSourceBytes,
            _compilationLimits.MaxTokens,
            _compilationLimits.MaxAstNodes,
            _compilationLimits.MaxLiteralBytes,
            _compilationLimits.EffectiveIntLiteralDigits(_fileOptions.MaxIntLiteralDigits),
            cancellationToken,
            deadlineTimestamp: null,
            maxDepth: _compilationLimits.EffectiveParseDepth);
    }

    /// <summary>
    /// Lexes, parses, and resolves a Starlark script once into an immutable, thread-safe <see cref="StarlarkProgram"/>
    /// that can be executed repeatedly and concurrently across rows or requests.
    /// Rejects unverified <see cref="StarlarkHostObject"/> instances unless explicitly marked thread-safe
    /// (<see cref="StarlarkThreadSafeAttribute"/>, <see cref="IStarlarkFreezable"/>, or <c>threadSafe: true</c>).
    /// </summary>
    /// <param name="source">Starlark script source code.</param>
    /// <param name="filename">Logical filename shown in diagnostics and stack traces.</param>
    /// <param name="dynamicGlobals">
    /// Optional names of per-execution variables (e.g. <c>"row"</c>, <c>"record"</c>) that will be supplied
    /// to <see cref="StarlarkProgram.Execute(IReadOnlyDictionary{string, object?}, bool?, StarlarkExecutionOptions?)"/> at run time.
    /// </param>
    /// <param name="cancellationToken">Optional cooperative cancellation token for compilation.</param>
    public StarlarkProgram Compile(
        string source,
        string filename = "<input>",
        IEnumerable<string>? dynamicGlobals = null,
        CancellationToken cancellationToken = default) =>
        CompileInternal(source, filename, dynamicGlobals, requireThreadSafeHosts: true, cancellationToken, deadlineTimestamp: null);

    /// <summary>
    /// Reads, parses, and resolves a <c>.star</c> file from disk into a reusable <see cref="StarlarkProgram"/>.
    /// </summary>
    public StarlarkProgram CompileFile(
        string filePath,
        IEnumerable<string>? dynamicGlobals = null,
        CancellationToken cancellationToken = default)
    {
        var fullPath = System.IO.Path.GetFullPath(filePath);
        var source = ReadBoundedFileText(fullPath, _compilationLimits.MaxSourceBytes, throwSyntaxError: true, cancellationToken);
        return Compile(source, fullPath, dynamicGlobals, cancellationToken);
    }

    /// <summary>
    /// Lexes, parses, and resolves a standalone Starlark expression once into an immutable, thread-safe
    /// <see cref="StarlarkProgram"/> suitable for repeated concurrent evaluation via <see cref="StarlarkProgram.Eval{T}(StarlarkExecutionOptions?)"/>.
    /// Rejects unverified <see cref="StarlarkHostObject"/> instances unless explicitly marked thread-safe.
    /// </summary>
    public StarlarkProgram CompileExpr(
        string expression,
        string filename = "<expr>",
        IEnumerable<string>? dynamicGlobals = null,
        CancellationToken cancellationToken = default) =>
        CompileExprInternal(expression, filename, dynamicGlobals, requireThreadSafeHosts: true, cancellationToken, deadlineTimestamp: null);

    /// <summary>
    /// Parses, resolves, and executes a Starlark script string once, returning the resulting top-level globals.
    /// Any <see cref="StarlarkExecutionOptions.Timeout"/> or <see cref="StarlarkExecutionOptions.CancellationToken"/>
    /// spans both compilation and execution.
    /// </summary>
    public StarlarkExecutionResult Execute(
        string source,
        string filename = "<input>",
        StarlarkExecutionOptions? options = null) =>
        ExecuteOneShot(
            options,
            (ct, deadline) => CompileInternal(source, filename, dynamicGlobals: null, requireThreadSafeHosts: false, ct, deadline),
            static (prog, opts) => prog.Execute(opts));

    /// <summary>
    /// Reads and executes a <c>.star</c> file from disk once.
    /// Any <see cref="StarlarkExecutionOptions.Timeout"/> or <see cref="StarlarkExecutionOptions.CancellationToken"/>
    /// spans file reading, compilation, and execution.
    /// </summary>
    public StarlarkExecutionResult ExecuteFile(
        string filePath,
        StarlarkExecutionOptions? options = null)
    {
        var fullPath = System.IO.Path.GetFullPath(filePath);
        return ExecuteOneShot(
            options,
            (ct, deadline) =>
            {
                var source = ReadBoundedFileText(fullPath, _compilationLimits.MaxSourceBytes, throwSyntaxError: true, ct, deadline);
                return CompileInternal(source, fullPath, dynamicGlobals: null, requireThreadSafeHosts: false, ct, deadline);
            },
            static (prog, opts) => prog.Execute(opts));
    }

    /// <summary>
    /// Parses, resolves, and evaluates a standalone Starlark expression once, returning the raw <see cref="IStarlarkValue"/>.
    /// Any <see cref="StarlarkExecutionOptions.Timeout"/> or <see cref="StarlarkExecutionOptions.CancellationToken"/>
    /// spans both compilation and evaluation.
    /// </summary>
    public IStarlarkValue EvalRaw(
        string expression,
        string filename = "<expr>",
        StarlarkExecutionOptions? options = null) =>
        ExecuteOneShot(
            options,
            (ct, deadline) => CompileExprInternal(expression, filename, dynamicGlobals: null, requireThreadSafeHosts: false, ct, deadline),
            static (prog, opts) => prog.EvalRaw(opts));

    /// <summary>
    /// Parses, resolves, and evaluates a standalone Starlark expression once, converting the result to <typeparamref name="T"/>.
    /// Any <see cref="StarlarkExecutionOptions.Timeout"/> or <see cref="StarlarkExecutionOptions.CancellationToken"/>
    /// spans compilation, evaluation, and output marshaling.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public T Eval<T>(
        string expression,
        string filename = "<expr>",
        StarlarkExecutionOptions? options = null) =>
        ExecuteOneShot(
            options,
            (ct, deadline) => CompileExprInternal(expression, filename, dynamicGlobals: null, requireThreadSafeHosts: false, ct, deadline),
            static (prog, opts) => prog.Eval<T>(opts));

    private static TResult ExecuteOneShot<TResult>(
        StarlarkExecutionOptions? options,
        Func<CancellationToken, long?, StarlarkProgram> compile,
        Func<StarlarkProgram, StarlarkExecutionOptions?, TResult> run)
    {
        var externalCt = options?.CancellationToken ?? default;
        if (externalCt.IsCancellationRequested)
            throw new StarlarkEvalException("Starlark computation cancelled: cancelled", StarlarkErrorKind.Cancelled);

        if (options?.Timeout is not { } timeout)
        {
            StarlarkProgram program;
            try
            {
                program = compile(externalCt, null);
            }
            catch (OperationCanceledException ex) when (externalCt.IsCancellationRequested)
            {
                throw new StarlarkEvalException("Starlark computation cancelled: cancelled", StarlarkErrorKind.Cancelled, ex);
            }

            return run(program, options);
        }

        var startTicks = Stopwatch.GetTimestamp();
        var deadlineTimestamp = StarlarkThread.ComputeDeadlineTimestamp(timeout);

        StarlarkProgram timedProgram;
        try
        {
            timedProgram = compile(externalCt, deadlineTimestamp);
        }
        catch (OperationCanceledException ex) when (externalCt.IsCancellationRequested)
        {
            throw new StarlarkEvalException("Starlark computation cancelled: cancelled", StarlarkErrorKind.Cancelled, ex);
        }

        if (StarlarkThread.IsDeadlineExceeded(deadlineTimestamp))
            throw new StarlarkEvalException("Starlark computation cancelled: timeout", StarlarkErrorKind.Cancelled);

        var remaining = timeout - Stopwatch.GetElapsedTime(startTicks);
        if (remaining <= TimeSpan.Zero)
            throw new StarlarkEvalException("Starlark computation cancelled: timeout", StarlarkErrorKind.Cancelled);

        return run(timedProgram, options with { Timeout = remaining });
    }

    private StarlarkProgram CompileInternal(
        string source,
        string filename,
        IEnumerable<string>? dynamicGlobals,
        bool requireThreadSafeHosts,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (predeclaredSnapshot, factoriesSnapshot, modulesSnapshot, extensionIdsSnapshot, optsSnapshot, isPredeclared) =
            SnapshotForCompile(dynamicGlobals, requireThreadSafeHosts);
        var backendSnapshot = _backend;
        var compilationLimitsSnapshot = _compilationLimits;
        var compiledFile = StarlarkEval.CompileFileInternal(
            filename,
            source,
            isPredeclared,
            optsSnapshot,
            backendSnapshot,
            compilationLimitsSnapshot,
            cancellationToken,
            deadlineTimestamp);

        return new StarlarkProgram(
            compiledFile,
            compiledExpr: null,
            predeclaredSnapshot,
            factoriesSnapshot,
            modulesSnapshot,
            optsSnapshot,
            backendSnapshot,
            _exportOnly,
            _validateRawOverrides,
            _decimalMode,
            _profileIdentifier,
            _stdxRegistered,
            _stdxModules,
            _stdxPredeclared,
            extensionIdsSnapshot,
            _fileResolver,
            _clock,
            _disableClock,
            _defaultTimeZone,
            _timeZoneLoader,
            _print,
            compilationLimitsSnapshot,
            _resourceLimits,
            _libraryLimits);
    }

    private StarlarkProgram CompileExprInternal(
        string expression,
        string filename,
        IEnumerable<string>? dynamicGlobals,
        bool requireThreadSafeHosts,
        CancellationToken cancellationToken,
        long? deadlineTimestamp)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (predeclaredSnapshot, factoriesSnapshot, modulesSnapshot, extensionIdsSnapshot, optsSnapshot, isPredeclared) =
            SnapshotForCompile(dynamicGlobals, requireThreadSafeHosts);
        var backendSnapshot = _backend;
        var compilationLimitsSnapshot = _compilationLimits;
        var compiledExpr = StarlarkEval.CompileExprInternal(
            filename,
            expression,
            isPredeclared,
            optsSnapshot,
            backendSnapshot,
            compilationLimitsSnapshot,
            cancellationToken,
            deadlineTimestamp);

        return new StarlarkProgram(
            compiledFile: null,
            compiledExpr,
            predeclaredSnapshot,
            factoriesSnapshot,
            modulesSnapshot,
            optsSnapshot,
            backendSnapshot,
            _exportOnly,
            _validateRawOverrides,
            _decimalMode,
            _profileIdentifier,
            _stdxRegistered,
            _stdxModules,
            _stdxPredeclared,
            extensionIdsSnapshot,
            _fileResolver,
            _clock,
            _disableClock,
            _defaultTimeZone,
            _timeZoneLoader,
            _print,
            compilationLimitsSnapshot,
            _resourceLimits,
            _libraryLimits);
    }

    private EnvironmentSnapshot GetOrCreateSnapshot()
    {
        if (_cachedSnapshot is { } cached)
            return cached;

        foreach (var val in _predeclared.Values)
            val.Freeze();

        var effectivePredeclared = _predeclared;
        if (_stdlibRegistered && (_stdlibPredeclare ?? !_fileOptions.ModuleLoading) &&
            (_stdlibTimeEligible || _stdlibMathEligible || _stdlibJsonEligible))
        {
            var copy = new StringDict(_predeclared);
            if (_stdlibTimeEligible && !copy.ContainsKey("time") && !_hostFactories.ContainsKey("time"))
                copy["time"] = TimeModule.Module;
            if (_stdlibMathEligible && !copy.ContainsKey("math") && !_hostFactories.ContainsKey("math"))
                copy["math"] = MathModule.Module;
            if (_stdlibJsonEligible && !copy.ContainsKey("json") && !_hostFactories.ContainsKey("json"))
                copy["json"] = JsonModule.Module;
            effectivePredeclared = copy;
        }

        IReadOnlyList<string> extIds = _extensionIdentifiers.Count == 0
            ? Array.Empty<string>()
            : Array.AsReadOnly(_extensionIdentifiers.ToArray());

        var unverifiedHostError = FindFirstUnverifiedHostError();
        var built = new EnvironmentSnapshot(
            effectivePredeclared.ToFrozenDictionary(StringComparer.Ordinal),
            _hostFactories.ToFrozenDictionary(StringComparer.Ordinal),
            _modules.ToFrozenDictionary(StringComparer.Ordinal),
            extIds,
            unverifiedHostError);

        _cachedSnapshot = built;
        return built;
    }

    private (
        FrozenDictionary<string, IStarlarkValue> Predeclared,
        FrozenDictionary<string, Func<StarlarkHostObject>> HostFactories,
        FrozenDictionary<string, StringDict> Modules,
        IReadOnlyList<string> ExtensionIdentifiers,
        FileOptions Options,
        Func<string, bool> IsPredeclared) SnapshotForCompile(
        IEnumerable<string>? dynamicGlobals,
        bool requireThreadSafeHosts)
    {
        var snap = GetOrCreateSnapshot();
        if (requireThreadSafeHosts && snap.UnverifiedHostError is { } err)
            throw new InvalidOperationException(err);

        var predeclaredSnapshot = snap.Predeclared;
        var factoriesSnapshot = snap.HostFactories;
        var modulesSnapshot = snap.Modules;
        var extensionIdsSnapshot = snap.ExtensionIdentifiers;
        var optsSnapshot = _fileOptions;

        Func<string, bool> isPredeclared;
        if (dynamicGlobals is not null)
        {
            var dynamicSet = new HashSet<string>(dynamicGlobals, StringComparer.Ordinal);
            isPredeclared = name =>
                predeclaredSnapshot.ContainsKey(name) ||
                factoriesSnapshot.ContainsKey(name) ||
                dynamicSet.Contains(name);
        }
        else if (factoriesSnapshot.Count > 0)
        {
            isPredeclared = name =>
                predeclaredSnapshot.ContainsKey(name) ||
                factoriesSnapshot.ContainsKey(name);
        }
        else
        {
            isPredeclared = predeclaredSnapshot.ContainsKey;
        }

        return (predeclaredSnapshot, factoriesSnapshot, modulesSnapshot, extensionIdsSnapshot, optsSnapshot, isPredeclared);
    }

    private string? FindFirstUnverifiedHostError()
    {
        foreach (var (name, val) in _predeclared)
        {
            var err = FindUnverifiedHostInGraph(val, $"predeclared global '{name}'");
            if (err is not null)
                return err;
        }

        foreach (var (moduleName, exports) in _modules)
        {
            foreach (var (symbolName, val) in exports)
            {
                var err = FindUnverifiedHostInGraph(val, $"module '{moduleName}' symbol '{symbolName}'");
                if (err is not null)
                    return err;
            }
        }

        return null;
    }

    private static string? FindUnverifiedHostInGraph(IStarlarkValue root, string location)
    {
        if (root is StarlarkNone or StarlarkBool or StarlarkInt or StarlarkFloat or StarlarkString or StarlarkBytes)
            return null;

        string? foundError = null;
        StarlarkValueOps.WalkValueGraph([root], cur =>
        {
            if (foundError is null && cur is StarlarkHostObject { IsThreadSafe: false } hostObj)
            {
                foundError =
                    $"Cannot compile a shared StarlarkProgram containing unverified host object '{hostObj.TypeName}' " +
                    $"in {location}. Mark the CLR type with [StarlarkThreadSafe] or implement IStarlarkFreezable, " +
                    "pass threadSafe: true to WithHostObject/StarlarkHostObject, or use WithHostObjectFactory for " +
                    "per-execution mutable host instances.";
            }
        });

        return foundError;
    }

    internal static void ValidateNoPermissiveHostObjects(IStarlarkValue root, string location)
    {
        if (root is StarlarkNone or StarlarkBool or StarlarkInt or StarlarkFloat or StarlarkString or StarlarkBytes)
            return;

        if (root is StarlarkHostObject directHost)
        {
            if (!directHost.ExportOnly)
            {
                throw new InvalidOperationException(
                    $"Cannot supply permissive StarlarkHostObject '{directHost.TypeName}' via {location} while exportOnly is enabled. " +
                    "Construct the StarlarkHostObject with exportOnly: true or use the CLR-marshaling overload.");
            }
            return;
        }

        StarlarkValueOps.WalkValueGraph([root], cur =>
        {
            if (cur is StarlarkHostObject { ExportOnly: false } nestedHost)
            {
                throw new InvalidOperationException(
                    $"Cannot supply permissive StarlarkHostObject '{nestedHost.TypeName}' via {location} while exportOnly is enabled. " +
                    "Construct the StarlarkHostObject with exportOnly: true or use the CLR-marshaling overload.");
            }
        });
    }

    private void RegisterNamespaceModuleCore(string prefix, IHasAttrs module, bool predeclare)
    {
        RegisterModuleAliases(prefix, module);

        if (predeclare)
        {
            SetPredeclared(prefix, module);
        }
        else
        {
            InvalidateSnapshot();
            ClearStdlibEligibility(prefix);
            _predeclared.Remove(prefix);
            _hostFactories.Remove(prefix);
        }
    }

    private Dictionary<string, IStarlarkValue> ExtractExistingNamespaceMembers(string prefix)
    {
        var members = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal);
        IHasAttrs? existing = null;

        if (_predeclared.TryGetValue(prefix, out var preVal) && preVal is IHasAttrs preAttrs)
        {
            existing = preAttrs;
        }
        else if (_modules.TryGetValue(prefix, out var modExports) &&
                 modExports.TryGetValue(prefix, out var modVal) &&
                 modVal is IHasAttrs modAttrs)
        {
            existing = modAttrs;
        }

        if (existing is StarlarkLibModule libMod)
        {
            foreach (var (k, v) in libMod.Members)
                members[k] = v;
        }
        else if (existing is not null)
        {
            foreach (var attr in existing.AttrNames())
            {
                var val = existing.Attr(attr);
                if (val is not null)
                    members[attr] = val;
            }
        }

        return members;
    }

    private void RegisterModuleAliases(string baseName, IHasAttrs module, params string[] extraNames)
    {
        module.Freeze();
        var exports = new StringDict { [baseName] = module };

        WithModule(baseName, exports);
        WithModule($"{baseName}.star", exports);
        foreach (var extra in extraNames)
            WithModule(extra, exports);
    }

    private static string ReadBoundedFileText(
        string fullPath,
        int maxSourceBytes,
        bool throwSyntaxError,
        CancellationToken cancellationToken,
        long? deadlineTimestamp = null)
    {
        Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);

        if (maxSourceBytes <= 0 && !cancellationToken.CanBeCanceled && !deadlineTimestamp.HasValue)
            return System.IO.File.ReadAllText(fullPath);

        static Exception SizeError(string path, int limit, bool asSyntax) =>
            asSyntax
                ? new SyntaxException(Position.Make(path, 1, 1), $"source exceeds maximum size ({limit} bytes)")
                : new StarlarkEvalException($"source exceeds maximum size ({limit} bytes)", StarlarkErrorKind.AllocationLimitExceeded);

        using var fs = System.IO.File.OpenRead(fullPath);
        if (maxSourceBytes > 0 && fs.CanSeek && fs.Length > maxSourceBytes)
            throw SizeError(fullPath, maxSourceBytes, throwSyntaxError);

        var initialCap = fs.CanSeek ? (int)Math.Min(fs.Length, 64 * 1024) : 0;
        using var ms = new System.IO.MemoryStream(initialCap);
        var buf = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            long total = 0;
            while (true)
            {
                Scanner.CheckCancellationAndDeadline(cancellationToken, deadlineTimestamp);
                var read = fs.Read(buf, 0, buf.Length);
                if (read == 0)
                    break;

                total += read;
                if (maxSourceBytes > 0 && total > maxSourceBytes)
                    throw SizeError(fullPath, maxSourceBytes, throwSyntaxError);

                ms.Write(buf, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        ms.Position = 0;
        using var reader = new System.IO.StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(System.IO.Path.DirectorySeparatorChar) ? path : path + System.IO.Path.DirectorySeparatorChar;

    private static System.IO.FileSystemInfo? TryResolveSymlinkTarget(
        System.IO.FileSystemInfo info,
        out bool isSymlink)
    {
        try
        {
            if (info.LinkTarget is null)
            {
                isSymlink = false;
                return null;
            }

            isSymlink = true;
            return info.ResolveLinkTarget(returnFinalTarget: true);
        }
        catch (PlatformNotSupportedException)
        {
            isSymlink = false;
            return null;
        }
    }

    private static string CanonicalizeExistingFilePath(string fullFilePath)
    {
        try
        {
            var resolvedPath = System.IO.Path.GetFullPath(fullFilePath);
            var fileInfo = new System.IO.FileInfo(resolvedPath);
            if (TryResolveSymlinkTarget(fileInfo, out var isFileLink) is { } linkTarget && isFileLink)
                resolvedPath = System.IO.Path.GetFullPath(linkTarget.FullName);

            var dirPath = System.IO.Path.GetDirectoryName(resolvedPath);
            var leafName = System.IO.Path.GetFileName(resolvedPath);
            if (string.IsNullOrEmpty(dirPath) || string.IsNullOrEmpty(leafName))
                return resolvedPath;

            if (ResolveDirectoryTarget(dirPath) is { } targetDir)
                dirPath = targetDir;

            var canonicalDir = CanonicalizeDirectoryPath(dirPath);
            if (leafName.IndexOfAny(['*', '?']) < 0 && System.IO.Directory.Exists(canonicalDir))
            {
                var matches = new System.IO.DirectoryInfo(canonicalDir).GetFiles(leafName);
                if (matches.Length == 1)
                    leafName = matches[0].Name;
            }

            return System.IO.Path.Combine(canonicalDir, leafName);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return fullFilePath;
        }
    }

    private static string CanonicalizeDirectoryPath(string fullDirPath)
    {
        try
        {
            var trimmed = fullDirPath.TrimEnd(
                System.IO.Path.DirectorySeparatorChar,
                System.IO.Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(trimmed) || !System.IO.Directory.Exists(trimmed))
                return EnsureTrailingSeparator(fullDirPath);

            var dir = new System.IO.DirectoryInfo(trimmed);
            var root = dir.Root.FullName;
            var segments = new List<string>();
            for (var cur = dir; cur is not null && !string.Equals(cur.FullName, root, StringComparison.OrdinalIgnoreCase); cur = cur.Parent)
            {
                if (cur.Parent is not null && cur.Name.IndexOfAny(['*', '?']) < 0)
                {
                    var entries = cur.Parent.GetDirectories(cur.Name);
                    segments.Add(entries.Length == 1 ? entries[0].Name : cur.Name);
                }
                else
                {
                    segments.Add(cur.Name);
                }
            }

            if (OperatingSystem.IsWindows() && root.Length >= 2 && root[1] == ':' && char.IsLower(root[0]))
                root = char.ToUpperInvariant(root[0]) + root[1..];

            var rebuilt = root;
            for (var i = segments.Count - 1; i >= 0; i--)
                rebuilt = System.IO.Path.Combine(rebuilt, segments[i]);

            return EnsureTrailingSeparator(System.IO.Path.GetFullPath(rebuilt));
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return EnsureTrailingSeparator(fullDirPath);
        }
    }

    private static string? ResolveDirectoryTarget(string dirPath)
    {
        try
        {
            var currentFull = System.IO.Path.GetFullPath(dirPath)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(currentFull))
                return null;

            const int MaxSymlinkHops = 16;
            var resolvedAny = false;
            var tailSegments = new List<string>();

            for (var hop = 0; hop < MaxSymlinkHops; hop++)
            {
                tailSegments.Clear();
                var probe = currentFull;
                var expandedOnPass = false;

                while (!string.IsNullOrEmpty(probe))
                {
                    if (System.IO.Directory.Exists(probe))
                    {
                        var info = new System.IO.DirectoryInfo(probe);
                        var target = TryResolveSymlinkTarget(info, out var isDirLink);
                        if (isDirLink)
                        {
                            if (target is null)
                                return null;

                            var rebuilt = System.IO.Path.GetFullPath(target.FullName);
                            for (var i = tailSegments.Count - 1; i >= 0; i--)
                                rebuilt = System.IO.Path.Combine(rebuilt, tailSegments[i]);

                            currentFull = System.IO.Path.GetFullPath(rebuilt)
                                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                            resolvedAny = true;
                            expandedOnPass = true;
                            break;
                        }
                    }

                    var parent = System.IO.Path.GetDirectoryName(probe);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal))
                        break;

                    var leaf = System.IO.Path.GetFileName(probe);
                    if (!string.IsNullOrEmpty(leaf))
                        tailSegments.Add(leaf);
                    probe = parent;
                }

                if (!expandedOnPass)
                    break;
            }

            return resolvedAny ? EnsureTrailingSeparator(currentFull) : null;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static bool IsTargetWithinRoot(
        string candidate, string fullRoot, string resolvedRoot, StringComparison comparison)
    {
        static bool StartsWithRoot(string path, string rootA, string rootB, StringComparison cmp)
        {
            var normalized = System.IO.Path.GetFullPath(path);
            return normalized.StartsWith(rootA, cmp) || normalized.StartsWith(rootB, cmp);
        }

        static bool IsDirWithinRoot(string dirPath, string rootA, string rootB, StringComparison cmp)
        {
            var normalized = EnsureTrailingSeparator(System.IO.Path.GetFullPath(dirPath));
            return normalized.StartsWith(rootA, cmp) || normalized.StartsWith(rootB, cmp);
        }

        try
        {
            var fileInfo = new System.IO.FileInfo(candidate);
            var fileTarget = TryResolveSymlinkTarget(fileInfo, out var isFileLink);
            if (isFileLink)
            {
                if (fileTarget is null)
                    return false;
                var targetDir = System.IO.Path.GetDirectoryName(fileTarget.FullName);
                var canonicalTarget = string.IsNullOrEmpty(targetDir)
                    ? fileTarget.FullName
                    : System.IO.Path.Combine(CanonicalizeDirectoryPath(targetDir), fileTarget.Name);
                if (!StartsWithRoot(canonicalTarget, fullRoot, resolvedRoot, comparison))
                    return false;
            }

            var current = System.IO.Path.GetDirectoryName(candidate);
            while (!string.IsNullOrEmpty(current))
            {
                var currentWithSep = EnsureTrailingSeparator(current);
                if (string.Equals(currentWithSep, fullRoot, comparison) ||
                    string.Equals(currentWithSep, resolvedRoot, comparison))
                {
                    break;
                }

                var dirInfo = new System.IO.DirectoryInfo(current);
                var dirTarget = TryResolveSymlinkTarget(dirInfo, out var isDirLink);
                if (isDirLink)
                {
                    if (dirTarget is null || !IsDirWithinRoot(CanonicalizeDirectoryPath(dirTarget.FullName), fullRoot, resolvedRoot, comparison))
                        return false;
                }

                var parent = System.IO.Path.GetDirectoryName(current);
                if (string.Equals(parent, current, comparison))
                    break;
                current = parent;
            }

            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// Immutable, thread-safe compiled Starlark script or expression produced by <see cref="StarlarkEnvironment.Compile"/>
/// or <see cref="StarlarkEnvironment.CompileExpr"/>. Safe to execute concurrently across multiple threads provided
/// all registered host delegates, source/clock/timezone providers, and shared host objects are thread-safe,
/// and any raw <see cref="IStarlarkValue"/> graphs shared across concurrent executions have already been frozen
/// via <see cref="IStarlarkValue.Freeze"/> prior to publication.
/// </summary>
public sealed class StarlarkProgram
{
    private readonly CompiledFile? _compiledFile;
    private readonly CompiledExpr? _compiledExpr;
    private readonly FrozenDictionary<string, IStarlarkValue> _basePredeclared;
    private readonly FrozenDictionary<string, Func<StarlarkHostObject>> _hostFactories;
    private readonly FrozenDictionary<string, StringDict> _modules;
    private readonly FileOptions _fileOptions;
    private readonly IStarlarkBackend _backend;
    private readonly bool _defaultExportOnly;
    private readonly bool _validateRawOverrides;
    private readonly StarlarkDecimalMode _decimalMode;
    private readonly string _profileIdentifier;
    private readonly bool _stdxRegistered;
    private readonly StdxModules _stdxModules;
    private readonly bool _stdxPredeclared;
    private readonly IReadOnlyList<string> _domainExtensions;
    private readonly Func<string, int, CancellationToken, long?, (string Path, string Source)?>? _fileResolver;
    private readonly Func<DateTimeOffset>? _clock;
    private readonly bool _disableClock;
    private readonly TimeZoneInfo? _defaultTimeZone;
    private readonly Func<string, TimeZoneInfo?>? _timeZoneLoader;
    private readonly Action<StarlarkThread, string>? _print;
    private readonly StarlarkCompilationLimits _compilationLimits;
    private readonly StarlarkResourceLimits _resourceLimits;
    private readonly StarlarkLibraryLimits _libraryLimits;
    private readonly StarlarkThreadConfig _threadConfig;
    private readonly bool _hasLoadStatements;
    private readonly IStarlarkValue?[] _basePredeclaredSlots;
    private readonly FrozenDictionary<string, int> _predeclaredSlotMap;
    private StarlarkExecutionContract? _executionContract;

    internal StarlarkProgram(
        CompiledFile? compiledFile,
        CompiledExpr? compiledExpr,
        FrozenDictionary<string, IStarlarkValue> basePredeclared,
        FrozenDictionary<string, Func<StarlarkHostObject>> hostFactories,
        FrozenDictionary<string, StringDict> modules,
        FileOptions fileOptions,
        IStarlarkBackend backend,
        bool defaultExportOnly,
        bool validateRawOverrides,
        StarlarkDecimalMode decimalMode,
        string profileIdentifier,
        bool stdxRegistered,
        StdxModules stdxModules,
        bool stdxPredeclared,
        IReadOnlyList<string> domainExtensions,
        Func<string, int, CancellationToken, long?, (string Path, string Source)?>? fileResolver,
        Func<DateTimeOffset>? clock,
        bool disableClock,
        TimeZoneInfo? defaultTimeZone,
        Func<string, TimeZoneInfo?>? timeZoneLoader,
        Action<StarlarkThread, string>? print,
        StarlarkCompilationLimits compilationLimits,
        StarlarkResourceLimits resourceLimits,
        StarlarkLibraryLimits libraryLimits)
    {
        _compiledFile = compiledFile;
        _compiledExpr = compiledExpr;
        _basePredeclared = basePredeclared;
        _hostFactories = hostFactories;
        _modules = modules;
        _fileOptions = fileOptions;
        _backend = backend;
        _defaultExportOnly = defaultExportOnly;
        _validateRawOverrides = validateRawOverrides;
        _decimalMode = decimalMode;
        _profileIdentifier = profileIdentifier;
        _stdxRegistered = stdxRegistered;
        _stdxModules = stdxModules;
        _stdxPredeclared = stdxPredeclared;
        _domainExtensions = domainExtensions;
        _fileResolver = fileResolver;
        _clock = clock;
        _disableClock = disableClock;
        _defaultTimeZone = defaultTimeZone;
        _timeZoneLoader = timeZoneLoader;
        _print = print;
        _compilationLimits = compilationLimits;
        _resourceLimits = resourceLimits;
        _libraryLimits = libraryLimits;

        _threadConfig = new StarlarkThreadConfig
        {
            JsonMaxDepth = libraryLimits.JsonMaxDepth,
            JsonMaxOutputLength = libraryLimits.JsonMaxOutputLength,
            TextMaxPadWidth = libraryLimits.TextMaxPadWidth,
            NumberMaxWidth = libraryLimits.NumberMaxWidth,
            NumberMaxDecimals = libraryLimits.NumberMaxDecimals,
            NumberMaxDigits = libraryLimits.NumberMaxDigits,
            DecimalMode = decimalMode,
            Clock = disableClock ? null : clock,
            DisableClock = disableClock,
            DefaultTimeZone = defaultTimeZone,
            TimeZoneLoader = timeZoneLoader,
        };

        if (compiledFile is not null)
        {
            foreach (var stmt in compiledFile.File.Stmts)
            {
                if (stmt is LoadStmt)
                {
                    _hasLoadStatements = true;
                    break;
                }
            }
        }

        var preNames = compiledFile is not null
            ? compiledFile.ModuleInfo.Predeclared
            : compiledExpr!.ModuleInfo.Predeclared;

        if (preNames.Count == 0)
        {
            _basePredeclaredSlots = [];
            _predeclaredSlotMap = FrozenDictionary<string, int>.Empty;
        }
        else
        {
            var baseSlots = new IStarlarkValue?[preNames.Count];
            var slotMap = new Dictionary<string, int>(preNames.Count, StringComparer.Ordinal);
            for (var i = 0; i < preNames.Count; i++)
            {
                var name = preNames[i];
                slotMap[name] = i;
                if (basePredeclared.TryGetValue(name, out var baseVal))
                    baseSlots[i] = baseVal;
            }
            _basePredeclaredSlots = baseSlots;
            _predeclaredSlotMap = slotMap.ToFrozenDictionary(StringComparer.Ordinal);
        }
    }

    /// <summary>True when compiled via <see cref="StarlarkEnvironment.CompileExpr"/>; false for a full script.</summary>
    public bool IsExpression => _compiledExpr is not null;

    /// <summary>Logical filename associated with this program.</summary>
    public string Filename => _compiledFile?.Filename ?? _compiledExpr!.Filename;

    /// <summary>
    /// Default <c>exportOnly</c> policy snapshotted from <see cref="StarlarkEnvironment"/> at compile time
    /// for marshaling per-execution CLR overrides.
    /// </summary>
    public bool DefaultExportOnly => _defaultExportOnly;

    /// <summary>
    /// Whether per-execution raw overrides recursively validate nested containers for <c>MaxIntBits</c>
    /// and <c>exportOnly</c> policy.
    /// </summary>
    public bool ValidateRawOverrides => _validateRawOverrides;

    /// <summary>
    /// <see cref="StarlarkDecimalMode"/> snapshotted from <see cref="StarlarkEnvironment"/> at compile time.
    /// </summary>
    public StarlarkDecimalMode DecimalMode => _decimalMode;

    /// <summary>
    /// Explicit default timezone snapshotted at compile time, or <c>null</c> to use host OS local timezone.
    /// </summary>
    public TimeZoneInfo? DefaultTimeZone => _defaultTimeZone;

    /// <summary>Semantic execution profile identifier snapshotted at compile time (e.g. <c>"strict-formula/1.0"</c>).</summary>
    public string ProfileIdentifier => _profileIdentifier;

    /// <summary>
    /// Immutable <see cref="StarlarkExecutionContract"/> snapshotted at compile time for persisting or
    /// verifying template compatibility.
    /// </summary>
    public StarlarkExecutionContract ExecutionContract =>
        Volatile.Read(ref _executionContract) ?? EnsureExecutionContract();

    private StarlarkExecutionContract EnsureExecutionContract()
    {
        var built = StarlarkEnvironment.BuildExecutionContract(
            _profileIdentifier,
            _stdxRegistered,
            _stdxModules,
            _stdxPredeclared,
            _domainExtensions,
            _decimalMode,
            _defaultTimeZone,
            _disableClock,
            _clock);
        return Interlocked.CompareExchange(ref _executionContract, built, null) ?? built;
    }

    /// <summary>Compilation and module-loading limits snapshotted at compile time.</summary>
    public StarlarkCompilationLimits CompilationLimits => _compilationLimits;

    /// <summary>Per-thread execution resource limits snapshotted at compile time.</summary>
    public StarlarkResourceLimits ResourceLimits => _resourceLimits;

    /// <summary>Per-thread standard/extra library limits snapshotted at compile time.</summary>
    public StarlarkLibraryLimits LibraryLimits => _libraryLimits;

    /// <summary>
    /// Returns the zero-based predeclared slot index for <paramref name="name"/>, or <c>-1</c> if
    /// <paramref name="name"/> is not referenced anywhere in this compiled script or expression.
    /// Completely reflection-free and AOT-compatible.
    /// </summary>
    public int GetGlobalSlot(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _predeclaredSlotMap.TryGetValue(name, out var slot) ? slot : -1;
    }

    /// <summary>
    /// Creates a reusable, reflection-free <see cref="StarlarkRowBuffer"/> pre-populated with this
    /// program's base predeclared globals for high-throughput, NativeAOT-compatible batch loops.
    /// </summary>
    public StarlarkRowBuffer CreateRowBuffer() => new(this, _basePredeclaredSlots);

    // -----------------------------------------------------------------------
    // Script Execution
    // -----------------------------------------------------------------------

    /// <summary>Executes the compiled script on a fresh thread.</summary>
    public StarlarkExecutionResult Execute(StarlarkExecutionOptions? options = null) =>
        ExecuteRawCore(rawOverrides: null, options);

    /// <summary>
    /// Executes the compiled script using a pre-bound <see cref="StarlarkRowBuffer"/> without reflection
    /// or per-row dictionary allocation (trim- and NativeAOT-compatible).
    /// </summary>
    public StarlarkExecutionResult Execute(StarlarkRowBuffer row, StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!ReferenceEquals(row.Program, this))
            throw new ArgumentException("Row buffer belongs to a different StarlarkProgram instance.", nameof(row));
        if (_compiledFile is null)
            throw new InvalidOperationException("Cannot call Execute on a compiled expression; use Eval or EvalRaw instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            if (ReferenceEquals(_backend, TreeWalkerBackend.Instance))
            {
                var slots = BuildPredeclaredSlotsFromRowBuffer(thread, row);
                var globalSlots = TreeWalkerBackend.Instance.ExecCompiledFileSlots(_compiledFile, thread, slots, _basePredeclared);
                scope.Complete();
                return StarlarkExecutionResult.FromSlots(thread, _compiledFile, globalSlots, _defaultExportOnly, _validateRawOverrides);
            }

            var predeclared = BuildPredeclaredFromRowBuffer(thread, row);
            var globals = StarlarkEval.ExecCompiledFile(thread, _compiledFile, predeclared, _backend);
            scope.Complete();
            return StarlarkExecutionResult.FromOwned(thread, globals, _defaultExportOnly, _validateRawOverrides);
        }
    }

    /// <summary>
    /// Executes the compiled script with per-execution CLR variables overlaid onto the predeclared environment.
    /// Marshaling <paramref name="overrides"/> counts against the execution thread's step, allocation,
    /// integer bit-length, and traversal depth budgets.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits <see cref="DefaultExportOnly"/> (default <c>true</c>).
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkExecutionResult Execute(
        IReadOnlyDictionary<string, object?> overrides,
        bool? exportOnly = null,
        StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        return ExecuteClrCore(overrides, exportOnly ?? _defaultExportOnly, options);
    }

    /// <summary>
    /// Executes the compiled script with pre-built <see cref="IStarlarkValue"/> variables overlaid
    /// onto the predeclared environment.
    /// <para>
    /// <b>Ownership &amp; concurrency contract:</b> Caller-supplied mutable graphs in <paramref name="overrides"/>
    /// are frozen in place before execution and must belong exclusively to the calling thread until frozen.
    /// Do NOT pass the same initially unfrozen mutable container graph concurrently to multiple threads;
    /// call <see cref="IStarlarkValue.Freeze"/> once before sharing a graph across concurrent executions.
    /// When <see cref="ValidateRawOverrides"/> is <c>false</c>, callers are responsible for the validity and
    /// thread safety of nested values inside preconstructed containers.
    /// </para>
    /// </summary>
    public StarlarkExecutionResult ExecuteRaw(
        IReadOnlyDictionary<string, IStarlarkValue> overrides,
        StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        return ExecuteRawCore(overrides, options);
    }

    private StarlarkExecutionResult ExecuteRawCore(
        IReadOnlyDictionary<string, IStarlarkValue>? rawOverrides,
        StarlarkExecutionOptions? options)
    {
        if (_compiledFile is null)
            throw new InvalidOperationException("Cannot call Execute on a compiled expression; use Eval or EvalRaw instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            if (ReferenceEquals(_backend, TreeWalkerBackend.Instance))
            {
                var slots = BuildPredeclaredSlotsRaw(thread, rawOverrides);
                var globalSlots = TreeWalkerBackend.Instance.ExecCompiledFileSlots(_compiledFile, thread, slots, _basePredeclared);
                scope.Complete();
                return StarlarkExecutionResult.FromSlots(thread, _compiledFile, globalSlots, _defaultExportOnly, _validateRawOverrides);
            }

            var predeclared = BuildPredeclaredRaw(thread, rawOverrides);
            var globals = StarlarkEval.ExecCompiledFile(thread, _compiledFile, predeclared, _backend);
            scope.Complete();
            return StarlarkExecutionResult.FromOwned(thread, globals, _defaultExportOnly, _validateRawOverrides);
        }
    }

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    private StarlarkExecutionResult ExecuteClrCore(
        IReadOnlyDictionary<string, object?> overrides,
        bool exportOnly,
        StarlarkExecutionOptions? options)
    {
        if (_compiledFile is null)
            throw new InvalidOperationException("Cannot call Execute on a compiled expression; use Eval or EvalRaw instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            if (ReferenceEquals(_backend, TreeWalkerBackend.Instance))
            {
                var slots = BuildPredeclaredSlotsWithClrOverrides(thread, overrides, exportOnly);
                var globalSlots = TreeWalkerBackend.Instance.ExecCompiledFileSlots(_compiledFile, thread, slots, _basePredeclared);
                scope.Complete();
                return StarlarkExecutionResult.FromSlots(thread, _compiledFile, globalSlots, _defaultExportOnly, _validateRawOverrides);
            }

            var predeclared = BuildPredeclaredWithClrOverrides(thread, overrides, exportOnly);
            var globals = StarlarkEval.ExecCompiledFile(thread, _compiledFile, predeclared, _backend);
            scope.Complete();
            return StarlarkExecutionResult.FromOwned(thread, globals, _defaultExportOnly, _validateRawOverrides);
        }
    }

    // -----------------------------------------------------------------------
    // Expression Evaluation
    // -----------------------------------------------------------------------

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private IStarlarkValue EvalExprRawCore(
        StarlarkThread thread,
        IReadOnlyDictionary<string, IStarlarkValue>? rawOverrides)
    {
        if (ReferenceEquals(_backend, TreeWalkerBackend.Instance))
        {
            var slots = BuildPredeclaredSlotsRaw(thread, rawOverrides);
            return TreeWalkerBackend.Instance.EvalCompiledExprWithSlots(_compiledExpr!, thread, slots, _basePredeclared);
        }
        var env = BuildPredeclaredRaw(thread, rawOverrides);
        return StarlarkEval.EvalCompiledExpr(thread, _compiledExpr!, env, _backend);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private IStarlarkValue EvalExprRowCore(StarlarkThread thread, StarlarkRowBuffer row)
    {
        if (ReferenceEquals(_backend, TreeWalkerBackend.Instance))
        {
            var slots = BuildPredeclaredSlotsFromRowBuffer(thread, row);
            return TreeWalkerBackend.Instance.EvalCompiledExprWithSlots(_compiledExpr!, thread, slots, _basePredeclared);
        }
        var env = BuildPredeclaredFromRowBuffer(thread, row);
        return StarlarkEval.EvalCompiledExpr(thread, _compiledExpr!, env, _backend);
    }

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    private IStarlarkValue EvalExprClrCore(
        StarlarkThread thread,
        IReadOnlyDictionary<string, object?> overrides,
        bool exportOnly)
    {
        if (ReferenceEquals(_backend, TreeWalkerBackend.Instance))
        {
            var slots = BuildPredeclaredSlotsWithClrOverrides(thread, overrides, exportOnly);
            return TreeWalkerBackend.Instance.EvalCompiledExprWithSlots(_compiledExpr!, thread, slots, _basePredeclared);
        }
        var env = BuildPredeclaredWithClrOverrides(thread, overrides, exportOnly);
        return StarlarkEval.EvalCompiledExpr(thread, _compiledExpr!, env, _backend);
    }

    /// <summary>Evaluates the compiled expression on a fresh thread, returning the raw <see cref="IStarlarkValue"/>.</summary>
    public IStarlarkValue EvalRaw(StarlarkExecutionOptions? options = null)
    {
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var result = EvalExprRawCore(thread, rawOverrides: null);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression using a pre-bound <see cref="StarlarkRowBuffer"/> without reflection
    /// or per-row dictionary allocation (trim- and NativeAOT-compatible).
    /// </summary>
    public IStarlarkValue EvalRaw(StarlarkRowBuffer row, StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!ReferenceEquals(row.Program, this))
            throw new ArgumentException("Row buffer belongs to a different StarlarkProgram instance.", nameof(row));
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var result = EvalExprRowCore(thread, row);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression with per-execution CLR variables overlaid onto the predeclared environment.
    /// Marshaling <paramref name="overrides"/> counts against the execution thread's step, allocation,
    /// integer bit-length, and traversal depth budgets.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits <see cref="DefaultExportOnly"/> (default <c>true</c>).
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public IStarlarkValue EvalRaw(
        IReadOnlyDictionary<string, object?> overrides,
        bool? exportOnly = null,
        StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var result = EvalExprClrCore(thread, overrides, exportOnly ?? _defaultExportOnly);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression with pre-built <see cref="IStarlarkValue"/> variables overlaid
    /// onto the predeclared environment.
    /// <para>
    /// <b>Ownership &amp; concurrency contract:</b> Caller-supplied mutable graphs in <paramref name="overrides"/>
    /// are frozen in place before evaluation and must not be shared concurrently before <see cref="IStarlarkValue.Freeze"/> completes.
    /// </para>
    /// </summary>
    public IStarlarkValue EvalRaw(
        IReadOnlyDictionary<string, IStarlarkValue> overrides,
        StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var result = EvalExprRawCore(thread, overrides);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression and converts the result to a standard .NET object
    /// within the execution thread's step, allocation, cancellation, and traversal depth budgets.
    /// </summary>
    public object? Eval(StarlarkExecutionOptions? options = null)
    {
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var raw = EvalExprRawCore(thread, rawOverrides: null);
            var result = StarlarkMarshal.FromStarlarkInternal(raw, thread);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression using a <see cref="StarlarkRowBuffer"/> and converts the result
    /// to a standard .NET object without reflection (trim- and NativeAOT-compatible).
    /// </summary>
    public object? Eval(StarlarkRowBuffer row, StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!ReferenceEquals(row.Program, this))
            throw new ArgumentException("Row buffer belongs to a different StarlarkProgram instance.", nameof(row));
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var raw = EvalExprRowCore(thread, row);
            var result = StarlarkMarshal.FromStarlarkInternal(raw, thread);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression with per-execution CLR variables and converts the result to a standard .NET object
    /// within the execution thread's step, allocation, cancellation, and traversal depth budgets.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits <see cref="DefaultExportOnly"/> (default <c>true</c>).
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public object? Eval(
        IReadOnlyDictionary<string, object?> overrides,
        bool? exportOnly = null,
        StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var result = StarlarkMarshal.FromStarlarkInternal(EvalExprClrCore(thread, overrides, exportOnly ?? _defaultExportOnly), thread);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression and converts the result to <typeparamref name="T"/>
    /// within the execution thread's step, allocation, cancellation, and traversal depth budgets.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public T Eval<T>(StarlarkExecutionOptions? options = null)
    {
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var raw = EvalExprRawCore(thread, rawOverrides: null);
            var result = StarlarkMarshal.FromStarlarkInternal<T>(raw, thread);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression using a <see cref="StarlarkRowBuffer"/> and converts the result
    /// to <typeparamref name="T"/> within the execution thread's budgets.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public T Eval<T>(StarlarkRowBuffer row, StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!ReferenceEquals(row.Program, this))
            throw new ArgumentException("Row buffer belongs to a different StarlarkProgram instance.", nameof(row));
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var raw = EvalExprRowCore(thread, row);
            var result = StarlarkMarshal.FromStarlarkInternal<T>(raw, thread);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression with per-execution CLR variables and converts the result to <typeparamref name="T"/>
    /// within the execution thread's step, allocation, cancellation, and traversal depth budgets.
    /// When <paramref name="exportOnly"/> is <c>null</c>, inherits <see cref="DefaultExportOnly"/> (default <c>true</c>).
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public T Eval<T>(
        IReadOnlyDictionary<string, object?> overrides,
        bool? exportOnly = null,
        StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var raw = EvalExprClrCore(thread, overrides, exportOnly ?? _defaultExportOnly);
            var result = StarlarkMarshal.FromStarlarkInternal<T>(raw, thread);
            scope.Complete();
            return result;
        }
    }

    /// <summary>
    /// Evaluates the compiled expression with pre-built <see cref="IStarlarkValue"/> variables and converts
    /// the result to <typeparamref name="T"/> within the execution thread's budgets.
    /// Caller-supplied mutable graphs are frozen in place before evaluation and must not be shared concurrently
    /// before <see cref="IStarlarkValue.Freeze"/> completes.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public T EvalWithRaw<T>(
        IReadOnlyDictionary<string, IStarlarkValue> overrides,
        StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        if (_compiledExpr is null)
            throw new InvalidOperationException("Cannot call Eval on a compiled script; use Execute instead.");

        var thread = CreateThread(options, out var scope);
        using (scope)
        {
            ThrowIfAlreadyCancelled(thread);
            var raw = EvalExprRawCore(thread, overrides);
            var result = StarlarkMarshal.FromStarlarkInternal<T>(raw, thread);
            scope.Complete();
            return result;
        }
    }

    // -----------------------------------------------------------------------
    // Per-Execution Thread, Cancellation Scope & Predeclared Overlay Helpers
    // -----------------------------------------------------------------------

    internal static void ThrowIfAlreadyCancelled(StarlarkThread thread)
    {
        thread.CheckDeadlineNow();
        if (thread.CancelReason is { } reason)
            throw new StarlarkEvalException($"Starlark computation cancelled: {reason}", thread.CancelKind);
    }

    private List<string> PredeclaredNamesList =>
        _compiledFile is not null
            ? _compiledFile.ModuleInfo.Predeclared
            : _compiledExpr!.ModuleInfo.Predeclared;

    private void ValidateAndFreezeRawOverride(StarlarkThread thread, string key, IStarlarkValue value)
    {
        if (value is StarlarkInt vi)
        {
            StarlarkEval.CheckIntBits(thread, vi);
            return;
        }

        if (value is StarlarkString sv)
        {
            if (_validateRawOverrides && sv.Len >= 64)
                thread.Step(StarlarkThread.BulkStepCost(sv.Len));
            return;
        }

        if (value is StarlarkBytes bv)
        {
            if (_validateRawOverrides && bv.Len >= 64)
                thread.Step(StarlarkThread.BulkStepCost(bv.Len));
            return;
        }

        if (value is StarlarkNone or StarlarkBool or StarlarkFloat)
            return;

        if (value is StarlarkHostObject hostObj)
        {
            if (_defaultExportOnly && !hostObj.ExportOnly)
            {
                throw new InvalidOperationException(
                    $"Cannot pass permissive StarlarkHostObject '{hostObj.TypeName}' as raw override '{key}' while exportOnly is enabled. " +
                    "Construct the StarlarkHostObject with exportOnly: true or use the CLR-marshaling overload.");
            }
            hostObj.Freeze();
            return;
        }

        if (_validateRawOverrides)
        {
            var checkInts = thread.MaxIntBits > 0;
            var checkExportOnly = _defaultExportOnly;
            StarlarkValueOps.WalkValueGraph([value], node =>
            {
                if (checkInts && node is StarlarkInt nestedInt)
                    StarlarkEval.CheckIntBits(thread, nestedInt);
                else if (checkExportOnly && node is StarlarkHostObject { ExportOnly: false } nestedHost)
                {
                    throw new InvalidOperationException(
                        $"Cannot pass permissive StarlarkHostObject '{nestedHost.TypeName}' inside raw override '{key}' while exportOnly is enabled. " +
                        "Construct the StarlarkHostObject with exportOnly: true or use the CLR-marshaling overload.");
                }
            }, thread, "raw override validation");
        }

        value.Freeze();
    }

    private IStarlarkValue?[] BuildPredeclaredSlotsFromRowBuffer(StarlarkThread thread, StarlarkRowBuffer row)
    {
        var hasFactories = _hostFactories.Count > 0;
        if (!hasFactories && !row.HasOverrides)
            return _basePredeclaredSlots;

        if (_basePredeclaredSlots.Length == 0)
        {
            if (hasFactories)
            {
                foreach (var (_, factory) in _hostFactories)
                {
                    thread.Step();
                    thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
                    _ = factory();
                }
            }
            return [];
        }

        var slots = new IStarlarkValue?[_basePredeclaredSlots.Length];
        row.SlotsSpan.CopyTo(slots);

        if (hasFactories)
        {
            foreach (var (name, factory) in _hostFactories)
            {
                if (_predeclaredSlotMap.TryGetValue(name, out var fIdx))
                {
                    if (row.IsSlotOverridden(fIdx))
                        continue;

                    thread.Step();
                    thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
                    slots[fIdx] = factory();
                }
                else
                {
                    thread.Step();
                    thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
                    _ = factory();
                }
            }
        }

        if (row.HasOverrides)
        {
            var preNames = PredeclaredNamesList;
            if (slots.Length <= 64)
            {
                var mask = row.OverrideMask;
                while (mask != 0)
                {
                    var idx = BitOperations.TrailingZeroCount(mask);
                    ValidateAndFreezeRawOverride(thread, preNames[idx], slots[idx]!);
                    mask &= mask - 1;
                }
            }
            else
            {
                for (var i = 0; i < slots.Length; i++)
                {
                    if (row.IsSlotOverridden(i))
                        ValidateAndFreezeRawOverride(thread, preNames[i], slots[i]!);
                }
            }
        }

        return slots;
    }

    private IReadOnlyDictionary<string, IStarlarkValue> BuildPredeclaredFromRowBuffer(
        StarlarkThread thread,
        StarlarkRowBuffer row)
    {
        if (_hostFactories.Count == 0 && !row.HasOverrides)
            return _basePredeclared;

        var preNames = PredeclaredNamesList;
        var dynamicBindings = new Dictionary<string, IStarlarkValue>(_hostFactories.Count + preNames.Count, StringComparer.Ordinal);

        if (row.HasOverrides)
        {
            var rowSlots = row.SlotsSpan;
            for (var i = 0; i < rowSlots.Length; i++)
            {
                if (row.IsSlotOverridden(i))
                {
                    var val = rowSlots[i]!;
                    ValidateAndFreezeRawOverride(thread, preNames[i], val);
                    dynamicBindings[preNames[i]] = val;
                }
            }
        }

        foreach (var (name, factory) in _hostFactories)
        {
            if (dynamicBindings.ContainsKey(name))
                continue;

            thread.Step();
            thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
            dynamicBindings[name] = factory();
        }

        return new DictionaryPredeclaredOverlay(_basePredeclared, dynamicBindings);
    }

    private IStarlarkValue?[] BuildPredeclaredSlotsRaw(
        StarlarkThread thread,
        IReadOnlyDictionary<string, IStarlarkValue>? rawOverrides)
    {
        var hasFactories = _hostFactories.Count > 0;
        var hasRawOverrides = rawOverrides is { Count: > 0 };

        if (!hasFactories && !hasRawOverrides)
            return _basePredeclaredSlots;

        IStarlarkValue?[] slots;
        if (_basePredeclaredSlots.Length == 0)
        {
            slots = [];
        }
        else
        {
            slots = new IStarlarkValue?[_basePredeclaredSlots.Length];
            _basePredeclaredSlots.AsSpan().CopyTo(slots);
        }

        if (hasFactories)
        {
            foreach (var (name, factory) in _hostFactories)
            {
                if (hasRawOverrides && rawOverrides!.ContainsKey(name))
                    continue;

                thread.Step();
                thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
                var hostObj = factory();
                if (_predeclaredSlotMap.TryGetValue(name, out var fIdx))
                    slots[fIdx] = hostObj;
            }
        }

        if (hasRawOverrides)
        {
            if (rawOverrides is FrozenDictionary<string, IStarlarkValue> frozen)
            {
                foreach (var (k, v) in frozen)
                    ApplyRawOverrideSlot(thread, slots, k, v);
            }
            else if (rawOverrides is Dictionary<string, IStarlarkValue> dict)
            {
                foreach (var (k, v) in dict)
                    ApplyRawOverrideSlot(thread, slots, k, v);
            }
            else
            {
                foreach (var (k, v) in rawOverrides!)
                    ApplyRawOverrideSlot(thread, slots, k, v);
            }
        }

        return slots;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void ApplyRawOverrideSlot(
        StarlarkThread thread,
        IStarlarkValue?[] slots,
        string key,
        IStarlarkValue value)
    {
        if (value is null)
        {
            throw new ArgumentException(
                $"Predeclared override '{key}' cannot be null; use StarlarkNone.Instance instead.",
                "overrides");
        }
        ValidateAndFreezeRawOverride(thread, key, value);
        if (_predeclaredSlotMap.TryGetValue(key, out var slotIdx))
            slots[slotIdx] = value;
    }

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    private IStarlarkValue?[] BuildPredeclaredSlotsWithClrOverrides(
        StarlarkThread thread,
        IReadOnlyDictionary<string, object?> overrides,
        bool exportOnly)
    {
        var hasFactories = _hostFactories.Count > 0;
        var hasOverrides = overrides.Count > 0;

        if (!hasFactories && !hasOverrides)
            return _basePredeclaredSlots;

        IStarlarkValue?[] slots;
        if (_basePredeclaredSlots.Length == 0)
        {
            slots = [];
        }
        else
        {
            slots = new IStarlarkValue?[_basePredeclaredSlots.Length];
            _basePredeclaredSlots.AsSpan().CopyTo(slots);
        }

        if (hasFactories)
        {
            foreach (var (name, factory) in _hostFactories)
            {
                if (hasOverrides && overrides.ContainsKey(name))
                    continue;

                thread.Step();
                thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
                var hostObj = factory();
                if (_predeclaredSlotMap.TryGetValue(name, out var fIdx))
                    slots[fIdx] = hostObj;
            }
        }

        if (hasOverrides)
        {
            if (overrides is Dictionary<string, object?> dict)
            {
                foreach (var (k, v) in dict)
                {
                    thread.Step();
                    var sv = StarlarkMarshal.ToStarlarkInternal(v, exportOnly, thread);
                    sv.Freeze();
                    if (_predeclaredSlotMap.TryGetValue(k, out var slotIdx))
                        slots[slotIdx] = sv;
                }
            }
            else
            {
                foreach (var (k, v) in overrides)
                {
                    thread.Step();
                    var sv = StarlarkMarshal.ToStarlarkInternal(v, exportOnly, thread);
                    sv.Freeze();
                    if (_predeclaredSlotMap.TryGetValue(k, out var slotIdx))
                        slots[slotIdx] = sv;
                }
            }
        }

        return slots;
    }

    private IReadOnlyDictionary<string, IStarlarkValue> BuildPredeclaredRaw(
        StarlarkThread thread,
        IReadOnlyDictionary<string, IStarlarkValue>? rawOverrides)
    {
        var hasFactories = _hostFactories.Count > 0;
        var hasRawOverrides = rawOverrides is { Count: > 0 };

        if (!hasFactories && !hasRawOverrides)
            return _basePredeclared;

        if (!hasFactories &&
            rawOverrides is FrozenDictionary<string, IStarlarkValue> frozen &&
            ReferenceEquals(frozen.Comparer, StringComparer.Ordinal))
        {
            var shadowsBase = false;
            foreach (var (k, v) in frozen)
            {
                if (v is null)
                {
                    throw new ArgumentException(
                        $"Predeclared override '{k}' cannot be null; use StarlarkNone.Instance instead.",
                        nameof(rawOverrides));
                }
                ValidateAndFreezeRawOverride(thread, k, v);
                if (!shadowsBase && _basePredeclared.ContainsKey(k))
                    shadowsBase = true;
            }
            return new FrozenPredeclaredOverlay(_basePredeclared, frozen, shadowsBase);
        }

        var capacity = _hostFactories.Count + (rawOverrides?.Count ?? 0);
        var dynamicBindings = new Dictionary<string, IStarlarkValue>(capacity, StringComparer.Ordinal);

        if (hasFactories)
        {
            foreach (var (name, factory) in _hostFactories)
            {
                if (hasRawOverrides && rawOverrides!.ContainsKey(name))
                    continue;

                thread.Step();
                thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
                dynamicBindings[name] = factory();
            }
        }

        if (hasRawOverrides)
        {
            foreach (var (k, v) in rawOverrides!)
            {
                if (v is null)
                {
                    throw new ArgumentException(
                        $"Predeclared override '{k}' cannot be null; use StarlarkNone.Instance instead.",
                        nameof(rawOverrides));
                }
                ValidateAndFreezeRawOverride(thread, k, v);
                dynamicBindings[k] = v;
            }
        }

        return new DictionaryPredeclaredOverlay(_basePredeclared, dynamicBindings);
    }

    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    private IReadOnlyDictionary<string, IStarlarkValue> BuildPredeclaredWithClrOverrides(
        StarlarkThread thread,
        IReadOnlyDictionary<string, object?> overrides,
        bool exportOnly)
    {
        var hasFactories = _hostFactories.Count > 0;
        var hasOverrides = overrides.Count > 0;

        if (!hasFactories && !hasOverrides)
            return _basePredeclared;

        var capacity = _hostFactories.Count + overrides.Count;
        var dynamicBindings = new Dictionary<string, IStarlarkValue>(capacity, StringComparer.Ordinal);

        if (hasFactories)
        {
            foreach (var (name, factory) in _hostFactories)
            {
                if (hasOverrides && overrides.ContainsKey(name))
                    continue;

                thread.Step();
                thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
                dynamicBindings[name] = factory();
            }
        }

        if (hasOverrides)
        {
            foreach (var (k, v) in overrides)
            {
                thread.Step();
                var sv = StarlarkMarshal.ToStarlarkInternal(v, exportOnly, thread);
                sv.Freeze();
                dynamicBindings[k] = sv;
            }
        }

        return new DictionaryPredeclaredOverlay(_basePredeclared, dynamicBindings);
    }

    private StarlarkThread CreateThread(StarlarkExecutionOptions? options, out StarlarkExecutionScope scope)
    {
        var limits = _resourceLimits.TightenWith(options);

        var thread = new StarlarkThread
        {
            Name = Filename,
            Config = _threadConfig,
            Print = _print,
            MaxSteps = limits.MaxSteps,
            MaxCallStackDepth = limits.MaxCallStackDepth,
            MaxAllocBytes = limits.MaxAllocBytes,
            MaxIntBits = limits.MaxIntBits,
            MaxCompareDepth = limits.MaxCompareDepth,
            MaxTraversalDepth = limits.MaxTraversalDepth,
            MaxEvalDepth = limits.MaxEvalDepth,
        };

        var needsLoadToken = _hasLoadStatements && _fileResolver is not null;
        scope = StarlarkExecutionScope.Begin(thread, options, needsLoadToken);
        var loadToken = scope.Token;
        var loadDeadline = scope.DeadlineTimestamp;

        if (_hasLoadStatements)
        {
            Dictionary<string, StringDict>? loadedCache = null;
            Dictionary<string, StringDict>? loadedByPath = null;
            HashSet<string>? inProgress = null;
            HashSet<string>? inProgressPaths = null;
            var dynamicLoadedCount = 0;
            long aggregateSourceBytes = 0;
            var pathComparer = StringComparer.Ordinal;

            thread.Load = (t, moduleName) =>
            {
                t.CheckDeadlineNow();

                if (loadedCache is null)
                {
                    loadedCache = new Dictionary<string, StringDict>(_modules.Count, StringComparer.Ordinal);
                    foreach (var (name, exports) in _modules)
                        loadedCache[name] = exports;
                }

                if (loadedCache.TryGetValue(moduleName, out var cached))
                    return cached;

                inProgress ??= new HashSet<string>(StringComparer.Ordinal);
                if (!inProgress.Add(moduleName))
                    throw new StarlarkEvalException($"cycle in load graph involving {moduleName}");

                string? canonicalPath = null;
                try
                {
                    if (_compilationLimits.MaxLoadDepth > 0 && inProgress.Count > _compilationLimits.MaxLoadDepth)
                    {
                        throw new StarlarkEvalException(
                            $"exceeded maximum load depth ({_compilationLimits.MaxLoadDepth})",
                            StarlarkErrorKind.TraversalLimitExceeded);
                    }

                    (string Path, string Source) resolved;
                    try
                    {
                        resolved = _fileResolver?.Invoke(moduleName, _compilationLimits.MaxSourceBytes, loadToken, loadDeadline)
                                   ?? throw new StarlarkEvalException($"cannot load {moduleName}");
                    }
                    catch (OperationCanceledException) when (
                        t.CancelReason is not null || (loadDeadline.HasValue && StarlarkThread.IsDeadlineExceeded(loadDeadline.Value)))
                    {
                        t.CheckDeadlineNow();
                        throw new StarlarkEvalException(
                            $"Starlark computation cancelled: {t.CancelReason ?? "timeout"}",
                            t.CancelKind);
                    }

                    canonicalPath = resolved.Path;
                    loadedByPath ??= new Dictionary<string, StringDict>(pathComparer);
                    if (loadedByPath.TryGetValue(canonicalPath, out var cachedByPath))
                    {
                        loadedCache[moduleName] = cachedByPath;
                        return cachedByPath;
                    }

                    inProgressPaths ??= new HashSet<string>(pathComparer);
                    if (!inProgressPaths.Add(canonicalPath))
                        throw new StarlarkEvalException($"cycle in load graph involving {moduleName}");

                    if (_compilationLimits.MaxLoadedModules > 0 &&
                        dynamicLoadedCount >= _compilationLimits.MaxLoadedModules)
                    {
                        throw new StarlarkEvalException(
                            $"exceeded maximum loaded module count ({_compilationLimits.MaxLoadedModules})",
                            StarlarkErrorKind.AllocationLimitExceeded);
                    }

                    var sourceBytes = Encoding.UTF8.GetByteCount(resolved.Source);
                    if (_compilationLimits.MaxSourceBytes > 0 && sourceBytes > _compilationLimits.MaxSourceBytes)
                    {
                        throw new StarlarkEvalException(
                            $"module source exceeds maximum size ({_compilationLimits.MaxSourceBytes} bytes)",
                            StarlarkErrorKind.AllocationLimitExceeded);
                    }

                    if (_compilationLimits.MaxAggregateModuleSourceBytes > 0 &&
                        aggregateSourceBytes + sourceBytes > _compilationLimits.MaxAggregateModuleSourceBytes)
                    {
                        throw new StarlarkEvalException(
                            $"aggregate loaded module source exceeds maximum size ({_compilationLimits.MaxAggregateModuleSourceBytes} bytes)",
                            StarlarkErrorKind.AllocationLimitExceeded);
                    }

                    t.Step(StarlarkThread.BulkStepCost(sourceBytes));
                    dynamicLoadedCount++;
                    aggregateSourceBytes += sourceBytes;

                    StringDict loadedGlobals;
                    try
                    {
                        loadedGlobals = StarlarkEval.ExecFileInternal(
                            t,
                            resolved.Path,
                            resolved.Source,
                            BuildModulePredeclared(t),
                            _fileOptions,
                            _backend,
                            _compilationLimits,
                            loadToken);
                    }
                    catch (OperationCanceledException) when (
                        t.CancelReason is not null || (loadDeadline.HasValue && StarlarkThread.IsDeadlineExceeded(loadDeadline.Value)))
                    {
                        t.CheckDeadlineNow();
                        throw new StarlarkEvalException(
                            $"Starlark computation cancelled: {t.CancelReason ?? "timeout"}",
                            t.CancelKind);
                    }

                    loadedCache[moduleName] = loadedGlobals;
                    loadedByPath[canonicalPath] = loadedGlobals;
                    return loadedGlobals;
                }
                finally
                {
                    if (canonicalPath is not null)
                        inProgressPaths?.Remove(canonicalPath);
                    inProgress.Remove(moduleName);
                }
            };
        }

        return thread;
    }

    private StringDict BuildModulePredeclared(StarlarkThread thread)
    {
        var copy = new StringDict(_basePredeclared.Count + _hostFactories.Count);
        foreach (var (k, v) in _basePredeclared)
            copy[k] = v;

        if (_hostFactories.Count > 0)
        {
            foreach (var (name, factory) in _hostFactories)
            {
                thread.Step();
                thread.ChargeAlloc(AllocCost.ObjectHeaderBytes, "host factory");
                copy[name] = factory();
            }
        }

        return copy;
    }

    /// <summary>
    /// Zero-copy concrete overlay for <see cref="FrozenDictionary{TKey, TValue}"/> per-row bindings.
    /// Probes the L1-resident base dictionary first whenever row keys do not shadow base globals.
    /// </summary>
    private sealed class FrozenPredeclaredOverlay(
        FrozenDictionary<string, IStarlarkValue> baseDict,
        FrozenDictionary<string, IStarlarkValue> overrides,
        bool shadowsBase) : IReadOnlyDictionary<string, IStarlarkValue>
    {
        public IStarlarkValue this[string key] =>
            TryGetValue(key, out var val) ? val : throw new KeyNotFoundException($"Key '{key}' not found.");

        public IEnumerable<string> Keys
        {
            get
            {
                foreach (var k in overrides.Keys)
                    yield return k;
                foreach (var k in baseDict.Keys)
                {
                    if (!overrides.ContainsKey(k))
                        yield return k;
                }
            }
        }

        public IEnumerable<IStarlarkValue> Values
        {
            get
            {
                foreach (var v in overrides.Values)
                    yield return v;
                foreach (var (k, v) in baseDict)
                {
                    if (!overrides.ContainsKey(k))
                        yield return v;
                }
            }
        }

        public int Count
        {
            get
            {
                if (!shadowsBase)
                    return baseDict.Count + overrides.Count;

                var count = baseDict.Count;
                foreach (var k in overrides.Keys)
                {
                    if (!baseDict.ContainsKey(k))
                        count++;
                }
                return count;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool ContainsKey(string key) =>
            baseDict.ContainsKey(key) || overrides.ContainsKey(key);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(string key, [MaybeNullWhen(false)] out IStarlarkValue value) =>
            shadowsBase
                ? (overrides.TryGetValue(key, out value) || baseDict.TryGetValue(key, out value))
                : (baseDict.TryGetValue(key, out value) || overrides.TryGetValue(key, out value));

        public IEnumerator<KeyValuePair<string, IStarlarkValue>> GetEnumerator()
        {
            foreach (var kv in overrides)
                yield return kv;
            foreach (var kv in baseDict)
            {
                if (!overrides.ContainsKey(kv.Key))
                    yield return kv;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// Concrete overlay for <see cref="Dictionary{TKey, TValue}"/> per-row bindings and host factories.
    /// </summary>
    private sealed class DictionaryPredeclaredOverlay(
        FrozenDictionary<string, IStarlarkValue> baseDict,
        Dictionary<string, IStarlarkValue> overrides) : IReadOnlyDictionary<string, IStarlarkValue>
    {
        public IStarlarkValue this[string key] =>
            TryGetValue(key, out var val) ? val : throw new KeyNotFoundException($"Key '{key}' not found.");

        public IEnumerable<string> Keys
        {
            get
            {
                foreach (var k in overrides.Keys)
                    yield return k;
                foreach (var k in baseDict.Keys)
                {
                    if (!overrides.ContainsKey(k))
                        yield return k;
                }
            }
        }

        public IEnumerable<IStarlarkValue> Values
        {
            get
            {
                foreach (var v in overrides.Values)
                    yield return v;
                foreach (var (k, v) in baseDict)
                {
                    if (!overrides.ContainsKey(k))
                        yield return v;
                }
            }
        }

        public int Count
        {
            get
            {
                var count = baseDict.Count;
                foreach (var k in overrides.Keys)
                {
                    if (!baseDict.ContainsKey(k))
                        count++;
                }
                return count;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool ContainsKey(string key) =>
            overrides.ContainsKey(key) || baseDict.ContainsKey(key);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool TryGetValue(string key, [MaybeNullWhen(false)] out IStarlarkValue value) =>
            overrides.TryGetValue(key, out value) || baseDict.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, IStarlarkValue>> GetEnumerator()
        {
            foreach (var kv in overrides)
                yield return kv;
            foreach (var kv in baseDict)
            {
                if (!overrides.ContainsKey(kv.Key))
                    yield return kv;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

/// <summary>
/// Manages per-call monotonic deadline and cooperative cancellation registrations for a <see cref="StarlarkThread"/>,
/// preventing late timer callbacks from poisoning a completed <see cref="StarlarkExecutionResult"/>.
/// </summary>
internal readonly struct StarlarkExecutionScope : IDisposable
{
    private sealed class ScopeState(StarlarkThread thread)
    {
        private int _disarmed;
        private int _completed;
        private string? _scopeCancelReason;

        public bool IsCompleted => Volatile.Read(ref _completed) != 0;
        public string? ScopeCancelReason => Volatile.Read(ref _scopeCancelReason);

        public void Disarm() => Volatile.Write(ref _disarmed, 1);

        public void MarkCompleted()
        {
            Volatile.Write(ref _disarmed, 1);
            Volatile.Write(ref _completed, 1);
        }

        public void CancelFromCallback(string reason, StarlarkErrorKind kind)
        {
            if (Volatile.Read(ref _disarmed) != 0)
                return;

            if (thread.CancelReason is null)
            {
                thread.Cancel(reason, kind);
                Interlocked.CompareExchange(ref _scopeCancelReason, reason, null);
            }
        }
    }

    private readonly StarlarkThread? _thread;
    private readonly ScopeState? _state;
    private readonly CancellationTokenSource? _timeoutCts;
    private readonly CancellationTokenSource? _linkedCts;
    private readonly CancellationTokenRegistration _externalReg;
    private readonly CancellationTokenRegistration _timeoutReg;

    public CancellationToken Token { get; }
    public long? DeadlineTimestamp { get; }
    public string? ScopeCancelReason => _state?.ScopeCancelReason;

    private StarlarkExecutionScope(
        StarlarkThread? thread,
        ScopeState? state,
        CancellationToken token,
        long? deadlineTimestamp,
        CancellationTokenSource? timeoutCts,
        CancellationTokenSource? linkedCts,
        CancellationTokenRegistration externalReg,
        CancellationTokenRegistration timeoutReg)
    {
        _thread = thread;
        _state = state;
        Token = token;
        DeadlineTimestamp = deadlineTimestamp;
        _timeoutCts = timeoutCts;
        _linkedCts = linkedCts;
        _externalReg = externalReg;
        _timeoutReg = timeoutReg;
    }

    public static StarlarkExecutionScope Begin(
        StarlarkThread thread,
        StarlarkExecutionOptions? options,
        bool needsCancellationToken = true)
    {
        if (options is null)
            return default;

        var externalCt = options.CancellationToken;
        var hasExternal = externalCt.CanBeCanceled;
        var hasTimeout = options.Timeout.HasValue;

        if (!hasExternal && !hasTimeout)
            return default;

        if (hasExternal && externalCt.IsCancellationRequested)
        {
            thread.Cancel("cancelled", StarlarkErrorKind.Cancelled);
            return new StarlarkExecutionScope(thread, state: null, externalCt, null, null, null, default, default);
        }

        // Fast path: timeout-only on a program without dynamic load() needs only the lock-free monotonic deadline.
        if (!hasExternal && !needsCancellationToken)
        {
            var deadlineOnly = StarlarkThread.ComputeDeadlineTimestamp(options.Timeout!.Value);
            thread.SetDeadline(deadlineOnly);
            return new StarlarkExecutionScope(thread, state: null, default, deadlineOnly, null, null, default, default);
        }

        var state = new ScopeState(thread);
        CancellationTokenSource? timeoutCts = null;
        CancellationTokenSource? linkedCts = null;
        CancellationTokenRegistration externalReg = default;
        CancellationTokenRegistration timeoutReg = default;
        long? deadlineTimestamp = null;

        try
        {
            if (hasExternal)
            {
                externalReg = externalCt.Register(
                    static s => ((ScopeState)s!).CancelFromCallback("cancelled", StarlarkErrorKind.Cancelled),
                    state,
                    useSynchronizationContext: false);
            }

            if (hasTimeout)
            {
                var timeout = options.Timeout!.Value;
                deadlineTimestamp = StarlarkThread.ComputeDeadlineTimestamp(timeout);
                thread.SetDeadline(deadlineTimestamp.Value);

                if (needsCancellationToken)
                {
                    timeoutCts = new CancellationTokenSource(timeout);
                    timeoutReg = timeoutCts.Token.Register(
                        static s => ((ScopeState)s!).CancelFromCallback("timeout", StarlarkErrorKind.Cancelled),
                        state,
                        useSynchronizationContext: false);
                }
            }

            CancellationToken effectiveToken;
            if (hasExternal && timeoutCts is not null)
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt, timeoutCts.Token);
                effectiveToken = linkedCts.Token;
            }
            else
            {
                effectiveToken = timeoutCts?.Token ?? externalCt;
            }

            return new StarlarkExecutionScope(
                thread,
                state,
                effectiveToken,
                deadlineTimestamp,
                timeoutCts,
                linkedCts,
                externalReg,
                timeoutReg);
        }
        catch
        {
            state.Disarm();
            thread.ClearDeadline();
            externalReg.Dispose();
            timeoutReg.Dispose();
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Marks the scoped execution as completed normally so late timer/cancellation callbacks
    /// cannot poison the thread after the call has already succeeded.
    /// </summary>
    public void Complete() => _state?.MarkCompleted();

    public void Dispose()
    {
        _state?.Disarm();
        _thread?.ClearDeadline();

        // CancellationTokenRegistration.Dispose() waits for any in-flight callback to exit.
        _externalReg.Dispose();
        _timeoutReg.Dispose();
        _linkedCts?.Dispose();
        _timeoutCts?.Dispose();

        // If a timer/cancellation callback raced after the final Step() but before Complete(),
        // clear the scope-originated cancel state so the completed StarlarkExecutionResult remains usable.
        if (_state is { IsCompleted: true, ScopeCancelReason: { } scopeReason } &&
            _thread is not null &&
            string.Equals(_thread.CancelReason, scopeReason, StringComparison.Ordinal))
        {
            _thread.Uncancel();
        }
    }
}

/// <summary>
/// Holds the frozen top-level globals and thread state produced by <see cref="StarlarkEnvironment.Execute"/>
/// or <see cref="StarlarkProgram.Execute(StarlarkExecutionOptions?)"/>.
/// <para>
/// <b>Thread-safety, timeout &amp; reuse contract:</b> Frozen <see cref="Globals"/> may be read concurrently when their
/// contents permit it. <c>Get</c>, <c>TryGet</c>, <c>Call</c>, and <c>CallRaw</c> mutate <see cref="Thread"/>'s
/// counters/stack and must not be invoked concurrently on the same <see cref="StarlarkExecutionResult"/> instance.
/// Supply <see cref="StarlarkExecutionOptions"/> to bound output marshaling or subsequent function calls.
/// If a call fails solely due to its per-call <see cref="StarlarkExecutionOptions"/> (<c>Timeout</c>,
/// <c>CancellationToken</c>, or a tightened per-call <c>MaxSteps</c> below <see cref="Thread"/>'s cumulative limit),
/// the per-call cancellation is cleared on unwind so pure Starlark globals/functions remain callable within the
/// remaining cumulative thread budgets (any mutable CLR host state modified prior to cancellation is not rolled back).
/// Exhausting <see cref="Thread"/>'s cumulative <c>MaxSteps</c> or calling <see cref="StarlarkThread.Cancel(string)"/>
/// directly leaves <see cref="Thread"/> permanently cancelled.
/// </para>
/// </summary>
public sealed class StarlarkExecutionResult
{
    private readonly CompiledFile? _compiledFile;
    private readonly IStarlarkValue?[]? _globalSlots;
    private IReadOnlyDictionary<string, IStarlarkValue>? _globals;
    private readonly bool _exportOnly;
    private readonly bool _validateRawInputs;

    public StarlarkThread Thread { get; }

    public IReadOnlyDictionary<string, IStarlarkValue> Globals =>
        Volatile.Read(ref _globals) ?? EnsureGlobalsDictionary();

    public StarlarkExecutionResult(StarlarkThread thread, IReadOnlyDictionary<string, IStarlarkValue> globals)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(globals);
        Thread = thread;
        _exportOnly = true;
        _validateRawInputs = false;

        var copy = new Dictionary<string, IStarlarkValue>(globals.Count, StringComparer.Ordinal);
        foreach (var (k, v) in globals)
        {
            v.Freeze();
            copy[k] = v;
        }
        _globals = new ReadOnlyDictionary<string, IStarlarkValue>(copy);
    }

    private StarlarkExecutionResult(
        StarlarkThread thread,
        CompiledFile? compiledFile,
        IStarlarkValue?[]? globalSlots,
        ReadOnlyDictionary<string, IStarlarkValue>? globals,
        bool exportOnly,
        bool validateRawInputs)
    {
        Thread = thread;
        _compiledFile = compiledFile;
        _globalSlots = globalSlots;
        _globals = globals;
        _exportOnly = exportOnly;
        _validateRawInputs = validateRawInputs;
    }

    internal static StarlarkExecutionResult FromOwned(
        StarlarkThread thread,
        StringDict ownedFrozenGlobals,
        bool exportOnly = true,
        bool validateRawInputs = false) =>
        new(thread, null, null, new ReadOnlyDictionary<string, IStarlarkValue>(ownedFrozenGlobals), exportOnly, validateRawInputs);

    internal static StarlarkExecutionResult FromSlots(
        StarlarkThread thread,
        CompiledFile compiledFile,
        IStarlarkValue?[] globalSlots,
        bool exportOnly = true,
        bool validateRawInputs = false)
    {
        return new(thread, compiledFile, globalSlots, null, exportOnly, validateRawInputs);
    }

    private IReadOnlyDictionary<string, IStarlarkValue> EnsureGlobalsDictionary()
    {
        var infoGlobals = _compiledFile!.ModuleInfo.Globals;
        var slots = _globalSlots!;

        var dict = new StringDict(infoGlobals.Count);
        for (var i = 0; i < infoGlobals.Count; i++)
        {
            if (slots[i] is { } v)
                dict[infoGlobals[i].First!.Name] = v;
        }
        var ro = new ReadOnlyDictionary<string, IStarlarkValue>(dict);
        return Interlocked.CompareExchange(ref _globals, ro, null) ?? ro;
    }

    private bool TryLookupGlobal(string name, [NotNullWhen(true)] out IStarlarkValue? value)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_globalSlots is { } slots)
        {
            var found = _compiledFile!.LookupGlobal(slots, name);
            if (found is not null)
            {
                value = found;
                return true;
            }
            value = null;
            return false;
        }

        return _globals!.TryGetValue(name, out value);
    }

    /// <summary>Returns the raw <see cref="IStarlarkValue"/> bound to <paramref name="name"/>, or <c>null</c> if absent.</summary>
    public IStarlarkValue? GetRaw(string name) =>
        TryLookupGlobal(name, out var val) ? val : null;

    private IStarlarkValue GetRequiredRaw(string name) =>
        TryLookupGlobal(name, out var val)
            ? val
            : throw new KeyNotFoundException($"Starlark global '{name}' was not defined.");

    /// <summary>Retrieves a top-level string global without reflection (AOT-safe).</summary>
    public string GetString(string name) => GetRequiredRaw(name).AsString();

    /// <summary>Attempts to retrieve a top-level string global without reflection; returns <c>false</c> if absent or not a string.</summary>
    public bool TryGetString(string name, [NotNullWhen(true)] out string? value)
    {
        if (TryLookupGlobal(name, out var raw) && raw.TryGetString(out value))
            return true;
        value = null;
        return false;
    }

    /// <summary>Retrieves a defensive copy of a top-level <c>bytes</c> global without reflection (AOT-safe).</summary>
    public byte[] GetBytes(string name) => GetRequiredRaw(name).AsByteArray();

    /// <summary>Attempts to retrieve a defensive copy of a top-level <c>bytes</c> global without reflection; returns <c>false</c> if absent or not <c>bytes</c>.</summary>
    public bool TryGetBytes(string name, [NotNullWhen(true)] out byte[]? value)
    {
        if (TryLookupGlobal(name, out var raw) && raw.TryGetBytes(out value))
            return true;
        value = null;
        return false;
    }

    /// <summary>Retrieves a zero-copy <see cref="ReadOnlySpan{T}"/> view over a top-level <c>bytes</c> global without reflection (AOT-safe).</summary>
    public ReadOnlySpan<byte> GetBytesSpan(string name) => GetRequiredRaw(name).AsBytes();

    /// <summary>Retrieves a top-level boolean global without reflection (AOT-safe).</summary>
    public bool GetBoolean(string name) => GetRequiredRaw(name).AsBoolean();

    /// <summary>Attempts to retrieve a top-level boolean global without reflection; returns <c>false</c> if absent or not a bool.</summary>
    public bool TryGetBoolean(string name, out bool value)
    {
        if (TryLookupGlobal(name, out var raw) && raw.TryGetBoolean(out value))
            return true;
        value = false;
        return false;
    }

    /// <summary>Retrieves a top-level 64-bit integer global without reflection (AOT-safe).</summary>
    public long GetInt64(string name) => GetRequiredRaw(name).AsInt64();

    /// <summary>Attempts to retrieve a top-level 64-bit integer global without reflection; returns <c>false</c> if absent or out of range.</summary>
    public bool TryGetInt64(string name, out long value)
    {
        if (TryLookupGlobal(name, out var raw) && raw.TryGetInt64(out value))
            return true;
        value = 0;
        return false;
    }

    /// <summary>Retrieves a top-level 32-bit integer global without reflection (AOT-safe).</summary>
    public int GetInt32(string name) => GetRequiredRaw(name).AsInt32();

    /// <summary>Attempts to retrieve a top-level 32-bit integer global without reflection; returns <c>false</c> if absent or out of range.</summary>
    public bool TryGetInt32(string name, out int value)
    {
        if (TryLookupGlobal(name, out var raw) && raw.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }

    /// <summary>Retrieves a top-level arbitrary-precision integer global without reflection (AOT-safe).</summary>
    public BigInteger GetBigInteger(string name) => GetRequiredRaw(name).AsBigInteger();

    /// <summary>Attempts to retrieve a top-level arbitrary-precision integer global without reflection; returns <c>false</c> if absent or not an int.</summary>
    public bool TryGetBigInteger(string name, out BigInteger value)
    {
        if (TryLookupGlobal(name, out var raw) && raw.TryGetBigInteger(out value))
            return true;
        value = BigInteger.Zero;
        return false;
    }

    /// <summary>Retrieves a top-level float (or int) global as <see cref="double"/> without reflection (AOT-safe).</summary>
    public double GetDouble(string name) => GetRequiredRaw(name).AsDouble();

    /// <summary>Attempts to retrieve a top-level float (or int) global as <see cref="double"/> without reflection.</summary>
    public bool TryGetDouble(string name, out double value)
    {
        if (TryLookupGlobal(name, out var raw) && raw.TryGetDouble(out value))
            return true;
        value = 0;
        return false;
    }

    /// <summary>Retrieves a top-level float, int, or exact decimal string global as <see cref="decimal"/> without reflection (AOT-safe).</summary>
    public decimal GetDecimal(string name) => GetRequiredRaw(name).AsDecimal();

    /// <summary>Attempts to retrieve a top-level float, int, or exact decimal string global as <see cref="decimal"/> without reflection.</summary>
    public bool TryGetDecimal(string name, out decimal value)
    {
        if (TryLookupGlobal(name, out var raw) && raw.TryGetDecimal(out value))
            return true;
        value = default;
        return false;
    }

    /// <summary>
    /// Retrieves a top-level global and converts it to a standard .NET object
    /// within <see cref="Thread"/>'s step, allocation, and traversal depth budgets.
    /// </summary>
    public object? Get(string name, StarlarkExecutionOptions? options = null)
    {
        var val = GetRequiredRaw(name);
        return InvokeWithOptions(options, () => StarlarkMarshal.FromStarlarkInternal(val, Thread));
    }

    /// <summary>
    /// Retrieves a top-level global and converts it to <typeparamref name="T"/>
    /// within <see cref="Thread"/>'s step, allocation, and traversal depth budgets.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public T Get<T>(string name, StarlarkExecutionOptions? options = null)
    {
        var val = GetRequiredRaw(name);
        return InvokeWithOptions(options, () => StarlarkMarshal.FromStarlarkInternal<T>(val, Thread));
    }

    /// <summary>
    /// Attempts to retrieve and convert a top-level global to <typeparamref name="T"/>
    /// within <see cref="Thread"/>'s step, allocation, and traversal depth budgets.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public bool TryGet<T>(string name, out T value) =>
        TryGet(name, options: null, out value);

    /// <summary>
    /// Attempts to retrieve and convert a top-level global to <typeparamref name="T"/>
    /// using per-call <paramref name="options"/> within <see cref="Thread"/>'s budgets.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public bool TryGet<T>(string name, StarlarkExecutionOptions? options, out T value)
    {
        if (TryLookupGlobal(name, out var val))
        {
            value = InvokeWithOptions(options, () => StarlarkMarshal.FromStarlarkInternal<T>(val, Thread));
            return true;
        }
        value = default!;
        return false;
    }

    /// <summary>
    /// Invokes a zero-argument Starlark function defined in the script's globals and converts
    /// the return value to <typeparamref name="T"/> within <see cref="Thread"/>'s cumulative budgets.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public T Call<T>(string functionName, StarlarkExecutionOptions? options = null) =>
        InvokeWithOptions(
            options,
            () =>
            {
                var raw = CallRawUnscoped(functionName, StarlarkTuple.Empty, []);
                return StarlarkMarshal.FromStarlarkInternal<T>(raw, Thread);
            });

    /// <summary>
    /// Invokes a Starlark callable defined in the script's globals using pre-built Starlark arguments
    /// within <see cref="Thread"/>'s cumulative budgets.
    /// </summary>
    public IStarlarkValue CallRaw(
        string functionName,
        StarlarkTuple args,
        IReadOnlyList<(string, IStarlarkValue)>? kwargs = null,
        StarlarkExecutionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        return InvokeWithOptions(options, () => CallRawUnscoped(functionName, args, kwargs));
    }

    private IStarlarkValue CallRawUnscoped(
        string functionName,
        StarlarkTuple args,
        IReadOnlyList<(string, IStarlarkValue)>? kwargs)
    {
        if (!TryLookupGlobal(functionName, out var fnVal))
            throw new KeyNotFoundException($"Starlark function '{functionName}' was not defined.");
        if (fnVal is not ICallable)
            throw new StarlarkEvalException($"'{functionName}' ({fnVal.TypeName}) is not callable.", StarlarkErrorKind.TypeError);

        for (var i = 0; i < args.Len; i++)
            ValidateCallRawArg(args.Index(i), $"argument #{i + 1}");

        if (kwargs is { Count: > 0 })
        {
            for (var i = 0; i < kwargs.Count; i++)
                ValidateCallRawArg(kwargs[i].Item2, $"keyword argument '{kwargs[i].Item1}'");
        }

        return StarlarkEval.Call(Thread, fnVal, args, kwargs ?? []);
    }

    private void ValidateCallRawArg(IStarlarkValue value, string location)
    {
        if (value is null)
            throw new ArgumentException($"CallRaw {location} cannot be null; use StarlarkNone.Instance instead.");

        if (value is StarlarkInt vi)
        {
            StarlarkEval.CheckIntBits(Thread, vi);
            return;
        }

        if (value is StarlarkString sv)
        {
            if (_validateRawInputs && sv.Len >= 64)
                Thread.Step(StarlarkThread.BulkStepCost(sv.Len));
            return;
        }

        if (value is StarlarkBytes bv)
        {
            if (_validateRawInputs && bv.Len >= 64)
                Thread.Step(StarlarkThread.BulkStepCost(bv.Len));
            return;
        }

        if (value is StarlarkNone or StarlarkBool or StarlarkFloat)
            return;

        if (value is StarlarkHostObject hostObj)
        {
            if (_exportOnly && !hostObj.ExportOnly)
            {
                throw new InvalidOperationException(
                    $"Cannot pass permissive StarlarkHostObject '{hostObj.TypeName}' as CallRaw {location} while exportOnly is enabled. " +
                    "Construct the StarlarkHostObject with exportOnly: true or use the CLR-marshaling APIs.");
            }
            return;
        }

        if (_validateRawInputs)
        {
            var checkInts = Thread.MaxIntBits > 0;
            var checkExportOnly = _exportOnly;
            StarlarkValueOps.WalkValueGraph([value], node =>
            {
                if (checkInts && node is StarlarkInt nestedInt)
                    StarlarkEval.CheckIntBits(Thread, nestedInt);
                else if (checkExportOnly && node is StarlarkHostObject { ExportOnly: false } nestedHost)
                {
                    throw new InvalidOperationException(
                        $"Cannot pass permissive StarlarkHostObject '{nestedHost.TypeName}' inside CallRaw {location} while exportOnly is enabled. " +
                        "Construct the StarlarkHostObject with exportOnly: true or use the CLR-marshaling APIs.");
                }
            }, Thread, "CallRaw argument validation");
        }
    }

    private TResult InvokeWithOptions<TResult>(StarlarkExecutionOptions? options, Func<TResult> action)
    {
        if (options is null)
            return action();

        var wasUncancelled = Thread.CancelReason is null;
        var savedMaxSteps = Thread.MaxSteps;
        var savedMaxAlloc = Thread.MaxAllocBytes;
        var savedMaxIntBits = Thread.MaxIntBits;
        var savedMaxCallStack = Thread.MaxCallStackDepth;
        var savedMaxTraversal = Thread.MaxTraversalDepth;
        var savedMaxEvalDepth = Thread.MaxEvalDepth;
        var tightened = false;
        var tightenedSteps = false;
        StarlarkExecutionScope scope = default;

        try
        {
            if (options.MaxSteps is { } callSteps)
            {
                var callCap = Thread.Steps > ulong.MaxValue - callSteps
                    ? ulong.MaxValue
                    : Thread.Steps + callSteps;
                if (callCap < savedMaxSteps)
                {
                    Thread.MaxSteps = callCap;
                    tightened = true;
                    tightenedSteps = true;
                }
            }

            if (options.MaxAllocBytes is { } callAlloc)
            {
                var callCap = AllocCost.SaturatingAdd(Thread.AllocatedBytes, callAlloc);
                if (callCap < savedMaxAlloc)
                {
                    Thread.MaxAllocBytes = callCap;
                    tightened = true;
                }
            }

            if (options.MaxIntBits is { } optBits and > 0)
            {
                var effectiveBits = savedMaxIntBits == 0 ? optBits : Math.Min(savedMaxIntBits, optBits);
                if (effectiveBits != savedMaxIntBits)
                {
                    Thread.MaxIntBits = effectiveBits;
                    tightened = true;
                }
            }

            if (options.MaxCallStackDepth is { } optStack && optStack < savedMaxCallStack)
            {
                Thread.MaxCallStackDepth = optStack;
                tightened = true;
            }

            if (options.MaxTraversalDepth is { } optTrav && optTrav < savedMaxTraversal)
            {
                Thread.MaxTraversalDepth = optTrav;
                tightened = true;
            }

            if (options.MaxEvalDepth is { } optEval && optEval < savedMaxEvalDepth)
            {
                Thread.MaxEvalDepth = optEval;
                tightened = true;
            }

            scope = StarlarkExecutionScope.Begin(Thread, options, needsCancellationToken: Thread.Load is not null);
            StarlarkProgram.ThrowIfAlreadyCancelled(Thread);
            var result = action();
            scope.Complete();
            return result;
        }
        finally
        {
            var scopeReason = scope.ScopeCancelReason;
            var scopeDeadline = scope.DeadlineTimestamp;
            scope.Dispose();

            if (tightened)
            {
                Thread.MaxSteps = savedMaxSteps;
                Thread.MaxAllocBytes = savedMaxAlloc;
                Thread.MaxIntBits = savedMaxIntBits;
                Thread.MaxCallStackDepth = savedMaxCallStack;
                Thread.MaxTraversalDepth = savedMaxTraversal;
                Thread.MaxEvalDepth = savedMaxEvalDepth;
            }

            if (wasUncancelled && Thread.CancelReason is { } activeReason)
            {
                var scopedCancel =
                    (scopeReason is not null && string.Equals(activeReason, scopeReason, StringComparison.Ordinal)) ||
                    (options.CancellationToken.IsCancellationRequested && string.Equals(activeReason, "cancelled", StringComparison.Ordinal)) ||
                    (scopeDeadline is { } dl && StarlarkThread.IsDeadlineExceeded(dl) && string.Equals(activeReason, "timeout", StringComparison.Ordinal)) ||
                    (tightenedSteps && Thread.Steps < savedMaxSteps && Thread.CancelKind == StarlarkErrorKind.StepLimitExceeded && string.Equals(activeReason, "too many steps", StringComparison.Ordinal));

                if (scopedCancel)
                    Thread.Uncancel();
            }
        }
    }
}