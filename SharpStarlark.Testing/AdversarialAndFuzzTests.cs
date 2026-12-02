using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Dynamic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Resolve;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;
using System.Diagnostics;
using SharpStarlark.VarLabel;

namespace SharpStarlark.Tests;

public static class AdversarialAndFuzzTests
{
    public static string PathFor_TestResult_Adversarial =>
        System.IO.Path.Combine(Shared.BaseFolder, "result_test_adversarial.txt");

    public static string PathFor_TestResult_Concurrency =>
        System.IO.Path.Combine(Shared.BaseFolder, "result_test_concurrency.txt");

    /// <summary>
    /// Runs all adversarial, fuzzing, edge-case, and concurrency suites.
    /// Set <paramref name="includeProcessCrashProbes"/> to <c>true</c> once iterative <c>Freeze()</c>
    /// and stack-guarded <c>WriteValue()</c>/<c>Hash()</c> are implemented, as deep non-cyclic
    /// container probes can otherwise terminate the CLR with an uncatchable <see cref="StackOverflowException"/>.
    /// </summary>
    public static TestContext RunAll(string? filter = null, bool includeProcessCrashProbes = false)
    {
        var ctx = new TestContext();
        var report = new StringBuilder();
        var calibrationLines = new List<string>();

        void RunSuite(string name, Action<TestContext> suite, List<string>? detailLines = null)
        {
            if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return;

            var passBefore = ctx.Passed;
            var failBefore = ctx.Failed;
            try
            {
                suite(ctx);
            }
            catch (Exception ex)
            {
                ctx.Error($"[{name}] unhandled {ex.GetType().Name}: {ex.Message}");
            }

            report.AppendLine($"  {name}: +{ctx.Passed - passBefore} passed, +{ctx.Failed - failBefore} failed");
            if (detailLines is { Count: > 0 })
            {
                foreach (var line in detailLines)
                    report.AppendLine($"    {line}");
            }
        }

        try
        {
            RunSuite("sandbox_bypass", c => TestSandboxAndResourceBypasses(c, includeProcessCrashProbes));
            RunSuite("engine_and_stdlib_edges", TestEngineAndStdlibEdgeCases);
            RunSuite("fuzz_crash_freedom", TestDeterministicFuzzCrashFreedom);
            RunSuite("host_interop_edges", TestHostInteropAndMarshalingEdges);
            RunSuite("vdp_boundaries", TestCustomVdpBuiltinsBoundaries);
            RunSuite("phase1_boundaries", TestPhase1BoundaryHardening);
            RunSuite("phase2_hardening", TestPhase2Hardening);
            RunSuite("review_hardening", TestReviewHardeningRegressions);
            RunSuite("phase3_wasm_and_hardening", TestPhase3WasmAndHardening);
            RunSuite("paranoid_adversarial", ParanoidAdversarialTests.RunAll);
            RunSuite("audit_fixes_p0_p2", AuditFixesTests.RunAll);
            RunSuite("allocation_calibration", c => TestAllocationCalibration(c, calibrationLines), calibrationLines);
            RunSuite("concurrency", c => TestConcurrencyStress(c, rounds: 3));
        }
        finally
        {
            WriteReport(PathFor_TestResult_Adversarial, "Adversarial", report, ctx);
        }

        return ctx;
    }

    /// <summary>
    /// Standalone concurrency soak entry point (can be run in a loop without fuzz/sandbox overhead).
    /// </summary>
    public static TestContext RunConcurrencyStress(int rounds = 5)
    {
        var ctx = new TestContext();
        var report = new StringBuilder();

        try
        {
            var passBefore = ctx.Passed;
            var failBefore = ctx.Failed;
            TestConcurrencyStress(ctx, rounds);
            report.AppendLine($"  concurrency ({rounds} rounds): +{ctx.Passed - passBefore} passed, +{ctx.Failed - failBefore} failed");
        }
        catch (Exception ex)
        {
            ctx.Error($"[concurrency] unhandled {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            WriteReport(PathFor_TestResult_Concurrency, "Concurrency", report, ctx);
        }

        return ctx;
    }

    // -----------------------------------------------------------------------
    // Suite 1: Sandbox & Resource-Limit Bypass Probes
    // -----------------------------------------------------------------------

    private static void TestSandboxAndResourceBypasses(TestContext ctx, bool includeProcessCrashProbes)
    {
        // Tight caps so any bypass fails cleanly in <1ms without risking OOM.
        var allocEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithPrint(static (_, _) => { })
            .WithMaxAllocBytes(4096)
            .WithMaxIntBits(128)
            .WithMaxSteps(200_000)
            .WithFileOptions(new FileOptions
            {
                Set = true,
                While = true,
                TopLevelControl = true,
                GlobalReassign = true,
                Recursion = true,
            });

        // 1. json.decode huge integer bypassing MaxIntBits (500 decimal digits ~= 1660 bits > 128)
        var hugeJsonInt = new string('9', 500);
        AssertErrorKind(ctx, "Sandbox: json.decode integer respects MaxIntBits",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => allocEnv.EvalRaw($"json.decode('{hugeJsonInt}')"));

        // 2. json.decode large array bypassing MaxAllocBytes
        var bigJsonArray = "[" + string.Join(',', Enumerable.Repeat("1", 5000)) + "]";
        AssertErrorKind(ctx, "Sandbox: json.decode array respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.CompileExpr("json.decode(p)", dynamicGlobals: ["p"])
                          .EvalRaw(new Dictionary<string, IStarlarkValue> { ["p"] = StarlarkString.Of(bigJsonArray) }));

        // 3. json.decode large object bypassing MaxAllocBytes
        var bigJsonObj = "{" + string.Join(',', Enumerable.Range(0, 1500).Select(i => $"\"k{i}\":1")) + "}";
        AssertErrorKind(ctx, "Sandbox: json.decode object respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.CompileExpr("json.decode(p)", dynamicGlobals: ["p"])
                          .EvalRaw(new Dictionary<string, IStarlarkValue> { ["p"] = StarlarkString.Of(bigJsonObj) }));

        // 4. json.indent output amplification (short input, huge indent string)
        var indentEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithJsonLimits(maxDepth: 64, maxOutputLength: 256);
        AssertErrorKind(ctx, "Sandbox: json.indent respects maxOutputLength",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => indentEnv.EvalRaw("json.indent('[1,2,3,4,5,6,7,8,9,10]', indent = ' ' * 50)"));
        AssertErrorKind(ctx, "Sandbox: json.encode_indent respects maxOutputLength",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => indentEnv.EvalRaw("json.encode_indent([1,2,3,4,5,6,7,8,9,10], indent = ' ' * 50)"));

        // 5. stdx.csv_* allocation caps
        var bigCsv = string.Concat(Enumerable.Repeat("a,b,c,d\n", 2000));
        var bigCsvArg = new Dictionary<string, IStarlarkValue> { ["p"] = StarlarkString.Of(bigCsv) };

        AssertErrorKind(ctx, "Sandbox: stdx.csv_read_all respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.CompileExpr("stdx.csv_read_all(p)", dynamicGlobals: ["p"]).EvalRaw(bigCsvArg));

        AssertErrorKind(ctx, "Sandbox: stdx.csv_read_dicts respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.CompileExpr("stdx.csv_read_dicts(p)", dynamicGlobals: ["p"]).EvalRaw(bigCsvArg));

        AssertErrorKind(ctx, "Sandbox: stdx.csv_read_row respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.CompileExpr("stdx.csv_read_row(p)", dynamicGlobals: ["p"])
                          .EvalRaw(new Dictionary<string, IStarlarkValue> { ["p"] = StarlarkString.Of(new string('x', 5000)) }));

        AssertErrorKind(ctx, "Sandbox: stdx.csv_write_all respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                row = ["x" * 100] * 10
                rows = [row] * 50
                out = stdx.csv_write_all(rows)
                """));

        AssertErrorKind(ctx, "Sandbox: stdx.csv_write_row respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.EvalRaw("stdx.csv_write_row(['x' * 100] * 50)"));

        AssertErrorKind(ctx, "Sandbox: stdx.csv_write_dicts respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                item = {"a": "x" * 200, "b": "y" * 200}
                rows = [item] * 50
                out = stdx.csv_write_dicts(rows, ["a", "b"])
                """));

        // 6. stdx.base64_* allocation caps (including verifying try_decode* does not swallow AllocationLimitExceeded)
        {
            var bigB64 = Convert.ToBase64String(new byte[12_000]);
            var bigB64Arg = new Dictionary<string, IStarlarkValue> { ["p"] = StarlarkString.Of(bigB64) };

            AssertErrorKind(ctx, "Sandbox: stdx.base64_decode respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => allocEnv.CompileExpr("stdx.base64_decode(p)", dynamicGlobals: ["p"]).EvalRaw(bigB64Arg));

            AssertErrorKind(ctx, "Sandbox: stdx.base64_decode_bytes respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => allocEnv.CompileExpr("stdx.base64_decode_bytes(p)", dynamicGlobals: ["p"]).EvalRaw(bigB64Arg));

            AssertErrorKind(ctx, "Sandbox: stdx.base64_try_decode respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => allocEnv.CompileExpr("stdx.base64_try_decode(p)", dynamicGlobals: ["p"]).EvalRaw(bigB64Arg));

            AssertErrorKind(ctx, "Sandbox: stdx.base64_try_decode_bytes respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => allocEnv.CompileExpr("stdx.base64_try_decode_bytes(p)", dynamicGlobals: ["p"]).EvalRaw(bigB64Arg));
        }

        AssertErrorKind(ctx, "Sandbox: stdx.base64_encode respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.CompileExpr("stdx.base64_encode(p)", dynamicGlobals: ["p"])
                          .EvalRaw(new Dictionary<string, IStarlarkValue> { ["p"] = StarlarkString.Of(new string('A', 6000)) }));

        // 7. String formatting & join amplification
        AssertErrorKind(ctx, "Sandbox: str.join respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.EvalRaw("('x' * 500).join(['a'] * 20)"));

        AssertErrorKind(ctx, "Sandbox: str.replace expansion respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.EvalRaw("('a' * 200).replace('a', 'b' * 50)"));

        AssertErrorKind(ctx, "Sandbox: str.format expansion respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.EvalRaw("('{0}' * 50).format('x' * 200)"));

        AssertErrorKind(ctx, "Sandbox: % formatting expansion respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.EvalRaw("'%s' * 50 % tuple(['x' * 200] * 50)"));

        // 8. Container growth ops: list comprehension, dict | dict, set | set, set ^ set
        AssertErrorKind(ctx, "Sandbox: list comprehension respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.EvalRaw("[i for i in range(10000)]"));

        AssertErrorKind(ctx, "Sandbox: dict | dict respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                a = {i: i for i in range(20)}
                b = {i + 20: i for i in range(20)}
                c = a | b
                """));

        AssertErrorKind(ctx, "Sandbox: set | set respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                a = set(range(20))
                b = set(range(20, 40))
                c = a | b
                """));

        AssertErrorKind(ctx, "Sandbox: set ^ set respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                a = set(range(20))
                b = set(range(20, 40))
                c = a ^ b
                """));

        // Overlapping union avoids charging duplicate entries and stays within the 4096-byte budget
        ctx.AssertEqual(18,
            allocEnv.Eval<int>("len(set(range(18)) | set(range(18)))"),
            "Sandbox: overlapping set | set within MaxAllocBytes succeeds");

        // 9. DAG expansion DoS via WriteValue (2^10 * 100B ~= 108 KB >> 4096B, safe & fast even if unfixed)
        const string dagSetup = """
            x = ["a" * 100]
            for _ in range(10):
                x = [x, x]
            """;

        AssertErrorKind(ctx, "Sandbox: str(dag) respects MaxAllocBytes / WriteValue budget",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute(dagSetup + "\ns = str(x)"));

        AssertErrorKind(ctx, "Sandbox: repr(dag) respects MaxAllocBytes / WriteValue budget",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute(dagSetup + "\ns = repr(x)"));

        AssertErrorKind(ctx, "Sandbox: print(dag) respects MaxAllocBytes / WriteValue budget",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute(dagSetup + "\nprint(x)"));

        AssertErrorKind(ctx, "Sandbox: '%s' % (dag,) respects MaxAllocBytes / WriteValue budget",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute(dagSetup + "\ns = '%s' % (x,)"));

        AssertErrorKind(ctx, "Sandbox: '{}'.format(dag) respects MaxAllocBytes / WriteValue budget",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute(dagSetup + "\ns = '{}'.format(x)"));

        // 10. Arithmetic & literal bit-length bombs: int64 literal, repeated squaring, shifts
        var tightIntEnv = new StarlarkEnvironment().WithMaxIntBits(32);
        AssertErrorKind(ctx, "Sandbox: int64 literal (fits in long, >32 bits) respects MaxIntBits(32)",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => tightIntEnv.EvalRaw("100000000000"));

        var compiledInt64Lit = tightIntEnv.CompileExpr("100000000000");
        AssertErrorKind(ctx, "Sandbox: cached int64 literal still enforces MaxIntBits(32)",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => compiledInt64Lit.EvalRaw());

        AssertErrorKind(ctx, "Sandbox: repeated squaring respects MaxIntBits",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => allocEnv.Execute("""
                x = 1 << 70
                y = x * x
                """));

        AssertErrorKind(ctx, "Sandbox: negative large shift rejected cleanly",
            StarlarkErrorKind.Evaluation,
            () => allocEnv.EvalRaw("1 << -1"));

        ctx.AssertEqual(0,
            allocEnv.Eval<int>("100 >> 1000000000000000000000"),
            "Sandbox: huge right shift (positive) returns 0 in O(1)");
        ctx.AssertEqual(-1,
            allocEnv.Eval<int>("-100 >> 1000000000000000000000"),
            "Sandbox: huge right shift (negative) returns -1 in O(1)");

        // 11. Step budget enforcement in comprehensions & higher-order builtins (sorted/min/max)
        var stepEnv = new StarlarkEnvironment().WithMaxSteps(200);
        AssertErrorKind(ctx, "Sandbox: nested comprehension respects MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => stepEnv.EvalRaw("[x + y for x in range(100) for y in range(100)]"));

        AssertErrorKind(ctx, "Sandbox: sorted(key=...) respects MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => stepEnv.EvalRaw("sorted(range(1000), key = lambda x: -x)"));

        // 12. Mutual recursion respects MaxCallStackDepth
        var stackEnv = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { Recursion = true })
            .WithMaxCallStackDepth(8);
        AssertErrorKind(ctx, "Sandbox: mutual recursion respects MaxCallStackDepth",
            StarlarkErrorKind.StackLimitExceeded,
            () => stackEnv.Execute("""
                def a(n):
                    return 0 if n == 0 else b(n - 1)
                def b(n):
                    return 0 if n == 0 else a(n - 1)
                r = a(50)
                """));

        // 13. Opt-in deep non-cyclic container probes (Freeze / WriteValue / Tuple.Hash stack overflow)
        if (includeProcessCrashProbes)
        {
            var deepEnv = new StarlarkEnvironment()
                .WithMaxSteps(200_000)
                .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

            // Building a 20,000-deep list and freezing it at module exit must not crash the CLR.
            AssertNoClrCrash(ctx, "Sandbox: Freeze() on 20,000-deep non-cyclic list does not StackOverflow",
                () =>
                {
                    _ = deepEnv.Execute("""
                        x = []
                        for _ in range(20000):
                            x = [x]
                        """);
                });

            // Formatting a 20,000-deep list must raise TraversalLimitExceeded, never StackOverflow.
            AssertErrorKind(ctx, "Sandbox: str() on 20,000-deep non-cyclic list guarded against StackOverflow",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => deepEnv.Execute("""
                    x = []
                    for _ in range(20000):
                        x = [x]
                    s = str(x)
                    """));

            // Hashing a 20,000-deep tuple as a dict key must not crash the CLR.
            AssertErrorKind(ctx, "Sandbox: Hash() on 20,000-deep non-cyclic tuple guarded against StackOverflow",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => deepEnv.Execute("""
                    t = ()
                    for _ in range(20000):
                        t = (t,)
                    d = {t: 1}
                    """));
        }

        // 14. Cumulative memory budget guarantees (sub-limit loop allocations, d[k]=v, slices, struct+, string transforms)
        AssertErrorKind(ctx, "Sandbox: cumulative loop of sub-limit string allocations trips MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.EvalRaw("[['a' * 500] for _ in range(20)]"));

        AssertErrorKind(ctx, "Sandbox: dict item assignment d[k] = v respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                d = {}
                for i in range(200):
                    d[i] = i
                """));

        {
            var overwriteRes = allocEnv.Execute("""
                d = {"k": 0}
                for i in range(500):
                    d["k"] = i
                out = d["k"]
                """);
            ctx.AssertEqual(499, overwriteRes.Get<int>("out"),
                "Sandbox: overwriting existing dict key does not exhaust MaxAllocBytes");
            ctx.AssertTrue(overwriteRes.Thread.AllocatedBytes > 0 && overwriteRes.Thread.AllocatedBytes <= 4096,
                $"Sandbox: AllocatedBytes tracks cumulative thread memory ({overwriteRes.Thread.AllocatedBytes} bytes)");
        }

        AssertErrorKind(ctx, "Sandbox: repeated slicing respects cumulative MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                s = "a" * 500
                for _ in range(20):
                    t = s[:]
                """));

        AssertErrorKind(ctx, "Sandbox: struct concatenation respects cumulative MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                s = struct(a = 1)
                for _ in range(200):
                    s = s + struct(b = 2)
                """));

        AssertErrorKind(ctx, "Sandbox: str.upper loop respects cumulative MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                s = "abcde" * 80
                for _ in range(20):
                    t = s.upper()
                """));

        AssertErrorKind(ctx, "Sandbox: stdx.strip_accents loop respects cumulative MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocEnv.Execute("""
                s = "ééééé" * 40
                for _ in range(25):
                    t = stdx.strip_accents(s)
                """));

        // 15. Deterministic explicit depth limits (WriteValue, Hash, Comparisons, Marshal, AST Walk/Resolve, Iterative Freeze)
        var depthEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithMaxTraversalDepth(12)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true, Set = true });

        ctx.AssertEqual("[[[[[[[[1]]]]]]]]",
            depthEnv.Execute("x = 1\nfor _ in range(8):\n    x = [x]\ns = str(x)").Get<string>("s"),
            "Depth: str() within MaxTraversalDepth succeeds");

        AssertErrorKind(ctx, "Depth: str() on nested list respects MaxTraversalDepth(12)",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => depthEnv.Execute("x = 1\nfor _ in range(15):\n    x = [x]\ns = str(x)"));

        AssertErrorKind(ctx, "Depth: str() on nested struct respects MaxTraversalDepth(12)",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => depthEnv.Execute("s = 1\nfor _ in range(15):\n    s = struct(v = s)\nout = str(s)"));

        ctx.AssertEqual(1,
            depthEnv.Execute("t = 1\nfor _ in range(8):\n    t = (t,)\nd = {t: 1}\nout = d[t]").Get<int>("out"),
            "Depth: hashing nested tuple within MaxTraversalDepth succeeds");

        AssertErrorKind(ctx, "Depth: hashing nested tuple respects MaxTraversalDepth(12)",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => depthEnv.Execute("t = 1\nfor _ in range(15):\n    t = (t,)\nd = {t: 1}"));

        AssertErrorKind(ctx, "Depth: hashing nested struct respects MaxTraversalDepth(12)",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => depthEnv.Execute("s = 1\nfor _ in range(15):\n    s = struct(v = s)\nd = {s: 1}"));

        // Dict / Set / Struct comparisons preserve recursion depth without resetting to CompareLimit
        var cmpEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithMaxCompareDepth(4)
            .WithFileOptions(new FileOptions { Set = true });

        ctx.AssertTrue(cmpEnv.Eval<bool>("{((1,),): 1} == {((1,),): 1}"),
            "Depth: dict comparison with keys within MaxCompareDepth(4) succeeds");

        AssertErrorKind(ctx, "Depth: dict comparison preserves depth across nested tuple keys",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => cmpEnv.EvalRaw("{((((1,),),),): 1} == {((((1,),),),): 1}"));

        AssertErrorKind(ctx, "Depth: set equality preserves depth across nested tuple elements",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => cmpEnv.EvalRaw("set([((((1,),),),)]) == set([((((1,),),),)])"));

        AssertErrorKind(ctx, "Depth: set subset preserves depth across nested tuple elements",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => cmpEnv.EvalRaw("set([((((1,),),),)]) <= set([((((1,),),),)])"));

        {
            IStarlarkValue ctor = StructModule.DefaultConstructor;
            for (var i = 0; i < 4; i++)
                ctor = StarlarkStruct.FromDictionary(ctor, new Dictionary<string, IStarlarkValue>());
            var nestedCtorStruct = StarlarkStruct.FromDictionary(ctor, new Dictionary<string, IStarlarkValue>());
            AssertErrorKind(ctx, "Depth: StarlarkStruct comparison preserves depth across nested constructors",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => StarlarkValueOps.CompareDepth(Token.EQL, nestedCtorStruct, nestedCtorStruct, depth: 3));
        }

        // StarlarkMarshal explicit maxDepth enforcement (ToStarlark, FromStarlark, and ExecutionResult.Get)
        {
            object? deepClr = 1;
            for (var i = 0; i < 15; i++)
                deepClr = new List<object?> { deepClr };

            AssertErrorKind(ctx, "Depth: StarlarkMarshal.ToStarlark enforces explicit maxDepth(10)",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => StarlarkMarshal.ToStarlark(deepClr, maxDepth: 10));

            var deepStar = StarlarkMarshal.ToStarlark(deepClr, maxDepth: 20);
            AssertErrorKind(ctx, "Depth: StarlarkMarshal.FromStarlark enforces explicit maxDepth(10)",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => StarlarkMarshal.FromStarlark(deepStar, maxDepth: 10));

            ctx.AssertTrue(StarlarkMarshal.FromStarlark(deepStar, maxDepth: 20) is List<object?>,
                "Depth: StarlarkMarshal round-trip within explicit maxDepth(20) succeeds");

            var deepExecRes = depthEnv.Execute("x = 1\nfor _ in range(15):\n    x = [x]");
            AssertErrorKind(ctx, "Depth: StarlarkExecutionResult.Get enforces thread MaxTraversalDepth(12)",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => deepExecRes.Get("x"));
        }

        // Iterative SyntaxWalker and explicit Resolver depth limits
        {
            var deepNotSrc = string.Concat(Enumerable.Repeat("not ", 600)) + "0";
            var deepNotExpr = FileOptions.Default.ParseExpr("deep_not.star", deepNotSrc);

            var walkDepth = 0;
            var visitedNodes = 0;
            SyntaxWalker.Walk(deepNotExpr, n =>
            {
                if (n is null) { walkDepth--; return true; }
                walkDepth++;
                visitedNodes++;
                return true;
            });
            ctx.AssertTrue(walkDepth == 0 && visitedNodes > 600,
                $"Depth: iterative SyntaxWalker handles 600-deep AST (visited={visitedNodes}, balance={walkDepth})");

            var defaultResEx = ctx.AssertThrows<ResolveException>(
                () => Resolver.ResolveExpr(
                    FileOptions.Default, deepNotExpr, static _ => false, StarlarkEval.Universe.ContainsKey),
                "Depth: Resolver default maxDepth(512) rejects 600-deep AST");
            if (defaultResEx is not null)
            {
                ctx.AssertTrue(defaultResEx.Message.Contains("excessive nesting", StringComparison.Ordinal),
                    $"Depth: Resolver overflow reports excessive nesting (got '{defaultResEx.Message}')");
            }

            var parens40 = FileOptions.Default.ParseExpr("parens40.star", new string('(', 40) + "1" + new string(')', 40));
            ctx.AssertThrows<ResolveException>(
                () => Resolver.ResolveExpr(
                    FileOptions.Default, parens40, static _ => false, StarlarkEval.Universe.ContainsKey, maxDepth: 20),
                "Depth: Resolver explicit maxDepth(20) rejects 40-deep AST");
        }

        // Iterative Freeze() on deeply chained StarlarkLibModule and StarlarkBuiltin receivers
        {
            IStarlarkValue modChain = StarlarkNone.Instance;
            for (var i = 0; i < 5000; i++)
                modChain = new StarlarkLibModule("m", new Dictionary<string, IStarlarkValue> { ["next"] = modChain });
            AssertNoClrCrash(ctx, "Depth: StarlarkLibModule.Freeze() handles 5,000-deep chain iteratively",
                () => modChain.Freeze());

            var builtinChain = new StarlarkBuiltin("b", static (_, _, _, _) => StarlarkNone.Instance);
            for (var i = 0; i < 5000; i++)
                builtinChain = builtinChain.BindReceiver(builtinChain);
            AssertNoClrCrash(ctx, "Depth: StarlarkBuiltin.Freeze() handles 5,000-deep receiver chain iteratively",
                () => builtinChain.Freeze());
        }

        // 16. Proportional execution-step accounting (statements, expressions, bulk operators, O(N) builtins & LibExtra)
        void AssertTooManySteps(string label, Action action)
        {
            var ex = ctx.AssertThrows<StarlarkEvalException>(action, label);
            if (ex is not null)
            {
                ctx.AssertTrue(
                    ex.Kind == StarlarkErrorKind.StepLimitExceeded &&
                    ex.Message.Contains("too many steps", StringComparison.Ordinal),
                    $"{label}: expected StepLimitExceeded/'too many steps' (got {ex.Kind}: '{ex.Message}')");
            }
        }

        // 16a. Straight-line statements and wide expressions consume steps
        {
            var tightStmtEnv = new StarlarkEnvironment()
                .WithMaxSteps(50)
                .WithFileOptions(new FileOptions { GlobalReassign = true });

            var straightLine = string.Join('\n', Enumerable.Repeat("x = 1", 100));
            AssertTooManySteps("Steps: straight-line script respects MaxSteps",
                () => tightStmtEnv.Execute(straightLine));

            var wideExpr = string.Join(" + ", Enumerable.Repeat("1", 100));
            AssertTooManySteps("Steps: wide arithmetic expression respects MaxSteps",
                () => tightStmtEnv.EvalRaw(wideExpr));

            var smallRes = new StarlarkEnvironment().Execute("a = 1\nb = 2\nc = a + b");
            ctx.AssertTrue(smallRes.Thread.Steps >= 8,
                $"Steps: straight-line statements/expressions increment Thread.Steps (got {smallRes.Thread.Steps})");
        }

        // 16b. Bulk O(N) operators (+, *, in, slicing, list += list, list.extend(list), list.insert/pop, ==, <=)
        {
            var opStepEnv = new StarlarkEnvironment()
                .WithMaxSteps(100)
                .WithFileOptions(new FileOptions { Set = true, GlobalReassign = true });

            var bigStr = new string('a', 20_000);
            var strOverrides = new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(bigStr) };

            AssertTooManySteps("Steps: str + str respects MaxSteps",
                () => opStepEnv.CompileExpr("s + s", dynamicGlobals: ["s"]).EvalRaw(strOverrides));

            AssertTooManySteps("Steps: str * n respects MaxSteps",
                () => opStepEnv.EvalRaw("'a' * 20000"));

            AssertTooManySteps("Steps: substr in str respects MaxSteps",
                () => opStepEnv.CompileExpr("'z' in s", dynamicGlobals: ["s"]).EvalRaw(strOverrides));

            AssertTooManySteps("Steps: str[:] slice respects MaxSteps",
                () => opStepEnv.CompileExpr("s[:]", dynamicGlobals: ["s"]).EvalRaw(strOverrides));

            var bigListA = new StarlarkList(Enumerable.Repeat<IStarlarkValue>(StarlarkInt.One, 20_000));
            var bigListB = new StarlarkList(Enumerable.Repeat<IStarlarkValue>(StarlarkInt.One, 20_000));
            var listOverrides = new Dictionary<string, IStarlarkValue> { ["xs"] = bigListA, ["ys"] = bigListB };

            AssertTooManySteps("Steps: elem in list respects MaxSteps",
                () => opStepEnv.CompileExpr("0 in xs", dynamicGlobals: ["xs"]).EvalRaw(listOverrides));

            AssertTooManySteps("Steps: list == list respects MaxSteps",
                () => opStepEnv.CompileExpr("xs == ys", dynamicGlobals: ["xs", "ys"]).EvalRaw(listOverrides));

            AssertTooManySteps("Steps: list += list fast path respects MaxSteps",
                () => opStepEnv.Compile("a = []\na += xs", dynamicGlobals: ["xs"]).ExecuteRaw(listOverrides));

            AssertTooManySteps("Steps: list.extend(list) fast path respects MaxSteps",
                () => opStepEnv.Compile("a = []\na.extend(xs)", dynamicGlobals: ["xs"]).ExecuteRaw(listOverrides));

            var dictA = new StarlarkDict(500);
            var dictB = new StarlarkDict(500);
            for (var i = 0; i < 500; i++)
            {
                var k = StarlarkString.Of($"k{i}");
                var v = StarlarkInt.Of(i);
                dictA.SetKey(k, v);
                dictB.SetKey(k, v);
            }
            AssertTooManySteps("Steps: dict == dict respects MaxSteps",
                () => opStepEnv.CompileExpr("d1 == d2", dynamicGlobals: ["d1", "d2"])
                               .EvalRaw(new Dictionary<string, IStarlarkValue> { ["d1"] = dictA, ["d2"] = dictB }));

            var setA = new StarlarkSet(500);
            var setB = new StarlarkSet(500);
            for (var i = 0; i < 500; i++)
            {
                setA.Insert(StarlarkInt.Of(i));
                setB.Insert(StarlarkInt.Of(i));
            }
            var setOverrides = new Dictionary<string, IStarlarkValue> { ["s1"] = setA, ["s2"] = setB };

            AssertTooManySteps("Steps: set == set respects MaxSteps",
                () => opStepEnv.CompileExpr("s1 == s2", dynamicGlobals: ["s1", "s2"]).EvalRaw(setOverrides));

            AssertTooManySteps("Steps: set <= set respects MaxSteps",
                () => opStepEnv.CompileExpr("s1 <= s2", dynamicGlobals: ["s1", "s2"]).EvalRaw(setOverrides));

            // O(N) list.insert(0, x) and list.pop(0) shifts charge proportionally vs O(1) tail ops
            var shiftStepEnv = new StarlarkEnvironment().WithMaxSteps(250);
            var tailInsertRes = shiftStepEnv.Execute("a = [0] * 10000\na.insert(10000, 1)");
            AssertTooManySteps("Steps: list.insert(0, x) O(N) shift respects MaxSteps",
                () => shiftStepEnv.Execute("a = [0] * 10000\na.insert(0, 1)"));

            var tailPopRes = shiftStepEnv.Execute("a = [0] * 10000\na.pop()");
            AssertTooManySteps("Steps: list.pop(0) O(N) shift respects MaxSteps",
                () => shiftStepEnv.Execute("a = [0] * 10000\na.pop(0)"));

            ctx.AssertTrue(tailInsertRes.Thread.Steps < 250 && tailPopRes.Thread.Steps < 250,
                "Steps: O(1) tail list.insert/pop stay within tight budget");
        }

        // 16c. str.strip is O(N + M) and respects MaxSteps
        {
            var stripTarget = new string('a', 20_000);
            var stripChars = new string('a', 20_000);
            var stripOverrides = new Dictionary<string, IStarlarkValue>
            {
                ["s"] = StarlarkString.Of(stripTarget),
                ["c"] = StarlarkString.Of(stripChars),
            };

            AssertTooManySteps("Steps: str.strip respects MaxSteps",
                () => new StarlarkEnvironment().WithMaxSteps(100)
                    .CompileExpr("s.strip(c)", dynamicGlobals: ["s", "c"])
                    .EvalRaw(stripOverrides));

            ctx.AssertEqual("",
                new StarlarkEnvironment()
                    .CompileExpr("s.strip(c)", dynamicGlobals: ["s", "c"])
                    .EvalWithRaw<string>(stripOverrides),
                "Steps: str.strip on 20k x 20k chars completes cleanly in O(N + M)");
        }

        // 16d. stdx & varlabel (.star and managed C#) helpers charge proportional steps
        {
            var extraStepEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithStdx()
                .WithVarLabel()
                .WithMaxSteps(100);

            var managedVarLabelStepEnv = new StarlarkEnvironment()
                .WithVarLabelManaged()
                .WithMaxSteps(100);

            var bigAscii = new string('A', 20_000);
            var bigDigits = new string('7', 20_000);
            var bigAccents = new string('é', 10_000);
            var bigB64 = Convert.ToBase64String(new byte[15_000]);
            var bigDatePat = "'" + new string('x', 20_000) + "'";
            var bigDateSrc = new string('x', 20_000);

            var sArg = new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(bigAscii) };
            var dArg = new Dictionary<string, IStarlarkValue> { ["d"] = StarlarkString.Of(bigDigits) };
            var accArg = new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(bigAccents) };
            var b64Arg = new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(bigB64) };
            var dateArg = new Dictionary<string, IStarlarkValue>
            {
                ["src"] = StarlarkString.Of(bigDateSrc),
                ["pat"] = StarlarkString.Of(bigDatePat),
            };

            AssertTooManySteps("Steps: stdx.crc32 respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.crc32(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.crc64 respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.crc64(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.crc64(xz) respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.crc64(s, 'xz')", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.md5 respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.md5(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.sha1 respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.sha1(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.sha256 respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.sha256(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.sha512 respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.sha512(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));

            AssertTooManySteps("Steps: stdx.base64_encode respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.base64_encode(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.base64_decode respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.base64_decode(s)", dynamicGlobals: ["s"]).EvalRaw(b64Arg));
            AssertTooManySteps("Steps: stdx.base64_decode_bytes respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.base64_decode_bytes(s)", dynamicGlobals: ["s"]).EvalRaw(b64Arg));
            AssertTooManySteps("Steps: stdx.base64_try_decode respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.base64_try_decode(s)", dynamicGlobals: ["s"]).EvalRaw(b64Arg));
            AssertTooManySteps("Steps: stdx.base64_try_decode_bytes respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.base64_try_decode_bytes(s)", dynamicGlobals: ["s"]).EvalRaw(b64Arg));
            AssertTooManySteps("Steps: stdx.base64_is_valid respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.base64_is_valid(s)", dynamicGlobals: ["s"]).EvalRaw(b64Arg));

            AssertTooManySteps("Steps: stdx.csv_read_all respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.csv_read_all(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.csv_read_row respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.csv_read_row(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.csv_write_row respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.csv_write_row([s])", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.csv_read_dicts respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.csv_read_dicts(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));

            AssertTooManySteps("Steps: stdx.len_chars respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.len_chars(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.keep_chars respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.keep_chars(s, 'A')", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.digits_only respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.digits_only(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));
            AssertTooManySteps("Steps: stdx.strip_accents respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.strip_accents(s)", dynamicGlobals: ["s"]).EvalRaw(accArg));

            AssertTooManySteps("Steps: varlabel.check_digit_gs1 (.star) respects MaxSteps",
                () => extraStepEnv.CompileExpr("varlabel.check_digit_gs1(d)", dynamicGlobals: ["d"]).EvalRaw(dArg));
            AssertTooManySteps("Steps: varlabel.check_digit_luhn (.star) respects MaxSteps",
                () => extraStepEnv.CompileExpr("varlabel.check_digit_luhn(d)", dynamicGlobals: ["d"]).EvalRaw(dArg));
            AssertTooManySteps("Steps: varlabel.check_digit_mod43 (.star) respects MaxSteps",
                () => extraStepEnv.CompileExpr("varlabel.check_digit_mod43(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));

            AssertTooManySteps("Steps: varlabel.check_digit_gs1 (managed) respects MaxSteps",
                () => managedVarLabelStepEnv.CompileExpr("varlabel.check_digit_gs1(d)", dynamicGlobals: ["d"]).EvalRaw(dArg));
            AssertTooManySteps("Steps: varlabel.check_digit_luhn (managed) respects MaxSteps",
                () => managedVarLabelStepEnv.CompileExpr("varlabel.check_digit_luhn(d)", dynamicGlobals: ["d"]).EvalRaw(dArg));
            AssertTooManySteps("Steps: varlabel.check_digit_mod43 (managed) respects MaxSteps",
                () => managedVarLabelStepEnv.CompileExpr("varlabel.check_digit_mod43(s)", dynamicGlobals: ["s"]).EvalRaw(sArg));

            var bigIntOverrides = new Dictionary<string, IStarlarkValue>
            {
                ["n"] = StarlarkInt.Of(System.Numerics.BigInteger.One << 1500),
            };
            AssertTooManySteps("Steps: stdx.format_int(big_int, base=16) respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.format_int(n, base = 16)", dynamicGlobals: ["n"]).EvalRaw(bigIntOverrides));
            AssertTooManySteps("Steps: stdx.try_int(huge_str) respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.try_int(d)", dynamicGlobals: ["d"]).EvalRaw(dArg));

            AssertTooManySteps("Steps: stdx.date_format respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.date_format('2026-01-01', pat)", dynamicGlobals: ["pat"]).EvalRaw(dateArg));
            AssertTooManySteps("Steps: stdx.date_parse respects MaxSteps",
                () => extraStepEnv.CompileExpr("stdx.date_parse(src, pat)", dynamicGlobals: ["src", "pat"]).EvalRaw(dateArg));
        }

        // 17. Integer bit-length completeness & lexer literal-length cap
        {
            var int64Env = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithMaxIntBits(64);

            AssertErrorKind(ctx, "IntBits: math.ceil(1e300) respects MaxIntBits(64)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => int64Env.EvalRaw("math.ceil(1e300)"));
            AssertErrorKind(ctx, "IntBits: math.floor(-1e300) respects MaxIntBits(64)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => int64Env.EvalRaw("math.floor(-1e300)"));

            AssertErrorKind(ctx, "IntBits: ~((1 << 64) - 1) respects MaxIntBits(64)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => int64Env.EvalRaw("~((1 << 63) - 1 + (1 << 63))"));

            AssertErrorKind(ctx, "IntBits: time.unix_nano respects MaxIntBits(64)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => int64Env.EvalRaw("time.from_timestamp(1000000000000).unix_nano"));
            AssertErrorKind(ctx, "IntBits: getattr(time, 'unix_nano') respects MaxIntBits(64)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => int64Env.EvalRaw("getattr(time.from_timestamp(1000000000000), 'unix_nano')"));

            var int32Env = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithMaxIntBits(32);
            AssertErrorKind(ctx, "IntBits: duration // duration respects MaxIntBits(32)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => int32Env.EvalRaw("(time.hour * 10000) // time.nanosecond"));

            // Negative power of two (-2^128 has magnitude bit length 129 > 128)
            var negPow128 = "-" + (BigInteger.One << 128).ToString(CultureInfo.InvariantCulture);
            AssertErrorKind(ctx, "IntBits: json.decode(-2^128) respects MaxIntBits(128)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => allocEnv.EvalRaw($"json.decode('{negPow128}')"));

            // Lexer-time integer literal cap (default 4300 decimal digits)
            var dec4300 = new string('9', 4300);
            var dec4301 = new string('9', 4301);
            ctx.AssertTrue(
                FileOptions.Default.ParseExpr("ok_dec.star", dec4300) is Literal { Value: BigInteger },
                "Lexer: 4300-digit decimal literal accepted by default");
            ctx.AssertThrows<SyntaxException>(
                () => FileOptions.Default.ParseExpr("too_big_dec.star", dec4301),
                "Lexer: 4301-digit decimal literal rejected by default cap");
            ctx.AssertThrows<SyntaxException>(
                () => FileOptions.Default.ParseExpr("too_big_hex.star", "0x" + new string('f', 4000)),
                "Lexer: oversized hex literal rejected by default cap");
            ctx.AssertThrows<SyntaxException>(
                () => FileOptions.Default.ParseExpr("too_big_bin.star", "0b" + new string('1', 15_000)),
                "Lexer: oversized binary literal rejected by default cap");

            // Custom limit = 0 disables cap; verify O(N) bit-packing exactness for hex/octal/binary
            var unlimitedOpts = new FileOptions { MaxIntLiteralDigits = 0 };
            var hex200 = "0x" + new string('a', 200);
            var oct200 = "0o3" + new string('7', 199);
            var bin200 = "0b1" + new string('0', 199);

            var expectedHex = BigInteger.Parse("0" + new string('a', 200), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var expectedOct = (BigInteger.One << 599) - 1; // 0o3 followed by 199 '7's = 2 + 199*3 = 599 ones
            var expectedBin = BigInteger.One << 199;

            ctx.AssertEqual(expectedHex, (BigInteger)((Literal)unlimitedOpts.ParseExpr("h.star", hex200)).Value!, "Lexer: O(N) hex BigInteger exact");
            ctx.AssertEqual(expectedOct, (BigInteger)((Literal)unlimitedOpts.ParseExpr("o.star", oct200)).Value!, "Lexer: O(N) octal BigInteger exact");
            ctx.AssertEqual(expectedBin, (BigInteger)((Literal)unlimitedOpts.ParseExpr("b.star", bin200)).Value!, "Lexer: O(N) binary BigInteger exact");
        }

        // 18. Host interop & per-execution overrides budgeting (Step, Alloc, Depth, MaxIntBits, hasattr)
        {
            var hostBudgetEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithHostObject("probe", new BudgetedHostProbe())
                .WithHostObject("prop_probe", new BudgetedPropertyOnlyHost())
                .WithGlobal("fib", FibonacciSequence.Instance)
                .WithMaxAllocBytes(4096)
                .WithMaxIntBits(128)
                .WithMaxSteps(500)
                .WithMaxTraversalDepth(12);

            // CLR -> Starlark property getter & method return budgets
            AssertErrorKind(ctx, "HostBudget: property returning huge string respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => hostBudgetEnv.EvalRaw("probe.huge_string"));
            AssertErrorKind(ctx, "HostBudget: getattr(host, 'huge_string') respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => hostBudgetEnv.EvalRaw("getattr(probe, 'huge_string')"));
            AssertErrorKind(ctx, "HostBudget: property returning huge BigInteger respects MaxIntBits",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => hostBudgetEnv.EvalRaw("probe.huge_int"));
            AssertErrorKind(ctx, "HostBudget: property returning raw StarlarkInt respects MaxIntBits",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => hostBudgetEnv.EvalRaw("probe.huge_raw_int"));
            AssertErrorKind(ctx, "HostBudget: method returning infinite IEnumerable respects MaxSteps",
                StarlarkErrorKind.StepLimitExceeded,
                () => hostBudgetEnv.EvalRaw("probe.infinite_sequence()"));
            AssertErrorKind(ctx, "HostBudget: method returning deep CLR list respects MaxTraversalDepth",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => hostBudgetEnv.EvalRaw("probe.deep_nested_list()"));
            AssertErrorKind(ctx, "HostBudget: method returning large IReadOnlyDictionary<int,int> respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => hostBudgetEnv.EvalRaw("probe.big_generic_dict()"));
            AssertErrorKind(ctx, "HostBudget: json.encode(host) enforces budgets on host property getters",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => hostBudgetEnv.EvalRaw("json.encode(prop_probe)"));

            // Starlark -> CLR argument marshaling budgets (BindArguments / FromStarlark)
            AssertErrorKind(ctx, "HostBudget: passing range(10**8) to List<int> host method respects budgets",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => hostBudgetEnv.EvalRaw("probe.consume_list(range(100000000))"));
            AssertErrorKind(ctx, "HostBudget: passing infinite Starlark iterable to object host method respects budgets",
                StarlarkErrorKind.StepLimitExceeded,
                () => hostBudgetEnv.EvalRaw("probe.consume_object(fib)"));

            // Per-execution overrides count against thread MaxSteps, MaxAllocBytes, MaxIntBits, and MaxTraversalDepth
            var ovProg = new StarlarkEnvironment()
                .WithMaxAllocBytes(2048)
                .WithMaxIntBits(64)
                .WithMaxSteps(100)
                .WithMaxTraversalDepth(8)
                .CompileExpr("x", dynamicGlobals: ["x"]);

            AssertErrorKind(ctx, "HostBudget: overrides huge string respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => ovProg.EvalRaw(new Dictionary<string, object?> { ["x"] = new string('a', 5000) }));

            AssertTooManySteps("HostBudget: overrides infinite IEnumerable respects MaxSteps",
                () => ovProg.EvalRaw(new Dictionary<string, object?> { ["x"] = InfiniteInts() }));

            AssertErrorKind(ctx, "HostBudget: overrides oversized BigInteger respects MaxIntBits",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => ovProg.EvalRaw(new Dictionary<string, object?> { ["x"] = BigInteger.One << 100 }));

            AssertErrorKind(ctx, "HostBudget: raw overrides oversized StarlarkInt respects MaxIntBits",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => ovProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["x"] = StarlarkInt.Of(BigInteger.One << 100) }));

            object? deepOv = 1;
            for (var i = 0; i < 15; i++)
                deepOv = new List<object?> { deepOv };
            AssertErrorKind(ctx, "HostBudget: overrides deep CLR container respects MaxTraversalDepth",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => ovProg.EvalRaw(new Dictionary<string, object?> { ["x"] = deepOv }));

            // hasattr does not swallow thread cancellation
            var cancelStepEnv = new StarlarkEnvironment()
                .WithHostObject("probe", new BudgetedHostProbe())
                .WithMaxSteps(5);
            AssertTooManySteps("HostBudget: hasattr does not swallow thread cancellation",
                () => cancelStepEnv.EvalRaw("[hasattr(probe, 'huge_string') for _ in range(20)]"));
        }
    }

    private static IEnumerable<int> InfiniteInts()
    {
        for (var i = 0; ; i++)
            yield return i;
    }

    // -----------------------------------------------------------------------
    // Suite 2: Engine, Stdlib, Parser Span & REPL Edge Cases
    // -----------------------------------------------------------------------

    private static void TestEngineAndStdlibEdgeCases(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithHostObject("svc", new ThrowingHost(), exportOnly: false);

        // 1. MathModule.Gamma mid-range Lanczos overflow (143..171.6) & negative reflection
        {
            const double expected143 = 2.6953641378881617e245; // 142!
            var g143 = env.Eval<double>("math.gamma(143.0)");
            ctx.AssertTrue(
                double.IsFinite(g143) && Math.Abs(g143 - expected143) / expected143 < 1e-12,
                $"Math: gamma(143.0) finite & accurate (got {g143:G17})");

            const double expected170 = 4.269068009004705e304; // 169!
            var g170 = env.Eval<double>("math.gamma(170.0)");
            ctx.AssertTrue(
                double.IsFinite(g170) && Math.Abs(g170 - expected170) / expected170 < 1e-12,
                $"Math: gamma(170.0) finite & accurate (got {g170:G17})");

            var g172 = env.Eval<double>("math.gamma(172.0)");
            ctx.AssertTrue(double.IsPositiveInfinity(g172), $"Math: gamma(172.0) == +Inf (got {g172})");

            // Gamma(-142.5) = pi / (sin(-142.5*pi) * Gamma(143.5)) ~= -9.75e-247 (finite & non-zero)
            var gNeg = env.Eval<double>("math.gamma(-142.5)");
            ctx.AssertTrue(
                double.IsFinite(gNeg) && Math.Abs(gNeg) > 1e-250,
                $"Math: gamma(-142.5) finite & non-zero (got {gNeg:G17})");
        }

        // 2. TimeModule.GoTimeLayout.Parse out-of-range and sub-minute timezone offsets
        AssertStarlarkError(ctx, "Time: parse_time rejects impossible offset +99:99 as StarlarkEvalException",
            () => env.EvalRaw("time.parse_time('2026-01-01T00:00:00+99:99')"));

        AssertStarlarkError(ctx, "Time: parse_time rejects invalid offset minutes +00:60",
            () => env.EvalRaw("time.parse_time('2026-01-01T00:00:00+00:60')"));

        AssertNoClrCrash(ctx, "Time: parse_time handles |offset| > 14h (+20:00) without raw CLR exception",
            () => env.EvalRaw("time.parse_time('2026-01-01T00:00:00+20:00')"));

        AssertNoClrCrash(ctx, "Time: parse_time handles second-precision offset (+01:00:30) without raw CLR exception",
            () => env.EvalRaw("time.parse_time('2026-01-01T00:00:00+01:00:30', '2006-01-02T15:04:05Z07:00')"));

        // 3. StarlarkFloat.Format (%f / %F) precision in [1e15, 2^52)
        ctx.AssertEqual(
            "1000000000000000.500000",
            env.Eval<string>("'%f' % (1000000000000000.0 + 0.5)"),
            "Float: %f preserves .5 fractional part at 1e15 + 0.5");

        ctx.AssertEqual(
            "2251799813685248.500000",
            env.Eval<string>("'%f' % (2251799813685248.0 + 0.5)"),
            "Float: %f preserves .5 fractional part at 2^51 + 0.5");

        // 4. str.format 32-bit wrap-around in TryParseDecimal & duplicate **kwargs
        AssertStarlarkError(ctx, "Str.format: {4294967296} does not wrap around to index 0",
            () => env.EvalRaw("'{4294967296}'.format('hello')"));

        AssertStarlarkError(ctx, "Str.format: {8589934592} does not wrap around to index 0",
            () => env.EvalRaw("'{8589934592}'.format('hello')"));

        AssertStarlarkError(ctx, "Str.format: duplicate keyword argument via **kwargs rejected",
            () => env.EvalRaw("'{a}'.format(a = 1, **{'a': 2})"));

        // 5. getattr(..., default) vs. real getter error & StarlarkDuration missing-attr semantics
        AssertStarlarkError(ctx, "GetAttr: getattr(host, 'boom', default) does not swallow getter exceptions",
            () => env.EvalRaw("getattr(svc, 'boom', 'fallback')"));

        ctx.AssertEqual(
            "fallback",
            env.Eval<string>("getattr(time.second, 'no_such_attr', 'fallback')"),
            "GetAttr: getattr(time.duration, missing, default) returns default");

        var durAttrEx = ctx.AssertThrows<StarlarkEvalException>(
            () => env.EvalRaw("time.second.secnds"),
            "Time: typo on time.duration attribute fails");
        if (durAttrEx is not null)
        {
            ctx.AssertTrue(
                durAttrEx.Message.Contains("did you mean .seconds?", StringComparison.Ordinal),
                $"Time: typo on time.duration suggests .seconds (got '{durAttrEx.Message}')");
        }

        // 6. AST Span().End includes closing delimiter on TupleExpr, IndexExpr, SliceExpr, LoadStmt
        ctx.AssertEqual("span.star:1:3",
            FileOptions.Default.ParseExpr("span.star", "()").End.ToString(),
            "AST Span: empty TupleExpr End includes ')'");
        ctx.AssertEqual("span.star:1:5",
            FileOptions.Default.ParseExpr("span.star", "a[0]").End.ToString(),
            "AST Span: IndexExpr End includes ']'");
        ctx.AssertEqual("span.star:1:7",
            FileOptions.Default.ParseExpr("span.star", "a[1:2]").End.ToString(),
            "AST Span: SliceExpr End includes ']'");
        ctx.AssertEqual("span.star:1:15",
            FileOptions.Default.Parse("span.star", "load(\"m\", \"x\")").Stmts[0].End.ToString(),
            "AST Span: LoadStmt End includes ')'");

        // 7. ExecReplChunk global reassignment visible to functions defined in prior chunks
        {
            var replOpts = new FileOptions { GlobalReassign = true };
            var replGlobals = new StringDict();
            var replThread = new StarlarkThread { Name = "repl" };

            var c1 = replOpts.Parse("repl", "x = 10\ndef read_x():\n    return x\n");
            StarlarkEval.ExecReplChunk(c1, replThread, replGlobals);

            var c2 = replOpts.Parse("repl", "x = 20\ny = read_x()\n");
            StarlarkEval.ExecReplChunk(c2, replThread, replGlobals);

            ctx.AssertEqual(20, StarlarkInt.AsInt32(replGlobals["y"]),
                "REPL: function defined in chunk 1 sees updated global from chunk 2");
        }

        // 8. QuoteUtil.TryUnquote handles raw Windows CRLF line continuation (\\\r\n)
        {
            var ok = QuoteUtil.TryUnquote("\"a\\\r\nb\"", out var val, out _, out var isByte, out var err);
            ctx.AssertTrue(ok && !isByte && err is null && (string?)val == "ab",
                $"QuoteUtil: TryUnquote handles escaped CRLF continuation (ok={ok}, val='{val}', err='{err}')");
        }
    }

    // -----------------------------------------------------------------------
    // Suite 3: Deterministic Crash-Freedom Fuzzing (Fixed Seed)
    // -----------------------------------------------------------------------

    private static void TestDeterministicFuzzCrashFreedom(TestContext ctx)
    {
        const int Seed = 0x57A81A8C;
        var rng = new Random(Seed);

        FuzzScannerParserWalkerResolver(ctx, rng, iterations: 1200);
        FuzzRawUtf8Bytes(ctx, rng, iterations: 400);
        FuzzJsonModule(ctx, rng, iterations: 1200);
        FuzzCsvBuiltins(ctx, rng, iterations: 800);
        FuzzBase64Builtins(ctx, rng, iterations: 800);
        FuzzDateBuiltins(ctx, rng, iterations: 800);
        FuzzTimeModule(ctx, rng, iterations: 800);
        FuzzTextAndNumberBuiltins(ctx, rng, iterations: 600);
        FuzzStringFormatting(ctx, rng, iterations: 600);
    }

    private static void FuzzScannerParserWalkerResolver(TestContext ctx, Random rng, int iterations)
    {
        string[] seeds =
        [
            "def f(a, b=1, *args, c=2, **kw):\n    return [x + y for x in a if x > 0 for y in b]\n",
            "load('mod.star', 'a', b='c')\nx = {k: v for k, v in [(1, 2)]}\n",
            "s = '''multi\\nline\\u0041\\U0001F600''' + r\"raw\\x\" + b\"\\xff\\000\"\n",
            "if a:\n    x = 1 if b else 2\nelif c:\n    pass\nelse:\n    for i, (j, k) in d:\n        break\n",
            "x = a[1:2:3] + (1,) + [1, 2] # comment\n# trailing\n",
            "0x1234 + 0o77 + 0b101 + 1.5e-10 + .5 + 5.\n",
            "lambda x, y=1: x // y % 2 << 1 >> 1 ^ ~x | y & 3\n",
        ];

        string[] tokens =
        [
            "(", ")", "[", "]", "{", "}", ":", ",", ".", "=", "==", "!=", "<=", ">=",
            "+", "-", "*", "**", "/", "//", "%", "|", "&", "^", "~", "<<", ">>",
            "def ", "if ", "elif ", "else:", "for ", "in ", "while ", "lambda ", "load(",
            "return ", "break", "continue", "pass", "not ", "and ", "or ",
            "\"", "'", "\"\"\"", "'''", "r\"", "b\"", "\\", "\\n", "\\x", "\\u", "\\U", "\\377",
            "\n", "\r\n", "\r", "\t", "    ", "  ", "# comment\n", "\0", "0x", "0o", "0b", "1e", "1e9999",
            "😀", "€", "\uFFFF",
        ];

        var opts = new FileOptions
        {
            Set = true,
            While = true,
            TopLevelControl = true,
            GlobalReassign = true,
            LoadBindsGlobally = true,
            Recursion = true,
        };

        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var src = (i % 3) switch
            {
                0 => MutateString(rng, seeds[rng.Next(seeds.Length)], tokens),
                1 => GenerateTokenSoup(rng, tokens, maxTokens: 40),
                _ => GenerateRandomAsciiAndUnicode(rng, maxLen: 80),
            };

            try
            {
                var file = opts.Parse($"fuzz_{i}.star", src, ParseMode.RetainComments);
                var depth = 0;
                SyntaxWalker.Walk(file, n =>
                {
                    if (n is null) { depth--; return true; }
                    _ = n.Span();
                    depth++;
                    return true;
                });
                if (depth != 0)
                {
                    ctx.Error($"[FuzzParser iter={i}] unbalanced SyntaxWalker depth={depth}");
                    if (++failures >= 10) return;
                }

                Resolver.ResolveFile(file, static _ => true, StarlarkEval.Universe.ContainsKey);
            }
            catch (SyntaxException) { }
            catch (ResolveException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzParser iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | src={EscapeSample(src)}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    private static void FuzzRawUtf8Bytes(TestContext ctx, Random rng, int iterations)
    {
        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var len = rng.Next(0, 128);
            var bytes = new byte[len];
            rng.NextBytes(bytes);

            if (len > 4 && i % 2 == 0)
            {
                bytes[0] = (byte)(i % 4 == 0 ? '"' : '\'');
                bytes[1] = (byte)'\\';
                bytes[^1] = bytes[0];
            }

            try
            {
                var fp = new FilePortion(bytes, FirstLine: 1, FirstCol: 1);
                _ = FileOptions.Default.Parse($"raw_{i}.star", fp, ParseMode.RetainComments);
            }
            catch (SyntaxException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzRawUtf8 iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    private static void FuzzJsonModule(TestContext ctx, Random rng, int iterations)
    {
        string[] seeds =
        [
            "{\"a\":[1,2.5,-0,true,false,null,\"\\u0041\\uD83D\\uDE00\"]}",
            "[1e308, -1e-308, 999999999999999999999999999999]",
            "\"\\uD800\\uDC00\\uD800\\uD800\\uDC00\"",
            "[[[[[[[[[[1]]]]]]]]]]",
            "{\"a\":1,\"a\":2}",
        ];
        string[] tokens =
        [
            "{", "}", "[", "]", ":", ",", "\"", "\\", "\\\"", "\\n", "\\u", "\\u00", "\\uD800", "\\uDC00", "\\uZZZZ",
            "true", "false", "null", "0", "-0", "00", "1.", ".1", "1e", "1e+", "1e-", "1e999999", "-999999999999999999999",
            " ", "\t", "\r", "\n", "\0", "\x01", "😀",
        ];

        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithJsonLimits(maxDepth: 64, maxOutputLength: 16_384)
            .WithMaxAllocBytes(65_536)
            .WithMaxIntBits(256);

        var decodeProg = env.CompileExpr("json.decode(s)", dynamicGlobals: ["s"]);
        var indentProg = env.CompileExpr("json.indent(s)", dynamicGlobals: ["s"]);

        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var input = (i % 3) switch
            {
                0 => MutateString(rng, seeds[rng.Next(seeds.Length)], tokens),
                1 => GenerateTokenSoup(rng, tokens, maxTokens: 35),
                _ => GenerateRandomAsciiAndUnicode(rng, maxLen: 60),
            };

            var arg = new Dictionary<string, object?> { ["s"] = input };
            try
            {
                _ = decodeProg.Eval<object?>(arg);
            }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzJson.decode iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | in={EscapeSample(input)}");
                if (++failures >= 10) return;
            }

            try
            {
                _ = indentProg.Eval<object?>(arg);
            }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzJson.indent iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | in={EscapeSample(input)}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    private static void FuzzCsvBuiltins(TestContext ctx, Random rng, int iterations)
    {
        string[] seeds =
        [
            "a,b,c\n1,2,3\n",
            "\"a\"\"b\",\"c\nd\",e\r\n",
            "# comment\n  a, b , c\r",
        ];
        string[] tokens = [",", "\t", "\"", "\"\"", "\n", "\r\n", "\r", "#", " ", "a", "€", "😀", "\0"];

        var env = new StarlarkEnvironment()
            .WithStdx(StdxModules.Csv)
            .WithMaxAllocBytes(65_536);

        var readAllProg = env.CompileExpr(
            "stdx.csv_read_all(s, comma = c, comment = cm, lazy_quotes = lq, trim_leading_space = tls, fields_per_record = fpr, skip = sk)",
            dynamicGlobals: ["s", "c", "cm", "lq", "tls", "fpr", "sk"]);
        var readRowProg = env.CompileExpr(
            "stdx.csv_read_row(s, comma = c, lazy_quotes = lq, trim_leading_space = tls)",
            dynamicGlobals: ["s", "c", "lq", "tls"]);
        var readDictsProg = env.CompileExpr(
            "stdx.csv_read_dicts(s, comma = c, comment = cm, lazy_quotes = lq, trim_leading_space = tls, skip = sk)",
            dynamicGlobals: ["s", "c", "cm", "lq", "tls", "sk"]);

        string[] commas = [",", "\t", ";", "", ",,", "\n", "\""];
        string[] comments = ["", "#", ";", ",", "\r"];

        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var input = (i % 2 == 0)
                ? MutateString(rng, seeds[rng.Next(seeds.Length)], tokens)
                : GenerateTokenSoup(rng, tokens, maxTokens: 40);

            var c = commas[rng.Next(commas.Length)];
            var cm = comments[rng.Next(comments.Length)];
            var lq = rng.Next(2) == 0;
            var tls = rng.Next(2) == 0;
            var fpr = rng.Next(-2, 5);
            var sk = rng.Next(-1, 4);

            try
            {
                _ = readAllProg.EvalRaw(new Dictionary<string, object?>
                {
                    ["s"] = input,
                    ["c"] = c,
                    ["cm"] = cm,
                    ["lq"] = lq,
                    ["tls"] = tls,
                    ["fpr"] = fpr,
                    ["sk"] = sk,
                });
            }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzCsv.read_all iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | in={EscapeSample(input)}");
                if (++failures >= 10) return;
            }

            try
            {
                _ = readRowProg.EvalRaw(new Dictionary<string, object?>
                {
                    ["s"] = input,
                    ["c"] = c,
                    ["lq"] = lq,
                    ["tls"] = tls,
                });
            }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzCsv.read_row iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | in={EscapeSample(input)}");
                if (++failures >= 10) return;
            }

            try
            {
                _ = readDictsProg.EvalRaw(new Dictionary<string, object?>
                {
                    ["s"] = input,
                    ["c"] = c,
                    ["cm"] = cm,
                    ["lq"] = lq,
                    ["tls"] = tls,
                    ["sk"] = sk,
                });
            }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzCsv.read_dicts iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | in={EscapeSample(input)}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    private static void FuzzBase64Builtins(TestContext ctx, Random rng, int iterations)
    {
        string[] encodings = ["standard", "standard_raw", "url", "url_raw", "bogus", ""];
        string[] tokens = ["A", "Z", "a", "z", "0", "9", "+", "/", "-", "_", "=", "==", "===", "\r", "\n", " ", "\0", "€", "😀"];

        var env = new StarlarkEnvironment().WithStdx(StdxModules.Base64);
        var decProg = env.CompileExpr("stdx.base64_decode(s, encoding = enc)", dynamicGlobals: ["s", "enc"]);
        var decBytesProg = env.CompileExpr("stdx.base64_decode_bytes(s, encoding = enc)", dynamicGlobals: ["s", "enc"]);
        var tryDecProg = env.CompileExpr("stdx.base64_try_decode(s, None, enc)", dynamicGlobals: ["s", "enc"]);
        var tryDecBytesProg = env.CompileExpr("stdx.base64_try_decode_bytes(s, None, enc)", dynamicGlobals: ["s", "enc"]);
        var isValidProg = env.CompileExpr("stdx.base64_is_valid(s, encoding = enc)", dynamicGlobals: ["s", "enc"]);

        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var input = GenerateTokenSoup(rng, tokens, maxTokens: 32);
            var enc = encodings[rng.Next(encodings.Length)];
            var args = new Dictionary<string, object?> { ["s"] = input, ["enc"] = enc };

            try { _ = decProg.EvalRaw(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzBase64.decode iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | enc={enc} in={EscapeSample(input)}");
                if (++failures >= 10) return;
            }

            try { _ = decBytesProg.EvalRaw(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzBase64.decode_bytes iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | enc={enc} in={EscapeSample(input)}");
                if (++failures >= 10) return;
            }

            try
            {
                var valid = ((StarlarkBool)isValidProg.EvalRaw(args)).Value;
                var tryStr = tryDecProg.EvalRaw(args);
                var tryBytes = tryDecBytesProg.EvalRaw(args);
                if (valid != (tryStr is not StarlarkNone) || valid != (tryBytes is not StarlarkNone))
                {
                    ctx.Error($"[FuzzBase64.consistency iter={i}] is_valid={valid} disagreed with try_decode* | enc={enc} in={EscapeSample(input)}");
                    if (++failures >= 10) return;
                }
            }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzBase64.try_or_valid iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | enc={enc} in={EscapeSample(input)}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    private static void FuzzDateBuiltins(TestContext ctx, Random rng, int iterations)
    {
        string[] dateTokens =
        [
            "0000", "0001", "1999", "2024", "2026", "9999", "00", "01", "02", "12", "13", "28", "29", "30", "31", "32",
            "000", "365", "366", "367", "23", "24", "59", "60", "W01", "W52", "W53", "W54",
            "-", "/", ".", " ", "T", ":", "Z", "+00:00", "-23:59", "+99:99", "1", "7", "8", "'", "EXP ", "😀",
        ];
        string[] fmtTokens =
        [
            "YYYY", "YY", "GGGG", "GG", "MM", "M", "DD", "D", "DDD", "WW", "E",
            "HH", "H", "mm", "ss", "MMM", "dddd", "-", "/", ".", " ", "T", ":", "'", "''", "'EXP '", "X", "😀",
        ];

        var env = new StarlarkEnvironment().WithStdx(StdxModules.Date);
        var parseProg = env.CompileExpr("stdx.date_parse(s, fmt)", dynamicGlobals: ["s", "fmt"]);
        var fmtProg = env.CompileExpr("stdx.date_format(s, fmt)", dynamicGlobals: ["s", "fmt"]);

        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var s = GenerateTokenSoup(rng, dateTokens, maxTokens: 10);
            var fmt = GenerateTokenSoup(rng, fmtTokens, maxTokens: 10);
            var args = new Dictionary<string, object?> { ["s"] = s, ["fmt"] = fmt };

            try { _ = parseProg.Eval<object?>(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzDate.parse iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | s={EscapeSample(s)} fmt={EscapeSample(fmt)}");
                if (++failures >= 10) return;
            }

            try { _ = fmtProg.Eval<object?>(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzDate.format iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | s={EscapeSample(s)} fmt={EscapeSample(fmt)}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    private static void FuzzTimeModule(TestContext ctx, Random rng, int iterations)
    {
        string[] layouts =
        [
            TimeModule.Rfc3339Layout,
            "2006-01-02T15:04:05-07:00",
            "2006-01-02 15:04:05.999999999 -0700 MST",
            "2006-01-02 15:04:05 Z07",
            "Jan _2 15:04:05 2006",
            "03:04:05PM",
        ];
        string[] offsets =
        [
            "Z", "+00:00", "-05:00", "+14:00", "+15:00", "+20:00", "-23:59",
            "+99:99", "+01:00:30", "-00:00:59", "+9999", "+01", "",
        ];
        string[] durTokens =
        [
            "-", "+", "0", "1", "99999999999999999999", ".", "0.5", "ns", "us", "µs", "ms", "s", "m", "h", "d", "x", " ",
        ];

        var env = new StarlarkEnvironment().WithStandardLibraries(predeclareModules: true);
        var parseTimeProg = env.CompileExpr("time.parse_time(s, fmt)", dynamicGlobals: ["s", "fmt"]);
        var parseDurProg = env.CompileExpr("time.parse_duration(s)", dynamicGlobals: ["s"]);

        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var layout = layouts[rng.Next(layouts.Length)];
            var off = offsets[rng.Next(offsets.Length)];
            var s = (i % 2 == 0)
                ? $"2026-{rng.Next(0, 14):D2}-{rng.Next(0, 33):D2}T{rng.Next(0, 26):D2}:{rng.Next(0, 62):D2}:{rng.Next(0, 62):D2}{off}"
                : $"2026-01-01 00:00:00 {off}";

            try
            {
                _ = parseTimeProg.EvalRaw(new Dictionary<string, object?> { ["s"] = s, ["fmt"] = layout });
            }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzTime.parse_time iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | s={EscapeSample(s)} fmt={layout}");
                if (++failures >= 10) return;
            }

            var dur = GenerateTokenSoup(rng, durTokens, maxTokens: 8);
            try
            {
                _ = parseDurProg.EvalRaw(new Dictionary<string, object?> { ["s"] = dur });
            }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzTime.parse_duration iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | dur={EscapeSample(dur)}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    private static void FuzzTextAndNumberBuiltins(TestContext ctx, Random rng, int iterations)
    {
        string[] textTokens =
        [
            "a", "É", "e\u0301", "\u0308", "😀", "\uD800", "\uDC00", "\uD83D", " ", "\n", "\r\n", "\0", "€",
            "0", "1", "9", ".", "+", "-", "e", "E", "e9999999", "e-9999999", "123", "-0.00", "nan", "inf", ",",
        ];

        var env = new StarlarkEnvironment()
            .WithStdx(StdxModules.Text | StdxModules.Number)
            .WithMaxAllocBytes(32_768)
            .WithNumberLimits(maxDecimals: 20, maxDigits: 128);

        var stripProg = env.CompileExpr("stdx.strip_accents(s)", dynamicGlobals: ["s"]);
        var wrapProg = env.CompileExpr("stdx.wrap_chars(s, w)", dynamicGlobals: ["s", "w"]);
        var tryIntProg = env.CompileExpr("stdx.try_int(s)", dynamicGlobals: ["s"]);
        var tryFloatProg = env.CompileExpr("stdx.try_float(s)", dynamicGlobals: ["s"]);
        var tryDecProg = env.CompileExpr("stdx.try_decimal(s)", dynamicGlobals: ["s"]);
        var fmtNumProg = env.CompileExpr("stdx.format_number(s, 2)", dynamicGlobals: ["s"]);
        var decAddProg = env.CompileExpr("stdx.dec_add(s, '1')", dynamicGlobals: ["s"]);

        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var s = GenerateTokenSoup(rng, textTokens, maxTokens: 16);
            var args = new Dictionary<string, object?> { ["s"] = s };

            try { _ = stripProg.EvalRaw(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzText.strip_accents iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message}");
                if (++failures >= 10) return;
            }

            try { _ = wrapProg.EvalRaw(new Dictionary<string, object?> { ["s"] = s, ["w"] = rng.Next(-2, 12) }); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzText.wrap_chars iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message}");
                if (++failures >= 10) return;
            }

            try { _ = tryIntProg.EvalRaw(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzNumber.try_int iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message}");
                if (++failures >= 10) return;
            }

            try { _ = tryFloatProg.EvalRaw(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzNumber.try_float iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message}");
                if (++failures >= 10) return;
            }

            try { _ = tryDecProg.EvalRaw(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzNumber.try_decimal iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | s={EscapeSample(s)}");
                if (++failures >= 10) return;
            }

            try { _ = fmtNumProg.EvalRaw(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzNumber.format_number iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | s={EscapeSample(s)}");
                if (++failures >= 10) return;
            }

            try { _ = decAddProg.EvalRaw(args); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzNumber.dec_add iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | s={EscapeSample(s)}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    private static void FuzzStringFormatting(TestContext ctx, Random rng, int iterations)
    {
        string[] pctTokens =
        [
            "%", "%%", "%s", "%r", "%d", "%i", "%o", "%x", "%X", "%e", "%E", "%f", "%F", "%g", "%G", "%c",
            "%(a)s", "%(a)", "%()", "%(", "%10s", "%-10d", "%05.2f", "%999999999999s", "%.99999999f", "%*d", "abc",
        ];
        string[] fmtTokens =
        [
            "{", "}", "{{", "}}", "{0}", "{1}", "{-1}", "{4294967296}", "{999999999999999999999}",
            "{a}", "{a.b}", "{a[0]}", "{!s}", "{!r}", "{!z}", "{:d}", "{:}", "{{{0}}}", "text",
        ];

        var env = new StarlarkEnvironment().WithMaxAllocBytes(32_768);
        var pctProg = env.CompileExpr("s % x", dynamicGlobals: ["s", "x"]);
        var fmtProg = env.CompileExpr("s.format(1, 'hi', a = 2)", dynamicGlobals: ["s"]);

        object?[] sampleArgs = [1, -42, 3.5, "hi", true, null, new object[] { 1, 2 }, new Dictionary<string, object?> { ["a"] = 7 }];

        var failures = 0;
        for (var i = 0; i < iterations; i++)
        {
            var ps = GenerateTokenSoup(rng, pctTokens, maxTokens: 12);
            var argVal = sampleArgs[rng.Next(sampleArgs.Length)];
            try { _ = pctProg.Eval<object?>(new Dictionary<string, object?> { ["s"] = ps, ["x"] = argVal }); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzStrPct iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | s={EscapeSample(ps)}");
                if (++failures >= 10) return;
            }

            var fs = GenerateTokenSoup(rng, fmtTokens, maxTokens: 12);
            try { _ = fmtProg.Eval<object?>(new Dictionary<string, object?> { ["s"] = fs }); }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzStrFmt iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | s={EscapeSample(fs)}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    // -----------------------------------------------------------------------
    // Suite 4: Host Interop & Marshaling Edge Cases
    // -----------------------------------------------------------------------

    private enum SampleMode { None = 0, Fast = 1, Safe = 2 }

    private readonly struct HostPoint(int x, int y)
    {
        public readonly int X = x;
        public int Y { get; } = y;
        public int Manhattan() => Math.Abs(X) + Math.Abs(Y);
    }

    private class BaseHost
    {
        public virtual string VirtualProp => "base-virtual";
        public string ShadowedProp => "base-shadowed";
        public string ShadowedMethod() => "base-method";
    }

    private sealed class DerivedHost : BaseHost
    {
        public override string VirtualProp => "derived-virtual";
        public new string ShadowedProp => "derived-shadowed";
        public new string ShadowedMethod() => "derived-method";
    }

    private interface IExplicitOnly
    {
        string HiddenInterfaceProp { get; }
        int HiddenInterfaceMethod();
    }

    private sealed class TrickyReflectionHost : IExplicitOnly
    {
        public static string StaticProp => "static-val";
        public static int StaticMethod() => 99;

        public string NormalProp => "normal";
        public string this[int index] => $"idx:{index}";

        string IExplicitOnly.HiddenInterfaceProp => "explicit";
        int IExplicitOnly.HiddenInterfaceMethod() => 7;

        public T GenericEcho<T>(T value) => value;
        public int Add(int a, int b) => a + b;
        public string NullableEcho(int? n, SampleMode? mode = null) =>
            $"{(n.HasValue ? n.Value.ToString(CultureInfo.InvariantCulture) : "null")}:{(mode.HasValue ? mode.Value.ToString() : "null")}";
        public decimal ScaleDecimal(decimal amount, decimal factor) => amount * factor;
        public int SumParams(params int[] values) => values.Sum();
    }

    private sealed class ThrowingHost
    {
        public string Boom => throw new InvalidOperationException("getter boom");
        public override string ToString() => throw new InvalidOperationException("tostring boom");
    }

    private sealed class BudgetedHostProbe
    {
        [StarlarkExport]
        public string HugeString => new('x', 10_000);

        [StarlarkExport]
        public BigInteger HugeInt => BigInteger.One << 200;

        [StarlarkExport]
        public StarlarkInt HugeRawInt => StarlarkInt.Of(BigInteger.One << 200);

        [StarlarkExport]
        public IEnumerable<int> InfiniteSequence()
        {
            for (var i = 0; ; i++)
                yield return i;
        }

        [StarlarkExport]
        public object DeepNestedList()
        {
            object cur = 1;
            for (var i = 0; i < 30; i++)
                cur = new List<object> { cur };
            return cur;
        }

        [StarlarkExport]
        public int ConsumeList(List<int> items) => items.Count;

        [StarlarkExport]
        public int ConsumeObject(object? value) => value is null ? 0 : 1;

        [StarlarkExport]
        public int ConsumeDict(Dictionary<string, int> dict) => dict.Count;

        [StarlarkExport]
        public IReadOnlyDictionary<int, int> BigGenericDict() =>
            Enumerable.Range(0, 500).ToDictionary(i => i, i => i);
    }

    private sealed class RenamedExportHost
    {
        [StarlarkExport("public_alias")]
        public string InternalSecretName => "value";
    }

    private sealed class RestrictedPoco
    {
        public string Name { get; set; } = "";
        public string Secret { get; private set; } = "unchanged";
        public string this[int index]
        {
            get => index.ToString(CultureInfo.InvariantCulture);
            set { }
        }
    }

    private static void TestHostInteropAndMarshalingEdges(TestContext ctx)
    {
        // 1. Value-type (readonly struct) host object
        var structEnv = new StarlarkEnvironment().WithHostObject("pt", new HostPoint(3, -4), exportOnly: false);
        var ptRes = structEnv.Execute("rx = pt.x\nry = pt.y\nd = pt.manhattan()");
        ctx.AssertEqual(3, ptRes.Get<int>("rx"), "Value-type host field");
        ctx.AssertEqual(-4, ptRes.Get<int>("ry"), "Value-type host property");
        ctx.AssertEqual(7, ptRes.Get<int>("d"), "Value-type host method");

        // 2. Derived class with override + `new`-shadowed property and method
        try
        {
            var derivedEnv = new StarlarkEnvironment().WithHostObject("d", new DerivedHost(), exportOnly: false);
            var dRes = derivedEnv.Execute("v = d.virtual_prop\ns = d.shadowed_prop\nm = d.shadowed_method()");
            ctx.AssertEqual("derived-virtual", dRes.Get<string>("v"), "Host override property");
            ctx.AssertEqual("derived-shadowed", dRes.Get<string>("s"), "Host new-shadowed property");
            ctx.AssertEqual("derived-method", dRes.Get<string>("m"), "Host new-shadowed method");
        }
        catch (Exception ex)
        {
            ctx.Error($"Host derived/shadowed members threw {ex.GetType().Name}: {ex.Message}");
        }

        // 3. Class with indexer, explicit interface impl, static members, generic method, nullable & decimal params
        var trickyEnv = new StarlarkEnvironment().WithHostObject("h", new TrickyReflectionHost(), exportOnly: false);
        ctx.AssertEqual("normal", trickyEnv.Eval<string>("h.normal_prop"), "Host with indexer/generic/explicit-iface loads cleanly");
        ctx.AssertEqual(11, trickyEnv.Eval<int>("h.add(4, 7)"), "Host normal method alongside generic method");
        ctx.AssertEqual("null:null", trickyEnv.Eval<string>("h.nullable_echo(None)"), "Host nullable value params with None");
        ctx.AssertEqual("5:null", trickyEnv.Eval<string>("h.nullable_echo(5)"), "Host nullable int param with value");
        ctx.AssertEqual("12.50",
            trickyEnv.Eval<decimal>("h.scale_decimal(2.5, 5)").ToString("0.00", CultureInfo.InvariantCulture),
            "Host decimal parameter & return marshaling");

        // 4. ExpandoObject (IDictionary<string, object?> without non-generic IDictionary) marshals as dict, not list
        dynamic expando = new ExpandoObject();
        expando.sku = "ABC-123";
        expando.qty = 5;
        var expandoStar = StarlarkMarshal.ToStarlark((object)expando);
        ctx.AssertEqual("dict", expandoStar.TypeName, "Marshal: ExpandoObject converts to Starlark dict");

        // 5. ConvertToPoco safety: never overwrite `private set` properties, never crash on indexers
        var pocoDict = new StarlarkDict();
        pocoDict.SetKey(StarlarkString.Of("name"), StarlarkString.Of("Ada"));
        pocoDict.SetKey(StarlarkString.Of("secret"), StarlarkString.Of("pwned"));
        pocoDict.SetKey(StarlarkString.Of("item"), StarlarkString.Of("indexer-probe"));
        try
        {
            var poco = StarlarkMarshal.FromStarlark<RestrictedPoco>(pocoDict);
            ctx.AssertEqual("Ada", poco.Name, "Marshal: ConvertToPoco sets public writable property");
            ctx.AssertEqual("unchanged", poco.Secret, "Marshal: ConvertToPoco does not overwrite private-set property");
        }
        catch (Exception ex)
        {
            ctx.Error($"Marshal: ConvertToPoco with indexer/private-set threw {ex.GetType().Name}: {ex.Message}");
        }

        // 6. Host object with throwing ToString() raises StarlarkEvalException instead of leaking raw CLR exception
        var throwEnv = new StarlarkEnvironment().WithHostObject("bad", new ThrowingHost());
        AssertStarlarkError(ctx, "Host: throwing ToString() wrapped as StarlarkEvalException",
            () => throwEnv.EvalRaw("str(bad)"));

        // 7. Default exportOnly=true hides unexported members, does not leak renamed CLR names, and tightens permissive wrappers
        var aliasEnv = new StarlarkEnvironment().WithHostObject("r", new RenamedExportHost());
        ctx.AssertEqual("value", aliasEnv.Eval<string>("r.public_alias"), "Host: explicit export alias accessible by default");
        ctx.AssertTrue(!aliasEnv.Eval<bool>("hasattr(r, 'InternalSecretName')"),
            "Host: explicit StarlarkExport rename in default exportOnly mode does not leak CLR name");

        var leakyWrapper = new StarlarkHostObject(new TrickyReflectionHost(), exportOnly: false);
        var defaultEnv = new StarlarkEnvironment().WithGlobal("g", leakyWrapper);
        ctx.AssertTrue(!defaultEnv.Eval<bool>("hasattr(g, 'normal_prop')"),
            "Host: default exportOnly tightens pre-wrapped permissive StarlarkHostObject in WithGlobal");
        var defaultProg = new StarlarkEnvironment().CompileExpr("hasattr(o, 'normal_prop')", dynamicGlobals: ["o"]);
        ctx.AssertTrue(!defaultProg.Eval<bool>(new Dictionary<string, object?> { ["o"] = leakyWrapper }),
            "Host: default exportOnly tightens pre-wrapped permissive StarlarkHostObject in StarlarkProgram.Eval");

        // 8. Integer & decimal overflow boundaries in StarlarkMarshal.FromStarlark<T>
        AssertStarlarkError(ctx, "Marshal: byte overflow (256)", () => StarlarkMarshal.FromStarlark<byte>(StarlarkInt.Of(256)));
        AssertStarlarkError(ctx, "Marshal: byte underflow (-1)", () => StarlarkMarshal.FromStarlark<byte>(StarlarkInt.Of(-1)));
        AssertStarlarkError(ctx, "Marshal: sbyte overflow (128)", () => StarlarkMarshal.FromStarlark<sbyte>(StarlarkInt.Of(128)));
        AssertStarlarkError(ctx, "Marshal: sbyte underflow (-129)", () => StarlarkMarshal.FromStarlark<sbyte>(StarlarkInt.Of(-129)));
        AssertStarlarkError(ctx, "Marshal: short overflow (32768)", () => StarlarkMarshal.FromStarlark<short>(StarlarkInt.Of(32768)));
        AssertStarlarkError(ctx, "Marshal: ushort underflow (-1)", () => StarlarkMarshal.FromStarlark<ushort>(StarlarkInt.Of(-1)));
        AssertStarlarkError(ctx, "Marshal: int overflow (long.MaxValue)", () => StarlarkMarshal.FromStarlark<int>(StarlarkInt.Of(long.MaxValue)));
        AssertStarlarkError(ctx, "Marshal: uint underflow (-1)", () => StarlarkMarshal.FromStarlark<uint>(StarlarkInt.Of(-1)));
        AssertStarlarkError(ctx, "Marshal: ulong underflow (-1)", () => StarlarkMarshal.FromStarlark<ulong>(StarlarkInt.Of(-1)));
        AssertStarlarkError(ctx, "Marshal: decimal overflow from BigInteger",
            () => StarlarkMarshal.FromStarlark<decimal>(StarlarkInt.Of(BigInteger.Pow(10, 40))));
        AssertStarlarkError(ctx, "Marshal: decimal from NaN",
            () => StarlarkMarshal.FromStarlark<decimal>(new StarlarkFloat(double.NaN)));
        AssertStarlarkError(ctx, "Marshal: decimal from +Inf",
            () => StarlarkMarshal.FromStarlark<decimal>(new StarlarkFloat(double.PositiveInfinity)));

        // 9. Deeply nested non-cyclic marshaling (depth 100) succeeds cleanly
        object? deepClr = 42;
        for (var i = 0; i < 100; i++)
            deepClr = new List<object?> { deepClr };
        var deepStar = StarlarkMarshal.ToStarlark(deepClr);
        var roundTrip = StarlarkMarshal.FromStarlark(deepStar);
        ctx.AssertTrue(roundTrip is List<object?>, "Deep non-cyclic CLR <-> Starlark round-trip");
    }

    // -----------------------------------------------------------------------
    // Suite 5: Custom VDP Built-ins Edge & Boundary Cases
    // -----------------------------------------------------------------------

    private static void TestCustomVdpBuiltinsBoundaries(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithStdx(StdxModules.Text | StdxModules.Number | StdxModules.Date)
            .WithVarLabel()
            .WithClock(() => new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero));

        // --- DateBuiltins boundaries ---
        AssertStarlarkError(ctx, "Date: 0001-01-01 minus 1 day", () => env.EvalRaw("stdx.date_add('0001-01-01', days = -1)"));
        AssertStarlarkError(ctx, "Date: 9999-12-31 plus 1 day", () => env.EvalRaw("stdx.date_add('9999-12-31', days = 1)"));
        AssertStarlarkError(ctx, "Date: huge years offset", () => env.EvalRaw("stdx.date_add('2026-01-01', years = 999999999)"));
        AssertStarlarkError(ctx, "Date: huge seconds offset", () => env.EvalRaw("stdx.date_add('2026-01-01', seconds = 1000000000000000000)"));
        AssertStarlarkError(ctx, "Date: non-leap century 1900-02-29", () => env.EvalRaw("stdx.date_parse('1900-02-29', 'YYYY-MM-DD')"));
        AssertStarlarkError(ctx, "Date: non-leap century 2100-02-29", () => env.EvalRaw("stdx.date_parse('2100-02-29', 'YYYY-MM-DD')"));
        ctx.AssertEqual("2000-02-29", env.Eval<string>("stdx.date_parse('2000-02-29', 'YYYY-MM-DD')"), "Date: leap century 2000-02-29");
        ctx.AssertEqual("2400-02-29", env.Eval<string>("stdx.date_parse('2400-02-29', 'YYYY-MM-DD')"), "Date: leap century 2400-02-29");
        AssertStarlarkError(ctx, "Date: unclosed literal quote in format", () => env.EvalRaw("stdx.date_format('2026-11-25', \"'EXP\")"));
        AssertStarlarkError(ctx, "Date: unclosed literal quote in parse", () => env.EvalRaw("stdx.date_parse('EXP', \"'EXP\")"));
        AssertStarlarkError(ctx, "Date: empty ISO input", () => env.EvalRaw("stdx.date_format('', 'YYYY')"));
        ctx.AssertEqual(3652058, env.Eval<int>("stdx.date_diff('9999-12-31', '0001-01-01', 'days')"), "Date: max calendar span diff");

        // DateFormat byte-budget consistency (10 * "YYYY" = 40 UTF-16 chars = 80 bytes > 64 bytes)
        var tightDateEnv = new StarlarkEnvironment().WithStdx(StdxModules.Date).WithMaxAllocBytes(64);
        AssertStarlarkError(ctx, "Date: stdx.date_format output respects MaxAllocBytes in bytes",
            () => tightDateEnv.EvalRaw("stdx.date_format('2026-11-25', 'YYYY-' * 10)"));

        // --- NumberBuiltins boundaries ---
        ctx.AssertEqual("-9223372036854775808", env.Eval<string>("stdx.format_int(-9223372036854775808)"), "Number: format_int long.MinValue");
        ctx.AssertEqual("-8000000000000000", env.Eval<string>("stdx.format_int(-9223372036854775808, base = 16)"), "Number: format_int long.MinValue hex");
        ctx.AssertEqual("1Z", env.Eval<string>("stdx.format_int(71, base = 36)"), "Number: format_int base 36");
        ctx.AssertEqual("😀😀42", env.Eval<string>("stdx.format_int(42, width = 4, fill = '😀')"), "Number: format_int non-BMP fill");
        ctx.AssertEqual("1000000000000000000000000000000.00",
            env.Eval<string>("stdx.format_number(1000000000000000000000000000000, 2)"),
            "Number: format_number 10^30 BigInteger");
        ctx.AssertEqual("0.00", env.Eval<string>("stdx.format_number(1e-300, 2)"), "Number: format_number subnormal/tiny float");

        try
        {
            var hugeFmt = env.Eval<string>("stdx.format_number(1e100, 2)");
            ctx.AssertTrue(hugeFmt.EndsWith(".00", StringComparison.Ordinal), "Number: format_number(1e100) formats cleanly");
        }
        catch (StarlarkEvalException)
        {
            ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"Number: format_number(1e100) threw unhandled {ex.GetType().Name}: {ex.Message}");
        }

        // Huge exponent under tight MaxAllocBytes must fail cleanly as StarlarkEvalException
        var tightNumEnv = new StarlarkEnvironment().WithStdx(StdxModules.Number).WithMaxAllocBytes(128);
        AssertStarlarkError(ctx, "Number: stdx.format_number(1e300, 100) respects MaxAllocBytes",
            () => tightNumEnv.EvalRaw("stdx.format_number(1e300, 100)"));

        // Exact decimal string exponent-bomb DoS guards & O(1) tiny-exponent rounding
        AssertStarlarkError(ctx, "Decimal: stdx.format_number('1e9999999', 2) rejected by MaxDigits",
            () => env.EvalRaw("stdx.format_number('1e9999999', 2)"));
        AssertStarlarkError(ctx, "Decimal: stdx.try_decimal('1e9999999') rejected by MaxDigits",
            () => env.EvalRaw("stdx.try_decimal('1e9999999')"));
        AssertStarlarkError(ctx, "Decimal: stdx.dec_add('1e9999999', '1') rejected by MaxDigits",
            () => env.EvalRaw("stdx.dec_add('1e9999999', '1')"));
        AssertStarlarkError(ctx, "Decimal: stdx.dec_mul('1e600', '1e600') rejected by MaxDigits",
            () => env.EvalRaw("stdx.dec_mul('1e600', '1e600')"));
        AssertStarlarkError(ctx, "Decimal: stdx.dec_div('1e600', '1e-600', 2) rejected by MaxDigits",
            () => env.EvalRaw("stdx.dec_div('1e600', '1e-600', 2)"));

        ctx.AssertEqual("0.00", env.Eval<string>("stdx.format_number('1e-99999999999999999999', 2)"),
            "Decimal: format_number short-circuits huge negative exponent (half_up)");
        ctx.AssertEqual("0.01", env.Eval<string>("stdx.format_number('1e-99999999999999999999', 2, rounding = 'ceil')"),
            "Decimal: format_number short-circuits huge negative exponent (ceil)");
        ctx.AssertEqual("0", env.Eval<string>("stdx.dec_div('1', '1e500', 2, 'floor')"),
            "Decimal: dec_div short-circuits huge negative shift (positive floor)");
        ctx.AssertEqual("-0.01", env.Eval<string>("stdx.dec_div('-1', '1e500', 2, 'floor')"),
            "Decimal: dec_div short-circuits huge negative shift (negative floor)");
        ctx.AssertEqual("0", env.Eval<string>("stdx.try_decimal('0e99999999999999999999')"),
            "Decimal: zero with huge exponent normalizes to 0");

        // Non-ASCII digits rejected across try_int, try_float, try_decimal, and format_number
        ctx.AssertEqual(-1, env.Eval<int>("stdx.try_int('١٢٣', -1)"), "Number: try_int rejects Arabic-Indic digits");
        ctx.AssertEqual(-1, env.Eval<int>("stdx.try_int('１２３', -1)"), "Number: try_int rejects fullwidth digits");
        ctx.AssertEqual(-1, env.Eval<int>("stdx.try_int('1_000', -1)"), "Number: try_int rejects underscores");
        ctx.AssertEqual(-1.0, env.Eval<double>("stdx.try_float('1_000.5', -1.0)"), "Number: try_float rejects underscores");
        ctx.AssertEqual(-1.0, env.Eval<double>("stdx.try_float('١٢.٣', -1.0)"), "Number: try_float rejects Arabic-Indic float");
        ctx.AssertEqual("bad", env.Eval<string>("stdx.try_decimal('١٢.٣', 'bad')"), "Decimal: try_decimal rejects Arabic-Indic digits");
        ctx.AssertEqual("bad", env.Eval<string>("stdx.try_decimal('１２.３', 'bad')"), "Decimal: try_decimal rejects fullwidth digits");
        AssertStarlarkError(ctx, "Decimal: stdx.format_number rejects Arabic-Indic string",
            () => env.EvalRaw("stdx.format_number('١٢.٣', 2)"));

        // --- TextBuiltins boundaries ---
        ctx.AssertEqual("😀😀", env.Eval<string>("stdx.truncate('abcdef', 2, '😀😀😀')"), "Text: truncate non-BMP suffix longer than max_chars");
        ctx.AssertEqual("😀a", env.Eval<string>("stdx.slice_chars('😀a€', -999999, 2)"), "Text: slice_chars huge negative start");
        ctx.AssertEqual("€", env.Eval<string>("stdx.slice_chars('😀a€', 2, 999999)"), "Text: slice_chars huge positive end");
        ctx.AssertEqual("", env.Eval<string>("stdx.slice_chars('', 0, 5)"), "Text: slice_chars empty string");
        ctx.AssertEqual("I", env.Eval<string>("stdx.strip_accents('İ')"), "Text: strip_accents Turkish dotted I");
        ctx.AssertEqual("ßøł", env.Eval<string>("stdx.strip_accents('ßøł')"), "Text: strip_accents preserves non-decomposable letters");
        ctx.AssertEqual("", env.Eval<string>("stdx.strip_accents('\\u0301\\u0308')"), "Text: strip_accents lone combining marks");

        // Unpaired UTF-16 surrogates from C# host strings must not throw raw CLR ArgumentException in strip_accents
        var stripProg = env.CompileExpr("stdx.strip_accents(s)", dynamicGlobals: ["s"]);
        AssertNoClrCrash(ctx, "Text: stdx.strip_accents handles unpaired high surrogate from CLR host string",
            () => stripProg.EvalRaw(new Dictionary<string, object?> { ["s"] = "a\uD800b" }));
        AssertNoClrCrash(ctx, "Text: stdx.strip_accents handles unpaired low surrogate from CLR host string",
            () => stripProg.EvalRaw(new Dictionary<string, object?> { ["s"] = "é\uDC00" }));

        // --- VarLabel (.star & managed C#) Barcode boundaries & differential parity ---
        var managedBarcodeEnv = new StarlarkEnvironment().WithVarLabelManaged();
        (string Impl, StarlarkEnvironment BarcodeEnv)[] barcodeModes =
        [
            ("star", env),
            ("managed", managedBarcodeEnv),
        ];

        foreach (var (impl, bEnv) in barcodeModes)
        {
            AssertStarlarkError(ctx, $"Barcode [{impl}]: GS1 rejects Arabic-Indic digits", () => bEnv.EvalRaw("varlabel.check_digit_gs1('١٢٣٤٥٦٧')"));
            AssertStarlarkError(ctx, $"Barcode [{impl}]: Luhn rejects Arabic-Indic digits", () => bEnv.EvalRaw("varlabel.check_digit_luhn('١٢٣٤٥٦٧')"));
            AssertStarlarkError(ctx, $"Barcode [{impl}]: GS1 rejects whitespace", () => bEnv.EvalRaw("varlabel.check_digit_gs1(' 1234567 ')"));
            AssertStarlarkError(ctx, $"Barcode [{impl}]: Luhn rejects whitespace", () => bEnv.EvalRaw("varlabel.check_digit_luhn(' 7992739871 ')"));
            AssertStarlarkError(ctx, $"Barcode [{impl}]: GS1 rejects supplementary emoji", () => bEnv.EvalRaw("varlabel.check_digit_gs1('123😀456')"));
            AssertStarlarkError(ctx, $"Barcode [{impl}]: Luhn rejects supplementary emoji", () => bEnv.EvalRaw("varlabel.check_digit_luhn('123😀456')"));
            AssertStarlarkError(ctx, $"Barcode [{impl}]: Mod43 rejects supplementary emoji", () => bEnv.EvalRaw("varlabel.check_digit_mod43('ABC😀DEF')"));

            var gs1Prog = bEnv.CompileExpr("varlabel.check_digit_gs1(s)", dynamicGlobals: ["s"]);
            AssertStarlarkError(ctx, $"Barcode [{impl}]: GS1 rejects unpaired surrogate host string cleanly",
                () => gs1Prog.EvalRaw(new Dictionary<string, object?> { ["s"] = "123\uD800456" }));

            ctx.AssertEqual("0", bEnv.Eval<string>("varlabel.check_digit_gs1('" + new string('0', 100) + "')"), $"Barcode [{impl}]: GS1 100 zeros");
            ctx.AssertEqual("0", bEnv.Eval<string>("varlabel.check_digit_luhn('" + new string('0', 100) + "')"), $"Barcode [{impl}]: Luhn 100 zeros");
            ctx.AssertEqual("0", bEnv.Eval<string>("varlabel.check_digit_mod43('0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-. $/+%')"), $"Barcode [{impl}]: Mod43 full alphabet check");
        }

        // Deterministic 300-case differential parity check (.star vs managed C#) across GS1, Luhn, and Mod43
        {
            const string mod43Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-. $/+%";
            var rng = new Random(0x3A8C_0DE1);

            var starGs1 = env.CompileExpr("varlabel.check_digit_gs1(s)", dynamicGlobals: ["s"]);
            var starLuhn = env.CompileExpr("varlabel.check_digit_luhn(s)", dynamicGlobals: ["s"]);
            var starMod43 = env.CompileExpr("varlabel.check_digit_mod43(s)", dynamicGlobals: ["s"]);

            var mgdGs1 = managedBarcodeEnv.CompileExpr("varlabel.check_digit_gs1(s)", dynamicGlobals: ["s"]);
            var mgdLuhn = managedBarcodeEnv.CompileExpr("varlabel.check_digit_luhn(s)", dynamicGlobals: ["s"]);
            var mgdMod43 = managedBarcodeEnv.CompileExpr("varlabel.check_digit_mod43(s)", dynamicGlobals: ["s"]);

            var mismatches = 0;
            for (var i = 0; i < 300 && mismatches == 0; i++)
            {
                var digitLen = rng.Next(1, 32);
                var digitChars = new char[digitLen];
                for (var k = 0; k < digitLen; k++)
                    digitChars[k] = (char)('0' + rng.Next(10));
                if (i % 10 == 0)
                    digitChars[rng.Next(digitLen)] = '-'; // inject invalid char every 10th sample

                var digitArg = new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(new string(digitChars)) };
                if (!CompareBarcodeOutcome(starGs1, mgdGs1, digitArg) ||
                    !CompareBarcodeOutcome(starLuhn, mgdLuhn, digitArg))
                {
                    mismatches++;
                    break;
                }

                var m43Len = rng.Next(1, 32);
                var m43Chars = new char[m43Len];
                for (var k = 0; k < m43Len; k++)
                    m43Chars[k] = mod43Alphabet[rng.Next(mod43Alphabet.Length)];
                if (i % 10 == 0)
                    m43Chars[rng.Next(m43Len)] = 'a'; // lowercase invalid in Code 39

                var m43Arg = new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(new string(m43Chars)) };
                if (!CompareBarcodeOutcome(starMod43, mgdMod43, m43Arg))
                {
                    mismatches++;
                    break;
                }
            }

            ctx.AssertEqual(0, mismatches, "Barcode: 300-case differential parity (.star vs managed C#)");
        }

        static bool CompareBarcodeOutcome(
            StarlarkProgram starProg,
            StarlarkProgram mgdProg,
            IReadOnlyDictionary<string, IStarlarkValue> arg)
        {
            string? starVal = null;
            var starOk = false;
            try { starVal = starProg.EvalRaw(arg).AsString(); starOk = true; }
            catch (StarlarkEvalException) { }

            string? mgdVal = null;
            var mgdOk = false;
            try { mgdVal = mgdProg.EvalRaw(arg).AsString(); mgdOk = true; }
            catch (StarlarkEvalException) { }

            return starOk == mgdOk && (!starOk || string.Equals(starVal, mgdVal, StringComparison.Ordinal));
        }
    }

    // -----------------------------------------------------------------------
    // Suite 6: Boundary Hardening (Output Marshaling, Compilation
    //          Budgets, Bounded load(), Cancellation/Timeouts, Presets)
    // -----------------------------------------------------------------------

    private sealed class Phase1IgnoredPoco
    {
        public string Visible { get; set; } = "";

        [StarlarkIgnore]
        public string Ignored { get; set; } = "untouched";
    }

    private static void TestPhase1BoundaryHardening(TestContext ctx)
    {
        // 1. Output marshaling budgets (compact DAGs stay below traversal depth & exec budget,
        //    but expand beyond MaxAllocBytes / MaxSteps during CLR conversion).
        {
            var dagEnv = new StarlarkEnvironment()
                .WithMaxAllocBytes(8_192)
                .WithMaxSteps(200_000)
                .WithMaxTraversalDepth(64)
                .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

            const string dagScript = """
                x = ["a" * 16]
                for _ in range(10):
                    x = [x, x]
                """;

            // Execution itself succeeds (only ~11 list allocations); output conversion must trip MaxAllocBytes.
            var resGet = dagEnv.Execute(dagScript);
            ctx.AssertTrue(resGet.GetRaw("x") is StarlarkList, "Phase1: compact DAG executes within budget");

            var exGet = ctx.AssertThrows<StarlarkEvalException>(
                () => resGet.Get("x"),
                "Phase1: StarlarkExecutionResult.Get enforces MaxAllocBytes on DAG");
            if (exGet is not null)
                ctx.AssertTrue(exGet.Message.Contains("excessive allocation", StringComparison.Ordinal),
                    $"Phase1: Get DAG error is allocation budget (got '{exGet.Message}')");

            var resTyped = dagEnv.Execute(dagScript);
            AssertStarlarkError(ctx, "Phase1: StarlarkExecutionResult.Get<object?> enforces MaxAllocBytes on DAG",
                () => resTyped.Get<object?>("x"));

            var resTryGet = dagEnv.Execute(dagScript);
            AssertStarlarkError(ctx, "Phase1: StarlarkExecutionResult.TryGet<object?> enforces MaxAllocBytes on DAG",
                () => resTryGet.TryGet<object?>("x", out _));

            // StarlarkExecutionResult.Call<T> enforces output marshaling budget
            var callScript = """
                def make_dag():
                    x = ["a" * 16]
                    for _ in range(10):
                        x = [x, x]
                    return x
                """;
            var resCallRaw = dagEnv.Execute(callScript);
            ctx.AssertTrue(resCallRaw.CallRaw("make_dag", StarlarkTuple.Empty) is StarlarkList,
                "Phase1: CallRaw returns compact DAG within budget");

            var resCallTyped = dagEnv.Execute(callScript);
            AssertStarlarkError(ctx, "Phase1: StarlarkExecutionResult.Call<object?> enforces MaxAllocBytes on DAG",
                () => resCallTyped.Call<object?>("make_dag"));

            // StarlarkProgram.Eval / Eval<T> / EvalWithRaw<T> enforce output marshaling budget
            const string dagExpr = "(lambda f: f(f(f(f(f(f(f(f(f(f(['a'])))))))))))(lambda x: [x, x])";
            var dagProg = dagEnv.CompileExpr(dagExpr);
            ctx.AssertTrue(dagProg.EvalRaw() is StarlarkList, "Phase1: EvalRaw returns compact DAG within budget");

            AssertStarlarkError(ctx, "Phase1: StarlarkProgram.Eval enforces MaxAllocBytes on DAG",
                () => dagProg.Eval());
            AssertStarlarkError(ctx, "Phase1: StarlarkProgram.Eval<object?> enforces MaxAllocBytes on DAG",
                () => dagProg.Eval<object?>());

            var dagParamProg = dagEnv.CompileExpr("v", dynamicGlobals: ["v"]);
            var rawDag = dagProg.EvalRaw();
            AssertStarlarkError(ctx, "Phase1: StarlarkProgram.EvalWithRaw<object?> enforces MaxAllocBytes on DAG",
                () => dagParamProg.EvalWithRaw<object?>(new Dictionary<string, IStarlarkValue> { ["v"] = rawDag }));

            // Output conversion advances Thread.Steps and Thread.AllocatedBytes on small results
            var smallRes = dagEnv.Execute("d = {'a': [1, 2, 3], 'b': [4, 5, 6]}");
            var stepsBefore = smallRes.Thread.Steps;
            var allocBefore = smallRes.Thread.AllocatedBytes;
            var materialized = smallRes.Get("d");
            ctx.AssertTrue(materialized is Dictionary<string, object?>, "Phase1: small dict materializes cleanly");
            ctx.AssertTrue(smallRes.Thread.Steps > stepsBefore && smallRes.Thread.AllocatedBytes > allocBefore,
                "Phase1: StarlarkExecutionResult.Get accounts steps and allocations on Thread");

            // ConvertToPoco honors [StarlarkIgnore] and cached setters work across repeated calls
            var pocoEnv = new StarlarkEnvironment();
            var pocoProg = pocoEnv.CompileExpr("{'visible': val, 'ignored': 'pwned'}", dynamicGlobals: ["val"]);
            var p1 = pocoProg.Eval<Phase1IgnoredPoco>(new Dictionary<string, object?> { ["val"] = "first" });
            var p2 = pocoProg.Eval<Phase1IgnoredPoco>(new Dictionary<string, object?> { ["val"] = "second" });
            ctx.AssertEqual("first", p1.Visible, "Phase1: cached POCO setter populates writable property (1)");
            ctx.AssertEqual("second", p2.Visible, "Phase1: cached POCO setter populates writable property (2)");
            ctx.AssertEqual("untouched", p1.Ignored, "Phase1: ConvertToPoco respects [StarlarkIgnore]");
        }

        // 2. Compilation limits (MaxSourceBytes, MaxTokens, MaxAstNodes, MaxBindings, MaxLiteralBytes,
        //    MaxIntLiteralDigits, Stream/File bounds, and cooperative compilation cancellation).
        {
            // MaxSourceBytes across Compile, CompileExpr, Parse, ParseExpr, Stream, and CompileFile
            var srcLimEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxSourceBytes = 64 });

            ctx.AssertThrows<SyntaxException>(
                () => srcLimEnv.Compile("x = '" + new string('a', 100) + "'"),
                "Phase1: Compile enforces MaxSourceBytes");
            ctx.AssertThrows<SyntaxException>(
                () => srcLimEnv.CompileExpr("'" + new string('a', 100) + "'"),
                "Phase1: CompileExpr enforces MaxSourceBytes");
            ctx.AssertThrows<SyntaxException>(
                () => srcLimEnv.Parse("x = '" + new string('a', 100) + "'"),
                "Phase1: Parse enforces MaxSourceBytes");
            ctx.AssertThrows<SyntaxException>(
                () => srcLimEnv.ParseExpr("'" + new string('a', 100) + "'"),
                "Phase1: ParseExpr enforces MaxSourceBytes");

            using (var bigStream = new System.IO.MemoryStream(Encoding.UTF8.GetBytes("x = '" + new string('a', 200) + "'")))
            {
                ctx.AssertThrows<SyntaxException>(
                    () => _ = new Scanner("stream.star", bigStream, keepComments: false, maxSourceBytes: 64),
                    "Phase1: Scanner enforces MaxSourceBytes on Stream");
            }

            var tmpFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sharpstarlark_p1_" + Guid.NewGuid().ToString("N") + ".star");
            try
            {
                System.IO.File.WriteAllText(tmpFile, "x = '" + new string('a', 100) + "'");
                ctx.AssertThrows<SyntaxException>(
                    () => srcLimEnv.CompileFile(tmpFile),
                    "Phase1: CompileFile enforces MaxSourceBytes before reading unbounded file");
            }
            finally
            {
                if (System.IO.File.Exists(tmpFile))
                    System.IO.File.Delete(tmpFile);
            }

            // MaxTokens
            var tokLimEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxTokens = 20 });
            var tokEx = ctx.AssertThrows<SyntaxException>(
                () => tokLimEnv.CompileExpr(string.Join(" + ", Enumerable.Repeat("1", 30))),
                "Phase1: CompileExpr enforces MaxTokens");
            if (tokEx is not null)
                ctx.AssertTrue(tokEx.Msg.Contains("token count", StringComparison.Ordinal),
                    $"Phase1: MaxTokens message (got '{tokEx.Msg}')");

            // MaxAstNodes
            var astLimEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxAstNodes = 25 });
            var astEx = ctx.AssertThrows<SyntaxException>(
                () => astLimEnv.CompileExpr(string.Join(" + ", Enumerable.Repeat("1", 30))),
                "Phase1: CompileExpr enforces MaxAstNodes");
            if (astEx is not null)
                ctx.AssertTrue(astEx.Msg.Contains("node count", StringComparison.Ordinal),
                    $"Phase1: MaxAstNodes message (got '{astEx.Msg}')");

            // MaxBindings
            var bindLimEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxBindings = 10 });
            var manyVars = string.Join('\n', Enumerable.Range(0, 20).Select(i => $"v{i} = {i}"));
            var bindEx = ctx.AssertThrows<ResolveException>(
                () => bindLimEnv.Compile(manyVars),
                "Phase1: Compile enforces MaxBindings");
            if (bindEx is not null)
                ctx.AssertTrue(bindEx.Message.Contains("binding count", StringComparison.Ordinal),
                    $"Phase1: MaxBindings message (got '{bindEx.Message}')");

            // MaxLiteralBytes (string, triple-quoted string, bytes literal, and multi-byte UTF-8)
            var litLimEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxLiteralBytes = 16 });
            ctx.AssertEqual("1234567890123456", litLimEnv.Eval<string>("'1234567890123456'"),
                "Phase1: MaxLiteralBytes allows exact 16-byte string");
            ctx.AssertThrows<SyntaxException>(
                () => litLimEnv.CompileExpr("'12345678901234567'"),
                "Phase1: MaxLiteralBytes rejects 17-byte string");
            ctx.AssertThrows<SyntaxException>(
                () => litLimEnv.CompileExpr("'''12345678901234567'''"),
                "Phase1: MaxLiteralBytes rejects oversized triple-quoted string");
            ctx.AssertThrows<SyntaxException>(
                () => litLimEnv.CompileExpr("b'12345678901234567'"),
                "Phase1: MaxLiteralBytes rejects oversized bytes literal");
            ctx.AssertThrows<SyntaxException>(
                () => litLimEnv.CompileExpr("'€€€€€€'"), // 6 * 3 = 18 UTF-8 bytes > 16
                "Phase1: MaxLiteralBytes checks UTF-8 byte length for multi-byte strings");

            // MaxIntLiteralDigits via StarlarkCompilationLimits tightens FileOptions
            var intLitEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxIntLiteralDigits = 10 });
            ctx.AssertThrows<SyntaxException>(
                () => intLitEnv.CompileExpr("12345678901"),
                "Phase1: StarlarkCompilationLimits.MaxIntLiteralDigits rejects oversized int literal");

            // Cooperative cancellation during Parse & Compile
            using var preCancelled = new CancellationTokenSource();
            preCancelled.Cancel();
            ctx.AssertThrows<OperationCanceledException>(
                () => new StarlarkEnvironment().Parse("x = 1", cancellationToken: preCancelled.Token),
                "Phase1: Parse honors pre-cancelled CancellationToken");
            ctx.AssertThrows<OperationCanceledException>(
                () => new StarlarkEnvironment().Compile("x = 1", cancellationToken: preCancelled.Token),
                "Phase1: Compile honors pre-cancelled CancellationToken");
            ctx.AssertThrows<OperationCanceledException>(
                () => new StarlarkEnvironment().CompileExpr("1 + 2", cancellationToken: preCancelled.Token),
                "Phase1: CompileExpr honors pre-cancelled CancellationToken");
        }

        // 3. Dynamic load() budgets & canonical module identity
        {
            // MaxLoadedModules
            var modCountEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxLoadedModules = 2 })
                .WithSourceLoader(name => name is "m1.star" or "m2.star" or "m3.star" ? "V = 1" : null);

            ctx.AssertEqual(2,
                modCountEnv.Execute("load('m1.star', a='V')\nload('m2.star', b='V')\nout = a + b").Get<int>("out"),
                "Phase1: load() within MaxLoadedModules succeeds");
            AssertStarlarkError(ctx, "Phase1: load() enforces MaxLoadedModules",
                () => modCountEnv.Execute("load('m1.star', a='V')\nload('m2.star', b='V')\nload('m3.star', c='V')"));

            // MaxLoadDepth
            var depthLoadEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxLoadDepth = 2 })
                .WithSourceLoader(name => name switch
                {
                    "a.star" => "load('b.star', 'V')\nA = V",
                    "b.star" => "load('c.star', 'V')\nV = V",
                    "c.star" => "V = 1",
                    _ => null,
                });
            AssertStarlarkError(ctx, "Phase1: load() enforces MaxLoadDepth",
                () => depthLoadEnv.Execute("load('a.star', 'A')"));

            // MaxAggregateModuleSourceBytes (each module fits MaxSourceBytes, aggregate exceeds cap)
            var aggEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits
                {
                    MaxSourceBytes = 100,
                    MaxAggregateModuleSourceBytes = 120,
                })
                .WithSourceLoader(name => name is "a.star" or "b.star"
                    ? "V = '" + new string('x', 70) + "'"
                    : null);
            AssertStarlarkError(ctx, "Phase1: load() enforces MaxAggregateModuleSourceBytes",
                () => aggEnv.Execute("load('a.star', a='V')\nload('b.star', b='V')"));

            // WithDirectoryLoader: canonical path deduplication, alias cycle detection, and MaxSourceBytes
            var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sharpstarlark_p1_dir_" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempDir);
            try
            {
                var sideEffectCount = 0;
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "shared.star"), "X = tick()");
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "cyc_a.star"), "load('./cyc_b.star', 'B')\nA = B");
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "cyc_b.star"), "load('cyc_a.star', 'A')\nB = A");
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "big.star"), "S = '" + new string('z', 200) + "'");

                var dirEnv = new StarlarkEnvironment()
                    .WithCompilationLimits(new StarlarkCompilationLimits { MaxSourceBytes = 100 })
                    .WithBuiltin("tick", (_, _, _, _) => StarlarkInt.Of(++sideEffectCount))
                    .WithDirectoryLoader(tempDir);

                var dedupRes = dirEnv.Execute("load('shared.star', a='X')\nload('./shared.star', b='X')\nout = a + b");
                ctx.AssertEqual(2, dedupRes.Get<int>("out"), "Phase1: canonical path load returns cached symbol");
                ctx.AssertEqual(1, sideEffectCount, "Phase1: canonical path aliases ('shared.star' vs './shared.star') execute once");

                AssertStarlarkError(ctx, "Phase1: canonical path detects alias load cycle",
                    () => dirEnv.Execute("load('cyc_a.star', 'A')"));

                AssertStarlarkError(ctx, "Phase1: WithDirectoryLoader enforces MaxSourceBytes",
                    () => dirEnv.Execute("load('big.star', 'S')"));
            }
            finally
            {
                if (System.IO.Directory.Exists(tempDir))
                    System.IO.Directory.Delete(tempDir, recursive: true);
            }
        }

        // 4. High-level cancellation, cooperative timeout, and tightening-only execution overrides
        {
            var loopProg = new StarlarkEnvironment()
                .WithFileOptions(new FileOptions { While = true, TopLevelControl = true, GlobalReassign = true })
                .Compile("i = 0\nwhile True:\n    i += 1");

            // Pre-cancelled token
            using (var preCts = new CancellationTokenSource())
            {
                preCts.Cancel();
                var ex = ctx.AssertThrows<StarlarkEvalException>(
                    () => loopProg.Execute(new StarlarkExecutionOptions { CancellationToken = preCts.Token }),
                    "Phase1: pre-cancelled CancellationToken aborts Execute immediately");
                if (ex is not null)
                    ctx.AssertTrue(ex.Message.Contains("cancelled", StringComparison.Ordinal),
                        $"Phase1: pre-cancelled message (got '{ex.Message}')");
            }

            // Live background cancellation
            using (var liveCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40)))
            {
                var ex = ctx.AssertThrows<StarlarkEvalException>(
                    () => loopProg.Execute(new StarlarkExecutionOptions { CancellationToken = liveCts.Token }),
                    "Phase1: live CancellationToken interrupts running script");
                if (ex is not null)
                    ctx.AssertTrue(ex.Message.Contains("cancelled", StringComparison.Ordinal),
                        $"Phase1: live cancel message (got '{ex.Message}')");
            }

            // Cooperative Timeout
            {
                var ex = ctx.AssertThrows<StarlarkEvalException>(
                    () => loopProg.Execute(new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(40) }),
                    "Phase1: StarlarkExecutionOptions.Timeout interrupts running script");
                if (ex is not null)
                    ctx.AssertTrue(ex.Message.Contains("timeout", StringComparison.Ordinal),
                        $"Phase1: timeout message (got '{ex.Message}')");
            }

            // Tightening-only semantics: per-call options can tighten, never relax compiled program policy
            var boundedProg = new StarlarkEnvironment()
                .WithMaxSteps(100)
                .WithMaxAllocBytes(2048)
                .WithMaxIntBits(64)
                .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true })
                .Compile("""
                    s = 0
                    for i in range(n):
                        s += i
                    buf = "a" * sz
                    big = 1 << sh
                    """,
                    dynamicGlobals: ["n", "sz", "sh"]);

            // Baseline within compiled limits succeeds
            var baseArgs = new Dictionary<string, object?> { ["n"] = 10, ["sz"] = 100, ["sh"] = 30 };
            ctx.AssertEqual(45, boundedProg.Execute(baseArgs).Get<int>("s"),
                "Phase1: baseline execution within compiled limits succeeds");

            // Attempting to relax MaxSteps above compiled 100 still fails
            AssertStarlarkError(ctx, "Phase1: execution options cannot relax compiled MaxSteps",
                () => boundedProg.Execute(
                    new Dictionary<string, object?> { ["n"] = 200, ["sz"] = 1, ["sh"] = 1 },
                    options: new StarlarkExecutionOptions { MaxSteps = 1_000_000 }));

            // Tightening MaxSteps below compiled 100 takes effect
            AssertStarlarkError(ctx, "Phase1: execution options can tighten MaxSteps",
                () => boundedProg.Execute(
                    baseArgs,
                    options: new StarlarkExecutionOptions { MaxSteps = 10 }));

            // Attempting to relax MaxAllocBytes above compiled 2048 still fails
            AssertStarlarkError(ctx, "Phase1: execution options cannot relax compiled MaxAllocBytes",
                () => boundedProg.Execute(
                    new Dictionary<string, object?> { ["n"] = 1, ["sz"] = 4096, ["sh"] = 1 },
                    options: new StarlarkExecutionOptions { MaxAllocBytes = 10_000_000 }));

            // Tightening MaxAllocBytes below compiled 2048 takes effect
            AssertStarlarkError(ctx, "Phase1: execution options can tighten MaxAllocBytes",
                () => boundedProg.Execute(
                    baseArgs,
                    options: new StarlarkExecutionOptions { MaxAllocBytes = 64 }));

            // Attempting to relax MaxIntBits above compiled 64 still fails
            AssertStarlarkError(ctx, "Phase1: execution options cannot relax compiled MaxIntBits",
                () => boundedProg.Execute(
                    new Dictionary<string, object?> { ["n"] = 1, ["sz"] = 1, ["sh"] = 100 },
                    options: new StarlarkExecutionOptions { MaxIntBits = 1024 }));

            // Tightening MaxIntBits below compiled 64 takes effect
            AssertStarlarkError(ctx, "Phase1: execution options can tighten MaxIntBits",
                () => boundedProg.Execute(
                    baseArgs,
                    options: new StarlarkExecutionOptions { MaxIntBits = 16 }));
        }

        // 5. Call-frame locals array allocation accounting
        {
            var frameAllocEnv = new StarlarkEnvironment()
                .WithMaxAllocBytes(1024)
                .WithFileOptions(new FileOptions { TopLevelControl = true });

            var manyLocals = string.Join('\n', Enumerable.Range(0, 20).Select(i => $"    v{i} = {i}"));
            var script = $"def f():\n{manyLocals}\n    return v0\nfor _ in range(30):\n    f()\n";
            AssertStarlarkError(ctx, "Phase1: StarlarkFunction.CallInternal charges local array allocation",
                () => frameAllocEnv.Execute(script));
        }

        // 6. Deployment presets & immutable configuration snapshotting
        {
            // CreateStrictFormula
            var vdpEnv = StarlarkEnvironment.CreateStrictFormula()
                .WithStdx(StdxModules.Number | StdxModules.Date | StdxModules.Text);

            var vdpProg = vdpEnv.CompileExpr("stdx.format_number(stdx.dec_add(price, '0.01'), 2)", dynamicGlobals: ["price"]);
            ctx.AssertEqual(StarlarkDecimalMode.String, vdpProg.DecimalMode,
                "Phase1: CreateRestrictedVdp defaults to StarlarkDecimalMode.String");
            ctx.AssertEqual("1234567890123456.79",
                vdpProg.Eval<string>(new Dictionary<string, object?> { ["price"] = 1234567890123456.78m }),
                "Phase1: CreateRestrictedVdp preserves exact CLR decimal");

            AssertStarlarkError(ctx, "Phase1: CreateRestrictedVdp disables wall clock by default",
                () => vdpEnv.EvalRaw("stdx.date_now()"));
            ctx.AssertThrows<ResolveException>(
                () => vdpEnv.Compile("load('math', 'math')"),
                "Phase1: CreateStrictFormula blocks load()");
            ctx.AssertThrows<ResolveException>(
                () => vdpEnv.Compile("def f():\n    while False:\n        pass"),
                "Phase1: CreateStrictFormula blocks while");
            ctx.AssertThrows<SyntaxException>(
                () => vdpEnv.CompileExpr("'" + new string('a', 70_000) + "'"),
                "Phase1: CreateStrictFormula enforces finite MaxSourceBytes");

            // CreateRestrictedCloud
            var cloudEnv = StarlarkEnvironment.CreateRestrictedCloud()
                .WithStandardLibraries(predeclareModules: true);
            var cloudProg = cloudEnv.CompileExpr("1 + 2");
            ctx.AssertTrue(
                cloudProg.ResourceLimits.MaxSteps < ulong.MaxValue &&
                cloudProg.ResourceLimits.MaxAllocBytes < (1L << 30) &&
                cloudProg.ResourceLimits.MaxIntBits > 0 &&
                cloudProg.CompilationLimits.MaxSourceBytes > 0 &&
                cloudProg.CompilationLimits.MaxLoadedModules > 0,
                "Phase1: CreateRestrictedCloud configures finite resource and compilation limits");
            AssertStarlarkError(ctx, "Phase1: CreateRestrictedCloud disables wall clock by default",
                () => cloudEnv.EvalRaw("time.now()"));

            // Mutating StarlarkEnvironment limits after Compile does not affect compiled StarlarkProgram
            var snapEnv = new StarlarkEnvironment()
                .WithMaxSteps(500)
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxSourceBytes = 1024 });
            var snapProg = snapEnv.CompileExpr("1 + 1");
            snapEnv.WithMaxSteps(999_999)
                   .WithCompilationLimits(new StarlarkCompilationLimits { MaxSourceBytes = 999_999 });
            ctx.AssertEqual(500UL, snapProg.ResourceLimits.MaxSteps,
                "Phase1: StarlarkProgram snapshots ResourceLimits immutably");
            ctx.AssertEqual(1024, snapProg.CompilationLimits.MaxSourceBytes,
                "Phase1: StarlarkProgram snapshots CompilationLimits immutably");
        }
    }

    private sealed class FlakyFreezableHost : IStarlarkFreezable
    {
        public bool ShouldFail = true;
        public int Attempts;
        public bool FrozenFlag;

        [StarlarkExport]
        public string Status => FrozenFlag ? "frozen" : "mutable";

        public void Freeze()
        {
            Attempts++;
            if (ShouldFail)
                throw new InvalidOperationException("transient freeze failure");
            FrozenFlag = true;
        }
    }

    private sealed class BlockingFreezableHost(ManualResetEventSlim entered, ManualResetEventSlim release)
        : IStarlarkFreezable
    {
        public int FreezeCalls;
        public volatile bool Completed;

        [StarlarkExport]
        public bool IsDone => Completed;

        public void Freeze()
        {
            Interlocked.Increment(ref FreezeCalls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            Completed = true;
        }
    }

    private sealed class ReentrantFreezableHost : IStarlarkFreezable
    {
        public StarlarkHostObject? Wrapper;
        public int FreezeCalls;

        [StarlarkExport]
        public int Calls => FreezeCalls;

        public void Freeze()
        {
            FreezeCalls++;
            Wrapper?.Freeze();
        }
    }

    private sealed class PermissiveLeakHost
    {
        [StarlarkExport]
        public string PublicVal => "ok";

        public string PrivateSecret => "secret";
    }

    private sealed class ThrowingJsonMarshaler : IStarlarkValue, IJsonMarshaler
    {
        public string TypeName => "bad_json";
        public void Freeze() { }
        public bool Truth => true;
        public uint Hash() => 1u;
        public string MarshalJson() => throw new InvalidOperationException("marshal boom");
        public override string ToString() => "<bad_json>";
    }

    private sealed class ThrowingSetterPoco
    {
        public string Name
        {
            get => "";
            set => throw new InvalidOperationException("setter boom");
        }
    }

    private static void AssertErrorKind(
        TestContext ctx, string label, StarlarkErrorKind expectedKind, Action action)
    {
        try
        {
            action();
            ctx.Error($"{label}: succeeded unexpectedly (expected StarlarkErrorKind.{expectedKind})");
        }
        catch (StarlarkEvalException ex)
        {
            if (ex.Kind == expectedKind)
                ctx.Pass();
            else
                ctx.Error($"{label}: expected StarlarkErrorKind.{expectedKind}, got {ex.Kind} ('{ex.Message}')");
        }
        catch (Exception ex)
        {
            ctx.Error($"{label}: threw unhandled CLR {ex.GetType().Name}: {ex.Message}");
        }
    }

    // -----------------------------------------------------------------------
    // Suite 7: Correctness & Hardening (Host Freeze State Machine,
    //          StarlarkString Surrogate Canonicalization, TimeModule Determinism,
    //          Deep Raw-Value Validation, Structured StarlarkErrorKind)
    // -----------------------------------------------------------------------

    private static void TestPhase2Hardening(TestContext ctx)
    {
        // 1. StarlarkHostObject.Freeze() 3-state machine: rollback on error, concurrency barrier, re-entrancy
        {
            // 1a. Exception rollback: failed Freeze() must NOT leave wrapper marked frozen
            var flaky = new FlakyFreezableHost();
            var flakyWrapper = new StarlarkHostObject(flaky);
            AssertErrorKind(ctx, "Phase2: throwing IStarlarkFreezable.Freeze raises HostError",
                StarlarkErrorKind.HostError, () => flakyWrapper.Freeze());
            ctx.AssertTrue(!flakyWrapper.IsFrozen, "Phase2: failed Freeze() rolls back IsFrozen to false");
            ctx.AssertEqual(1, flaky.Attempts, "Phase2: failed Freeze() ran once");

            // Retry after fixing underlying state succeeds and transitions to Frozen
            flaky.ShouldFail = false;
            flakyWrapper.Freeze();
            flakyWrapper.Freeze();
            ctx.AssertTrue(flakyWrapper.IsFrozen && flaky.FrozenFlag, "Phase2: retry Freeze() succeeds and marks IsFrozen");
            ctx.AssertEqual(2, flaky.Attempts, "Phase2: subsequent Freeze() after success is idempotent");

            // 1b. Concurrent barrier: caller 2 must block until caller 1 finishes Freeze(), never observing premature IsFrozen
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var blocking = new BlockingFreezableHost(entered, release);
            var blockingWrapper = new StarlarkHostObject(blocking);

            var observedPrematureFreeze = false;
            var t1 = Task.Run(() => blockingWrapper.Freeze());
            ctx.AssertTrue(entered.Wait(TimeSpan.FromSeconds(5)), "Phase2: Freeze() thread 1 entered IStarlarkFreezable.Freeze");
            ctx.AssertTrue(!blockingWrapper.IsFrozen, "Phase2: IsFrozen remains false while Freeze() is in progress");

            var t2FinishedEarly = new ManualResetEventSlim(false);
            var t2 = Task.Run(() =>
            {
                blockingWrapper.Freeze();
                if (!blocking.Completed || !blockingWrapper.IsFrozen)
                    observedPrematureFreeze = true;
                t2FinishedEarly.Set();
            });

            ctx.AssertTrue(!t2FinishedEarly.Wait(TimeSpan.FromMilliseconds(40)),
                "Phase2: concurrent Freeze() caller waits for in-progress freeze to complete");
            release.Set();
            Task.WaitAll(t1, t2);
            ctx.AssertTrue(!observedPrematureFreeze && blockingWrapper.IsFrozen && blocking.Completed,
                "Phase2: concurrent Freeze() observes fully completed frozen state");
            ctx.AssertEqual(1, blocking.FreezeCalls, "Phase2: concurrent Freeze() invokes underlying Freeze() exactly once");

            // 1c. Same-thread re-entrant cyclic Freeze() does not deadlock or recurse infinitely
            var reentrant = new ReentrantFreezableHost();
            var reentrantWrapper = new StarlarkHostObject(reentrant);
            reentrant.Wrapper = reentrantWrapper;
            reentrantWrapper.Freeze();
            ctx.AssertTrue(reentrantWrapper.IsFrozen && reentrant.FreezeCalls == 1,
                "Phase2: re-entrant same-thread Freeze() completes without deadlock");
        }

        // 2. StarlarkString UTF-16/UTF-8 canonicalization, equality & hash invariance, and hash caching
        {
            const string highSurrogateHost = "a\uD800b";
            const string lowSurrogateHost = "a\uDC00b";
            const string reversedPairHost = "a\uDC00\uD800b";
            const string replacementCanonical = "a\uFFFDb";
            const string doubleReplacement = "a\uFFFD\uFFFDb";

            // Construction canonicalizes unpaired surrogates immediately
            var sHigh = StarlarkString.Of(highSurrogateHost);
            var sLow = StarlarkString.Of(lowSurrogateHost);
            var sRev = StarlarkString.Of(reversedPairHost);
            var sRep = StarlarkString.Of(replacementCanonical);
            var sUtf8 = StarlarkString.FromUtf8Bytes(Encoding.UTF8.GetBytes(replacementCanonical));

            ctx.AssertEqual(replacementCanonical, sHigh.Value, "Phase2: unpaired high surrogate canonicalized to U+FFFD");
            ctx.AssertEqual(replacementCanonical, sLow.Value, "Phase2: unpaired low surrogate canonicalized to U+FFFD");
            ctx.AssertEqual(doubleReplacement, sRev.Value, "Phase2: reversed surrogate pair canonicalized to two U+FFFD");

            // Equality and hash invariant BEFORE and AFTER materializing UTF-8 cache
            var hashHighBefore = sHigh.Hash();
            var hashRepBefore = sRep.Hash();
            var hashUtf8Before = sUtf8.Hash();
            ctx.AssertTrue(StarlarkValueOps.Equal(sHigh, sRep), "Phase2: canonicalized surrogate == U+FFFD before UTF-8 cache");
            ctx.AssertTrue(StarlarkValueOps.Equal(sHigh, sLow), "Phase2: high surrogate == low surrogate before UTF-8 cache");
            ctx.AssertEqual(hashRepBefore, hashHighBefore, "Phase2: hash matches U+FFFD before UTF-8 cache");
            ctx.AssertEqual(hashUtf8Before, hashHighBefore, "Phase2: hash matches FromUtf8Bytes before UTF-8 cache");

            // Force UTF-8 materialization on sHigh only, then re-verify equality & hash
            _ = sHigh.Utf8Bytes.Length;
            ctx.AssertTrue(StarlarkValueOps.Equal(sHigh, sRep), "Phase2: equality invariant after materializing UTF-8 cache");
            ctx.AssertTrue(StarlarkValueOps.Equal(sHigh, sUtf8), "Phase2: equality invariant against FromUtf8Bytes");
            ctx.AssertEqual(hashHighBefore, sHigh.Hash(), "Phase2: cached hash invariant after UTF-8 materialization");

            // Starlark dictionary key consistency across malformed host strings and valid UTF-8 literals
            var dictProg = new StarlarkEnvironment()
                .Compile("d = {k1: 1}\nd[k2] = 2\nfound = d[k3]\nsize = len(d)", dynamicGlobals: ["k1", "k2", "k3"]);
            var dictRes = dictProg.Execute(new Dictionary<string, object?>
            {
                ["k1"] = highSurrogateHost,
                ["k2"] = lowSurrogateHost,
                ["k3"] = replacementCanonical,
            });
            ctx.AssertEqual(1, dictRes.Get<int>("size"), "Phase2: malformed host strings map to single canonical dict key");
            ctx.AssertEqual(2, dictRes.Get<int>("found"), "Phase2: canonical U+FFFD key looks up malformed host key");

            // Valid supplementary surrogate pair (😀) remains untouched and matches UTF-8 bytes
            var emojiStr = StarlarkString.Of("a😀b");
            var emojiBytes = StarlarkString.FromUtf8Bytes("a😀b"u8);
            ctx.AssertEqual("a😀b", emojiStr.Value, "Phase2: valid surrogate pair preserved intact");
            ctx.AssertTrue(StarlarkValueOps.Equal(emojiStr, emojiBytes), "Phase2: valid surrogate pair equals UTF-8 bytes");
            ctx.AssertEqual(emojiBytes.Hash(), emojiStr.Hash(), "Phase2: valid surrogate pair hash matches UTF-8 bytes");

            // strip_accents works cleanly on canonicalized malformed host strings
            var stripRes = new StarlarkEnvironment()
                .WithStdx(StdxModules.Text)
                .CompileExpr("stdx.strip_accents(s)", dynamicGlobals: ["s"])
                .Eval<string>(new Dictionary<string, object?> { ["s"] = "é\uD800" });
            ctx.AssertEqual("e\uFFFD", stripRes, "Phase2: stdx.strip_accents strips accents on canonicalized surrogate string");
        }

        // 3. TimeModule determinism: DefaultTimeZone, custom clock isolation, and LocationLoader("Local")
        {
            var customTz = TimeZoneInfo.CreateCustomTimeZone("Test/Plus3", TimeSpan.FromHours(3), "TP3", "TP3");
            var customClockOffset545 = new DateTimeOffset(2026, 6, 15, 17, 45, 0, new TimeSpan(5, 45, 0));

            // 3a. WithDefaultTimeZone controls from_timestamp(), "Local" lookups, and now()
            var tzProg = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithDefaultTimeZone(customTz)
                .WithClock(() => new DateTimeOffset(2026, 6, 15, 15, 0, 0, TimeSpan.FromHours(3)))
                .Compile("""
                    ts = time.from_timestamp(0)
                    ts_str = ts.format("2006-01-02 15:04 MST")
                    now_str = time.now().format("2006-01-02 15:04 MST")
                    loc_t = time.time(year = 2026, month = 1, day = 1, hour = 3, location = "Local")
                    utc_t = time.time(year = 2026, month = 1, day = 1, hour = 0, location = "UTC")
                    loc_matches_utc = loc_t.unix == utc_t.unix
                    """);

            var tzRes = tzProg.Execute();
            ctx.AssertEqual("1970-01-01 03:00 TP3", tzRes.Get<string>("ts_str"),
                "Phase2: time.from_timestamp uses configured DefaultTimeZone instead of OS Local");
            ctx.AssertEqual("2026-06-15 15:00 TP3", tzRes.Get<string>("now_str"),
                "Phase2: time.now() attaches matching DefaultTimeZone deterministically");
            ctx.AssertTrue(tzRes.Get<bool>("loc_matches_utc"),
                "Phase2: location='Local' resolves to configured DefaultTimeZone");

            // 3b. Custom clock without DefaultTimeZone never probes TimeZoneInfo.Local even when offset matches host OS
            var hostOffset = TimeZoneInfo.Local.GetUtcOffset(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
            if (hostOffset != TimeSpan.Zero)
            {
                var matchingHostOffsetClock = new DateTimeOffset(2026, 6, 15, 12, 0, 0, hostOffset);
                var abbr = new StarlarkEnvironment()
                    .WithStandardLibraries(predeclareModules: true)
                    .WithClock(() => matchingHostOffsetClock)
                    .Eval<string>("time.now().format('MST')");
                ctx.AssertEqual("fixed", abbr,
                    "Phase2: custom clock matching host OS offset does not leak TimeZoneInfo.Local");
            }

            var oddOffsetAbbr = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithClock(() => customClockOffset545)
                .Eval<string>("time.now().format('MST')");
            ctx.AssertEqual("fixed", oddOffsetAbbr,
                "Phase2: custom clock with fixed offset formats deterministically as 'fixed'");

            // 3c. WithTimeZoneLoader controls "Local" (no OS TimeZoneInfo.Local bypass)
            var blockedLocalEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithTimeZoneLoader(id => id == "Test/Plus3" ? customTz : null);
            ctx.AssertTrue(!blockedLocalEnv.Eval<bool>("time.is_valid_timezone('Local')"),
                "Phase2: WithTimeZoneLoader blocks 'Local' when loader returns null and no DefaultTimeZone is set");

            var loaderWithDefaultEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithDefaultTimeZone(customTz)
                .WithTimeZoneLoader(_ => null);
            ctx.AssertTrue(loaderWithDefaultEnv.Eval<bool>("time.is_valid_timezone('Local')"),
                "Phase2: 'Local' falls back to explicit DefaultTimeZone when custom loader returns null");
            ctx.AssertEqual("TP3",
                loaderWithDefaultEnv.Eval<string>("time.from_timestamp(0).in_location('Local').format('MST')"),
                "Phase2: in_location('Local') uses explicit DefaultTimeZone");

            // 3d. Restricted VDP & Cloud presets default to UTC and snapshot immutably
            var cloudTzEnv = StarlarkEnvironment.CreateRestrictedCloud()
                .WithStandardLibraries(predeclareModules: true);
            var cloudTzProg = cloudTzEnv.CompileExpr("time.from_timestamp(0).format('2006-01-02T15:04:05Z07:00 MST')");
            cloudTzEnv.WithDefaultTimeZone(customTz); // post-compile mutation must not affect compiled program
            ctx.AssertEqual(TimeZoneInfo.Utc, cloudTzProg.DefaultTimeZone,
                "Phase2: CreateRestrictedCloud snapshots DefaultTimeZone = UTC");
            ctx.AssertEqual("1970-01-01T00:00:00Z UTC", cloudTzProg.Eval<string>(),
                "Phase2: CreateRestrictedCloud formats from_timestamp deterministically in UTC");
        }

        // 4. Deep raw-value policy validation (WithGlobalRaw, WithModule, and WithValidateRawOverrides)
        {
            var permissiveHost = new StarlarkHostObject(new PermissiveLeakHost(), exportOnly: false, threadSafe: true);
            var nestedList = new StarlarkList([permissiveHost]);
            var nestedDict = new StarlarkDict();
            nestedDict.SetKey(StarlarkString.Of("h"), permissiveHost);
            var nestedStruct = StarlarkStruct.FromDictionary(
                StructModule.DefaultConstructor,
                new Dictionary<string, IStarlarkValue> { ["h"] = permissiveHost });

            // WithGlobalRaw rejects nested permissive host objects under default exportOnly=true
            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithGlobalRaw("x", nestedList),
                "Phase2: WithGlobalRaw rejects permissive host object nested in StarlarkList");
            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithGlobalRaw("x", nestedDict),
                "Phase2: WithGlobalRaw rejects permissive host object nested in StarlarkDict");
            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithGlobalRaw("x", nestedStruct),
                "Phase2: WithGlobalRaw rejects permissive host object nested in StarlarkStruct");

            // WithModule rejects nested permissive host objects under default exportOnly=true
            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithModule("m", new StringDict { ["x"] = nestedList }),
                "Phase2: WithModule rejects permissive host object nested in module exports");

            // WithValidateRawOverrides(true) recursively checks exportOnly & MaxIntBits on raw overrides
            var strictRawProg = StarlarkEnvironment.CreateRestrictedCloud()
                .WithMaxIntBits(64)
                .CompileExpr("x", dynamicGlobals: ["x"]);

            ctx.AssertTrue(strictRawProg.ValidateRawOverrides,
                "Phase2: CreateRestrictedCloud enables ValidateRawOverrides");

            ctx.AssertThrows<InvalidOperationException>(
                () => strictRawProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["x"] = nestedList }),
                "Phase2: ValidateRawOverrides rejects nested permissive host in EvalRaw");

            var frozenNestedHost = System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(
                new Dictionary<string, IStarlarkValue> { ["x"] = nestedList }, StringComparer.Ordinal);
            ctx.AssertThrows<InvalidOperationException>(
                () => strictRawProg.EvalRaw(frozenNestedHost),
                "Phase2: ValidateRawOverrides rejects nested permissive host in FrozenDictionary fast path");

            var nestedBigInt = new StarlarkList([StarlarkInt.Of(BigInteger.One << 100)]);
            AssertErrorKind(ctx, "Phase2: ValidateRawOverrides enforces MaxIntBits on nested StarlarkInt",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => strictRawProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["x"] = nestedBigInt }));

            var frozenNestedBigInt = System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(
                new Dictionary<string, IStarlarkValue> { ["x"] = nestedBigInt }, StringComparer.Ordinal);
            AssertErrorKind(ctx, "Phase2: ValidateRawOverrides enforces MaxIntBits on FrozenDictionary fast path",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => strictRawProg.EvalRaw(frozenNestedBigInt));

            // Direct permissive host override is rejected even when ValidateRawOverrides is false (under exportOnly=true)
            var defaultRawProg = new StarlarkEnvironment().CompileExpr("x", dynamicGlobals: ["x"]);
            ctx.AssertThrows<InvalidOperationException>(
                () => defaultRawProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["x"] = permissiveHost }),
                "Phase2: EvalRaw rejects direct permissive host object when exportOnly=true");
        }

        // 5. Structured StarlarkErrorKind classification & preservation across wrapping layers
        {
            var kindEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithStdx(StdxModules.Number)
                .WithMaxAllocBytes(4096)
                .WithMaxIntBits(64)
                .WithMaxSteps(50_000)
                .WithMaxCompareDepth(4)
                .WithMaxTraversalDepth(10)
                .WithMaxCallStackDepth(8)
                .WithMaxEvalDepth(24)
                .WithJsonLimits(maxDepth: 6, maxOutputLength: 128)
                .WithFileOptions(new FileOptions { Set = true, While = true, TopLevelControl = true, GlobalReassign = true, Recursion = true });

            // StepLimitExceeded vs. Cancelled
            var stepOnlyEnv = new StarlarkEnvironment()
                .WithFileOptions(new FileOptions { While = true, TopLevelControl = true })
                .WithMaxSteps(50);
            AssertErrorKind(ctx, "Phase2 Kind: MaxSteps reports StepLimitExceeded",
                StarlarkErrorKind.StepLimitExceeded,
                () => stepOnlyEnv.Execute("while True:\n    pass"));

            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                AssertErrorKind(ctx, "Phase2 Kind: CancellationToken reports Cancelled",
                    StarlarkErrorKind.Cancelled,
                    () => stepOnlyEnv.Execute("x = 1", options: new StarlarkExecutionOptions { CancellationToken = cts.Token }));
            }

            AssertErrorKind(ctx, "Phase2 Kind: Timeout reports Cancelled",
                StarlarkErrorKind.Cancelled,
                () => new StarlarkEnvironment()
                    .WithFileOptions(new FileOptions { While = true, TopLevelControl = true })
                    .Execute("while True:\n    pass", options: new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(30) }));

            // AllocationLimitExceeded (direct, built-in wrapped, json output limit, and DAG output marshaling)
            AssertErrorKind(ctx, "Phase2 Kind: string repeat reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => kindEnv.EvalRaw("'a' * 10000"));

            AssertErrorKind(ctx, "Phase2 Kind: list.append budget wrap preserves AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => kindEnv.Execute("a = []\nfor i in range(2000):\n    a.append(i)"));

            AssertErrorKind(ctx, "Phase2 Kind: dict.setdefault budget wrap preserves AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => kindEnv.Execute("d = {}\nfor i in range(500):\n    d.setdefault(i, i)"));

            AssertErrorKind(ctx, "Phase2 Kind: set.add budget wrap preserves AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => kindEnv.Execute("s = set()\nfor i in range(500):\n    s.add(i)"));

            AssertErrorKind(ctx, "Phase2 Kind: json.encode maxOutputLength reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => kindEnv.EvalRaw("json.encode(['x' * 30] * 10)"));

            AssertErrorKind(ctx, "Phase2 Kind: json.indent maxOutputLength reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => kindEnv.EvalRaw("json.indent('[1,2,3,4,5]', indent = ' ' * 40)"));

            // IntegerLimitExceeded (operators, cached literal, int(), try_int(), math.ceil, json.decode)
            AssertErrorKind(ctx, "Phase2 Kind: shift reports IntegerLimitExceeded",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => kindEnv.EvalRaw("1 << 64"));

            AssertErrorKind(ctx, "Phase2 Kind: multiply reports IntegerLimitExceeded",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => kindEnv.EvalRaw("(1 << 40) * (1 << 40)"));

            AssertErrorKind(ctx, "Phase2 Kind: int() reports IntegerLimitExceeded",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => kindEnv.EvalRaw("int('99999999999999999999999')"));

            AssertErrorKind(ctx, "Phase2 Kind: stdx.try_int() reports IntegerLimitExceeded",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => kindEnv.EvalRaw("stdx.try_int('99999999999999999999999')"));

            AssertErrorKind(ctx, "Phase2 Kind: math.ceil(1e300) reports IntegerLimitExceeded",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => kindEnv.EvalRaw("math.ceil(1e300)"));

            AssertErrorKind(ctx, "Phase2 Kind: json.decode big int reports IntegerLimitExceeded",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => kindEnv.EvalRaw("json.decode('999999999999999999999999999')"));

            // TraversalLimitExceeded (format, hash, compare, struct, json depth, marshal depth, load depth)
            AssertErrorKind(ctx, "Phase2 Kind: str() nesting reports TraversalLimitExceeded",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => kindEnv.Execute("x = 1\nfor _ in range(15):\n    x = [x]\ns = str(x)"));

            AssertErrorKind(ctx, "Phase2 Kind: tuple hash nesting reports TraversalLimitExceeded",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => kindEnv.Execute("t = 1\nfor _ in range(15):\n    t = (t,)\nd = {t: 1}"));

            AssertErrorKind(ctx, "Phase2 Kind: struct hash nesting reports TraversalLimitExceeded",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => kindEnv.Execute("s = 1\nfor _ in range(15):\n    s = struct(v = s)\nd = {s: 1}"));

            AssertErrorKind(ctx, "Phase2 Kind: comparison nesting reports TraversalLimitExceeded",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => kindEnv.EvalRaw("{((((1,),),),): 1} == {((((1,),),),): 1}"));

            AssertErrorKind(ctx, "Phase2 Kind: json.decode depth reports TraversalLimitExceeded",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => kindEnv.EvalRaw("json.decode('[[[[[[[1]]]]]]]')"));

            AssertErrorKind(ctx, "Phase2 Kind: json.encode depth reports TraversalLimitExceeded",
                StarlarkErrorKind.TraversalLimitExceeded,
                () => kindEnv.EvalRaw("json.encode([[[[[[[1]]]]]]])"));

            {
                var deepList = kindEnv.Execute("x = 1\nfor _ in range(15):\n    x = [x]");
                AssertErrorKind(ctx, "Phase2 Kind: output marshal depth reports TraversalLimitExceeded",
                    StarlarkErrorKind.TraversalLimitExceeded,
                    () => deepList.Get("x"));
            }

            {
                var loadDepthEnv = new StarlarkEnvironment()
                    .WithCompilationLimits(new StarlarkCompilationLimits { MaxLoadDepth = 1 })
                    .WithSourceLoader(name => name == "a.star" ? "load('b.star', 'B')\nA = B" : "B = 1");
                AssertErrorKind(ctx, "Phase2 Kind: load() MaxLoadDepth reports TraversalLimitExceeded",
                    StarlarkErrorKind.TraversalLimitExceeded,
                    () => loadDepthEnv.Execute("load('a.star', 'A')"));
            }

            // StackLimitExceeded (call stack & AST eval depth)
            AssertErrorKind(ctx, "Phase2 Kind: recursion MaxCallStackDepth reports StackLimitExceeded",
                StarlarkErrorKind.StackLimitExceeded,
                () => kindEnv.Execute("def f(n):\n    return 0 if n == 0 else f(n - 1)\nr = f(30)"));

            AssertErrorKind(ctx, "Phase2 Kind: AST MaxEvalDepth reports StackLimitExceeded",
                StarlarkErrorKind.StackLimitExceeded,
                () => kindEnv.EvalRaw(new string('(', 40) + "1" + new string(')', 40)));

            // TypeError
            AssertErrorKind(ctx, "Phase2 Kind: call non-function reports TypeError",
                StarlarkErrorKind.TypeError,
                () => kindEnv.EvalRaw("42()"));

            AssertErrorKind(ctx, "Phase2 Kind: unknown binary op reports TypeError",
                StarlarkErrorKind.TypeError,
                () => kindEnv.EvalRaw("'a' + 1"));

            AssertErrorKind(ctx, "Phase2 Kind: invalid slice operand reports TypeError",
                StarlarkErrorKind.TypeError,
                () => kindEnv.EvalRaw("42[0:1]"));

            AssertErrorKind(ctx, "Phase2 Kind: json.encode unencodable value reports TypeError",
                StarlarkErrorKind.TypeError,
                () => kindEnv.EvalRaw("json.encode(len)"));

            // HostError (host property getter, host method, ToString, IJsonMarshaler, TimeZoneLoader, POCO setter)
            var hostErrEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithHostObject("bad", new ThrowingHost(), exportOnly: false)
                .WithGlobalRaw("bad_json", new ThrowingJsonMarshaler())
                .WithFunction("boom_fn", new Func<int>(() => throw new InvalidOperationException("fn boom")))
                .WithTimeZoneLoader(_ => throw new InvalidOperationException("tz boom"));

            AssertErrorKind(ctx, "Phase2 Kind: host property getter exception reports HostError",
                StarlarkErrorKind.HostError,
                () => hostErrEnv.EvalRaw("bad.boom"));

            AssertErrorKind(ctx, "Phase2 Kind: host ToString() exception reports HostError",
                StarlarkErrorKind.HostError,
                () => hostErrEnv.EvalRaw("str(bad)"));

            AssertErrorKind(ctx, "Phase2 Kind: host delegate exception reports HostError",
                StarlarkErrorKind.HostError,
                () => hostErrEnv.EvalRaw("boom_fn()"));

            AssertErrorKind(ctx, "Phase2 Kind: IJsonMarshaler exception reports HostError",
                StarlarkErrorKind.HostError,
                () => hostErrEnv.EvalRaw("json.encode(bad_json)"));

            AssertErrorKind(ctx, "Phase2 Kind: TimeZoneLoader exception reports HostError",
                StarlarkErrorKind.HostError,
                () => hostErrEnv.EvalRaw("time.is_valid_timezone('Any/Zone')"));

            AssertErrorKind(ctx, "Phase2 Kind: POCO setter exception reports HostError",
                StarlarkErrorKind.HostError,
                () => hostErrEnv.Eval<ThrowingSetterPoco>("{'name': 'ada'}"));
        }
    }

    private sealed class BudgetedPropertyOnlyHost
    {
        [StarlarkExport]
        public string HugeString => new('x', 10_000);
    }

    private sealed class ContainerReturningHost
    {
        private readonly IStarlarkValue _value;

        public ContainerReturningHost(IStarlarkValue value) => _value = value;

        [StarlarkExport]
        public IStarlarkValue GetContainer() => _value;
    }

    private class BasePoco
    {
        public string Value { get; set; } = "base";
    }

    private sealed class DerivedExportPoco : BasePoco
    {
        [StarlarkExport("custom_value")]
        public new string Value { get; set; } = "derived";
    }

    private static void TestReviewHardeningRegressions(TestContext ctx)
    {
        // 1. StarlarkString O(1) UTF-8 byte length & representation-independent deterministic step accounting
        {
            var sampleText = "Привет, 你好, 😀€" + new string('é', 200);
            var expectedUtf8Len = Encoding.UTF8.GetByteCount(sampleText);

            var sCold1 = StarlarkString.Of(sampleText);
            var sCold2 = StarlarkString.Of(sampleText);
            ctx.AssertEqual(expectedUtf8Len, sCold1.Len, "Review: StarlarkString.Len matches UTF-8 byte count before materialization");

            var prog = new StarlarkEnvironment()
                .Compile("out = (len(a), hash(a), a == b)", dynamicGlobals: ["a", "b"]);

            var rCold = prog.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["a"] = sCold1, ["b"] = sCold2 });
            _ = sCold1.Utf8Bytes.Length;
            _ = sCold2.Utf8Bytes.Length;
            var rWarm = prog.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["a"] = sCold1, ["b"] = sCold2 });

            var sUtf8A = StarlarkString.FromUtf8Bytes(Encoding.UTF8.GetBytes(sampleText));
            var sUtf8B = StarlarkString.FromUtf8Bytes(Encoding.UTF8.GetBytes(sampleText));
            var rUtf8 = prog.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["a"] = sUtf8A, ["b"] = sUtf8B });

            ctx.AssertEqual(rCold.Thread.Steps, rWarm.Thread.Steps,
                "Review: StarlarkString step count identical before and after UTF-8 materialization");
            ctx.AssertEqual(rCold.Thread.Steps, rUtf8.Thread.Steps,
                "Review: StarlarkString step count identical for UTF-16 vs UTF-8 construction");
            ctx.AssertEqual(expectedUtf8Len, sCold1.Len,
                "Review: StarlarkString.Len invariant after UTF-8 materialization");
        }

        // 2. StarlarkMarshal nested IStarlarkValue validation (exportOnly + MaxIntBits), key collisions, POCO shadowing
        {
            var permissiveHost = new StarlarkHostObject(new PermissiveLeakHost(), exportOnly: false, threadSafe: true);
            var nestedList = new StarlarkList([permissiveHost]);
            var nestedBigIntList = new StarlarkList([StarlarkInt.Of(BigInteger.One << 100)]);

            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithGlobal("g", nestedList),
                "Review: WithGlobal rejects permissive host object nested in pre-built StarlarkList");

            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithStruct("s", new Dictionary<string, object?> { ["k"] = nestedList }),
                "Review: WithStruct rejects permissive host object nested in pre-built StarlarkList");

            var clrProg = new StarlarkEnvironment()
                .WithMaxIntBits(64)
                .CompileExpr("x", dynamicGlobals: ["x"]);

            ctx.AssertThrows<InvalidOperationException>(
                () => clrProg.EvalRaw(new Dictionary<string, object?> { ["x"] = nestedList }),
                "Review: EvalRaw(CLR overrides) rejects permissive host object nested in pre-built StarlarkList");

            AssertErrorKind(ctx, "Review: EvalRaw(CLR overrides) rejects oversized StarlarkInt nested in pre-built StarlarkList",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => clrProg.EvalRaw(new Dictionary<string, object?> { ["x"] = nestedBigIntList }));

            var hostReturnEnv = new StarlarkEnvironment()
                .WithHostObject("h", new ContainerReturningHost(nestedList));
            ctx.AssertThrows<InvalidOperationException>(
                () => hostReturnEnv.EvalRaw("h.get_container()"),
                "Review: host method returning pre-built StarlarkList with permissive host rejected under exportOnly");

            // Lossy UTF-8 byte-backed StarlarkString dict key collision throws instead of silently overwriting
            var collidingDict = new StarlarkDict();
            collidingDict.SetKey(StarlarkString.FromUtf8Bytes([0xFF]), StarlarkInt.Of(100));
            collidingDict.SetKey(StarlarkString.FromUtf8Bytes([0xFE]), StarlarkInt.Of(200));

            AssertErrorKind(ctx, "Review: FromStarlark rejects lossy UTF-8 dictionary key collision",
                StarlarkErrorKind.Evaluation,
                () => StarlarkMarshal.FromStarlark(collidingDict));

            AssertErrorKind(ctx, "Review: FromStarlark<Dictionary<string, int>> rejects lossy UTF-8 key collision",
                StarlarkErrorKind.Evaluation,
                () => StarlarkMarshal.FromStarlark<Dictionary<string, int>>(collidingDict));

            // BuildPocoTargetInfo handles `new`-shadowed properties and [StarlarkExport] aliases
            var derivedPoco = new StarlarkEnvironment()
                .Eval<DerivedExportPoco>("{'custom_value': 'updated'}");
            ctx.AssertEqual("updated", derivedPoco.Value,
                "Review: ConvertToPoco resolves `new`-shadowed property and [StarlarkExport] alias");
            ctx.AssertEqual("base", ((BasePoco)derivedPoco).Value,
                "Review: ConvertToPoco targets most-derived shadowed property, not base");
        }

        // 3. TimeModule: ParseGoDuration DoS guard, StarlarkTime.FormatMethod budgets, 64-bit year
        {
            var timeEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithMaxAllocBytes(4096)
                .WithMaxSteps(2_000);

            var hugeDur = new string('9', 50_000) + "ns";
            AssertErrorKind(ctx, "Review: time.parse_duration rejects huge digit run cleanly",
                StarlarkErrorKind.Evaluation,
                () => timeEnv.CompileExpr("time.parse_duration(s)", dynamicGlobals: ["s"])
                             .EvalRaw(new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(hugeDur) }));

            AssertErrorKind(ctx, "Review: time.format enforces MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => timeEnv.EvalRaw("time.from_timestamp(0).format('2006 ' * 1000)"));

            var tightTimeStepEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithMaxSteps(30);
            AssertErrorKind(ctx, "Review: time.format enforces MaxSteps",
                StarlarkErrorKind.StepLimitExceeded,
                () => tightTimeStepEnv.EvalRaw("time.from_timestamp(0).format('2006 ' * 2000)"));

            var extremeYear = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .Eval<long>("time.from_timestamp(9223372036854775807).year");
            ctx.AssertTrue(extremeYear > int.MaxValue,
                $"Review: extreme timestamp year preserves 64-bit precision without int32 wrap (got {extremeYear})");
        }

        // 4. Interpolate (%d/%x) MaxIntBits & stepping, `in dict` step propagation, sub-32-bit MaxIntBits
        {
            var fmtIntEnv = new StarlarkEnvironment().WithMaxIntBits(64);
            AssertErrorKind(ctx, "Review: '%d' % 1e300 enforces MaxIntBits",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => fmtIntEnv.EvalRaw("'%d' % 1e300"));
            AssertErrorKind(ctx, "Review: '%x' % 1e300 enforces MaxIntBits",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => fmtIntEnv.EvalRaw("'%x' % 1e300"));

            var fmtStepEnv = new StarlarkEnvironment().WithMaxSteps(40);
            AssertErrorKind(ctx, "Review: '%x' on large BigInteger enforces MaxSteps",
                StarlarkErrorKind.StepLimitExceeded,
                () => fmtStepEnv.EvalRaw("'%x' % (1 << 500)"));

            // `in dict` must propagate StepLimitExceeded instead of swallowing it as False
            var bigKeyTuple = StarlarkTuple.Of(StarlarkString.Of(new string('a', 20_000)));
            var lookupDict = new StarlarkDict();
            lookupDict.SetKey(bigKeyTuple, StarlarkInt.One);
            lookupDict.Freeze();

            AssertErrorKind(ctx, "Review: 'in dict' propagates StepLimitExceeded instead of returning False",
                StarlarkErrorKind.StepLimitExceeded,
                () => new StarlarkEnvironment().WithMaxSteps(20)
                    .CompileExpr("k in d", dynamicGlobals: ["k", "d"])
                    .EvalRaw(new Dictionary<string, IStarlarkValue> { ["k"] = bigKeyTuple, ["d"] = lookupDict }));

            // Sub-32-bit MaxIntBits enforced on built-ins and iterator-yielded integers
            var tinyIntEnv = new StarlarkEnvironment()
                .WithGlobalRaw("fib", FibonacciSequence.Instance)
                .WithMaxIntBits(4);
            AssertErrorKind(ctx, "Review: len() enforces MaxIntBits(4)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => tinyIntEnv.EvalRaw("len('abcdefghijklmnop')"));
            AssertErrorKind(ctx, "Review: ord() enforces MaxIntBits(4)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => tinyIntEnv.EvalRaw("ord('A')"));
            AssertErrorKind(ctx, "Review: enumerate() enforces MaxIntBits(4)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => tinyIntEnv.EvalRaw("enumerate([0, 0], 15)"));
            AssertErrorKind(ctx, "Review: enumerate() over string.elems() enforces MaxIntBits(4)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => tinyIntEnv.EvalRaw("enumerate('abcdefghijklmnopq'.elems())"));
            AssertErrorKind(ctx, "Review: comprehension over iterator enforces MaxIntBits(4)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => tinyIntEnv.EvalRaw("[x for x in fib]"));
            AssertErrorKind(ctx, "Review: list(iterable) enforces MaxIntBits(4)",
                StarlarkErrorKind.IntegerLimitExceeded,
                () => tinyIntEnv.EvalRaw("list(fib)"));
        }

        // 5. StarlarkDict fast paths (**kwargs, dict(d), d.update(d), d.values()) & Unicode capitalize/title
        {
            var bigDict = new StarlarkDict(400);
            for (var i = 0; i < 400; i++)
                bigDict.SetKey(StarlarkString.Of($"k{i}"), StarlarkInt.Of(i));
            bigDict.Freeze();
            var dOverride = new Dictionary<string, IStarlarkValue> { ["d"] = bigDict };

            var tightDictAllocEnv = new StarlarkEnvironment().WithMaxAllocBytes(1024);
            AssertErrorKind(ctx, "Review: **big_dict respects MaxAllocBytes without unbudgeted Items()",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => tightDictAllocEnv.Compile("def f(**kw):\n    return len(kw)\nout = f(**d)", dynamicGlobals: ["d"])
                                       .ExecuteRaw(dOverride));
            AssertErrorKind(ctx, "Review: dict(big_dict) respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => tightDictAllocEnv.CompileExpr("dict(d)", dynamicGlobals: ["d"]).EvalRaw(dOverride));
            AssertErrorKind(ctx, "Review: d.update(big_dict) respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => tightDictAllocEnv.Compile("x = {}\nx.update(d)", dynamicGlobals: ["d"]).ExecuteRaw(dOverride));

            var tightDictStepEnv = new StarlarkEnvironment().WithMaxSteps(50);
            AssertErrorKind(ctx, "Review: **big_dict respects MaxSteps",
                StarlarkErrorKind.StepLimitExceeded,
                () => tightDictStepEnv.Compile("def f(**kw):\n    return len(kw)\nout = f(**d)", dynamicGlobals: ["d"])
                                      .ExecuteRaw(dOverride));

            ctx.AssertEqual("[10, 20, 30]",
                new StarlarkEnvironment().EvalRaw("{'a': 10, 'b': 20, 'c': 30}.values()").ToString(),
                "Review: dict.values() fast path preserves insertion order");
            ctx.AssertEqual("😀abc",
                new StarlarkEnvironment().Eval<string>("'😀ABC'.capitalize()"),
                "Review: str.capitalize() preserves supplementary runes");
            ctx.AssertEqual("😀Abc Def",
                new StarlarkEnvironment().Eval<string>("'😀abc def'.title()"),
                "Review: str.title() preserves supplementary runes");
        }

        // 6. JsonModule 6x escape pre-check, CsvModule skip accounting, RestrictedVdp finite load caps
        {
            var jsonEscapeEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithJsonLimits(maxOutputLength: 100);
            AssertErrorKind(ctx, "Review: json.encode pre-checks 6x escaped length for control/HTML chars",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => jsonEscapeEnv.EvalRaw("json.encode('<' * 30)"));

            var csvSkipPayload = string.Concat(Enumerable.Repeat("skip1,skip2,skip3\n", 100)) + "a,b\n1,2\n";
            var csvSkipEnv = new StarlarkEnvironment()
                .WithStdx(StdxModules.Csv)
                .WithMaxAllocBytes(2048);
            var csvRows = csvSkipEnv
                .CompileExpr("stdx.csv_read_all(raw, skip = 100)", dynamicGlobals: ["raw"])
                .EvalRaw(new Dictionary<string, IStarlarkValue> { ["raw"] = StarlarkString.Of(csvSkipPayload) });
            ctx.AssertEqual("[[\"a\", \"b\"], [\"1\", \"2\"]]", csvRows.ToString(),
                "Review: stdx.csv_read_all(skip=100) avoids allocating skipped rows against MaxAllocBytes");

            var strictFormulaLimits = StarlarkCompilationLimits.StrictFormulaMode;
            ctx.AssertTrue(
                strictFormulaLimits.MaxLoadedModules > 0 &&
                strictFormulaLimits.MaxLoadDepth > 0 &&
                strictFormulaLimits.MaxAggregateModuleSourceBytes > 0,
                "Review: StrictFormula sets finite defense-in-depth module-loading limits");
        }
    }

    // -----------------------------------------------------------------------
    // Suite 8: Phase 3 Hardening (WASM Monotonic Deadlines, Parse/Resolve
    //          Depth Caps, ICU Probe, Error Kinds, Boxing, WriteValue, P3)
    // -----------------------------------------------------------------------

    private static void TestPhase3WasmAndHardening(TestContext ctx)
    {
        // 1. Monotonic deadline polling without any CancellationTokenSource / timer callback
        //    (simulates single-threaded browser WASM where timer callbacks cannot preempt a tight loop).
        {
            var loopCompiled = StarlarkEval.CompileFile(
                "wasm_deadline_loop.star",
                "i = 0\nwhile True:\n    i += 1",
                static _ => false,
                new FileOptions { While = true, TopLevelControl = true, GlobalReassign = true });

            var thread = new StarlarkThread { Name = "wasm_deadline_loop.star" };
            thread.SetDeadline(StarlarkThread.ComputeDeadlineTimestamp(TimeSpan.FromMilliseconds(25)));

            var ex = ctx.AssertThrows<StarlarkEvalException>(
                () => StarlarkEval.ExecCompiledFile(thread, loopCompiled),
                "Phase3: monotonic deadline interrupts loop without timer callback");
            if (ex is not null)
            {
                ctx.AssertTrue(
                    ex.Kind == StarlarkErrorKind.Cancelled &&
                    ex.Message.Contains("timeout", StringComparison.Ordinal),
                    $"Phase3: monotonic deadline reports Cancelled/timeout (got {ex.Kind}: '{ex.Message}')");
            }

            // Compile-time monotonic deadline aborts Scanner/Parser/Resolver without timer callbacks
            var expiredTimestamp = Stopwatch.GetTimestamp() - 1;
            AssertErrorKind(ctx, "Phase3: CompileFileInternal honors expired monotonic deadline",
                StarlarkErrorKind.Cancelled,
                () => StarlarkEval.CompileFileInternal(
                    "expired.star",
                    "x = 1 + 2",
                    static _ => false,
                    FileOptions.Default,
                    backend: null,
                    compilationLimits: null,
                    cancellationToken: default,
                    deadlineTimestamp: expiredTimestamp));

            AssertErrorKind(ctx, "Phase3: CompileExprInternal honors expired monotonic deadline",
                StarlarkErrorKind.Cancelled,
                () => StarlarkEval.CompileExprInternal(
                    "expired_expr.star",
                    "1 + 2",
                    static _ => false,
                    FileOptions.Default,
                    backend: null,
                    compilationLimits: null,
                    cancellationToken: default,
                    deadlineTimestamp: expiredTimestamp));

            // ExecutionScope clears deadline on exit so post-execution Get() is not poisoned
            var okRes = new StarlarkEnvironment().Execute(
                "x = 42",
                options: new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(20) });
            Thread.Sleep(35);
            ctx.AssertTrue(!okRes.Thread.HasDeadline, "Phase3: ExecutionScope clears thread deadline after Execute");
            ctx.AssertEqual(42, okRes.Get<int>("x"), "Phase3: post-execution Get succeeds after ExecutionScope disposal");
        }

        // 2. Unified Parse/Resolve depth limits across StrictFormulaMode, CloudMode, and custom caps
        {
            ctx.AssertEqual(128, StarlarkCompilationLimits.StrictFormulaMode.MaxParseDepth,
                "Phase3: StrictFormulaMode sets explicit MaxParseDepth=128");
            ctx.AssertEqual(128, StarlarkCompilationLimits.StrictFormulaMode.MaxResolveDepth,
                "Phase3: StrictFormulaMode sets explicit MaxResolveDepth=128");
            ctx.AssertEqual(160, StarlarkCompilationLimits.CloudMode.MaxParseDepth,
                "Phase3: CloudMode sets explicit MaxParseDepth=160");
            ctx.AssertEqual(160, StarlarkCompilationLimits.CloudMode.MaxResolveDepth,
                "Phase3: CloudMode sets explicit MaxResolveDepth=160");

            var deep20 = new string('(', 20) + "1" + new string(')', 20);
            var parseCapEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxParseDepth = 16 });
            ctx.AssertThrows<SyntaxException>(
                () => parseCapEnv.CompileExpr(deep20),
                "Phase3: StarlarkCompilationLimits.MaxParseDepth rejects deeply nested expression");

            var resolveCapEnv = new StarlarkEnvironment()
                .WithCompilationLimits(new StarlarkCompilationLimits { MaxResolveDepth = 12 });
            ctx.AssertThrows<ResolveException>(
                () => resolveCapEnv.CompileExpr(deep20),
                "Phase3: StarlarkCompilationLimits.MaxResolveDepth rejects deeply nested expression");
        }

        // 3. Unicode normalization support probe (guards against silent InvariantGlobalization no-ops)
        {
            ctx.AssertTrue(TextBuiltins.IsUnicodeNormalizationSupported,
                "Phase3: TextBuiltins.IsUnicodeNormalizationSupported is true on ICU/NLS runtime");
            TextBuiltins.EnsureUnicodeNormalizationSupported();
            ctx.Pass();
        }

        // 4. Exact long vs. BigInteger boxing in FromStarlark and Parser integer literals
        {
            var boxedSmall = StarlarkMarshal.FromStarlark(StarlarkInt.Of(42));
            ctx.AssertTrue(boxedSmall is long l && l == 42L,
                $"Phase3: FromStarlark boxes int64-range StarlarkInt as long (got {boxedSmall?.GetType().Name})");

            var boxedBig = StarlarkMarshal.FromStarlark(StarlarkInt.Of(BigInteger.One << 100));
            ctx.AssertTrue(boxedBig is BigInteger,
                $"Phase3: FromStarlark boxes >64-bit StarlarkInt as BigInteger (got {boxedBig?.GetType().Name})");

            var smallLit = (Literal)FileOptions.Default.ParseExpr("lit_i64.star", "42");
            ctx.AssertTrue(smallLit.Value is long lv && lv == 42L,
                $"Phase3: Parser boxes int64 literal as long (got {smallLit.Value?.GetType().Name})");

            var bigLit = (Literal)FileOptions.Default.ParseExpr("lit_big.star", "99999999999999999999999999");
            ctx.AssertTrue(bigLit.Value is BigInteger,
                $"Phase3: Parser boxes >64-bit literal as BigInteger (got {bigLit.Value?.GetType().Name})");
        }

        // 5. Consistent StarlarkErrorKind.AllocationLimitExceeded in stdx + format_number MaxDigits on floats/ints
        {
            var limEnv = new StarlarkEnvironment()
                .WithStdx(StdxModules.Text | StdxModules.Number)
                .WithTextLimits(maxPadWidth: 8)
                .WithNumberLimits(maxWidth: 8, maxDecimals: 4, maxDigits: 12);

            AssertErrorKind(ctx, "Phase3: stdx.pad_left maxPadWidth reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.pad_left('a', 9)"));

            AssertErrorKind(ctx, "Phase3: stdx.format_int maxWidth reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.format_int(1, width = 9)"));

            AssertErrorKind(ctx, "Phase3: stdx.format_number maxDecimals reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.format_number(1.2, 5)"));

            AssertErrorKind(ctx, "Phase3: stdx.dec_div maxDecimals reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.dec_div('1', '3', 5)"));

            AssertErrorKind(ctx, "Phase3: stdx.dec_round maxDecimals reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.dec_round('1.23456', 5)"));

            AssertErrorKind(ctx, "Phase3: stdx.format_number enforces MaxDigits on float (1e50)",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.format_number(1e50, 2)"));

            AssertErrorKind(ctx, "Phase3: stdx.format_number enforces MaxDigits on large int",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.format_number(1000000000000000, 2)"));

            AssertErrorKind(ctx, "Phase3: stdx.try_decimal maxDigits reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.try_decimal('1234567890123')"));

            AssertErrorKind(ctx, "Phase3: stdx.dec_add maxDigits reports AllocationLimitExceeded",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => limEnv.EvalRaw("stdx.dec_add('100000000000', '0.01')"));
        }

        // 6. WriteValue BigInt pre-check (MaxIntBits == 0)
        {
            var hugeInt = StarlarkInt.Of(BigInteger.One << 10_000); // ~3,011 decimal digits (~6,022 UTF-16 bytes)
            var hugeArg = new Dictionary<string, IStarlarkValue> { ["n"] = hugeInt };

            var allocProg = new StarlarkEnvironment()
                .WithMaxAllocBytes(2048)
                .CompileExpr("str(n)", dynamicGlobals: ["n"]);
            AssertErrorKind(ctx, "Phase3: WriteValue BigInt pre-checks MaxAllocBytes when MaxIntBits == 0",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => allocProg.EvalRaw(hugeArg));

            var stepProg = new StarlarkEnvironment()
                .WithMaxSteps(20)
                .CompileExpr("str(n)", dynamicGlobals: ["n"]);
            AssertErrorKind(ctx, "Phase3: WriteValue BigInt charges quadratic steps when MaxIntBits == 0",
                StarlarkErrorKind.StepLimitExceeded,
                () => stepProg.EvalRaw(hugeArg));
        }

        // 7. StarlarkBytes.Hash() caching, lazy StdxBuiltins cache, DateBuiltins '' escaping, StarlarkEngineInfo
        {
            var b = StarlarkBytes.Of("cached-bytes"u8);
            var expectedHash = StarlarkHashTable.HashBytes("cached-bytes"u8);
            ctx.AssertEqual(expectedHash, b.Hash(), "Phase3: StarlarkBytes.Hash() matches FNV-1a (first call)");
            ctx.AssertEqual(expectedHash, b.Hash(), "Phase3: StarlarkBytes.Hash() matches FNV-1a (cached call)");

            ctx.AssertTrue(ReferenceEquals(StdxBuiltins.Module, StdxBuiltins.CreateModule(StdxModules.All)),
                "Phase3: StdxBuiltins.CreateModule(All) reuses cached lazy AllModule");
            ctx.AssertTrue(ReferenceEquals(StdxBuiltins.CreateModule(StdxModules.None), StdxBuiltins.CreateModule(StdxModules.None)),
                "Phase3: StdxBuiltins.CreateModule(None) reuses cached lazy EmptyModule");

            var dateEnv = new StarlarkEnvironment().WithStdx(StdxModules.Date);
            ctx.AssertEqual("2026'11", dateEnv.Eval<string>("stdx.date_format('2026-11-24', \"YYYY''MM\")"),
                "Phase3: date_format standalone '' emits literal apostrophe");
            ctx.AssertEqual("it's 2026", dateEnv.Eval<string>("stdx.date_format('2026-11-24', \"'it''s 'YYYY\")"),
                "Phase3: date_format doubled '' inside quoted literal emits apostrophe");
            ctx.AssertEqual("2026-11-24", dateEnv.Eval<string>("stdx.date_parse(\"2026'11'24\", \"YYYY''MM''DD\")"),
                "Phase3: date_parse standalone '' matches literal apostrophe");

            ctx.AssertEqual("sharpstarlark/1.0", StarlarkEngineInfo.EngineIdentifier,
                "Phase3: StarlarkEngineInfo.EngineIdentifier");
            ctx.AssertEqual("stdx/1.0", StarlarkEngineInfo.StdxIdentifier,
                "Phase3: StarlarkEngineInfo.StdxIdentifier");
        }
    }

    // -----------------------------------------------------------------------
    // Suite 9: Allocation Budget Calibration vs. GC.GetAllocatedBytesForCurrentThread()
    //          + DateBuiltins DefaultTimeZone Determinism
    // -----------------------------------------------------------------------

    private static void TestAllocationCalibration(TestContext ctx, List<string>? reportLines = null)
    {
        // 1. DateBuiltins.date_now() respects WithDefaultTimeZone when no custom clock is configured
        {
            var customTz = TimeZoneInfo.CreateCustomTimeZone("Test/Plus3", TimeSpan.FromHours(3), "TP3", "TP3");
            var utcNowStr = new StarlarkEnvironment()
                .WithStdx(StdxModules.Date)
                .WithDefaultTimeZone(TimeZoneInfo.Utc)
                .Eval<string>("stdx.date_now()");
            ctx.AssertTrue(utcNowStr.EndsWith("+00:00", StringComparison.Ordinal),
                $"Phase3: stdx.date_now() with DefaultTimeZone=UTC formats +00:00 offset (got '{utcNowStr}')");

            var plus3NowStr = new StarlarkEnvironment()
                .WithStdx(StdxModules.Date)
                .WithDefaultTimeZone(customTz)
                .Eval<string>("stdx.date_now()");
            ctx.AssertTrue(plus3NowStr.EndsWith("+03:00", StringComparison.Ordinal),
                $"Phase3: stdx.date_now() with DefaultTimeZone=+03:00 formats +03:00 offset (got '{plus3NowStr}')");
        }

        // 2. Steady-state allocation calibration: verify StarlarkThread.AllocatedBytes tracks actual
        //    CLR heap allocation within a tight constant factor (no blind spots or wild drift).
        var calEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx(StdxModules.Csv)
            .WithFileOptions(new FileOptions { Set = true, TopLevelControl = true, GlobalReassign = true });

        void CalibrateScript(
            string label,
            string script,
            double maxActualToTrackedRatio,
            double maxTrackedToActualRatio = 4.0,
            IReadOnlyDictionary<string, IStarlarkValue>? rawOverrides = null,
            IEnumerable<string>? dynamicGlobals = null)
        {
            var prog = calEnv.Compile(script, filename: $"{label}.star", dynamicGlobals: dynamicGlobals);

            // Warm up once to exclude JIT & static initialization allocations.
            _ = rawOverrides is null ? prog.Execute() : prog.ExecuteRaw(rawOverrides);

            var gcBefore = GC.GetAllocatedBytesForCurrentThread();
            var res = rawOverrides is null ? prog.Execute() : prog.ExecuteRaw(rawOverrides);
            var actualBytes = GC.GetAllocatedBytesForCurrentThread() - gcBefore;
            var trackedBytes = res.Thread.AllocatedBytes;

            if (trackedBytes <= 0)
            {
                ctx.Error($"Calibration[{label}]: tracked AllocatedBytes was {trackedBytes} (actual GC = {actualBytes} bytes)");
                return;
            }

            var actualToTracked = (double)actualBytes / trackedBytes;
            var trackedToActual = (double)trackedBytes / Math.Max(1L, actualBytes);

            var measurement = string.Create(
                CultureInfo.InvariantCulture,
                $"[cal] {label}: tracked={trackedBytes:N0}B, actualGC={actualBytes:N0}B, " +
                $"actual/tracked={actualToTracked:F2}x (max {maxActualToTrackedRatio:F1}x), " +
                $"tracked/actual={trackedToActual:F2}x (max {maxTrackedToActualRatio:F1}x)");
            reportLines?.Add(measurement);

            ctx.AssertTrue(
                actualToTracked <= maxActualToTrackedRatio && trackedToActual <= maxTrackedToActualRatio,
                measurement);
        }

        CalibrateScript("string_repeat_64k", "s = 'a' * 65536", maxActualToTrackedRatio: 4.0);
        CalibrateScript("string_concat_loop", "s = 'a' * 256\nout = [s + s for _ in range(200)]", maxActualToTrackedRatio: 6.0);
        CalibrateScript("list_repeat_8000", "xs = [0] * 8000", maxActualToTrackedRatio: 4.0);
        CalibrateScript("list_comp_4000", "xs = [0 for _ in range(4000)]", maxActualToTrackedRatio: 6.0);
        CalibrateScript("list_ints_4000", "xs = [i for i in range(4000)]", maxActualToTrackedRatio: 6.0);
        CalibrateScript("dict_growth_1500", "d = {str(i): i for i in range(1500)}", maxActualToTrackedRatio: 8.0);
        CalibrateScript("set_growth_2000", "s = set(range(2000))", maxActualToTrackedRatio: 8.0);
        CalibrateScript("struct_1000", "xs = [struct(a = i, b = 'val') for i in range(1000)]", maxActualToTrackedRatio: 12.0);
        CalibrateScript("bigint_mul_loop", "x = 1 << 400\nxs = [x * x for _ in range(200)]", maxActualToTrackedRatio: 12.0);

        var jsonPayload = "[" + string.Join(',', Enumerable.Range(0, 500).Select(i => $"{{\"id\":{i},\"name\":\"item_{i}\"}}")) + "]";
        CalibrateScript(
            "json_decode_encode",
            "data = json.decode(raw)\nout = json.encode(data)",
            maxActualToTrackedRatio: 8.0,
            rawOverrides: new Dictionary<string, IStarlarkValue> { ["raw"] = StarlarkString.Of(jsonPayload) },
            dynamicGlobals: ["raw"]);

        var csvPayload = string.Concat(Enumerable.Range(0, 500).Select(i => $"row_{i},alpha,beta,{i}\n"));
        CalibrateScript(
            "csv_read_write",
            "rows = stdx.csv_read_all(raw)\nout = stdx.csv_write_all(rows)",
            maxActualToTrackedRatio: 8.0,
            rawOverrides: new Dictionary<string, IStarlarkValue> { ["raw"] = StarlarkString.Of(csvPayload) },
            dynamicGlobals: ["raw"]);

        // 3. Adversarial containment check: under MaxAllocBytes = 128 KiB, multi-megabyte allocation attacks
        //    must abort with AllocationLimitExceeded while keeping actual GC heap allocation bounded (< 2 MiB).
        const long budgetBytes = 128 * 1024;
        const long maxPermittedActualGc = 2 * 1024 * 1024;

        var cappedEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithMaxAllocBytes(budgetBytes)
            .WithMaxSteps(2_000_000)
            .WithFileOptions(new FileOptions { Set = true, TopLevelControl = true, GlobalReassign = true });

        void VerifyBoundedAbort(string label, Func<Action> prepareAction)
        {
            // Warm up once before measuring steady-state actual GC bytes during abort.
            try { prepareAction()(); } catch (StarlarkEvalException) { }

            var action = prepareAction();
            var gcBefore = GC.GetAllocatedBytesForCurrentThread();
            StarlarkErrorKind? caughtKind = null;
            try
            {
                action();
            }
            catch (StarlarkEvalException ex)
            {
                caughtKind = ex.Kind;
            }
            var actualGc = GC.GetAllocatedBytesForCurrentThread() - gcBefore;

            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"[contain] {label}: kind={caughtKind?.ToString() ?? "NONE"} (want AllocationLimitExceeded), " +
                $"actualGC={actualGc:N0}B (budget={budgetBytes:N0}B, cap={maxPermittedActualGc:N0}B)");
            reportLines?.Add(summary);

            ctx.AssertTrue(
                caughtKind == StarlarkErrorKind.AllocationLimitExceeded && actualGc <= maxPermittedActualGc,
                summary);
        }

        {
            var strBomb = cappedEnv.Compile("s = 'a' * 1024\nxs = [s + s for _ in range(5000)]");
            VerifyBoundedAbort("string_loop_10mb", () => () => strBomb.Execute());

            var dictBomb = cappedEnv.Compile("d = {str(i): 'x' * 64 for i in range(50000)}");
            VerifyBoundedAbort("dict_loop_15mb", () => () => dictBomb.Execute());

            var bigJsonArr = "[" + string.Join(',', Enumerable.Repeat("12345", 50_000)) + "]";
            var bigJsonVal = new Dictionary<string, IStarlarkValue> { ["raw"] = StarlarkString.Of(bigJsonArr) };
            var jsonBomb = cappedEnv.Compile("x = json.decode(raw)", dynamicGlobals: ["raw"]);
            VerifyBoundedAbort("json_decode_50k", () => () => jsonBomb.ExecuteRaw(bigJsonVal));

            var dagProg = cappedEnv.Compile("""
                x = ["a" * 32]
                for _ in range(20):
                    x = [x, x]
                """);
            VerifyBoundedAbort("dag_output_marshal", () =>
            {
                var r = dagProg.Execute();
                return () => _ = r.Get("x");
            });
        }
    }

    // -----------------------------------------------------------------------
    // Suite 10: Concurrency & Thread-Safety Stress
    // -----------------------------------------------------------------------

    private sealed class ColdHost<T>(T tag)
    {
        public T Tag { get; } = tag;
        public string Describe(int n) => $"{typeof(T).Name}:{Tag}:{n}";
    }

    private static void TestConcurrencyStress(TestContext ctx, int rounds)
    {
        for (var round = 0; round < rounds; round++)
        {
            RunColdStartHostCacheRace(ctx, round);
            RunCompiledLiteralAndMaxIntBitsRace(ctx, round);
            RunSharedProgramAndPerThreadClockIsolationRace(ctx, round);
        }
    }

    private static void RunColdStartHostCacheRace(TestContext ctx, int round)
    {
        object[] targets =
        [
            new ColdHost<int>(1),
            new ColdHost<long>(2),
            new ColdHost<double>(3.5),
            new ColdHost<decimal>(4.5m),
            new ColdHost<short>(5),
            new ColdHost<byte>(6),
        ];

        const int ThreadCount = 16;
        var errors = new ConcurrentQueue<string>();

        foreach (var target in targets)
        {
            using var gate = new ManualResetEventSlim(false);
            var ready = 0;
            var tasks = new Task[ThreadCount];

            for (var t = 0; t < ThreadCount; t++)
            {
                var tid = t;
                tasks[t] = Task.Run(() =>
                {
                    if (Interlocked.Increment(ref ready) == ThreadCount)
                        gate.Set();
                    gate.Wait();

                    try
                    {
                        var env = new StarlarkEnvironment().WithHostObject("h", target, exportOnly: false);
                        var res = env.Eval<string>($"h.describe({tid})");
                        if (!res.EndsWith($":{tid}", StringComparison.Ordinal))
                            errors.Enqueue($"round {round} tid {tid}: unexpected '{res}'");
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue($"round {round} {target.GetType().Name} tid {tid}: {ex.GetType().Name}: {ex.Message}");
                    }
                });
            }

            Task.WaitAll(tasks);
        }

        ctx.AssertTrue(errors.IsEmpty,
            errors.IsEmpty
                ? $"Concurrency: ColdHost cache race (round {round})"
                : $"Concurrency: ColdHost cache race (round {round}): {string.Join(" | ", errors.Take(3))}");
    }

    private static void RunCompiledLiteralAndMaxIntBitsRace(TestContext ctx, int round)
    {
        var compiledBig = StarlarkEval.CompileExpr(
            $"race_big_{round}.star",
            "1000000000000000000000000000000000 + 1",
            static _ => false);

        var compiledMix = StarlarkEval.CompileExpr(
            $"race_mix_{round}.star",
            "('hello', b'xyz', 3.14159, 42)",
            static _ => false);

        const int ThreadCount = 16;
        using var gate = new ManualResetEventSlim(false);
        var ready = 0;
        var errors = new ConcurrentQueue<string>();
        var tasks = new Task[ThreadCount];

        for (var t = 0; t < ThreadCount; t++)
        {
            var tid = t;
            var strict = (tid % 2) == 0;
            tasks[t] = Task.Run(() =>
            {
                if (Interlocked.Increment(ref ready) == ThreadCount)
                    gate.Set();
                gate.Wait();

                for (var iter = 0; iter < 40; iter++)
                {
                    try
                    {
                        var mixThread = new StarlarkThread { Name = $"mix_{tid}_{iter}" };
                        var mixVal = StarlarkEval.EvalCompiledExpr(mixThread, compiledMix);
                        if (mixVal.ToString() != "(\"hello\", b\"xyz\", 3.14159, 42)")
                            errors.Enqueue($"mix mismatch: {mixVal}");

                        var bigThread = new StarlarkThread
                        {
                            Name = $"big_{tid}_{iter}",
                            MaxIntBits = strict ? 64 : 256,
                        };

                        if (strict)
                        {
                            try
                            {
                                _ = StarlarkEval.EvalCompiledExpr(bigThread, compiledBig);
                                errors.Enqueue($"strict thread {tid} bypassed MaxIntBits");
                            }
                            catch (StarlarkEvalException) { }
                        }
                        else
                        {
                            var val = StarlarkEval.EvalCompiledExpr(bigThread, compiledBig);
                            if (val.ToString() != "1000000000000000000000000000000001")
                                errors.Enqueue($"permissive thread {tid} got '{val}'");
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue($"round {round} tid {tid}: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            });
        }

        Task.WaitAll(tasks);
        ctx.AssertTrue(errors.IsEmpty,
            errors.IsEmpty
                ? $"Concurrency: Literal cache & per-thread MaxIntBits race (round {round})"
                : $"Concurrency: Literal cache race (round {round}): {string.Join(" | ", errors.Take(3))}");
    }

    private static void RunSharedProgramAndPerThreadClockIsolationRace(TestContext ctx, int round)
    {
        const string sharedScript = """
            local_list = list(shared_list)
            local_list.append(str(row))
            payload = json.encode({"r": row, "v": shared_dict["k"] + row, "items": local_list})
            decoded = json.decode(payload)
            code = "4006381" + stdx.pad_left(str(row), 5, "0")
            gtin = code + varlabel.check_digit_gs1(code)
            out = stdx.format_int(decoded["v"], 4) + ":" + gtin + ":" + str(len(decoded["items"]))
            """;

        StarlarkProgram CompileShared(bool managedVarLabel)
        {
            var env = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithStdx()
                .WithGlobal("shared_list", new[] { "A", "B", "C" })
                .WithGlobal("shared_dict", new Dictionary<string, object?> { ["k"] = 10 });

            env = managedVarLabel ? env.WithVarLabelManaged() : env.WithVarLabel();
            return env.Compile(
                sharedScript,
                filename: $"shared_{(managedVarLabel ? "mgd" : "star")}_{round}.star",
                dynamicGlobals: ["row"]);
        }

        var sharedProg = CompileShared(managedVarLabel: false);
        var sharedManagedProg = CompileShared(managedVarLabel: true);

        const int ThreadCount = 12;
        using var gate = new ManualResetEventSlim(false);
        var ready = 0;
        var errors = new ConcurrentQueue<string>();
        var tasks = new Task[ThreadCount];

        for (var t = 0; t < ThreadCount; t++)
        {
            var tid = t;
            var fixedDay = new DateTimeOffset(2026, 1, 1 + tid, 12, 0, 0, TimeSpan.Zero);
            var clockEnv = new StarlarkEnvironment()
                .WithStdx(StdxModules.Date)
                .WithClock(() => fixedDay);

            tasks[t] = Task.Run(() =>
            {
                if (Interlocked.Increment(ref ready) == ThreadCount)
                    gate.Set();
                gate.Wait();

                for (var iter = 0; iter < 30; iter++)
                {
                    var rowId = tid * 100 + iter;
                    var rowOverride = new Dictionary<string, object?> { ["row"] = rowId };
                    try
                    {
                        var rStar = sharedProg.Execute(rowOverride);
                        var rMgd = sharedManagedProg.Execute(rowOverride);
                        var actualStar = rStar.Get<string>("out");
                        var actualMgd = rMgd.Get<string>("out");

                        var expectedPrefix = $"{10 + rowId:D4}:4006381{rowId:D5}";
                        if (!actualStar.StartsWith(expectedPrefix, StringComparison.Ordinal) ||
                            !actualStar.EndsWith(":4", StringComparison.Ordinal))
                        {
                            errors.Enqueue($"sharedProg(.star) row={rowId} got '{actualStar}'");
                        }
                        if (actualStar != actualMgd)
                        {
                            errors.Enqueue($"sharedProg parity mismatch row={rowId}: star='{actualStar}' vs mgd='{actualMgd}'");
                        }

                        var nowStr = clockEnv.Eval<string>("stdx.date_now(utc = True)");
                        var expectedNow = fixedDay.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                        if (nowStr != expectedNow)
                            errors.Enqueue($"clock bleed tid={tid}: expected '{expectedNow}', got '{nowStr}'");
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue($"round {round} tid {tid} iter {iter}: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            });
        }

        Task.WaitAll(tasks);
        ctx.AssertTrue(errors.IsEmpty,
            errors.IsEmpty
                ? $"Concurrency: shared StarlarkProgram (.star & managed) & clock isolation (round {round})"
                : $"Concurrency: shared program race (round {round}): {string.Join(" | ", errors.Take(3))}");
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static void AssertStarlarkError(TestContext ctx, string label, Action action)
    {
        try
        {
            action();
            ctx.Error($"{label}: succeeded unexpectedly (expected StarlarkEvalException)");
        }
        catch (StarlarkEvalException)
        {
            ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"{label}: threw unhandled CLR {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void AssertNoClrCrash(TestContext ctx, string label, Action action)
    {
        try
        {
            action();
            ctx.Pass();
        }
        catch (StarlarkEvalException)
        {
            ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"{label}: threw unhandled CLR {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string MutateString(Random rng, string seed, string[] tokens)
    {
        var sb = new StringBuilder(seed);
        var ops = rng.Next(1, 5);
        for (var i = 0; i < ops; i++)
        {
            switch (rng.Next(4))
            {
                case 0 when sb.Length > 0: // truncate
                    sb.Length = rng.Next(0, sb.Length);
                    break;
                case 1 when sb.Length > 0: // delete slice
                    var start = rng.Next(0, sb.Length);
                    var count = rng.Next(1, Math.Min(8, sb.Length - start) + 1);
                    sb.Remove(start, count);
                    break;
                case 2: // insert token
                    var pos = rng.Next(0, sb.Length + 1);
                    sb.Insert(pos, tokens[rng.Next(tokens.Length)]);
                    break;
                case 3 when sb.Length > 0: // flip char
                    var idx = rng.Next(0, sb.Length);
                    sb[idx] = (char)rng.Next(0, 128);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string GenerateTokenSoup(Random rng, string[] tokens, int maxTokens)
    {
        var count = rng.Next(0, maxTokens + 1);
        var sb = new StringBuilder(count * 3);
        for (var i = 0; i < count; i++)
            sb.Append(tokens[rng.Next(tokens.Length)]);
        return sb.ToString();
    }

    private static string GenerateRandomAsciiAndUnicode(Random rng, int maxLen)
    {
        var len = rng.Next(0, maxLen + 1);
        var sb = new StringBuilder(len);
        for (var i = 0; i < len; i++)
        {
            var kind = rng.Next(10);
            if (kind < 7)
                sb.Append((char)rng.Next(0, 128));
            else if (kind < 9)
                sb.Append((char)rng.Next(0x00A0, 0x0500));
            else
                sb.Append("😀");
        }
        return sb.ToString();
    }

    private static string EscapeSample(string s)
    {
        var clipped = s.Length > 80 ? s[..80] + "..." : s;
        return clipped.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "\\0");
    }

    private static void WriteReport(string path, string title, StringBuilder report, TestContext ctx)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            System.IO.Directory.CreateDirectory(dir);

        var text = new StringBuilder()
            .AppendLine("Suites:")
            .Append(report)
            .AppendLine()
            .Append(ctx.FormatSummary(title))
            .ToString();

        System.IO.File.WriteAllText(path, text, Encoding.UTF8);
    }
}