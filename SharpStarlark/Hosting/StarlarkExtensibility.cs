using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;

namespace SharpStarlark.Hosting;

/// <summary>
/// Reusable extension contract allowing library consumers and NuGet packages to register
/// C# built-ins, namespace modules, host types, or trusted <c>.star</c> libraries into
/// a <see cref="StarlarkEnvironment"/>.
/// </summary>
public interface IStarlarkExtension
{
    /// <summary>
    /// Optional semantic version identifier (for example, <c>"varlabel/1.0"</c>) recorded automatically in
    /// <see cref="StarlarkEnvironment.GetExecutionContract"/> and <see cref="StarlarkProgram.ExecutionContract"/>.
    /// </summary>
    string? SemanticIdentifier => null;

    /// <summary>
    /// Applies this extension's registrations to <paramref name="environment"/>.
    /// </summary>
    void Register(StarlarkEnvironment environment);
}

/// <summary>
/// Fluent, NativeAOT-friendly builder for constructing frozen Starlark namespace modules
/// (<see cref="StarlarkLibModule"/>) backed by C# built-in functions, constants, and nested submodules.
/// </summary>
public sealed class StarlarkModuleBuilder
{
    private static readonly FrozenSet<string> StarlarkKeywords = new[]
    {
        "and", "break", "continue", "def", "elif", "else", "for", "if", "in",
        "lambda", "load", "not", "or", "pass", "return", "while",
        "as", "async", "await", "class", "del", "except", "finally", "from",
        "global", "import", "is", "nonlocal", "raise", "try", "with", "yield",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly Dictionary<string, IStarlarkValue> _members = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new module builder with the given Starlark module/namespace identifier.
    /// </summary>
    public StarlarkModuleBuilder(string name)
    {
        ValidateIdentifier(name, nameof(name));
        Name = name;
    }

    private StarlarkModuleBuilder(string qualifiedName, bool skipValidation)
    {
        _ = skipValidation;
        Name = qualifiedName;
    }

    /// <summary>Logical module/namespace name.</summary>
    public string Name { get; }

    /// <summary>Number of members currently registered on this builder.</summary>
    public int Count => _members.Count;

    /// <summary>
    /// Registers an AOT- and trim-compatible <see cref="StarlarkBuiltinFunc"/> on this module.
    /// Ensure <paramref name="fn"/> is stateless or thread-safe when shared across concurrent executions.
    /// </summary>
    /// <param name="name">Attribute name exposed in Starlark (e.g. <c>"my_func"</c>).</param>
    /// <param name="fn">Native Starlark built-in callback.</param>
    /// <param name="qualifyDiagnosticName">
    /// When <c>true</c> (default), sets the built-in's diagnostic name to <c>"{Name}.{name}"</c>
    /// in error messages and stack traces.
    /// </param>
    public StarlarkModuleBuilder WithBuiltin(
        string name,
        StarlarkBuiltinFunc fn,
        bool qualifyDiagnosticName = true)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(fn);

        var diagName = qualifyDiagnosticName ? $"{Name}.{name}" : name;
        var builtin = new StarlarkBuiltin(diagName, fn);
        builtin.Freeze();
        _members[name] = builtin;
        return this;
    }

    /// <summary>
    /// Registers an arbitrary <see cref="IStarlarkValue"/> member on this module, freezing it in place.
    /// Completely trim- and NativeAOT-compatible.
    /// </summary>
    public StarlarkModuleBuilder WithValue(string name, IStarlarkValue value)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(value);

        value.Freeze();
        _members[name] = value;
        return this;
    }

    /// <summary>Registers a string constant on this module (AOT-safe).</summary>
    public StarlarkModuleBuilder WithConstant(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return WithValue(name, StarlarkString.Of(value));
    }

    /// <summary>Registers a 64-bit integer constant on this module (AOT-safe).</summary>
    public StarlarkModuleBuilder WithConstant(string name, long value) =>
        WithValue(name, StarlarkInt.Of(value));

    /// <summary>Registers a floating-point constant on this module (AOT-safe).</summary>
    public StarlarkModuleBuilder WithConstant(string name, double value) =>
        WithValue(name, StarlarkFloat.Of(value));

    /// <summary>Registers a boolean constant on this module (AOT-safe).</summary>
    public StarlarkModuleBuilder WithConstant(string name, bool value) =>
        WithValue(name, StarlarkBool.Of(value));

    /// <summary>Registers a nested submodule on this module (AOT-safe).</summary>
    public StarlarkModuleBuilder WithSubmodule(string name, IHasAttrs submodule)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(submodule);

        submodule.Freeze();
        _members[name] = submodule;
        return this;
    }

    /// <summary>Builds and registers a nested submodule on this module (AOT-safe).</summary>
    public StarlarkModuleBuilder WithSubmodule(string name, Action<StarlarkModuleBuilder> configure)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(configure);

        var sub = new StarlarkModuleBuilder($"{Name}.{name}", skipValidation: true);
        configure(sub);
        _members[name] = sub.Build();
        return this;
    }

    /// <summary>
    /// Wraps a C# <see cref="Delegate"/> and registers it as a function on this module.
    /// Uses reflection/expression compilation; prefer <see cref="WithBuiltin"/> for NativeAOT.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkModuleBuilder WithFunction(
        string name,
        Delegate fn,
        bool exportOnly = true,
        bool qualifyDiagnosticName = true)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(fn);

        var diagName = qualifyDiagnosticName ? $"{Name}.{name}" : name;
        var wrapped = StarlarkMarshal.WrapDelegate(diagName, fn, exportOnly);
        wrapped.Freeze();
        _members[name] = wrapped;
        return this;
    }

    /// <summary>
    /// Wraps a CLR object in a <see cref="StarlarkHostObject"/>, freezes it, and registers it on this module.
    /// Uses reflection; prefer <see cref="WithValue"/> or <see cref="WithBuiltin"/> for NativeAOT.
    /// </summary>
    [RequiresUnreferencedCode(StarlarkMarshal.ReflectionUnreferencedCodeMessage)]
    [RequiresDynamicCode(StarlarkMarshal.ReflectionDynamicCodeMessage)]
    public StarlarkModuleBuilder WithHostObject(
        string name,
        object instance,
        string? typeName = null,
        bool exportOnly = true,
        bool threadSafe = false)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(instance);

        var host = new StarlarkHostObject(instance, typeName, exportOnly, threadSafe);
        host.Freeze();
        _members[name] = host;
        return this;
    }

    /// <summary>
    /// Builds an immutable, frozen <see cref="StarlarkLibModule"/> containing all registered members.
    /// </summary>
    public StarlarkLibModule Build()
    {
        var module = new StarlarkLibModule(Name, _members);
        module.Freeze();
        return module;
    }

    internal static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier, paramName);

        if (StarlarkKeywords.Contains(identifier))
        {
            throw new ArgumentException(
                $"'{identifier}' is a reserved Starlark keyword and cannot be used as an identifier.",
                paramName);
        }

        var span = identifier.AsSpan();
        var first = true;
        while (!span.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(span, out var rune, out var consumed) != OperationStatus.Done)
                throw new ArgumentException($"'{identifier}' contains invalid UTF-16 characters.", paramName);

            var valid = first ? IsIdentStart(rune) : (IsIdentStart(rune) || (rune.Value is >= '0' and <= '9'));
            if (!valid)
            {
                throw new ArgumentException(
                    $"'{identifier}' is not a valid Starlark identifier.",
                    paramName);
            }

            first = false;
            span = span[consumed..];
        }
    }

    private static bool IsIdentStart(Rune r) =>
        r.Value is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_' || Rune.IsLetter(r);
}