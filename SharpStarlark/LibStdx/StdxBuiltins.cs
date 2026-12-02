using System;
using System.Collections.Generic;
using SharpStarlark.Runtime;

namespace SharpStarlark.Lib;

/// <summary>
/// Selects which extra built-in groups are exposed on the <c>stdx</c> module.
/// </summary>
[Flags]
public enum StdxModules
{
    None = 0,
    Text = 1 << 0,
    Number = 1 << 1,
    Date = 1 << 2,
    Checksum = 1 << 3,
    Base64 = 1 << 4,
    Csv = 1 << 5,
    All = Text | Number | Date | Checksum | Base64 | Csv,
}

/// <summary>
/// Unified flat <c>stdx</c> extension module aggregating <see cref="TextBuiltins"/>,
/// <see cref="NumberBuiltins"/>, <see cref="DateBuiltins"/>, <see cref="ChecksumBuiltins"/>,
/// <see cref="Base64Builtins"/>, and <see cref="CsvBuiltins"/>
/// under a single <c>stdx.*</c> namespace.
/// </summary>
public static class StdxBuiltins
{
    // Nested holders with explicit static constructors ensure precise lazy initialization:
    // requesting a subset via CreateModule(...) never initializes excluded built-in modules.
    private static class EmptyModuleHolder
    {
        static EmptyModuleHolder() { }
        public static readonly StarlarkLibModule Instance = BuildModule(StdxModules.None);
    }

    private static class AllModuleHolder
    {
        static AllModuleHolder() { }
        public static readonly StarlarkLibModule Instance = BuildModule(StdxModules.All);
    }

    /// <summary>
    /// Frozen <c>stdx</c> module containing all built-in groups (<see cref="StdxModules.All"/>).
    /// </summary>
    public static IHasAttrs Module => AllModuleHolder.Instance;

    /// <summary>
    /// Returns a frozen <c>stdx</c> module containing only the requested <paramref name="modules"/>.
    /// </summary>
    public static IHasAttrs CreateModule(StdxModules modules = StdxModules.All)
    {
        if ((modules & ~StdxModules.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(modules), modules, "Unknown StdxModules flag.");

        if (modules == StdxModules.All)
            return AllModuleHolder.Instance;
        if (modules == StdxModules.None)
            return EmptyModuleHolder.Instance;

        return BuildModule(modules);
    }

    private static StarlarkLibModule BuildModule(StdxModules modules)
    {
        var members = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal);

        if ((modules & StdxModules.Text) != 0)
            AddFromModule(members, TextBuiltins.Module);
        if ((modules & StdxModules.Number) != 0)
            AddFromModule(members, NumberBuiltins.Module);
        if ((modules & StdxModules.Date) != 0)
            AddFromModule(members, DateBuiltins.Module);
        if ((modules & StdxModules.Checksum) != 0)
            AddFromModule(members, ChecksumBuiltins.Module);
        if ((modules & StdxModules.Base64) != 0)
            AddFromModule(members, Base64Builtins.Module);
        if ((modules & StdxModules.Csv) != 0)
            AddFromModule(members, CsvBuiltins.Module);

        var module = new StarlarkLibModule("stdx", members);
        module.Freeze();
        return module;
    }

    private static void AddFromModule(Dictionary<string, IStarlarkValue> dest, IHasAttrs source)
    {
        foreach (var name in source.AttrNames())
        {
            var fn = source.Attr(name);
            if (fn is null)
                continue;
            if (!dest.TryAdd(name, fn))
                throw new InvalidOperationException($"Duplicate stdx built-in name: '{name}'.");
        }
    }
}