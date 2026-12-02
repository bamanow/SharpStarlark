using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Tests;

/// <summary>
/// Port of go.starlark.net/starlarktest (assert.star + starlarktest.go)
/// providing assert.eq, assert.ne, assert.true, assert.lt, assert.contains,
/// assert.fails, freeze, and module() for upstream .star test suites.
/// </summary>
public static class StarlarkTestHarness
{
    private const string ReporterLocalKey = "Reporter";

    private const string EmbeddedAssertStar = """
        _num = ("float", "int")

        def _eq(x, y):
            if x != y:
                if (type(x) == "float" and type(y) in _num or
                    type(y) == "float" and type(x) in _num):
                    if not _floateq(float(x), float(y)):
                        error("floats: %r != %r (delta > 1 ulp)" % (x, y))
                else:
                    error("%r != %r" % (x, y))

        def _ne(x, y):
            if x == y:
                error("%r == %r" % (x, y))

        def _true(cond, msg = "assertion failed"):
            if not cond:
                error(msg)

        def _lt(x, y):
            if not (x < y):
                error("%s is not less than %s" % (x, y))

        def _contains(x, y):
            if y not in x:
                error("%s does not contain %s" % (x, y))

        def _fails(f, pattern):
            "assert_fails asserts that evaluation of f() fails with the specified error."
            msg = catch(f)
            if msg == None:
                error("evaluation succeeded unexpectedly (want error matching %r)" % pattern)
            elif not matches(pattern, msg):
                error("regular expression (%s) did not match error (%s)" % (pattern, msg))

        freeze = _freeze

        assert = module(
            "assert",
            fail = error,
            eq = _eq,
            ne = _ne,
            true = _true,
            lt = _lt,
            contains = _contains,
            fails = _fails,
        )
        """;

    private static readonly object InitLock = new();
    private static StringDict? _cachedAssertModule;

    public static void SetReporter(StarlarkThread thread, TestContext ctx) =>
        thread.SetLocal(ReporterLocalKey, ctx);

    private static TestContext GetReporter(StarlarkThread thread) =>
        thread.GetLocal(ReporterLocalKey) as TestContext
            ?? throw new InvalidOperationException("StarlarkTestHarness.SetReporter was not called.");

    public static StringDict LoadAssertModule()
    {
        lock (InitLock)
        {
            if (_cachedAssertModule is not null)
                return _cachedAssertModule;

            var predeclared = new StringDict
            {
                ["error"] = new StarlarkBuiltin("error", ErrorFn),
                ["catch"] = new StarlarkBuiltin("catch", CatchFn),
                ["matches"] = new StarlarkBuiltin("matches", MatchesFn),
                ["module"] = new StarlarkBuiltin("module", MakeModuleFn),
                ["_freeze"] = new StarlarkBuiltin("freeze", FreezeFn),
                ["_floateq"] = new StarlarkBuiltin("floateq", FloatEqFn),
            };

            var src = TryReadAssertStarFromUpstreamZip() ?? EmbeddedAssertStar;
            var thread = new StarlarkThread { Name = "assert.star" };
            _cachedAssertModule = StarlarkEval.ExecFile(thread, "assert.star", src, predeclared);
            return _cachedAssertModule;
        }
    }

    private static string? TryReadAssertStarFromUpstreamZip()
    {
        var zipPath = ExternalSuitesTests.FindUpstreamStarlarkGoZip();
        if (zipPath is null || !File.Exists(zipPath))
            return null;

        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith("/starlarktest/assert.star", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.Equals("starlarktest/assert.star", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }
        return null;
    }

    public static StringDict GetCrossImplPredeclared()
    {
        var assertMod = LoadAssertModule();
        var assertObj = (IHasAttrs)assertMod["assert"];

        var dict = new StringDict(assertMod);
        foreach (var (k, v) in GetTestPredeclared())
            dict[k] = v;

        // Shims used by bazelbuild/starlark (java/) and bazelbuild/bazel testdata
        dict["assert_"] = assertObj.Attr("true")!;
        dict["assert_eq"] = assertObj.Attr("eq")!;
        dict["assert_ne"] = assertObj.Attr("ne")!;
        dict["assert_fails"] = assertObj.Attr("fails")!;
        dict["assert_lt"] = assertObj.Attr("lt")!;
        dict["assert_contains"] = assertObj.Attr("contains")!;
        return dict;
    }

    private static IStarlarkValue CatchFn(StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var fn = new ArgBox<ICallable>();
        Unpack.Args("catch", args, kwargs, ("fn", fn));

        try
        {
            _ = StarlarkEval.Call(thread, fn.Value);
            return StarlarkNone.Instance;
        }
        catch (StarlarkEvalException ex)
        {
            return StarlarkString.Of(ex.Message);
        }
    }

    private static IStarlarkValue MatchesFn(StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var pattern = new ArgBox<string>();
        var str = new ArgBox<string>();
        Unpack.Args("matches", args, kwargs, ("pattern", pattern), ("str", str));

        try
        {
            return StarlarkBool.Of(Regex.IsMatch(str.Value, pattern.Value));
        }
        catch (ArgumentException ex)
        {
            throw new StarlarkEvalException($"matches: {ex.Message}", ex);
        }
    }

    private static IStarlarkValue ErrorFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (args.Len != 1)
            throw new StarlarkEvalException($"error: got {args.Len} arguments, want 1");

        var sb = new StringBuilder();
        var stack = thread.GetCallStack();
        var callerCount = Math.Max(0, stack.Count - 1); // pop 'error' itself
        if (callerCount > 0)
        {
            sb.AppendLine("Traceback (most recent call last):");
            for (var i = 0; i < callerCount; i++)
                sb.AppendLine($"  {stack[i].Pos}: in {stack[i].Name}");
        }

        sb.Append("Error: ");
        var msgVal = args.Index(0);
        sb.Append(msgVal is StarlarkString s ? s.Value : msgVal.ToString());

        GetReporter(thread).Error(sb.ToString());
        return StarlarkNone.Instance;
    }

    private static IStarlarkValue FreezeFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (kwargs.Count > 0)
            throw new StarlarkEvalException("freeze does not accept keyword arguments");
        if (args.Len != 1)
            throw new StarlarkEvalException($"freeze got {args.Len} arguments, wants 1");

        var val = args.Index(0);
        val.Freeze();
        return val;
    }

    private static IStarlarkValue FloatEqFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var xf = new ArgBox<StarlarkFloat>();
        var yf = new ArgBox<StarlarkFloat>();
        Unpack.PositionalArgs(b.Name, args, kwargs, 2, xf, yf);

        var x = xf.Value.Value;
        var y = yf.Value.Value;

        if (x == y)
            return StarlarkBool.True;
        if (double.IsNaN(x))
            return StarlarkBool.Of(double.IsNaN(y));
        if (double.IsNaN(y))
            return StarlarkBool.False;

        var xBits = BitConverter.DoubleToUInt64Bits(x);
        var yBits = BitConverter.DoubleToUInt64Bits(y);
        return StarlarkBool.Of(xBits == yBits + 1 || yBits == xBits + 1);
    }

    internal static IStarlarkValue MakeModuleFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var name = new ArgBox<string>();
        Unpack.PositionalArgs("module", args, [], 1, name);
        return new StarlarkModuleObject(name.Value, kwargs);
    }

    public static StringDict GetTestPredeclared() => new()
    {
        ["hasfields"] = new StarlarkBuiltin("hasfields", NewHasFieldsFn),
        ["fibonacci"] = FibonacciSequence.Instance,
        ["struct"] = new StarlarkBuiltin("struct", SharpStarlark.Lib.StructModule.Make),
        ["gensym"] = new StarlarkBuiltin("gensym", GensymFn),
        ["module"] = new StarlarkBuiltin("module", SharpStarlark.Lib.StructModule.MakeModule),
    };

    private static IStarlarkValue GensymFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var name = new ArgBox<string>();
        Unpack.Args("gensym", args, kwargs, ("name", name));
        return new StarlarkSymbol(name.Value);
    }

    private static IStarlarkValue NewHasFieldsFn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        if (args.Len + kwargs.Count > 0)
            throw new StarlarkEvalException($"{b.Name}: unexpected arguments");
        return new HasFieldsObject();
    }

    public sealed class StarlarkSymbol(string name) : ICallable
    {
        public string Name => name;
        public override string ToString() => name;
        public string TypeName => "symbol";
        public void Freeze() { }
        public bool Truth => true;
        public uint Hash() => throw new StarlarkEvalException($"unhashable: {TypeName}");

        public IStarlarkValue CallInternal(
            StarlarkThread thread, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
        {
            if (args.Len > 0)
                throw new StarlarkEvalException($"{name}: unexpected positional arguments");
            return SharpStarlark.Lib.StarlarkStruct.FromKeywords(this, kwargs);
        }
    }
}

/// <summary>
/// Lightweight module object (ported from starlarkstruct.Module) used by assert.star.
/// </summary>
public sealed class StarlarkModuleObject : IHasAttrs
{
    private readonly string _name;
    private readonly Dictionary<string, IStarlarkValue> _members;
    private readonly List<string> _sortedNames;
    private bool _frozen;

    public StarlarkModuleObject(string name, IEnumerable<(string Key, IStarlarkValue Value)> members)
    {
        _name = name;
        _members = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal);
        foreach (var (k, v) in members)
            _members[k] = v;

        _sortedNames = [.. _members.Keys];
        _sortedNames.Sort(StringComparer.Ordinal);
    }

    public string TypeName => "module";
    public bool Truth => true;
    public override string ToString() => $"<module {QuoteUtil.Quote(_name)}>";
    public uint Hash() => throw new StarlarkEvalException($"unhashable: {TypeName}");

    public void Freeze()
    {
        if (_frozen)
            return;
        _frozen = true;
        foreach (var v in _members.Values)
            v.Freeze();
    }

    public IStarlarkValue? Attr(string name) =>
        _members.TryGetValue(name, out var val) ? val : null;

    public IReadOnlyList<string> AttrNames() => _sortedNames;
}

public sealed class HasFieldsObject : IHasSetField, IHasBinary
{
    private readonly Dictionary<string, IStarlarkValue> _attrs = new(StringComparer.Ordinal);
    private bool _frozen;

    public override string ToString() => "hasfields";
    public string TypeName => "hasfields";
    public bool Truth => true;
    public uint Hash() => 42u;

    public void Freeze()
    {
        if (_frozen)
            return;
        _frozen = true;
        foreach (var v in _attrs.Values)
            v.Freeze();
    }

    public IStarlarkValue? Attr(string name) =>
        _attrs.TryGetValue(name, out var val) ? val : null;

    public void SetField(string name, IStarlarkValue val)
    {
        if (_frozen)
            throw new StarlarkEvalException("cannot set field on a frozen hasfields");
        if (name.StartsWith("no", StringComparison.Ordinal))
            throw new NoSuchAttrException($"no .{name} field");
        _attrs[name] = val;
    }

    public IReadOnlyList<string> AttrNames()
    {
        var names = new List<string>(_attrs.Keys);
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    public IStarlarkValue? Binary(Token op, IStarlarkValue other, Side side) =>
        op == Token.PLUS && other is StarlarkList ? StarlarkInt.Of(42) : null;
}

public sealed class FibonacciSequence : IIterable
{
    public static readonly FibonacciSequence Instance = new();
    private FibonacciSequence() { }

    public override string ToString() => "fib";
    public string TypeName => "fib";
    public bool Truth => true;
    public uint Hash() => throw new StarlarkEvalException("fib is unhashable");
    public void Freeze() { }
    public IStarlarkIterator Iterate() => new FibIterator();

    private sealed class FibIterator : IStarlarkIterator
    {
        private int _x = 0;
        private int _y = 1;
        public bool Next(out IStarlarkValue value)
        {
            value = StarlarkInt.Of(_x);
            (_x, _y) = (_y, _x + _y);
            return true;
        }
        public void Done() { }
    }
}