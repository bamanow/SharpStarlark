using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Resolve;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Tests;

/// <summary>
/// Subprocess-isolated crash-resistance probes.
/// Each probe executes in a fresh child process so an uncatchable <see cref="StackOverflowException"/>,
/// <see cref="OutOfMemoryException"/>, or fatal CLR abort is reported as a clean test failure
/// instead of terminating the parent test runner.
/// </summary>
public static class CrashProbes
{
    public static string PathFor_TestResult_CrashProbes =>
        System.IO.Path.Combine(Shared.BaseFolder, "result_test_crash_probes.txt");

    private static readonly (string Name, Action Run)[] Probes =
    [
        ("freeze_deep_list", ProbeFreezeDeepList),
        ("freeze_deep_dict", ProbeFreezeDeepDict),
        ("format_deep_list", ProbeFormatDeepList),
        ("hash_deep_tuple", ProbeHashDeepTuple),
        ("hash_deep_struct", ProbeHashDeepStruct),
        ("clr_stack_guard_high_traversal_limit", ProbeClrStackGuardHighTraversalLimit),
        ("parse_deep_parens", ProbeParseDeepParens),
        ("parse_deep_unary", ProbeParseDeepUnary),
        ("resolve_deep_ast", ProbeResolveDeepAst),
        ("eval_deep_ast", ProbeEvalDeepAst),
        ("deep_mutual_recursion", ProbeDeepMutualRecursion),
        ("json_deep_nesting", ProbeJsonDeepNesting),
        ("alloc_bomb_dag", ProbeAllocBombDag),
        ("alloc_bomb_literals_and_ops", ProbeAllocBombLiteralsAndOps),
        ("span_deep_left_binary", ProbeSpanDeepLeftBinary),
        ("span_deep_elif_chain", ProbeSpanDeepElifChain),
        ("span_deep_dot_chain", ProbeSpanDeepDotChain),
        ("compare_deep_dag", ProbeCompareDeepDag),
    ];

    public static IReadOnlyList<string> ProbeNames =>
        Probes.Select(static p => p.Name).ToArray();

    /// <summary>
    /// Child-process entry point invoked via <c>--crash-probe &lt;name&gt;</c>.
    /// Returns <c>0</c> if the probe behaves cleanly without crashing, or non-zero on failure.
    /// </summary>
    public static int RunSingleInProcess(string probeName)
    {
        foreach (var (name, run) in Probes)
        {
            if (string.Equals(name, probeName, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    run();
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[CrashProbe:{name}] FAILED ({ex.GetType().Name}): {ex.Message}");
                    return 1;
                }
            }
        }

        Console.Error.WriteLine($"Unknown crash probe '{probeName}'. Use --list-probes to see valid names.");
        return 2;
    }

    /// <summary>
    /// Runs every matching crash probe in its own isolated child process.
    /// </summary>
    public static TestContext RunAllIsolated(string? filter = null, int timeoutSeconds = 20)
    {
        var ctx = new TestContext();
        var report = new StringBuilder();

        var hostExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(hostExe))
        {
            ctx.Error("[CrashProbes] Environment.ProcessPath is unavailable; cannot spawn isolated child processes.");
            WriteReport(report, ctx);
            return ctx;
        }

        var entryDll = Assembly.GetEntryAssembly()?.Location;
        var isDotnetMuxer = string.Equals(
            System.IO.Path.GetFileNameWithoutExtension(hostExe),
            "dotnet",
            StringComparison.OrdinalIgnoreCase);

        if (isDotnetMuxer && string.IsNullOrEmpty(entryDll))
        {
            ctx.Error("[CrashProbes] Entry assembly path is unavailable for dotnet muxer launch.");
            WriteReport(report, ctx);
            return ctx;
        }

        foreach (var (name, _) in Probes)
        {
            if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            var sw = Stopwatch.StartNew();
            var psi = new ProcessStartInfo(hostExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            if (isDotnetMuxer)
                psi.ArgumentList.Add(entryDll!);

            psi.ArgumentList.Add("--crash-probe");
            psi.ArgumentList.Add(name);

            try
            {
                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    ctx.Error($"[CrashProbe:{name}] failed to start child process");
                    report.AppendLine($"  {name}: FAILED (process start returned null)");
                    continue;
                }

                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(timeoutSeconds * 1000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    ctx.Error($"[CrashProbe:{name}] timed out after {timeoutSeconds}s");
                    report.AppendLine($"  {name}: FAILED (timeout after {timeoutSeconds}s)");
                    continue;
                }

                var stdout = stdoutTask.GetAwaiter().GetResult().Trim();
                var stderr = stderrTask.GetAwaiter().GetResult().Trim();
                sw.Stop();

                if (proc.ExitCode == 0)
                {
                    ctx.Pass();
                    report.AppendLine($"  {name}: OK ({sw.ElapsedMilliseconds}ms)");
                }
                else
                {
                    var detail = !string.IsNullOrEmpty(stderr) ? stderr : stdout;
                    var msg = string.IsNullOrEmpty(detail)
                        ? $"exited with code {proc.ExitCode} (0x{proc.ExitCode:X8}) — possible StackOverflow/fatal CLR crash"
                        : $"exited with code {proc.ExitCode}: {detail}";
                    ctx.Error($"[CrashProbe:{name}] {msg}");
                    report.AppendLine($"  {name}: FAILED ({msg})");
                }
            }
            catch (Exception ex)
            {
                ctx.Error($"[CrashProbe:{name}] harness exception ({ex.GetType().Name}): {ex.Message}");
                report.AppendLine($"  {name}: FAILED ({ex.GetType().Name})");
            }
        }

        WriteReport(report, ctx);
        return ctx;
    }

    private static void WriteReport(StringBuilder report, TestContext ctx)
    {
        var dir = System.IO.Path.GetDirectoryName(PathFor_TestResult_CrashProbes);
        if (!string.IsNullOrEmpty(dir))
            System.IO.Directory.CreateDirectory(dir);

        var text = new StringBuilder()
            .AppendLine("Crash Probes (Subprocess-Isolated):")
            .Append(report)
            .AppendLine()
            .Append(ctx.FormatSummary("CrashProbes"))
            .ToString();

        System.IO.File.WriteAllText(PathFor_TestResult_CrashProbes, text, Encoding.UTF8);
    }

    // -----------------------------------------------------------------------
    // Individual Probes (Executed in Isolated Child Processes)
    // -----------------------------------------------------------------------

    private static void ExpectEvalError(Action action, StarlarkErrorKind expectedKind, string context)
    {
        try
        {
            action();
            throw new InvalidOperationException($"{context}: succeeded unexpectedly (expected {expectedKind})");
        }
        catch (StarlarkEvalException ex) when (ex.Kind == expectedKind)
        {
            // Expected bounded failure
        }
        catch (StarlarkEvalException ex)
        {
            throw new InvalidOperationException($"{context}: expected {expectedKind}, got {ex.Kind} ('{ex.Message}')", ex);
        }
    }

    private static void ProbeFreezeDeepList()
    {
        var env = new StarlarkEnvironment()
            .WithMaxSteps(1_000_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

        var res = env.Execute("""
            x = []
            for _ in range(25000):
                x = [x]
            """);
        if (res.GetRaw("x") is not StarlarkList)
            throw new InvalidOperationException("expected StarlarkList result");
    }

    private static void ProbeFreezeDeepDict()
    {
        var env = new StarlarkEnvironment()
            .WithMaxSteps(1_000_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

        var res = env.Execute("""
            d = {}
            for _ in range(10000):
                d = {"n": d}
            """);
        if (res.GetRaw("d") is not StarlarkDict)
            throw new InvalidOperationException("expected StarlarkDict result");
    }

    private static void ProbeFormatDeepList()
    {
        var env = new StarlarkEnvironment()
            .WithMaxSteps(1_000_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

        ExpectEvalError(
            () => env.Execute("""
                x = []
                for _ in range(25000):
                    x = [x]
                s = str(x)
                """),
            StarlarkErrorKind.TraversalLimitExceeded,
            "str(25000-deep list)");
    }

    private static void ProbeHashDeepTuple()
    {
        var env = new StarlarkEnvironment()
            .WithMaxSteps(1_000_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

        ExpectEvalError(
            () => env.Execute("""
                t = ()
                for _ in range(25000):
                    t = (t,)
                d = {t: 1}
                """),
            StarlarkErrorKind.TraversalLimitExceeded,
            "hash(25000-deep tuple)");
    }

    private static void ProbeHashDeepStruct()
    {
        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithMaxSteps(1_000_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

        ExpectEvalError(
            () => env.Execute("""
                s = struct(v = 1)
                for _ in range(5000):
                    s = struct(v = s)
                d = {s: 1}
                """),
            StarlarkErrorKind.TraversalLimitExceeded,
            "hash(5000-deep struct)");
    }

    private static void ProbeClrStackGuardHighTraversalLimit()
    {
        // Even if a host raises MaxTraversalDepth far above CLR stack capacity,
        // RuntimeHelpers.TryEnsureSufficientExecutionStack must convert it to a clean TraversalLimitExceeded.
        var env = new StarlarkEnvironment()
            .WithMaxSteps(2_000_000)
            .WithMaxTraversalDepth(100_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

        ExpectEvalError(
            () => env.Execute("""
                x = []
                for _ in range(25000):
                    x = [x]
                s = str(x)
                """),
            StarlarkErrorKind.TraversalLimitExceeded,
            "CLR stack guard on str() with MaxTraversalDepth=100000");

        ExpectEvalError(
            () => env.Execute("""
                t = ()
                for _ in range(25000):
                    t = (t,)
                d = {t: 1}
                """),
            StarlarkErrorKind.TraversalLimitExceeded,
            "CLR stack guard on Hash() with MaxTraversalDepth=100000");
    }

    private static void ProbeParseDeepParens()
    {
        var src = new string('(', 10_000) + "1" + new string(')', 10_000);
        try
        {
            _ = FileOptions.Default.ParseExpr("deep_parens.star", src);
            throw new InvalidOperationException("expected SyntaxException on 10,000 nested parens");
        }
        catch (SyntaxException)
        {
            // Expected
        }
    }

    private static void ProbeParseDeepUnary()
    {
        var src = string.Concat(Enumerable.Repeat("not ", 10_000)) + "0";
        try
        {
            _ = FileOptions.Default.ParseExpr("deep_unary.star", src);
            throw new InvalidOperationException("expected SyntaxException on 10,000 nested unary ops");
        }
        catch (SyntaxException)
        {
            // Expected
        }
    }

    private static void ProbeResolveDeepAst()
    {
        Expr expr = new Literal
        {
            Token = Token.INT,
            TokenPos = Position.Make("deep_ast.star", 1, 1),
            Raw = "1",
            Value = 1L,
        };
        for (var i = 0; i < 20_000; i++)
        {
            expr = new ParenExpr
            {
                Lparen = Position.Make("deep_ast.star", 1, 1),
                X = expr,
                Rparen = Position.Make("deep_ast.star", 1, 2),
            };
        }

        // Iterative SyntaxWalker must traverse 20,000-deep AST without stack overflow.
        var count = 0;
        SyntaxWalker.Walk(expr, n =>
        {
            if (n is not null) count++;
            return true;
        });
        if (count != 20_001)
            throw new InvalidOperationException($"unexpected SyntaxWalker node count: {count}");

        // Resolver must reject cleanly with ResolveException, not StackOverflowException.
        try
        {
            Resolver.ResolveExpr(
                FileOptions.Default,
                expr,
                static _ => false,
                StarlarkEval.Universe.ContainsKey,
                maxDepth: 100_000); // forces CLR stack guard to fire cleanly
            throw new InvalidOperationException("expected ResolveException on 20,000-deep AST");
        }
        catch (ResolveException)
        {
            // Expected
        }
    }

    private static void ProbeEvalDeepAst()
    {
        var env = new StarlarkEnvironment().WithMaxEvalDepth(128);
        var src = new string('(', 400) + "1" + new string(')', 400);

        ExpectEvalError(
            () => env.EvalRaw(src),
            StarlarkErrorKind.StackLimitExceeded,
            "MaxEvalDepth on 400-deep parens");
    }

    private static void ProbeDeepMutualRecursion()
    {
        // Even with an artificially high MaxCallStackDepth, CLR stack guard stops mutual recursion cleanly.
        var env = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { Recursion = true })
            .WithMaxCallStackDepth(50_000)
            .WithMaxEvalDepth(50_000)
            .WithMaxSteps(5_000_000);

        ExpectEvalError(
            () => env.Execute("""
                def a(n):
                    return 0 if n == 0 else b(n - 1)
                def b(n):
                    return 0 if n == 0 else a(n - 1)
                r = a(20000)
                """),
            StarlarkErrorKind.StackLimitExceeded,
            "CLR stack guard on deep mutual recursion");
    }

    private static void ProbeJsonDeepNesting()
    {
        var env = StarlarkEnvironment.CreateRestrictedCloud()
            .WithStandardLibraries(predeclareModules: true);

        var deepJson = new string('[', 10_000) + "1" + new string(']', 10_000);
        var decProg = env.CompileExpr("json.decode(s)", dynamicGlobals: ["s"]);
        ExpectEvalError(
            () => decProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(deepJson) }),
            StarlarkErrorKind.TraversalLimitExceeded,
            "json.decode(10000-deep array)");
    }

    private static void ProbeAllocBombDag()
    {
        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithMaxAllocBytes(64 * 1024)
            .WithMaxSteps(500_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

        const string dagSetup = """
            x = ["a" * 32]
            for _ in range(28):
                x = [x, x]
            """;

        // 2^28 leaves (~8 GiB if expanded): must abort via AllocationLimitExceeded in milliseconds, never OOM.
        ExpectEvalError(
            () => env.Execute(dagSetup + "\ns = str(x)"),
            StarlarkErrorKind.AllocationLimitExceeded,
            "str(2^28 DAG)");

        ExpectEvalError(
            () => env.Execute(dagSetup + "\ns = json.encode(x)"),
            StarlarkErrorKind.AllocationLimitExceeded,
            "json.encode(2^28 DAG)");

        var res = env.Execute(dagSetup);
        ExpectEvalError(
            () => res.Get("x"),
            StarlarkErrorKind.AllocationLimitExceeded,
            "ExecutionResult.Get(2^28 DAG)");
    }

    private static void ProbeAllocBombLiteralsAndOps()
    {
        var env = StarlarkEnvironment.CreateRestrictedCloud()
            .WithStandardLibraries(predeclareModules: true);

        ExpectEvalError(
            () => env.EvalRaw("'a' * 500000000"),
            StarlarkErrorKind.AllocationLimitExceeded,
            "500MB string repeat");

        ExpectEvalError(
            () => env.EvalRaw("[0] * 100000000"),
            StarlarkErrorKind.AllocationLimitExceeded,
            "100M list repeat");

        ExpectEvalError(
            () => env.EvalRaw("1 << 10000"),
            StarlarkErrorKind.IntegerLimitExceeded,
            "1 << 10000 shift");

        ExpectEvalError(
            () => env.EvalRaw("int('9' * 10000)"),
            StarlarkErrorKind.IntegerLimitExceeded,
            "int('9' * 10000)");

        // Cyclic containers freeze & format cleanly without crashing
        var cyclicRes = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .Execute("""
                a = []
                a.append(a)
                d = {}
                d["self"] = d
                s = struct(loop = a)
                out = (str(a), str(d), str(s))
                """);
        if (cyclicRes.GetRaw("out") is not StarlarkTuple)
            throw new InvalidOperationException("cyclic format failed");
    }

    private static void ProbeSpanDeepLeftBinary()
    {
        // Left-associative binary spine parsed iteratively by ParseTestPrec (20,000 terms)
        var deepSrc = string.Join(" + ", Enumerable.Repeat("1", 20_000));
        var expr = FileOptions.Default.ParseExpr("deep_bin.star", deepSrc);
        var (start, end) = expr.Span();
        if (start.Line != 1 || start.Col != 1 || end.Col <= 20_000)
            throw new InvalidOperationException($"unexpected deep binary span: {start}..{end}");

        // RetainComments exercises AssignComments -> Start/End across every node in the spine
        var commentedSrc = "# lead\n" + string.Join(" + ", Enumerable.Repeat("1", 4_000)) + " # tail\n";
        var commentedFile = FileOptions.Default.Parse("deep_bin_comments.star", commentedSrc, ParseMode.RetainComments);
        if (commentedFile.Stmts[0].Comments?.Before.Count != 1)
            throw new InvalidOperationException("expected leading comment attached to deep binary stmt");

        // Resolver and TreeWalker must both handle 20,000-term left-binary spines iteratively without StackOverflowException
        Resolver.ResolveExpr(
            FileOptions.Default,
            expr,
            static _ => false,
            StarlarkEval.Universe.ContainsKey);

        var sum = new StarlarkEnvironment()
            .WithMaxSteps(500_000)
            .Eval<int>(deepSrc, "deep_bin_eval.star");
        if (sum != 20_000)
            throw new InvalidOperationException($"expected 20000 from 20,000-term sum, got {sum}");
    }

    private static void ProbeSpanDeepElifChain()
    {
        var opts = new FileOptions { TopLevelControl = true };

        static string BuildElifChain(int count, bool withComments)
        {
            var sb = new StringBuilder(count * 20 + 64);
            if (withComments)
                sb.Append("# lead\n");
            sb.Append("if a:\n    pass\n");
            for (var i = 0; i < count; i++)
                sb.Append("elif a:\n    pass\n");
            sb.Append(withComments ? "else:\n    pass # tail\n" : "else:\n    pass\n");
            return sb.ToString();
        }

        // 12,000-branch elif chain: Span() and SyntaxWalker must not stack overflow
        var deepFile = opts.Parse("deep_elif.star", BuildElifChain(12_000, withComments: false));
        var (start, end) = deepFile.Span();
        if (start.Line != 1 || end.Line < 24_000)
            throw new InvalidOperationException($"unexpected elif span: {start}..{end}");

        // 4,000-branch elif chain with RetainComments exercises AssignComments -> End on every nested IfStmt
        var commentedFile = opts.Parse("deep_elif_comments.star", BuildElifChain(4_000, withComments: true), ParseMode.RetainComments);
        if (commentedFile.Stmts[0].Comments?.Before.Count != 1)
            throw new InvalidOperationException("expected leading comment on deep elif chain");

        try
        {
            Resolver.ResolveFile(deepFile, static name => name == "a", StarlarkEval.Universe.ContainsKey);
            throw new InvalidOperationException("expected ResolveException on 12,000-deep elif chain");
        }
        catch (ResolveException)
        {
            // Expected
        }
    }

    private static void ProbeSpanDeepDotChain()
    {
        // Chained .attr suffix parsed iteratively by ParsePrimaryWithSuffix (20,000 hops)
        var deepSrc = "a" + string.Concat(Enumerable.Repeat(".b", 20_000));
        var expr = FileOptions.Default.ParseExpr("deep_dot.star", deepSrc);
        var (start, end) = expr.Span();
        if (start.Col != 1 || end.Col != 1 + 20_000 * 2 + 1)
            throw new InvalidOperationException($"unexpected deep dot span: {start}..{end}");

        var commentedSrc = "# lead\n" + "a" + string.Concat(Enumerable.Repeat(".b", 4_000)) + " # tail\n";
        var commentedFile = FileOptions.Default.Parse("deep_dot_comments.star", commentedSrc, ParseMode.RetainComments);
        if (commentedFile.Stmts[0].Comments?.Before.Count != 1)
            throw new InvalidOperationException("expected leading comment on deep dot chain");

        try
        {
            Resolver.ResolveExpr(FileOptions.Default, expr, static name => name == "a", StarlarkEval.Universe.ContainsKey);
            throw new InvalidOperationException("expected ResolveException on 20,000-deep dot chain");
        }
        catch (ResolveException)
        {
            // Expected
        }
    }

    private static void ProbeCompareDeepDag()
    {
        const string dagCompareScript = """
            x = [1]
            y = [1]
            for _ in range(25):
                x = [x, x]
                y = [y, y]
            eq = (x == y)
            """;

        // 1. Default MaxCompareDepth (10) aborts 25-deep DAG comparison immediately
        var depthEnv = new StarlarkEnvironment()
            .WithMaxSteps(500_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });
        ExpectEvalError(
            () => depthEnv.Execute(dagCompareScript),
            StarlarkErrorKind.TraversalLimitExceeded,
            "DAG equality under default MaxCompareDepth(10)");

        // 2. Even with MaxCompareDepth raised above DAG height (100), exponential traversal trips MaxSteps
        var stepEnv = new StarlarkEnvironment()
            .WithMaxCompareDepth(100)
            .WithMaxSteps(50_000)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });
        ExpectEvalError(
            () => stepEnv.Execute(dagCompareScript),
            StarlarkErrorKind.StepLimitExceeded,
            "DAG equality under MaxCompareDepth(100) bounded by MaxSteps");
    }
}