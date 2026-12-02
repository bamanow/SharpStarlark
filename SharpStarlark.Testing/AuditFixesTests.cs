using SharpStarlark.Determinism;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Resolve;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;
using SharpStarlark.VarLabel;
using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;

namespace SharpStarlark.Tests;

/// <summary>
/// Targeted regression tests for the P0–P2 audit fixes, pre-1.0 review fixes, and allocation optimizations.
/// </summary>
public static class AuditFixesTests
{
    public static void RunAll(TestContext ctx)
    {
        TestCrossPlatformDeterminismAndIanaZones(ctx);
        TestCallRawOptionsAndScopeCompletion(ctx);
        TestHostFactoryVisibilityInLoad(ctx);
        TestZeroAllocIsLowerIsUpper(ctx);
        TestMarshalDictionaryFastPaths(ctx);
        TestCustomBackendLimitsAndDeadlines(ctx);
        TestThreadConfigAndStructFrameStack(ctx);
        TestStdxDirectUnpackDiagnostics(ctx);
        TestFractionalFloatHashDistributionAndInvariants(ctx);
        TestFlatBinaryChainsAndCloudEvalDepth(ctx);
        TestLinearTimeAssignCommentsOnDeepSpines(ctx);
        TestHasAttrGetAttrAndLoaderErrorSemantics(ctx);
        TestBudgetedGraphValidationCallRawPolicyAndResultReuse(ctx);
        TestPublicApiLockdownAndAotScalarAccessors(ctx);
        TestUncachedRangeIntBudgetAndInlineInt64(ctx);
        TestStage10PolishAndEnumTimeFeatures(ctx);
        TestInheritedIgnoreAndExportPolicy(ctx);
        TestBitwiseShiftSpecAndDispatch(ctx);
        TestBytesMarshalingDelegateValidationAndBigIntDecimal(ctx);
        TestIntAllocAccountingAndZeroAllocFloatHash(ctx);
        TestDirectoryLoaderCaseAndSymlinkCanonicalization(ctx);
        TestScannerReadLineEofAndBrRawBytesLiterals(ctx);
        TestFloatScientificMidpointRoundingParity(ctx);
        TestStructPocoMarshalingAndExportAttributeValidation(ctx);
        TestAtomicContainerFreezeRollbackAndFunctionModuleWalk(ctx);
        TestSandboxIndexingLazyUtf8AndTimerlessDeadline(ctx);
        TestStdlibOrderIndependenceAotValuesRowBufferAndContracts(ctx);
        TestPostReviewHardeningAndOptimizations(ctx);
        TestPre10UnifiedActionPlanRegressions(ctx);
        TestFinalPre10PolishAndFusedMethodRegressions(ctx);
    }

    // 1. Chunk 1 & 3: Windows-to-IANA "MST" normalization + pinned SHA-256 golden digest
    private static void TestCrossPlatformDeterminismAndIanaZones(TestContext ctx)
    {
        var r1 = CrossPlatformDeterminismSuite.Run();
        var r2 = CrossPlatformDeterminismSuite.Run();

        CrossPlatformDeterminismSuite.VerifyBaseline(r1);
        ctx.AssertEqual(CrossPlatformDeterminismSuite.ExpectedPortableRecordCount, r1.RecordCount,
            "Audit: Portable corpus matches expected 207 records");
        ctx.AssertEqual(CrossPlatformDeterminismSuite.ExpectedPortableSha256, r1.PortableSha256,
            "Audit: PortableSha256 matches pinned cross-platform baseline");
        ctx.AssertEqual(r1.PortableSha256, r2.PortableSha256,
            "Audit: PortableSha256 is deterministic across runs");

        if (r1.SystemIanaChecked)
        {
            ctx.AssertEqual(64, r1.SystemIanaSha256!.Length, "Audit: SystemIanaSha256 is 64-char hex");
            ctx.AssertEqual(r1.SystemIanaSha256, r2.SystemIanaSha256, "Audit: SystemIanaSha256 is deterministic");
        }
    }

    // 2. Chunk 2: CallRaw / Call<T> execution options, tightening-only restoration, and scope completion
    private static void TestCallRawOptionsAndScopeCompletion(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { While = true, Recursion = true })
            .WithMaxSteps(50_000)
            .WithMaxAllocBytes(32_768);

        var prog = env.Compile("""
            def work(n):
                s = 0
                for i in range(n):
                    s += i
                return s

            def alloc_str(n):
                return "a" * n

            def ok():
                return 42
            """);

        // Separate unbounded-step program so the 25ms wall-clock timeout fires before MaxSteps
        var spinProg = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { While = true })
            .Compile("""
                def spin():
                    i = 0
                    while True:
                        i += 1
                    return i
                """);

        // 2a. CallRaw & Call<T> honor per-call Timeout
        var resTimeout = spinProg.Execute();
        AssertErrorKind(ctx, "Audit: CallRaw enforces StarlarkExecutionOptions.Timeout",
            StarlarkErrorKind.Cancelled,
            () => resTimeout.CallRaw("spin", StarlarkTuple.Empty, options: new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(25) }));

        var resCallTimeout = spinProg.Execute();
        AssertErrorKind(ctx, "Audit: Call<int> enforces StarlarkExecutionOptions.Timeout",
            StarlarkErrorKind.Cancelled,
            () => resCallTimeout.Call<int>("spin", new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(25) }));

        // 2b. CallRaw honors pre-cancelled CancellationToken
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            var resCancel = prog.Execute();
            AssertErrorKind(ctx, "Audit: CallRaw honors pre-cancelled CancellationToken",
                StarlarkErrorKind.Cancelled,
                () => resCancel.CallRaw("ok", StarlarkTuple.Empty, options: new StarlarkExecutionOptions { CancellationToken = cts.Token }));
        }

        // 2c. Per-call MaxSteps & MaxAllocBytes tighten additional work and restore thread limits afterward
        var resTight = prog.Execute();
        var origMaxSteps = resTight.Thread.MaxSteps;
        var origMaxAlloc = resTight.Thread.MaxAllocBytes;

        AssertErrorKind(ctx, "Audit: CallRaw tightens per-call MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => resTight.CallRaw("work", StarlarkTuple.Of(StarlarkInt.Of(500)), options: new StarlarkExecutionOptions { MaxSteps = 40 }));
        ctx.AssertEqual(origMaxSteps, resTight.Thread.MaxSteps, "Audit: CallRaw restores Thread.MaxSteps after step failure");

        var resTightAlloc = prog.Execute();
        AssertErrorKind(ctx, "Audit: CallRaw tightens per-call MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => resTightAlloc.CallRaw("alloc_str", StarlarkTuple.Of(StarlarkInt.Of(1024)), options: new StarlarkExecutionOptions { MaxAllocBytes = 128 }));
        ctx.AssertEqual(origMaxAlloc, resTightAlloc.Thread.MaxAllocBytes, "Audit: CallRaw restores Thread.MaxAllocBytes after alloc failure");

        // Uncanceled thread after successful tightened call can make further calls with original limits
        var resSequential = prog.Execute();
        var r1 = resSequential.CallRaw("work", StarlarkTuple.Of(StarlarkInt.Of(10)), options: new StarlarkExecutionOptions { MaxSteps = 500 });
        ctx.AssertEqual(45, StarlarkInt.AsInt32(r1), "Audit: tightened CallRaw within budget succeeds");
        ctx.AssertEqual(origMaxSteps, resSequential.Thread.MaxSteps, "Audit: CallRaw restores Thread.MaxSteps after success");
        var r2 = resSequential.Call<int>("ok", new StarlarkExecutionOptions { Timeout = TimeSpan.FromSeconds(1) });
        ctx.AssertEqual(42, r2, "Audit: subsequent Call<int> on same result succeeds");

        // 2d. CallRaw cannot relax compiled thread's cumulative MaxSteps
        var tightProg = new StarlarkEnvironment()
            .WithMaxSteps(150)
            .Compile("def work(n):\n    s = 0\n    for i in range(n):\n        s += i\n    return s");
        var tightRes = tightProg.Execute();
        AssertErrorKind(ctx, "Audit: CallRaw options cannot relax Thread cumulative MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightRes.CallRaw("work", StarlarkTuple.Of(StarlarkInt.Of(500)), options: new StarlarkExecutionOptions { MaxSteps = 1_000_000 }));

        // 2e. Completed Execute with short Timeout is never poisoned after timeout elapses
        var completed = prog.Execute(new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(15) });
        Thread.Sleep(35);
        ctx.AssertTrue(completed.Thread.CancelReason is null, "Audit: completed Execute thread has null CancelReason after timeout elapses");
        ctx.AssertEqual(42, completed.Call<int>("ok"), "Audit: Call<int> succeeds on completed Execute after initial timeout elapsed");
    }

    // 3. Chunk 2: WithHostObjectFactory visibility & isolation inside dynamically loaded modules
    private sealed class IsolatedLoadCounter
    {
        private int _n;

        [StarlarkExport]
        public int Next() => ++_n;
    }

    private static void TestHostFactoryVisibilityInLoad(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithHostObjectFactory("ctr", () => new IsolatedLoadCounter())
            .WithSourceLoader(name => name == "mod.star" ? "M = ctr.next() + ctr.next()" : null);

        var prog = env.Compile("""
            load("mod.star", "M")
            a = ctr.next()
            out = M * 10 + a
            """);

        // Module gets a fresh counter (1 + 2 = 3); main script gets its own fresh counter (1) -> 31
        ctx.AssertEqual(31, prog.Execute().Get<int>("out"),
            "Audit: thread.Load provides isolated WithHostObjectFactory bindings to loaded modules");
    }

    // 4. Chunk 4: Zero-allocation StringIsLower / StringIsUpper + Unicode semantics + step accounting
    private static void TestZeroAllocIsLowerIsUpper(TestContext ctx)
    {
        var env = new StarlarkEnvironment();
        ctx.AssertTrue(env.Eval<bool>("'abc123!'.islower()"), "Audit: ascii islower true");
        ctx.AssertTrue(!env.Eval<bool>("'123!'.islower()"), "Audit: uncased islower false");
        ctx.AssertTrue(!env.Eval<bool>("'abcA'.islower()"), "Audit: mixed islower false");
        ctx.AssertTrue(env.Eval<bool>("'éclair'.islower()"), "Audit: unicode islower true");
        ctx.AssertTrue(env.Eval<bool>("'ÉCLAIR123'.isupper()"), "Audit: unicode isupper true");
        ctx.AssertTrue(!env.Eval<bool>("'123!'.isupper()"), "Audit: uncased isupper false");
        ctx.AssertTrue(!env.Eval<bool>("'\\u01C5'.islower()"), "Audit: titlecase rune ǅ islower false");
        ctx.AssertTrue(!env.Eval<bool>("'\\u01C5'.isupper()"), "Audit: titlecase rune ǅ isupper false");

        // Large-string GC allocation check (must NOT allocate a 128 KiB UTF-16 copy)
        var bigLower = StarlarkString.Of(new string('a', 65_536));
        var bigUpper = StarlarkString.Of(new string('A', 65_536));
        var lowerArgs = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal) { ["s"] = bigLower }
            .ToFrozenDictionary(StringComparer.Ordinal);
        var upperArgs = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal) { ["s"] = bigUpper }
            .ToFrozenDictionary(StringComparer.Ordinal);

        var lowerProg = env.CompileExpr("s.islower()", dynamicGlobals: ["s"]);
        var upperProg = env.CompileExpr("s.isupper()", dynamicGlobals: ["s"]);

        // Warm up JIT & UTF-16 cache
        _ = lowerProg.EvalRaw(lowerArgs);
        _ = upperProg.EvalRaw(upperArgs);

        var gcBeforeLower = GC.GetAllocatedBytesForCurrentThread();
        var lowerRes = lowerProg.EvalRaw(lowerArgs);
        var lowerAlloc = GC.GetAllocatedBytesForCurrentThread() - gcBeforeLower;

        var gcBeforeUpper = GC.GetAllocatedBytesForCurrentThread();
        var upperRes = upperProg.EvalRaw(upperArgs);
        var upperAlloc = GC.GetAllocatedBytesForCurrentThread() - gcBeforeUpper;

        ctx.AssertTrue(lowerRes.Truth && lowerAlloc < 4096,
            $"Audit: 64K str.islower() avoids string copy allocation (allocated {lowerAlloc}B)");
        ctx.AssertTrue(upperRes.Truth && upperAlloc < 4096,
            $"Audit: 64K str.isupper() avoids string copy allocation (allocated {upperAlloc}B)");

        // Step budget enforcement on large strings
        var tightStepEnv = new StarlarkEnvironment().WithMaxSteps(100);
        AssertErrorKind(ctx, "Audit: str.islower() respects MaxSteps on large string",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("s.islower()", dynamicGlobals: ["s"]).EvalRaw(lowerArgs));
        AssertErrorKind(ctx, "Audit: str.isupper() respects MaxSteps on large string",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("s.isupper()", dynamicGlobals: ["s"]).EvalRaw(upperArgs));
    }

    // 5. Chunk 5: StarlarkMarshal dictionary fast paths (Dictionary, ReadOnlyDictionary, FrozenDictionary, Hashtable)
    private static void TestMarshalDictionaryFastPaths(TestContext ctx)
    {
        var dict = new Dictionary<string, object?> { ["a"] = 1, ["b"] = "two" };
        var roDict = new ReadOnlyDictionary<string, object?>(dict);
        var frozenDict = dict.ToFrozenDictionary(StringComparer.Ordinal);
        var hashTable = new Hashtable { ["k"] = 99 };

        var env = new StarlarkEnvironment();
        var prog = env.CompileExpr("(d['a'], r['b'], f['a'], h['k'])", dynamicGlobals: ["d", "r", "f", "h"]);
        var res = prog.EvalRaw(new Dictionary<string, object?>
        {
            ["d"] = dict,
            ["r"] = roDict,
            ["f"] = frozenDict,
            ["h"] = hashTable,
        });
        ctx.AssertEqual("(1, \"two\", 1, 99)", res.ToString(), "Audit: all CLR dictionary shapes marshal accurately");

        // Cycle guard still catches self-referential Dictionary<string, object?>
        var cyclic = new Dictionary<string, object?>();
        cyclic["self"] = cyclic;
        AssertErrorKind(ctx, "Audit: concrete Dictionary<string, object?> cycle guard intact",
            StarlarkErrorKind.Evaluation,
            () => StarlarkMarshal.ToStarlark(cyclic));
    }

    // 6. Chunk 6: Custom IStarlarkBackend receives compilation limits, CancellationToken, and StarlarkDeadline
    private sealed class RecordingBackend : IStarlarkBackend
    {
        public StarlarkCompilationLimits? LastLimits;
        public CancellationToken LastToken;
        public StarlarkDeadline? LastDeadline;

        public CompiledFile CompileFile(
            FileOptions opts,
            string filename,
            object? src,
            Func<string, bool> isPredeclared,
            StarlarkCompilationLimits? compilationLimits = null,
            CancellationToken cancellationToken = default,
            StarlarkDeadline? deadline = null)
        {
            LastLimits = compilationLimits;
            LastToken = cancellationToken;
            LastDeadline = deadline;
            return TreeWalkerBackend.Instance.CompileFile(
                opts, filename, src, isPredeclared, compilationLimits, cancellationToken, deadline);
        }

        public StringDict ExecCompiledFile(CompiledFile compiled, StarlarkThread thread, IReadOnlyDictionary<string, IStarlarkValue> predeclared) =>
            TreeWalkerBackend.Instance.ExecCompiledFile(compiled, thread, predeclared);

        public CompiledExpr CompileExpr(
            FileOptions opts,
            string filename,
            object? src,
            Func<string, bool> isPredeclared,
            StarlarkCompilationLimits? compilationLimits = null,
            CancellationToken cancellationToken = default,
            StarlarkDeadline? deadline = null)
        {
            LastLimits = compilationLimits;
            LastToken = cancellationToken;
            LastDeadline = deadline;
            return TreeWalkerBackend.Instance.CompileExpr(
                opts, filename, src, isPredeclared, compilationLimits, cancellationToken, deadline);
        }

        public IStarlarkValue EvalCompiledExpr(CompiledExpr compiled, StarlarkThread thread, IReadOnlyDictionary<string, IStarlarkValue> env) =>
            TreeWalkerBackend.Instance.EvalCompiledExpr(compiled, thread, env);

        public StringDict ExecFile(
            FileOptions opts,
            StarlarkThread thread,
            string filename,
            object? src,
            StringDict predeclared,
            StarlarkCompilationLimits? compilationLimits = null,
            CancellationToken cancellationToken = default)
        {
            LastLimits = compilationLimits;
            LastToken = cancellationToken;
            LastDeadline = thread.Deadline;
            return TreeWalkerBackend.Instance.ExecFile(
                opts, thread, filename, src, predeclared, compilationLimits, cancellationToken);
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
            LastLimits = compilationLimits;
            LastToken = cancellationToken;
            LastDeadline = thread.Deadline;
            return TreeWalkerBackend.Instance.Eval(
                opts, thread, filename, src, env, compilationLimits, cancellationToken);
        }

        public void ExecReplChunk(
            FileNode file,
            StarlarkThread thread,
            StringDict globals,
            StarlarkCompilationLimits? compilationLimits = null,
            CancellationToken cancellationToken = default)
        {
            LastLimits = compilationLimits;
            LastToken = cancellationToken;
            LastDeadline = thread.Deadline;
            TreeWalkerBackend.Instance.ExecReplChunk(file, thread, globals, compilationLimits, cancellationToken);
        }
    }

    private static void TestCustomBackendLimitsAndDeadlines(TestContext ctx)
    {
        var backend = new RecordingBackend();
        var customLimits = new StarlarkCompilationLimits { MaxBindings = 42 };
        var env = new StarlarkEnvironment()
            .WithBackend(backend)
            .WithCompilationLimits(customLimits);

        _ = env.Execute("x = 1 + 2", options: new StarlarkExecutionOptions { Timeout = TimeSpan.FromSeconds(5) });
        ctx.AssertEqual(42, backend.LastLimits?.MaxBindings ?? -1, "Audit: custom IStarlarkBackend receives CompilationLimits");
        ctx.AssertTrue(backend.LastDeadline.HasValue, "Audit: custom IStarlarkBackend receives StarlarkDeadline on timed Execute");

        // ExecReplChunk enforces StarlarkCompilationLimits.MaxBindings
        var manyBindings = FileOptions.Default.Parse("repl.star", "a = 1\nb = 2\nc = 3\nd = 4\ne = 5\n");
        ctx.AssertThrows<ResolveException>(
            () => StarlarkEval.ExecReplChunk(
                manyBindings,
                new StarlarkThread { Name = "repl" },
                new StringDict(),
                compilationLimits: new StarlarkCompilationLimits { MaxBindings = 2 }),
            "Audit: ExecReplChunk honors StarlarkCompilationLimits.MaxBindings");
    }

    // 7. Chunk 7A: StarlarkThreadConfig defaults vs explicit SetLocal overrides + struct Frame growth
    private static void TestThreadConfigAndStructFrameStack(TestContext ctx)
    {
        var prog = StarlarkEnvironment.CreateStrictFormula()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithClock(static () => new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero))
            .Compile("""
                def get_now():
                    return stdx.date_now(utc = True)
                def check_digits(s):
                    return stdx.try_decimal(s)
                initial = get_now()
                """);

        var res = prog.Execute();
        ctx.AssertEqual("2026-11-28T12:00:00Z", res.Get<string>("initial"),
            "Audit: StarlarkThreadConfig provides clock without per-row SetLocal");

        // Explicit SetLocal on Thread overrides shared Config
        DateBuiltins.SetNow(res.Thread, static () => new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
        ctx.AssertEqual("2030-01-02T03:04:05Z", res.Call<string>("get_now"),
            "Audit: explicit DateBuiltins.SetNow overrides shared StarlarkThreadConfig");

        NumberBuiltins.SetMaxDigits(res.Thread, 4);
        AssertErrorKind(ctx, "Audit: explicit NumberBuiltins.SetMaxDigits overrides shared StarlarkThreadConfig",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => res.CallRaw("check_digits", StarlarkTuple.Of(StarlarkString.Of("12345"))));

        // Exercise struct Frame stack growth past initial capacity (2 -> 8 -> 16 -> 32) and verify backtrace
        var deepEnv = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { Recursion = true })
            .WithMaxCallStackDepth(32);

        var ex = ctx.AssertThrows<StarlarkRuntimeException>(
            () => deepEnv.Execute("""
                def dive(n):
                    if n == 0:
                        fail("bottom")
                    return dive(n - 1)
                r = dive(20)
                """, filename: "dive.star"),
            "Audit: deep recursion exercises struct Frame GrowStack()");

        if (ex is not null)
        {
            ctx.AssertTrue(ex.CallStack.Count >= 22,
                $"Audit: struct Frame preserves full call stack (depth={ex.CallStack.Count})");
            var bt = ex.Backtrace();
            ctx.AssertTrue(bt.Contains("dive.star:3:", StringComparison.Ordinal) && bt.Contains("Error in fail: fail: bottom", StringComparison.Ordinal),
                "Audit: struct Frame backtrace records accurate file positions");
        }
    }

    // 8. Chunk 7B: Direct-unpack diagnostics & spelling hints across hot stdx builtins
    private static void TestStdxDirectUnpackDiagnostics(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx();

        void AssertMsg(string label, string expr, string expectedSubstring)
        {
            var ex = ctx.AssertThrows<StarlarkEvalException>(() => env.EvalRaw(expr), label);
            if (ex is not null)
            {
                ctx.AssertTrue(ex.Message.Contains(expectedSubstring, StringComparison.Ordinal),
                    $"{label}: expected '{expectedSubstring}' in '{ex.Message}'");
            }
        }

        AssertMsg("Audit Unpack: crc32 spelling hint", "stdx.crc32(dat = '123')", "did you mean data");
        AssertMsg("Audit Unpack: crc64 duplicate kwarg", "stdx.crc64('a', data = 'b')", "multiple values for keyword argument data");
        AssertMsg("Audit Unpack: date_add spelling hint", "stdx.date_add('2026-01-01', day = 1)", "did you mean days");
        AssertMsg("Audit Unpack: date_diff missing arg", "stdx.date_diff('2026-01-01')", "missing argument for iso_b");
        AssertMsg("Audit Unpack: format_int spelling hint", "stdx.format_int(1, widht = 4)", "did you mean width");
        AssertMsg("Audit Unpack: format_number spelling hint", "stdx.format_number(1.5, roundng = 'half_up')", "did you mean rounding");
        AssertMsg("Audit Unpack: dec_mul missing arg", "stdx.dec_mul('1')", "missing argument for b");
        AssertMsg("Audit Unpack: dec_div duplicate kwarg", "stdx.dec_div('1', '2', 4, decimals = 2)", "multiple values for keyword argument decimals");
        AssertMsg("Audit Unpack: dec_round spelling hint", "stdx.dec_round('1.5', decmals = 0)", "did you mean decimals");
        AssertMsg("Audit Unpack: json.decode spelling hint", "json.decode('1', defult = 0)", "did you mean default");
    }

    // 9. Fractional & dyadic float hash distribution + int/float hash-equality invariants
    private static void TestFractionalFloatHashDistributionAndInvariants(TestContext ctx)
    {
        // Integral floats must match StarlarkInt.Hash() across zero, signed ints, 2^53, and >64-bit ints
        ctx.AssertEqual(StarlarkInt.Zero.Hash(), new StarlarkFloat(0.0).Hash(), "FloatHash: +0.0 == 0");
        ctx.AssertEqual(StarlarkInt.Zero.Hash(), new StarlarkFloat(-0.0).Hash(), "FloatHash: -0.0 == 0");
        ctx.AssertEqual(StarlarkInt.Of(-42).Hash(), new StarlarkFloat(-42.0).Hash(), "FloatHash: -42.0 == -42");
        ctx.AssertEqual(StarlarkInt.Of(1L << 53).Hash(), new StarlarkFloat(9007199254740992.0).Hash(), "FloatHash: 2^53 == int");
        ctx.AssertEqual(
            StarlarkInt.Of(BigInteger.One << 100).Hash(),
            new StarlarkFloat(Math.Pow(2.0, 100)).Hash(),
            "FloatHash: 2^100 == BigInteger");

        // Non-finite floats remain stable
        ctx.AssertEqual(1618033u, new StarlarkFloat(double.NaN).Hash(), "FloatHash: NaN");
        ctx.AssertEqual(1618033u, new StarlarkFloat(double.PositiveInfinity).Hash(), "FloatHash: +Inf");
        ctx.AssertEqual(1618033u, new StarlarkFloat(double.NegativeInfinity).Hash(), "FloatHash: -Inf");

        // Fractional floats in (-1, 1) and dyadic half-integers (i + 0.5) distribute across low-bit buckets
        var unitBuckets = new HashSet<uint>();
        var dyadicBuckets = new HashSet<uint>();
        for (var i = 1; i <= 512; i++)
        {
            unitBuckets.Add(new StarlarkFloat(i * 0.001).Hash() & 511u);
            dyadicBuckets.Add(new StarlarkFloat(i + 0.5).Hash() & 511u);
        }
        ctx.AssertTrue(unitBuckets.Count > 250, $"FloatHash: (0,1) bucket spread ({unitBuckets.Count}/512)");
        ctx.AssertTrue(dyadicBuckets.Count > 250, $"FloatHash: (i+0.5) bucket spread ({dyadicBuckets.Count}/512)");

        // 2,000 fractional & dyadic inserts/lookups must run in O(N) within a 50k step budget
        var env = new StarlarkEnvironment()
            .WithMaxSteps(50_000)
            .WithFileOptions(new FileOptions { Set = true });

        ctx.AssertEqual(2000,
            env.Eval<int>("len({i * 0.0001: i for i in range(1, 2001)})"),
            "FloatHash: 2,000 fractional dict keys in (0, 1) complete in O(N) steps");

        ctx.AssertEqual(2000,
            env.Eval<int>("len(set([i + 0.5 for i in range(2000)]))"),
            "FloatHash: 2,000 dyadic (i + 0.5) set elements complete in O(N) steps");
    }

    // 10. Flat left-associative binary chains in StrictFormulaMode/CloudMode + short-circuit order
    private static void TestFlatBinaryChainsAndCloudEvalDepth(TestContext ctx)
    {
        ctx.AssertEqual(160, StarlarkResourceLimits.CloudMode.MaxEvalDepth,
            "BinaryChain: CloudMode MaxEvalDepth matches MaxParseDepth/MaxResolveDepth (160)");

        // 200-term flat string concatenation (199 '+' ops > MaxResolveDepth=128 & MaxEvalDepth=128)
        var strictEnv = StarlarkEnvironment.CreateStrictFormula()
            .WithGlobalRaw("sep", StarlarkString.Of("|"));
        var flatConcat = string.Join(" + sep + ", Enumerable.Range(0, 100).Select(i => $"'{i}'"));
        var expected = string.Join("|", Enumerable.Range(0, 100));
        ctx.AssertEqual(expected,
            ((StarlarkString)strictEnv.CompileExpr(flatConcat).EvalRaw()).Value,
            "BinaryChain: 199-op flat string '+' chain compiles and evaluates in CreateStrictFormula()");

        // Genuine parenthesized nesting above 128 is still rejected in CreateStrictFormula()
        ctx.AssertThrows<SyntaxException>(
            () => strictEnv.CompileExpr(new string('(', 140) + "1" + new string(')', 140)),
            "BinaryChain: CreateStrictFormula() still rejects 140-deep parenthesized nesting");

        // Short-circuit side-effect preservation across mixed and/or chains (>16 ops to exercise overflow path)
        var ticks = 0;
        var scEnv = new StarlarkEnvironment()
            .WithBuiltin("bump", (_, _, _, _) => StarlarkInt.Of(++ticks));
        var scChain = string.Join(" + ", Enumerable.Repeat("1", 20))
                      + " == 20 and False and bump() == 1 or 99";
        ctx.AssertEqual(99, scEnv.Eval<int>(scChain), "BinaryChain: mixed comparison/and/or result");
        ctx.AssertEqual(0, ticks, "BinaryChain: short-circuit 'and' skips RHS evaluation");
    }

    // 11. O(N + C) AssignComments under ParseMode.RetainComments (worst-case comment positions)
    private static void TestLinearTimeAssignCommentsOnDeepSpines(TestContext ctx)
    {
        var src =
            "head = 1 # first-line suffix\n" +
            "chain = " + string.Join(" + ", Enumerable.Repeat("1", 8_000)) + "\n" +
            "# trailing-eof-comment\n";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var file = FileOptions.Default.Parse("linear_comments.star", src, ParseMode.RetainComments);
        sw.Stop();

        ctx.AssertEqual(1, file.Stmts[0].Comments?.Suffix.Count ?? 0,
            "AssignComments: attaches first-line suffix comment");
        ctx.AssertEqual(1, file.Comments?.After.Count ?? 0,
            "AssignComments: attaches trailing EOF line comment to FileNode.After");
        ctx.AssertTrue(sw.ElapsedMilliseconds < 500,
            $"AssignComments: 8,000-term RetainComments parse runs in linear time ({sw.ElapsedMilliseconds}ms)");

        var condFile = FileOptions.Default.Parse(
            "cond_comments.star",
            "# before cond\nx = 10 if flag else 20 # after cond\n",
            ParseMode.RetainComments);
        ctx.AssertEqual(1, condFile.Stmts[0].Comments?.Before.Count ?? 0,
            "AssignComments: CondExpr leading comment attached");
        ctx.AssertEqual(1, condFile.Stmts[0].Comments?.Suffix.Count ?? 0,
            "AssignComments: CondExpr suffix comment attached");
    }

    private sealed class CustomAttrProbe : IHasAttrs
    {
        public string TypeName => "custom_attr_probe";
        public override string ToString() => "<custom_attr_probe>";
        public void Freeze() { }
        public bool Truth => true;
        public uint Hash() => 1u;
        public IReadOnlyList<string> AttrNames() => ["present_eval_err", "present_type_err"];

        public IStarlarkValue? Attr(string name) => name switch
        {
            "present_eval_err" => throw new StarlarkEvalException("getter eval failure", StarlarkErrorKind.Evaluation),
            "present_type_err" => throw new StarlarkEvalException("getter type failure", StarlarkErrorKind.TypeError),
            "unlisted_eval_err" => throw new StarlarkEvalException("custom no such attr", StarlarkErrorKind.Evaluation),
            "unlisted_type_err" => throw new StarlarkEvalException("unexpected type failure", StarlarkErrorKind.TypeError),
            _ => null,
        };
    }

    // 12. hasattr / getattr spelling hints & TypeError propagation + load() HostError kind
    private static void TestHasAttrGetAttrAndLoaderErrorSemantics(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithGlobalRaw("p", new CustomAttrProbe());

        ctx.AssertTrue(env.Eval<bool>("hasattr(p, 'present_eval_err')"), "HasAttr: listed Evaluation error -> True");
        ctx.AssertTrue(env.Eval<bool>("hasattr(p, 'present_type_err')"), "HasAttr: listed TypeError -> True");

        ctx.AssertTrue(!env.Eval<bool>("hasattr(p, 'unlisted_eval_err')"), "HasAttr: unlisted Evaluation error -> False");
        AssertErrorKind(ctx, "HasAttr: unlisted TypeError propagates instead of returning False",
            StarlarkErrorKind.TypeError,
            () => env.EvalRaw("hasattr(p, 'unlisted_type_err')"));

        var strAttrEx = ctx.AssertThrows<StarlarkEvalException>(
            () => env.EvalRaw("getattr('abc', 'uppper')"),
            "GetAttr: 2-arg typo throws");
        if (strAttrEx is not null)
        {
            ctx.AssertTrue(strAttrEx.Message.Contains("did you mean .upper?", StringComparison.Ordinal),
                $"GetAttr: 2-arg string typo suggests .upper (got '{strAttrEx.Message}')");
        }

        var durAttrEx = ctx.AssertThrows<StarlarkEvalException>(
            () => env.EvalRaw("getattr(time.second, 'secnds')"),
            "GetAttr: 2-arg duration typo throws");
        if (durAttrEx is not null)
        {
            ctx.AssertTrue(durAttrEx.Message.Contains("did you mean .seconds?", StringComparison.Ordinal),
                $"GetAttr: 2-arg duration typo suggests .seconds (got '{durAttrEx.Message}')");
        }

        var throwingLoadEnv = new StarlarkEnvironment()
            .WithSourceLoader(_ => throw new InvalidOperationException("storage offline"));
        AssertErrorKind(ctx, "Load: unhandled CLR exception in WithSourceLoader reports HostError",
            StarlarkErrorKind.HostError,
            () => throwingLoadEnv.Execute("load('ext.star', 'X')"));
    }

    private sealed class HiddenSecretHost
    {
        [StarlarkExport]
        public string Ok => "ok";

        public string Secret => "secret";
    }

    // 13. Budgeted WalkValueGraph, CallRaw input validation, scoped Get options & post-failure result reuse
    private static void TestBudgetedGraphValidationCallRawPolicyAndResultReuse(TestContext ctx)
    {
        var hugeDupList = new StarlarkList(Enumerable.Repeat<IStarlarkValue>(StarlarkInt.One, 100_000));
        hugeDupList.Freeze();

        var stepBoundedProg = StarlarkEnvironment.CreateRestrictedCloud()
            .WithMaxSteps(500)
            .CompileExpr("len(xs)", dynamicGlobals: ["xs"]);
        AssertErrorKind(ctx, "WalkBudget: 100k raw list validation respects MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => stepBoundedProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["xs"] = hugeDupList }));

        var allocBoundedProg = StarlarkEnvironment.CreateRestrictedCloud()
            .WithMaxAllocBytes(16_384)
            .CompileExpr("len(xs)", dynamicGlobals: ["xs"]);
        AssertErrorKind(ctx, "WalkBudget: 100k raw list validation scratch respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => allocBoundedProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["xs"] = hugeDupList }));

        var cloudCallRes = StarlarkEnvironment.CreateRestrictedCloud()
            .WithMaxIntBits(64)
            .Compile("def echo(x):\n    return x")
            .Execute();

        var permissiveHost = new StarlarkHostObject(new HiddenSecretHost(), exportOnly: false, threadSafe: true);
        ctx.AssertThrows<InvalidOperationException>(
            () => cloudCallRes.CallRaw("echo", StarlarkTuple.Of(permissiveHost)),
            "CallRawPolicy: rejects direct permissive StarlarkHostObject");

        ctx.AssertThrows<InvalidOperationException>(
            () => cloudCallRes.CallRaw("echo", StarlarkTuple.Of(new StarlarkList([permissiveHost]))),
            "CallRawPolicy: rejects nested permissive StarlarkHostObject when ValidateRawOverrides=true");

        AssertErrorKind(ctx, "CallRawPolicy: enforces MaxIntBits on direct StarlarkInt argument",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => cloudCallRes.CallRaw("echo", StarlarkTuple.Of(StarlarkInt.Of(BigInteger.One << 100))));

        AssertErrorKind(ctx, "CallRawPolicy: enforces MaxIntBits on nested StarlarkInt argument",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => cloudCallRes.CallRaw("echo", StarlarkTuple.Of(new StarlarkList([StarlarkInt.Of(BigInteger.One << 100)]))));

        var reusableRes = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { While = true, TopLevelControl = true, GlobalReassign = true })
            .Execute("""
                x = 1
                for _ in range(10):
                    x = [x, x]
                def spin():
                    i = 0
                    while True:
                        i += 1
                def add(a, b):
                    return a + b
                """);

        AssertErrorKind(ctx, "ResultReuse: Get(options) enforces per-call MaxAllocBytes on DAG",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => reusableRes.Get("x", new StarlarkExecutionOptions { MaxAllocBytes = 512 }));

        AssertErrorKind(ctx, "ResultReuse: per-call Timeout aborts spin()",
            StarlarkErrorKind.Cancelled,
            () => reusableRes.CallRaw("spin", StarlarkTuple.Empty, options: new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(20) }));

        AssertErrorKind(ctx, "ResultReuse: tightened per-call MaxSteps aborts spin()",
            StarlarkErrorKind.StepLimitExceeded,
            () => reusableRes.CallRaw("spin", StarlarkTuple.Empty, options: new StarlarkExecutionOptions { MaxSteps = 50 }));

        var sumAfterAborts = StarlarkInt.AsInt32(
            reusableRes.CallRaw("add", StarlarkTuple.Of(StarlarkInt.Of(19), StarlarkInt.Of(23))));
        ctx.AssertEqual(42, sumAfterAborts, "ResultReuse: CallRaw succeeds after per-call Timeout and per-call MaxSteps aborts");

        var cumulStepRes = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { While = true })
            .WithMaxSteps(500)
            .Execute("""
                def spin():
                    i = 0
                    while True:
                        i += 1
                def add(a, b):
                    return a + b
                """);

        AssertErrorKind(ctx, "ResultReuse: exhausting cumulative MaxSteps trips StepLimitExceeded",
            StarlarkErrorKind.StepLimitExceeded,
            () => cumulStepRes.CallRaw("spin", StarlarkTuple.Empty));
        AssertErrorKind(ctx, "ResultReuse: cumulative StepLimitExceeded remains sticky on subsequent CallRaw",
            StarlarkErrorKind.StepLimitExceeded,
            () => cumulStepRes.CallRaw("add", StarlarkTuple.Of(StarlarkInt.One, StarlarkInt.One)));
    }

    // 14. Public API lockdown, immutable byte copies, WithStdx factory cleanup & AOT-safe scalar accessors
    private static void TestPublicApiLockdownAndAotScalarAccessors(TestContext ctx)
    {
        ctx.AssertTrue(!typeof(StarlarkHashTable).IsPublic, "ApiLockdown: StarlarkHashTable is internal");
        ctx.AssertTrue(!typeof(IStarlarkBackend).IsPublic, "ApiLockdown: IStarlarkBackend is internal");
        ctx.AssertTrue(!typeof(TreeWalkerBackend).IsPublic, "ApiLockdown: TreeWalkerBackend is internal");
        ctx.AssertTrue(!typeof(CompiledFile).IsPublic, "ApiLockdown: CompiledFile is internal");
        ctx.AssertTrue(!typeof(CompiledExpr).IsPublic, "ApiLockdown: CompiledExpr is internal");
        ctx.AssertTrue(!typeof(StarlarkDeadline).IsPublic, "ApiLockdown: StarlarkDeadline is internal");
        ctx.AssertTrue(typeof(StarlarkString).GetProperty("Utf8Memory") is null, "ApiLockdown: StarlarkString.Utf8Memory removed");
        ctx.AssertTrue(typeof(StarlarkBytes).GetProperty("Memory") is null, "ApiLockdown: StarlarkBytes.Memory removed");

        var s = StarlarkString.Of("immutable");
        var sCopy = s.ToUtf8ByteArray();
        sCopy[0] = (byte)'X';
        ctx.AssertEqual("immutable", s.Value, "ApiLockdown: mutating ToUtf8ByteArray() does not mutate StarlarkString");

        var b = StarlarkBytes.Of("raw"u8);
        var bCopy = b.ToByteArray();
        bCopy[0] = (byte)'Z';
        ctx.AssertEqual((byte)'r', b.AsBytes()[0], "ApiLockdown: mutating ToByteArray() does not mutate StarlarkBytes");

        var stdxFactoryCleared = new StarlarkEnvironment()
            .WithHostObjectFactory("stdx", static () => new HiddenSecretHost())
            .WithStdx(StdxModules.Text, predeclare: false);
        ctx.AssertThrows<ResolveException>(
            () => stdxFactoryCleared.CompileExpr("stdx"),
            "ApiLockdown: WithStdx(predeclare: false) removes prior 'stdx' host factory");

        var res = new StarlarkEnvironment()
            .Execute("""
                s = "LBL-0042"
                flag = True
                n32 = 42
                n64 = 5000000000
                big = 1 << 100
                flt = 3.5
                dec_str = "1234567890123456.78"
                raw_b = b"\x01\x02\xff"
                none_v = None
                """);

        ctx.AssertEqual("LBL-0042", res.GetString("s"), "AotAccessors: GetString");
        ctx.AssertTrue(res.GetBoolean("flag"), "AotAccessors: GetBoolean");
        ctx.AssertEqual(42, res.GetInt32("n32"), "AotAccessors: GetInt32");
        ctx.AssertEqual(5_000_000_000L, res.GetInt64("n64"), "AotAccessors: GetInt64");
        ctx.AssertEqual(BigInteger.One << 100, res.GetBigInteger("big"), "AotAccessors: GetBigInteger");
        ctx.AssertEqual(3.5, res.GetDouble("flt"), "AotAccessors: GetDouble(float)");
        ctx.AssertEqual(42.0, res.GetDouble("n32"), "AotAccessors: GetDouble(int)");
        ctx.AssertEqual(1234567890123456.78m, res.GetDecimal("dec_str"), "AotAccessors: GetDecimal(exact string)");
        ctx.AssertEqual(42m, res.GetDecimal("n32"), "AotAccessors: GetDecimal(int)");
        ctx.AssertEqual(3, res.GetRaw("raw_b")!.AsBytes().Length, "AotAccessors: AsBytes");

        ctx.AssertTrue(!res.TryGetString("none_v", out _) && !res.TryGetString("missing", out _),
            "AotAccessors: TryGetString returns false on None and missing");
        ctx.AssertTrue(!res.TryGetInt32("n64", out _),
            "AotAccessors: TryGetInt32 returns false on int64 overflow");
        AssertErrorKind(ctx, "AotAccessors: GetString on int throws TypeError",
            StarlarkErrorKind.TypeError,
            () => res.GetString("n32"));
    }

    // 15. Uncached range() StarlarkInt allocation accounting + inline int64 arithmetic
    private static void TestUncachedRangeIntBudgetAndInlineInt64(TestContext ctx)
    {
        var tightRangeEnv = new StarlarkEnvironment()
            .WithMaxAllocBytes(4096)
            .WithFileOptions(new FileOptions { TopLevelControl = true });

        AssertErrorKind(ctx, "IntAlloc: range(100000) loop charges uncached StarlarkInt allocations",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => tightRangeEnv.Execute("for _ in range(100000):\n    pass"));

        var prebuiltList = new StarlarkList(Enumerable.Repeat<IStarlarkValue>(StarlarkInt.Of(50_000), 200));
        prebuiltList.Freeze();
        var iterListProg = tightRangeEnv.Compile(
            "for _ in xs:\n    pass",
            dynamicGlobals: ["xs"]);
        _ = iterListProg.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["xs"] = prebuiltList });
        ctx.Pass();

        var i64Env = new StarlarkEnvironment();
        ctx.AssertEqual(
            (BigInteger)long.MaxValue + 1,
            i64Env.EvalRaw("-9223372036854775808 // -1").AsBigInteger(),
            "InlineInt64: long.MinValue // -1 promotes cleanly to BigInteger");
        ctx.AssertEqual(0L,
            i64Env.EvalRaw("-9223372036854775808 % -1").AsInt64(),
            "InlineInt64: long.MinValue % -1 == 0");
        ctx.AssertEqual(long.MaxValue,
            i64Env.EvalRaw("~(-9223372036854775808)").AsInt64(),
            "InlineInt64: ~long.MinValue == long.MaxValue");
    }

    private enum LabelPrintQuality
    {
        Draft = 0,
        Standard = 1,
        HighDpi = 2,
    }

    private sealed class PrintJobHost
    {
        [StarlarkExport]
        public LabelPrintQuality DefaultQuality => LabelPrintQuality.HighDpi;

        [StarlarkExport]
        public string DescribeQuality(LabelPrintQuality quality) => $"q:{quality}:{(int)quality}";
    }

    // 16. CreateStrictFormula().WithStandardLibraries(), cancellable SourceLoader, Enum marshal & Z07:00:00
    private static void TestStage10PolishAndEnumTimeFeatures(TestContext ctx)
    {
        var strictStd = StarlarkEnvironment.CreateStrictFormula()
            .WithStandardLibraries();
        ctx.AssertEqual("[1,2]", strictStd.EvalRaw("json.encode([1, 2])").AsString(),
            "Stage10: CreateStrictFormula().WithStandardLibraries() predeclares json");
        ctx.AssertEqual(4L, strictStd.EvalRaw("math.ceil(3.2)").AsInt64(),
            "Stage10: CreateStrictFormula().WithStandardLibraries() predeclares math");

        var observedCancelable = false;
        using (var cts = new CancellationTokenSource())
        {
            var loaderEnv = new StarlarkEnvironment()
                .WithSourceLoader((name, ct) =>
                {
                    observedCancelable = ct.CanBeCanceled;
                    return name == "m.star" ? "V = 7" : null;
                });
            var res = loaderEnv.Execute(
                "load('m.star', 'V')\nout = V",
                options: new StarlarkExecutionOptions { CancellationToken = cts.Token });
            ctx.AssertTrue(observedCancelable && res.GetInt32("out") == 7,
                "Stage10: WithSourceLoader(Func<string, CancellationToken, string?>) receives live token");
        }

        var enumEnv = new StarlarkEnvironment()
            .WithHostObject("job", new PrintJobHost());
        ctx.AssertEqual("HighDpi", enumEnv.EvalRaw("job.default_quality").AsString(),
            "Stage10: CLR Enum property marshals to Starlark string");
        ctx.AssertEqual("q:Standard:1", enumEnv.EvalRaw("job.describe_quality('standard')").AsString(),
            "Stage10: Starlark string marshals to CLR Enum parameter");
        ctx.AssertEqual("q:HighDpi:2", enumEnv.EvalRaw("job.describe_quality(2)").AsString(),
            "Stage10: Starlark int marshals to CLR Enum parameter");
        AssertStarlarkError(ctx, "Stage10: numeric string '99' rejected for CLR Enum parameter",
            () => enumEnv.EvalRaw("job.describe_quality('99')"));

        var tzEnv = new StarlarkEnvironment().WithStandardLibraries(predeclareModules: true);
        ctx.AssertEqual("2026-01-01T12:00:00+01:02:30",
            tzEnv.EvalRaw("time.parse_time('2026-01-01T12:00:00+01:02:30', '2006-01-02T15:04:05Z07:00:00').format('2006-01-02T15:04:05-07:00:00')").AsString(),
            "Stage10: Z07:00:00 / -07:00:00 round-trips sub-minute offset");
        ctx.AssertEqual("2026-01-01T12:00:00+03:00:00",
            tzEnv.EvalRaw("time.parse_time('2026-01-01T12:00:00+030000', '2006-01-02T15:04:05-070000').format('2006-01-02T15:04:05Z07:00:00')").AsString(),
            "Stage10: -070000 / Z07:00:00 emits :00 seconds on whole-hour offset");
    }

    private class GrandBasePolicyHost
    {
        [StarlarkExport]
        public virtual string SuppressedInMiddle { get; set; } = "grand";

        [StarlarkIgnore]
        public virtual string AlwaysIgnored { get; set; } = "secret";
    }

    private class MiddlePolicyHost : GrandBasePolicyHost
    {
        [StarlarkIgnore]
        public override string SuppressedInMiddle { get; set; } = "middle";
    }

    private sealed class LeafPolicyHost : MiddlePolicyHost
    {
        public override string SuppressedInMiddle { get; set; } = "leaf";
        public override string AlwaysIgnored { get; set; } = "leaf-secret";

        [StarlarkExport]
        public string Visible { get; set; } = "ok";
    }

    // 17.
    private static void TestInheritedIgnoreAndExportPolicy(TestContext ctx)
    {
        var strictEnv = new StarlarkEnvironment().WithHostObject("h", new LeafPolicyHost(), exportOnly: true);
        var permEnv = new StarlarkEnvironment().WithHostObject("h", new LeafPolicyHost(), exportOnly: false);

        ctx.AssertEqual("ok", strictEnv.Eval<string>("h.visible"), "InheritedPolicy: exported leaf property visible");
        ctx.AssertTrue(!strictEnv.Eval<bool>("hasattr(h, 'suppressed_in_middle')"),
            "InheritedPolicy: middle [StarlarkIgnore] suppresses grandparent [StarlarkExport] on leaf override (strict)");
        ctx.AssertTrue(!permEnv.Eval<bool>("hasattr(h, 'suppressed_in_middle')"),
            "InheritedPolicy: middle [StarlarkIgnore] hides leaf override (permissive)");
        ctx.AssertTrue(!permEnv.Eval<bool>("hasattr(h, 'always_ignored')"),
            "InheritedPolicy: base [StarlarkIgnore] hides leaf override (permissive)");

        var poco = strictEnv.Eval<LeafPolicyHost>(
            "{'visible': 'updated', 'always_ignored': 'pwned', 'suppressed_in_middle': 'pwned'}");
        ctx.AssertEqual("updated", poco.Visible, "InheritedPolicy POCO: writable non-ignored property updated");
        ctx.AssertEqual("leaf-secret", poco.AlwaysIgnored, "InheritedPolicy POCO: base [StarlarkIgnore] blocks write on override");
        ctx.AssertEqual("leaf", poco.SuppressedInMiddle, "InheritedPolicy POCO: middle [StarlarkIgnore] blocks write on override");
    }

    private sealed class CustomRightShiftOperand : IHasBinary
    {
        public string TypeName => "custom_rshift";
        public override string ToString() => "<custom_rshift>";
        public void Freeze() { }
        public bool Truth => true;
        public uint Hash() => 1u;

        public IStarlarkValue? Binary(Token op, IStarlarkValue other, Side side) =>
            side == Side.Right && op == Token.LTLT && other is StarlarkInt i
                ? StarlarkString.Of($"rshift:{i}")
                : null;
    }

    // 18.
    private static void TestBitwiseShiftSpecAndDispatch(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithGlobalRaw("custom_rhs", new CustomRightShiftOperand());

        ctx.AssertEqual(0L, env.EvalRaw("100 >> (1 << 40)").AsInt64(), "Shift: 100 >> (1 << 40) == 0");
        ctx.AssertEqual(-1L, env.EvalRaw("-100 >> (1 << 40)").AsInt64(), "Shift: -100 >> (1 << 40) == -1");
        ctx.AssertEqual(0L, env.EvalRaw("(1 << 100) >> (1 << 100)").AsInt64(), "Shift: (1 << 100) >> (1 << 100) == 0");
        ctx.AssertEqual(-1L, env.EvalRaw("-(1 << 100) >> (1 << 100)").AsInt64(), "Shift: -(1 << 100) >> (1 << 100) == -1");
        ctx.AssertEqual(0L, env.EvalRaw("0 >> (1 << 100)").AsInt64(), "Shift: 0 >> (1 << 100) == 0");

        ctx.AssertEqual("(-2, -1, -2, -1)",
            env.EvalRaw("(-128 >> 6, -128 >> 7, -129 >> 7, -129 >> 8)").ToString(),
            "Shift: negative power-of-two boundary right-shifts");

        var negEx = ctx.AssertThrows<StarlarkEvalException>(
            () => env.EvalRaw("1 << -(1 << 100)"),
            "Shift: BigInteger negative shift throws");
        if (negEx is not null)
        {
            ctx.AssertTrue(
                negEx.Kind == StarlarkErrorKind.Evaluation &&
                negEx.Message.Contains("negative shift count:", StringComparison.Ordinal),
                $"Shift: negative BigInteger shift message/kind (got {negEx.Kind}: '{negEx.Message}')");
        }

        var bigLshEx = ctx.AssertThrows<StarlarkEvalException>(
            () => env.EvalRaw("1 << (1 << 100)"),
            "Shift: BigInteger >= 512 left-shift throws IntegerLimitExceeded");
        if (bigLshEx is not null)
        {
            ctx.AssertTrue(
                bigLshEx.Kind == StarlarkErrorKind.IntegerLimitExceeded &&
                bigLshEx.Message.Contains("shift count too large:", StringComparison.Ordinal),
                $"Shift: oversized BigInteger left-shift message/kind (got {bigLshEx.Kind}: '{bigLshEx.Message}')");
        }

        ctx.AssertEqual("rshift:7", env.EvalRaw("7 << custom_rhs").AsString(),
            "Shift: int << custom dispatches IHasBinary(Side.Right)");

        AssertErrorKind(ctx, "Shift: int << string reports TypeError",
            StarlarkErrorKind.TypeError,
            () => env.EvalRaw("1 << 'a'"));
        AssertErrorKind(ctx, "Shift: int >> float reports TypeError",
            StarlarkErrorKind.TypeError,
            () => env.EvalRaw("1 >> 1.5"));
    }

    private delegate void RefParamDelegate(ref int value);
    private delegate int SpanParamDelegate(ReadOnlySpan<byte> data);

    private sealed class BinaryPayloadHost
    {
        [StarlarkExport]
        public string Inspect(byte[] data) => $"bytes:{data.Length}:{data[0]}";

        [StarlarkExport]
        public string Inspect(string text) => $"str:{text}";

        [StarlarkExport]
        public int SumMemory(ReadOnlyMemory<byte> mem)
        {
            var sum = 0;
            foreach (var b in mem.Span)
                sum += b;
            return sum;
        }

        [StarlarkExport]
        public byte[] EchoReversed(byte[] input)
        {
            var copy = (byte[])input.Clone();
            Array.Reverse(copy);
            return copy;
        }
    }

    // 19.
    private static void TestBytesMarshalingDelegateValidationAndBigIntDecimal(TestContext ctx)
    {
        var sourceBytes = new byte[] { 0x10, 0x20, 0xFF };
        var sourceMem = new ReadOnlyMemory<byte>([1, 2, 3, 4]);

        var env = new StarlarkEnvironment()
            .WithGlobal("g_bytes", sourceBytes)
            .WithGlobal("g_mem", sourceMem)
            .WithHostObject("bin", new BinaryPayloadHost());

        sourceBytes[0] = 0x99;

        var res = env.Execute("""
            t_bytes = type(g_bytes)
            t_mem = type(g_mem)
            ov_bytes = bin.inspect(g_bytes)
            ov_str = bin.inspect("abc")
            mem_sum = bin.sum_memory(g_mem)
            rev = bin.echo_reversed(b"\x01\x02\x03")
            """);

        ctx.AssertEqual("bytes", res.GetString("t_bytes"), "BytesMarshal: byte[] marshals to Starlark bytes");
        ctx.AssertEqual("bytes", res.GetString("t_mem"), "BytesMarshal: ReadOnlyMemory<byte> marshals to Starlark bytes");
        ctx.AssertEqual("bytes:3:16", res.GetString("ov_bytes"), "BytesMarshal: byte[] defensive copy & overload score");
        ctx.AssertEqual("str:abc", res.GetString("ov_str"), "BytesMarshal: string overload preserved");
        ctx.AssertEqual(10, res.GetInt32("mem_sum"), "BytesMarshal: StarlarkBytes -> ReadOnlyMemory<byte> parameter");

        var revTyped = res.Get<byte[]>("rev");
        var revUntyped = (byte[])res.Get("rev")!;
        var revAot = res.GetBytes("rev");
        ctx.AssertTrue(revTyped.SequenceEqual(new byte[] { 3, 2, 1 }), "BytesMarshal: Get<byte[]> from StarlarkBytes");
        ctx.AssertTrue(revUntyped.SequenceEqual(new byte[] { 3, 2, 1 }), "BytesMarshal: untyped Get() returns byte[]");
        ctx.AssertTrue(revAot.SequenceEqual(new byte[] { 3, 2, 1 }), "BytesMarshal: GetBytes AOT accessor");
        revAot[0] = 99;
        ctx.AssertEqual((byte)3, res.GetBytesSpan("rev")[0], "BytesMarshal: GetBytes returns defensive copy");

        var evalMem = env.Eval<ReadOnlyMemory<byte>>("b'\\x05\\x06'");
        ctx.AssertTrue(evalMem.Span.SequenceEqual(new byte[] { 5, 6 }), "BytesMarshal: Eval<ReadOnlyMemory<byte>>");
        var evalFromList = env.Eval<byte[]>("[65, 66, 67]");
        ctx.AssertTrue(evalFromList.SequenceEqual("ABC"u8.ToArray()), "BytesMarshal: Eval<byte[]> from int list");

        ctx.AssertThrows<ArgumentException>(
            () => StarlarkMarshal.WrapDelegate("bad_ref", new RefParamDelegate((ref int v) => v++)),
            "WrapDelegate: rejects ref parameter delegate");
        ctx.AssertThrows<ArgumentException>(
            () => StarlarkMarshal.WrapDelegate("bad_span", new SpanParamDelegate(static s => s.Length)),
            "WrapDelegate: rejects ReadOnlySpan<byte> ref-struct delegate");

        var maxDecInt = StarlarkInt.Of((BigInteger.One << 96) - 1);
        var minDecInt = StarlarkInt.Of(-((BigInteger.One << 96) - 1));
        var overflowDecInt = StarlarkInt.Of(BigInteger.One << 50_000);

        ctx.AssertEqual(decimal.MaxValue, maxDecInt.AsDecimal(), "BigIntDecimal: 2^96 - 1 == decimal.MaxValue");
        ctx.AssertEqual(decimal.MinValue, minDecInt.AsDecimal(), "BigIntDecimal: -(2^96 - 1) == decimal.MinValue");
        ctx.AssertEqual(decimal.MaxValue, StarlarkMarshal.FromStarlark<decimal>(maxDecInt), "BigIntDecimal Marshal: 2^96 - 1");
        ctx.AssertTrue(!overflowDecInt.TryGetDecimal(out _), "BigIntDecimal: 2^50000 TryGetDecimal returns false in O(1)");
        AssertStarlarkError(ctx, "BigIntDecimal: 2^50000 AsDecimal throws cleanly in O(1)",
            () => _ = overflowDecInt.AsDecimal());
        AssertStarlarkError(ctx, "BigIntDecimal Marshal: 2^50000 FromStarlark<decimal> throws cleanly in O(1)",
            () => _ = StarlarkMarshal.FromStarlark<decimal>(overflowDecInt));
    }

    // 20.
    private static void TestIntAllocAccountingAndZeroAllocFloatHash(TestContext ctx)
    {
        var tightEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx(StdxModules.Number)
            .WithMaxAllocBytes(4096);

        var jsonInts200 = "[" + string.Join(',', Enumerable.Repeat("12345", 200)) + "]";
        AssertErrorKind(ctx, "IntAccounting: json.decode charges non-cached 32-bit StarlarkInt allocations",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => tightEnv.CompileExpr("json.decode(s)", dynamicGlobals: ["s"])
                          .EvalRaw(new Dictionary<string, IStarlarkValue> { ["s"] = StarlarkString.Of(jsonInts200) }));

        AssertErrorKind(ctx, "IntAccounting: stdx.try_int charges non-cached 32-bit StarlarkInt allocations",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => tightEnv.EvalRaw("[stdx.try_int('12345') for _ in range(200)]"));

        ctx.AssertEqual(50,
            tightEnv.Eval<int>("len([stdx.try_int('42') for _ in range(50)])"),
            "IntAccounting: cached small ints in stdx.try_int do not charge IntObjectBytes");

        double[] integralFloats =
        [
            0.0, -0.0, -42.0, 2048.0, -3_000_000_000.0,
            -9223372036854775808.0, 9223372036854775808.0,
            Math.ScaleB(double.BitIncrement(1.0), 63),
            Math.ScaleB(double.BitIncrement(1.0), 70),
            1e300, -1e300,
        ];

        foreach (var d in integralFloats)
        {
            var f = new StarlarkFloat(d);
            var i = StarlarkInt.FiniteDoubleToInt(d);
            ctx.AssertEqual(i.Hash(), f.Hash(), $"FloatHashExact: ({d:G17}).Hash() == int.Hash()");
        }

        var f2000 = new StarlarkFloat(2000.0);
        var fHuge = new StarlarkFloat(1e300);
        _ = f2000.Hash();
        _ = fHuge.Hash();

        var gcBefore = GC.GetAllocatedBytesForCurrentThread();
        uint checksum = 0;
        for (var k = 0; k < 1_000; k++)
            checksum ^= f2000.Hash() ^ fHuge.Hash();
        var gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;

        ctx.AssertTrue(checksum == 0 && gcDelta == 0,
            $"FloatHashExact: 2,000 integral float Hash() calls allocated {gcDelta}B (expected 0B)");
    }

    // 21.
    private static void TestDirectoryLoaderCaseAndSymlinkCanonicalization(TestContext ctx)
    {
        var tempDir = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "sharpstarlark_canon_" + Guid.NewGuid().ToString("N"));
        var subDir = System.IO.Path.Combine(tempDir, "sub");
        System.IO.Directory.CreateDirectory(subDir);

        try
        {
            var ticks = 0;
            var sharedPath = System.IO.Path.Combine(subDir, "shared.star");
            System.IO.File.WriteAllText(sharedPath, "X = tick()");
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "cyc_a.star"), "load('CYC_B.STAR', 'B')\nA = B");
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "cyc_b.star"), "load('CYC_A.STAR', 'A')\nB = A");

            var env = new StarlarkEnvironment()
                .WithBuiltin("tick", (_, _, _, _) => StarlarkInt.Of(++ticks))
                .WithDirectoryLoader(tempDir, allowSubdirectories: true);

            var isCaseInsensitiveFs = System.IO.File.Exists(System.IO.Path.Combine(subDir, "SHARED.STAR"));
            if (isCaseInsensitiveFs)
            {
                var res = env.Execute("""
                    load("sub/shared.star", a = "X")
                    load("SUB/SHARED.STAR", b = "X")
                    out = a + b
                    """);
                ctx.AssertEqual(2, res.GetInt32("out"), "DirCanon: case-variant load returns cached export");
                ctx.AssertEqual(1, ticks, "DirCanon: case-variant module paths execute only once");

                var cycTicks = 0;
                var cycEnv = new StarlarkEnvironment()
                    .WithBuiltin("tick", (_, _, _, _) => StarlarkInt.Of(++cycTicks))
                    .WithDirectoryLoader(tempDir, allowSubdirectories: true);
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(tempDir, "self_cyc.star"),
                    "T = tick()\nload('SELF_CYC.STAR', 'T')");

                AssertStarlarkError(ctx, "DirCanon: case-variant self-cycle detected immediately",
                    () => cycEnv.Execute("load('self_cyc.star', 'T')"));
                ctx.AssertEqual(1, cycTicks, "DirCanon: case-variant self-cycle did not execute module twice");
            }
            else
            {
                ctx.Pass();
            }

            var aliasLink = System.IO.Path.Combine(tempDir, "alias_shared.star");
            var createdLink = false;
            try
            {
                System.IO.File.CreateSymbolicLink(aliasLink, sharedPath);
                createdLink = true;
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }

            if (createdLink)
            {
                ticks = 0;
                var linkRes = env.Execute("""
                    load("sub/shared.star", a = "X")
                    load("alias_shared.star", b = "X")
                    out = a + b
                    """);
                ctx.AssertEqual(2, linkRes.GetInt32("out"), "DirCanon: in-root symlink load returns cached export");
                ctx.AssertEqual(1, ticks, "DirCanon: in-root symlink target executes only once");
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, recursive: true);
        }
    }

    // 22. Step 1.1: Scanner.ReadNextLine() EOF token preservation & br"..." raw-bytes literals
    private static void TestScannerReadLineEofAndBrRawBytesLiterals(TestContext ctx)
    {
        // Simple statement with integer literal at EOF without trailing newline
        var intLines = new Queue<byte[]?>([Encoding.UTF8.GetBytes("x = 42"), null]);
        var intFile = FileOptions.Default.ParseCompoundStmt("repl_int.star", () => intLines.Count > 0 ? intLines.Dequeue() : null);
        ctx.AssertTrue(
            intFile.Stmts is [AssignStmt { LHS: Ident { Name: "x" }, RHS: Literal { Token: Token.INT, Value: 42L } }],
            "ScannerEOF: ParseCompoundStmt preserves int token at EOF without trailing newline");

        // Simple statement with identifier at EOF returning empty byte[]
        var identLines = new Queue<byte[]?>([Encoding.UTF8.GetBytes("y = foo_bar"), []]);
        var identFile = FileOptions.Default.ParseCompoundStmt("repl_ident.star", () => identLines.Count > 0 ? identLines.Dequeue() : []);
        ctx.AssertTrue(
            identFile.Stmts is [AssignStmt { LHS: Ident { Name: "y" }, RHS: Ident { Name: "foo_bar" } }],
            "ScannerEOF: ParseCompoundStmt preserves identifier token at EOF returning empty array");

        // Indented compound def statement whose final body line lacks a trailing newline
        var defLines = new Queue<byte[]?>(
        [
            Encoding.UTF8.GetBytes("def f():\n"),
            Encoding.UTF8.GetBytes("  return 42"),
            null,
        ]);
        var defFile = FileOptions.Default.ParseCompoundStmt("repl_def.star", () => defLines.Count > 0 ? defLines.Dequeue() : null);
        var replGlobals = new StringDict();
        StarlarkEval.ExecReplChunk(defFile, new StarlarkThread { Name = "repl" }, replGlobals);
        var callChunk = FileOptions.Default.Parse("repl_call.star", "ans = f()\n");
        StarlarkEval.ExecReplChunk(callChunk, new StarlarkThread { Name = "repl" }, replGlobals);
        ctx.AssertEqual(42, replGlobals["ans"].AsInt32(),
            "ScannerEOF: compound def without trailing newline executes cleanly in REPL");

        // Chunk boundary splitting a single identifier across two _readLineFunc chunks
        var splitChunks = new Queue<byte[]?>(
        [
            Encoding.UTF8.GetBytes("ab"),
            Encoding.UTF8.GetBytes("cd = 99"),
            null,
        ]);
        var splitFile = FileOptions.Default.ParseCompoundStmt("repl_split.star", () => splitChunks.Count > 0 ? splitChunks.Dequeue() : null);
        ctx.AssertTrue(
            splitFile.Stmts is [AssignStmt { LHS: Ident { Name: "abcd" }, RHS: Literal { Value: 99L } }],
            "ScannerEOF: ReadNextLine preserves active token bytes across chunk boundary");

        // br"..." / br'...' / triple-quoted raw-bytes literals
        var env = new StarlarkEnvironment();
        var brRes = env.Execute("""
            b1 = br"a\nb"
            b2 = br'x\ty'
            b3 = br'''line1\nline2'''
            same_as_rb = (b1 == rb"a\nb") and (len(b1) == 4) and (len(b2) == 4) and (b3 == rb"line1\nline2")
            """);
        ctx.AssertTrue(brRes.GetBoolean("same_as_rb"), "RawBytes: br'...' and br'''...''' match rb'...' spec");
    }

    // 23. Step 1.2: StarlarkFloat %e / %E exact IEEE-754 round-half-to-even midpoint parity
    private static void TestFloatScientificMidpointRoundingParity(TestContext ctx)
    {
        var env = new StarlarkEnvironment();

        // 1.0078125 = 129/128 (exact half-way at 6th fractional digit after even '2' -> rounds to '2')
        ctx.AssertEqual("1.007812e+00", env.Eval<string>("'%e' % 1.0078125"), "FloatSci: 1.0078125 rounds half-to-even (%e)");
        ctx.AssertEqual("-1.007812E+00", env.Eval<string>("'%E' % -1.0078125"), "FloatSci: -1.0078125 rounds half-to-even (%E)");

        // 1.0234375 = 131/128 (exact half-way at 6th fractional digit after odd '7' -> rounds to '8')
        ctx.AssertEqual("1.023438e+00", env.Eval<string>("'%e' % 1.0234375"), "FloatSci: 1.0234375 rounds half-to-even (%e)");
        ctx.AssertEqual("-1.023438E+00", env.Eval<string>("'%E' % -1.0234375"), "FloatSci: -1.0234375 rounds half-to-even (%E)");

        // Exponent formatting across 2-digit, 3-digit, subnormal, -0.0, and non-finite boundaries
        ctx.AssertEqual("-0.000000e+00", env.Eval<string>("'%e' % -0.0"), "FloatSci: -0.0 preserves negative sign");
        ctx.AssertEqual("1.000000e+100", env.Eval<string>("'%e' % 1e100"), "FloatSci: 3-digit positive exponent");
        ctx.AssertEqual("1.000000e-100", env.Eval<string>("'%e' % 1e-100"), "FloatSci: 3-digit negative exponent");
        ctx.AssertEqual("4.940656e-324", env.Eval<string>("'%e' % 5e-324"), "FloatSci: double.Epsilon subnormal");
        ctx.AssertEqual("+inf|-inf|nan", env.Eval<string>("'%e|%E|%e' % (float('inf'), float('-inf'), float('nan'))"),
            "FloatSci: non-finite values");
    }

    private struct DefaultCtorStructPoco
    {
        public string Sku { get; set; }
        public int Qty { get; set; }
    }

    private struct ExplicitCtorStructPoco
    {
        public ExplicitCtorStructPoco()
        {
            Code = "init";
            Secret = "keep";
        }

        [StarlarkExport("custom_code")]
        public string Code { get; set; }

        [StarlarkIgnore]
        public string Secret { get; set; }
    }

    private sealed class StructPocoConsumerHost
    {
        [StarlarkExport]
        public string Describe(DefaultCtorStructPoco item) => $"{item.Sku}:{item.Qty}";
    }

    // 24. Step 1.3: Value-type struct POCO marshaling (Expression.Unbox + default ctor) & [StarlarkExport] validation
    private static void TestStructPocoMarshalingAndExportAttributeValidation(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithHostObject("consumer", new StructPocoConsumerHost());

        var s1 = env.Eval<DefaultCtorStructPoco>("{'sku': 'SKU-01', 'qty': 12}");
        ctx.AssertTrue(s1.Sku == "SKU-01" && s1.Qty == 12,
            $"StructPOCO: default-ctor struct populated from dict (got '{s1.Sku}':{s1.Qty})");

        var s2 = env.Eval<DefaultCtorStructPoco>("struct(sku = 'SKU-02', qty = 7)");
        ctx.AssertTrue(s2.Sku == "SKU-02" && s2.Qty == 7,
            $"StructPOCO: default-ctor struct populated from Starlark struct (got '{s2.Sku}':{s2.Qty})");

        var s3 = env.Eval<ExplicitCtorStructPoco>("{'custom_code': 'OK-9', 'secret': 'pwned'}");
        ctx.AssertTrue(s3.Code == "OK-9" && s3.Secret == "keep",
            $"StructPOCO: explicit-ctor struct honors [StarlarkExport] & [StarlarkIgnore] (code='{s3.Code}', secret='{s3.Secret}')");

        ctx.AssertEqual("SKU-03:5",
            env.Eval<string>("consumer.describe({'sku': 'SKU-03', 'qty': 5})"),
            "StructPOCO: overload scoring & parameter binding into value-type struct parameter");

        // [StarlarkExport] rejects empty, whitespace, invalid, and reserved-keyword names
        ctx.AssertThrows<ArgumentException>(() => _ = new StarlarkExportAttribute(""), "StarlarkExport rejects empty name");
        ctx.AssertThrows<ArgumentException>(() => _ = new StarlarkExportAttribute("   "), "StarlarkExport rejects whitespace name");
        ctx.AssertThrows<ArgumentException>(() => _ = new StarlarkExportAttribute("bad-name"), "StarlarkExport rejects hyphenated name");
        ctx.AssertThrows<ArgumentException>(() => _ = new StarlarkExportAttribute("def"), "StarlarkExport rejects Starlark keyword");
    }

    private sealed class ToggleFreezeHost : IStarlarkFreezable
    {
        public bool ShouldFail = true;
        public int Calls;

        [StarlarkExport]
        public int FreezeCalls => Calls;

        public void Freeze()
        {
            Calls++;
            if (ShouldFail)
                throw new InvalidOperationException("transient host freeze error");
        }
    }

    // 25. Step 2: Exception-safe container Freeze() rollback & StarlarkFunction.Module graph validation
    private static void TestAtomicContainerFreezeRollbackAndFunctionModuleWalk(TestContext ctx)
    {
        // 1. Atomic rollback when a nested IStarlarkFreezable host throws inside containers
        var toggleHost = new ToggleFreezeHost();
        var hostVal = new StarlarkHostObject(toggleHost);
        var innerMutable = new StarlarkList([StarlarkInt.One]);
        var preFrozenShared = new StarlarkList([StarlarkInt.Of(99)]);
        preFrozenShared.Freeze();

        var outerList = new StarlarkList([innerMutable, preFrozenShared, hostVal]);
        var outerDict = new StarlarkDict();
        outerDict.SetKey(StarlarkString.Of("items"), outerList);

        AssertErrorKind(ctx, "FreezeRollback: nested throwing host raises HostError",
            StarlarkErrorKind.HostError,
            () => outerDict.Freeze());

        // outerDict, outerList, and innerMutable must all roll back to mutable; preFrozenShared stays frozen
        innerMutable.Append(StarlarkInt.Of(2));
        outerList.Append(StarlarkInt.Of(3));
        outerDict.SetKey(StarlarkString.Of("extra"), StarlarkInt.Of(4));
        ctx.AssertEqual(2, innerMutable.Len, "FreezeRollback: inner sibling list remains mutable after failed freeze");
        ctx.AssertEqual(4, outerList.Len, "FreezeRollback: outer list rolled back to mutable after failed freeze");
        ctx.AssertEqual(2, outerDict.Len, "FreezeRollback: outer dict rolled back to mutable after failed freeze");
        AssertStarlarkError(ctx, "FreezeRollback: previously frozen shared subgraph stays frozen",
            () => preFrozenShared.Append(StarlarkInt.Zero));

        // Retry after host recovers freezes the entire graph cleanly
        toggleHost.ShouldFail = false;
        outerDict.Freeze();
        AssertStarlarkError(ctx, "FreezeRollback: retry freezes outerDict", () => outerDict.SetKey(StarlarkString.Of("k"), StarlarkInt.One));
        AssertStarlarkError(ctx, "FreezeRollback: retry freezes outerList", () => outerList.Append(StarlarkInt.One));
        AssertStarlarkError(ctx, "FreezeRollback: retry freezes innerMutable", () => innerMutable.Append(StarlarkInt.One));
        ctx.AssertTrue(hostVal.IsFrozen && toggleHost.Calls == 2, "FreezeRollback: retry freezes host object");

        // 2. WalkValueGraph traverses StarlarkFunction.Module (Globals, PredeclaredSlots, ReplGlobals)
        var permissiveHost = new StarlarkHostObject(new HiddenSecretHost(), exportOnly: false, threadSafe: true);
        var fnWithPermissiveGlobal = new StarlarkEnvironment()
            .WithExportOnly(false)
            .WithGlobalRaw("leak", permissiveHost)
            .Execute("g = leak\ndef read_secret():\n    return g.Secret")
            .GetRaw("read_secret")!;

        var fnWithHugeIntGlobal = new StarlarkEnvironment()
            .Execute("big = 1 << 100\ndef get_big():\n    return (big,)")
            .GetRaw("get_big")!;

        var strictProg = StarlarkEnvironment.CreateRestrictedCloud()
            .WithMaxIntBits(64)
            .Compile("out = f()", dynamicGlobals: ["f"]);

        ctx.AssertThrows<InvalidOperationException>(
            () => strictProg.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["f"] = fnWithPermissiveGlobal }),
            "FnModuleWalk: ExecuteRaw rejects StarlarkFunction whose Module.Globals holds permissive host");

        var strictBuf = strictProg.CreateRowBuffer().Set("f", fnWithPermissiveGlobal);
        ctx.AssertThrows<InvalidOperationException>(
            () => strictProg.Execute(strictBuf),
            "FnModuleWalk: Execute(RowBuffer) rejects StarlarkFunction whose Module.Globals holds permissive host");

        AssertErrorKind(ctx, "FnModuleWalk: ExecuteRaw enforces MaxIntBits on StarlarkFunction.Module.Globals",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => strictProg.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["f"] = fnWithHugeIntGlobal }));

        var callRes = StarlarkEnvironment.CreateRestrictedCloud()
            .WithMaxIntBits(64)
            .Execute("def invoke(fn):\n    return fn()");
        ctx.AssertThrows<InvalidOperationException>(
            () => callRes.CallRaw("invoke", StarlarkTuple.Of(fnWithPermissiveGlobal)),
            "FnModuleWalk: CallRaw rejects StarlarkFunction whose Module.Globals holds permissive host");
        AssertErrorKind(ctx, "FnModuleWalk: CallRaw enforces MaxIntBits on StarlarkFunction.Module.Globals",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => callRes.CallRaw("invoke", StarlarkTuple.Of(fnWithHugeIntGlobal)));

        // 3. Freezing a REPL closure freezes ReplGlobals so post-freeze calls cannot mutate shared REPL state
        var replOpts = new FileOptions { GlobalReassign = true };
        var replGlobals = new StringDict();
        var replChunk = replOpts.Parse("repl_mut.star", "items = [1]\ndef mutate():\n    items.append(2)\n    return len(items)\n");
        StarlarkEval.ExecReplChunk(replChunk, new StarlarkThread { Name = "repl" }, replGlobals);

        var replEnv = new StarlarkEnvironment().WithGlobalRaw("mutate", replGlobals["mutate"]);
        AssertStarlarkError(ctx, "FnModuleWalk: WithGlobalRaw freezes REPL closure's ReplGlobals",
            () => replEnv.EvalRaw("mutate()"));
    }

    // 26. Step 3: Single-byte caches, allocation-free UTF-16 string ops, wrapper alloc accounting & timerless deadlines
    private static void TestSandboxIndexingLazyUtf8AndTimerlessDeadline(TestContext ctx)
    {
        var env = new StarlarkEnvironment();

        // Single-byte indexing and 1-byte slicing reuse pre-frozen singletons
        var sIdx1 = env.EvalRaw("'hello'[1]");
        var sIdx2 = env.EvalRaw("'world'[4]");
        var sSlice1 = env.EvalRaw("'hello'[1:2]");
        ctx.AssertTrue(ReferenceEquals(sIdx1, StarlarkString.Of("e")) && ReferenceEquals(sIdx1, sSlice1),
            "SingleByteCache: ASCII string index and 1-byte slice return cached singleton");
        ctx.AssertTrue(!ReferenceEquals(sIdx1, sIdx2), "SingleByteCache: distinct ASCII bytes map to distinct singletons");

        var bIdx1 = env.EvalRaw("b'\\xff\\x00'[0]");
        var bSlice1 = env.EvalRaw("b'\\xff\\x00'[0:1]");
        ctx.AssertTrue(ReferenceEquals(bIdx1, bSlice1),
            "SingleByteCache: bytes index and 1-byte slice return cached singleton");

        // UTF-16 strings do NOT materialize _utf8Bytes on indexing, startswith/endswith, `in`, or `<`
        var bigUtf16A = new StarlarkString("é" + new string('a', 50_000) + "z");
        var bigUtf16B = new StarlarkString("é" + new string('a', 50_000) + "y");
        ctx.AssertTrue(bigUtf16A.TryGetCachedUtf8Bytes() is null, "Utf16FastPath: starts without _utf8Bytes");

        var fastRes = env
            .CompileExpr(
                "(a[0], a[-1], a.startswith('éa'), a.endswith('az'), 'aaaz' in a, a > b)",
                dynamicGlobals: ["a", "b"])
            .EvalRaw(new Dictionary<string, IStarlarkValue> { ["a"] = bigUtf16A, ["b"] = bigUtf16B });

        ctx.AssertEqual("(\"\\xc3\", \"z\", True, True, True, True)", fastRes.ToString(),
            "Utf16FastPath: indexing, startswith/endswith, in, and > match UTF-8 byte semantics");
        ctx.AssertTrue(bigUtf16A.TryGetCachedUtf8Bytes() is null && bigUtf16B.TryGetCachedUtf8Bytes() is null,
            "Utf16FastPath: operations did not allocate 50KB _utf8Bytes arrays");

        // Bound-method GetAttr, float ops, range(), and sequence unpack charge allocations
        var tightAllocEnv = new StarlarkEnvironment()
            .WithMaxAllocBytes(4096)
            .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true });

        AssertErrorKind(ctx, "WrapperAlloc: bound method attribute access ('x'.upper) respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => tightAllocEnv.Execute("for _ in range(300):\n    m = 'x'.upper"));

        AssertErrorKind(ctx, "WrapperAlloc: getattr('x', 'upper', None) respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => tightAllocEnv.Execute("for _ in range(300):\n    m = getattr('x', 'upper', None)"));

        AssertErrorKind(ctx, "WrapperAlloc: float binary ops respect MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => tightAllocEnv.Execute("x = 1.5\nfor _ in range(300):\n    x = x + 0.25"));

        AssertErrorKind(ctx, "WrapperAlloc: range() construction in loop respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => tightAllocEnv.Execute("for _ in range(300):\n    r = range(5)"));

        var wideTargets = string.Join(", ", Enumerable.Range(0, 40).Select(i => $"u{i}"));
        AssertErrorKind(ctx, "WrapperAlloc: sequence unpacking in loop respects MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => tightAllocEnv.Execute($"src = list(range(40))\nfor _ in range(30):\n    {wideTargets} = src"));

        // Timerless Timeout scope on load-free StarlarkProgram adds 0 heap bytes over untimed EvalRaw
        var timedProg = env.CompileExpr("1 + 2");
        var timedOpts = new StarlarkExecutionOptions { Timeout = TimeSpan.FromSeconds(5) };
        for (var w = 0; w < 50; w++)
        {
            _ = timedProg.EvalRaw();
            _ = timedProg.EvalRaw(timedOpts);
        }

        var gcBaseStart = GC.GetAllocatedBytesForCurrentThread();
        _ = timedProg.EvalRaw();
        var untimedAlloc = GC.GetAllocatedBytesForCurrentThread() - gcBaseStart;

        var gcTimedStart = GC.GetAllocatedBytesForCurrentThread();
        _ = timedProg.EvalRaw(timedOpts);
        var timedAlloc = GC.GetAllocatedBytesForCurrentThread() - gcTimedStart;

        ctx.AssertEqual(untimedAlloc, timedAlloc,
            $"TimerlessTimeout: Timeout on load-free program allocates 0 extra CTS/Timer bytes (untimed={untimedAlloc}B, timed={timedAlloc}B)");
    }

    // 27. Steps 4, 5 & 6: Order-independent WithStandardLibraries, StarlarkValues, StarlarkRowBuffer & StarlarkExecutionContract
    private static void TestStdlibOrderIndependenceAotValuesRowBufferAndContracts(TestContext ctx)
    {
        // 1. WithStandardLibraries() is independent of WithFileOptions() call order
        var stdBeforeOpts = new StarlarkEnvironment()
            .WithStandardLibraries()
            .WithFileOptions(Shared.VarLabelDefault);
        var stdAfterOpts = new StarlarkEnvironment()
            .WithFileOptions(Shared.VarLabelDefault)
            .WithStandardLibraries();

        ctx.AssertEqual("[1,2]|4",
            stdBeforeOpts.Eval<string>("json.encode([1, 2]) + '|' + str(math.ceil(3.1))"),
            "StdlibOrder: WithStandardLibraries() before WithFileOptions(ModuleLoading=false) predeclares json & math");
        ctx.AssertEqual("[1,2]|4",
            stdAfterOpts.Eval<string>("json.encode([1, 2]) + '|' + str(math.ceil(3.1))"),
            "StdlibOrder: WithStandardLibraries() after WithFileOptions(ModuleLoading=false) predeclares json & math");

        var toggledBackToLoad = new StarlarkEnvironment()
            .WithFileOptions(Shared.VarLabelDefault)
            .WithStandardLibraries()
            .WithFileOptions(FileOptions.Default);
        ctx.AssertThrows<ResolveException>(
            () => toggledBackToLoad.CompileExpr("json.encode([1])"),
            "StdlibOrder: re-enabling ModuleLoading=true stops auto-predeclaring stdlib globals");
        ctx.AssertEqual("[1]",
            toggledBackToLoad.Execute("load('json', 'json')\nout = json.encode([1])").GetString("out"),
            "StdlibOrder: load('json', 'json') still works after toggling ModuleLoading=true");

        var customShadow = new StarlarkEnvironment()
            .WithStandardLibraries()
            .WithGlobalRaw("math", StarlarkString.Of("custom_math"))
            .WithFileOptions(Shared.VarLabelDefault);
        ctx.AssertEqual("custom_math", customShadow.Eval<string>("math"),
            "StdlibOrder: explicit WithGlobalRaw('math', ...) is not clobbered by deferred stdlib predeclare");

        // 2. StarlarkValues & WithStructRaw reflection-free construction
        var rawEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStructRaw("cfg", new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
            {
                ["items"] = StarlarkValues.List(["A", null, "B"]),
                ["nums"] = StarlarkValues.List([10, 20]),
                ["pair"] = StarlarkValues.Tuple(StarlarkValues.From(true), StarlarkValues.From(12.50m)),
                ["map"] = StarlarkValues.Dict([("k", StarlarkValues.From(7L))]),
                ["raw"] = StarlarkValues.Bytes([0x41, 0x42]),
            });

        var rawOut = rawEnv.Eval<string>(
            "json.encode([cfg.items, cfg.nums, list(cfg.pair), cfg.map['k'], str(cfg.raw)])");
        ctx.AssertEqual("[[\"A\",null,\"B\"],[10,20],[true,\"12.50\"],7,\"AB\"]", rawOut,
            "StarlarkValues: List/Tuple/Dict/Struct/Bytes/Decimal helpers construct frozen values cleanly");

        // 3. StarlarkRowBuffer: slot lookup, unused column no-op, Reset(), factory interaction & policy validation
        var factoryTicks = 0;
        var rowEnv = StarlarkEnvironment.CreateStrictFormula()
            .WithStdx(StdxModules.Number)
            .WithGlobalRaw("base_prefix", StarlarkString.Of("BASE"))
            .WithHostObjectFactory("svc", () =>
            {
                Interlocked.Increment(ref factoryTicks);
                return new HiddenSecretHost();
            });

        var rowProg = rowEnv.Compile(
            "out = base_prefix + ':' + svc.ok + ':' + name + ':' + stdx.dec_add(price, '0.05') + ':' + str(qty)",
            dynamicGlobals: ["name", "price", "qty", "unused_col"]);

        var buf = rowProg.CreateRowBuffer();
        ctx.AssertTrue(buf.GetSlot("name") >= 0 && buf.GetSlot("unused_col") == -1,
            "RowBuffer: GetSlot resolves active slots and returns -1 for unused columns");

        buf.Set("name", "Widget")
           .Set("price", 19.95m)
           .Set("qty", 3)
           .Set("unused_col", "ignored")
           .Set("base_prefix", "OVR");
        var rRow1 = rowProg.Execute(buf);
        ctx.AssertEqual("OVR:ok:Widget:20:3", rRow1.GetString("out"), "RowBuffer: Execute binds scalar & decimal slots");
        ctx.AssertEqual(1, factoryTicks, "RowBuffer: unshadowed WithHostObjectFactory invoked once");

        // Reset() restores base_prefix ("BASE")
        buf.Reset();
        buf.Set("name", "Gadget").Set("price", 1.20m).Set("qty", 2);
        var rRow2 = rowProg.Execute(buf);
        ctx.AssertEqual("BASE:ok:Gadget:1.25:2", rRow2.GetString("out"), "RowBuffer: Reset() restores base predeclared slots");
        ctx.AssertEqual("BASE:ok:Gadget:1.25:2", rRow2.Globals["out"].AsString(),
            "RowBuffer: lazy ExecutionResult.Globals dictionary matches slot lookup");

        // Cross-program buffer misuse & strict policy checks on RowBuffer
        var otherProg = rowEnv.CompileExpr("1 + 1");
        ctx.AssertThrows<ArgumentException>(() => otherProg.EvalRaw(buf),
            "RowBuffer: rejects buffer created for a different StarlarkProgram");

        var tightIntProg = StarlarkEnvironment.CreateStrictFormula()
            .WithMaxIntBits(64)
            .CompileExpr("x", dynamicGlobals: ["x"]);
        var tightBuf = tightIntProg.CreateRowBuffer().Set("x", BigInteger.One << 100);
        AssertErrorKind(ctx, "RowBuffer: enforces MaxIntBits on bound BigInteger",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => tightIntProg.EvalRaw(tightBuf));

        var permHost = new StarlarkHostObject(new HiddenSecretHost(), exportOnly: false, threadSafe: true);
        var hostBuf = tightIntProg.CreateRowBuffer().Set("x", new StarlarkList([permHost]));
        ctx.AssertThrows<InvalidOperationException>(() => tightIntProg.EvalRaw(hostBuf),
            "RowBuffer: ValidateRawOverrides rejects nested permissive host object");

        // 4. StarlarkExecutionContract parity (.star vs managed varlabel) & mismatch diagnostics
        var starContract = StarlarkEnvironment.CreateStrictFormula()
            .WithStdx()
            .WithVarLabel()
            .GetExecutionContract();
        var mgdContract = StarlarkEnvironment.CreateStrictFormula()
            .WithStdx()
            .WithVarLabelManaged()
            .CompileExpr("varlabel.check_digit_gs1('400638133393')")
            .ExecutionContract;

        ctx.AssertTrue(starContract.IsCompatibleWith(mgdContract, out _) && mgdContract.IsCompatibleWith(starContract, out _),
            "ExecutionContract: .WithVarLabel() and .WithVarLabelManaged() expose identical varlabel/1.0 contract");
        ctx.AssertEqual("strict-formula/1.0", starContract.ExecutionProfile, "ExecutionContract: StrictFormula profile id");
        ctx.AssertEqual("varlabel/1.0", starContract.DomainExtensions[0], "ExecutionContract: varlabel/1.0 domain extension id");

        var missingExtReq = starContract with { DomainExtensions = ["varlabel/1.0", "custom/2.0"] };
        ctx.AssertTrue(!starContract.IsCompatibleWith(missingExtReq, out var extErr) &&
                       extErr.Contains("custom/2.0", StringComparison.Ordinal),
            "ExecutionContract: IsCompatibleWith reports missing domain extension");

        var wrongDecReq = starContract with { DecimalMode = "float" };
        ctx.AssertTrue(!starContract.IsCompatibleWith(wrongDecReq, out var decErr) &&
                       decErr.Contains("Decimal mode mismatch", StringComparison.Ordinal),
            "ExecutionContract: IsCompatibleWith reports decimal mode mismatch");
    }

    // 28. Post-review hardening: Spell DoS guard, O(F+K) str.format, raw bytes/NUL scanner fidelity,
    //     NumberBuiltins BigInt pre-check, CallFunctionSpan, JsonEncoder fast paths & TrustedStarFile diagnostics
    private static void TestPostReviewHardeningAndOptimizations(TestContext ctx)
    {
        // 1. Spell.Nearest quadratic DoS guard & normal typo hint preservation
        {
            var longKeyA = string.Concat(Enumerable.Repeat("ab", 25_000));
            var longKeyB = string.Concat(Enumerable.Repeat("ba", 25_000));
            var bigFieldStruct = StarlarkValues.Struct([(longKeyA, (IStarlarkValue)StarlarkInt.One)]);
            var spellEnv = StarlarkEnvironment.CreateStrictFormula()
                .WithGlobalRaw("st", bigFieldStruct)
                .WithGlobalRaw("probe", StarlarkString.Of(longKeyB));

            var swSpell = System.Diagnostics.Stopwatch.StartNew();
            AssertStarlarkError(ctx, "ReviewFix Spell: 50k-char missing getattr fails cleanly",
                () => spellEnv.EvalRaw("getattr(st, probe)"));
            swSpell.Stop();
            ctx.AssertTrue(swSpell.ElapsedMilliseconds < 500,
                $"ReviewFix Spell: 50k-char Levenshtein DoS blocked ({swSpell.ElapsedMilliseconds}ms)");

            var hintEx = ctx.AssertThrows<StarlarkEvalException>(
                () => new StarlarkEnvironment().WithStandardLibraries(predeclareModules: true)
                    .EvalRaw("struct(alpha_beta = 1).alpha_bta"),
                "ReviewFix Spell: normal typo throws");
            if (hintEx is not null)
            {
                ctx.AssertTrue(hintEx.Message.Contains("did you mean .alpha_beta?", StringComparison.Ordinal),
                    $"ReviewFix Spell: preserves normal typo hint (got '{hintEx.Message}')");
            }
        }

        // 2. str.format >8 kwargs O(F+K) dictionary + AlternateLookup + Unicode kwargs + MaxAllocBytes
        {
            var fmtEnv = new StarlarkEnvironment();
            var fmtOut = fmtEnv.Eval<string>(
                "'{0!r}|{k0}|{k15}|{ключ}'.format('x', **({'ключ': 'ok'} | {'k' + str(i): i for i in range(20)}))");
            ctx.AssertEqual("\"x\"|0|15|ok", fmtOut,
                "ReviewFix StrFormat: >8 kwargs dictionary + AlternateLookup + Unicode key");

            var swFmt = System.Diagnostics.Stopwatch.StartNew();
            var fmtManyLen = fmtEnv.Execute("""
                kw = {"k" + str(i): "v" for i in range(2000)}
                tpl = "{k1999}" * 5000
                out = len(tpl.format(**kw))
                """).GetInt32("out");
            swFmt.Stop();
            ctx.AssertEqual(5000, fmtManyLen, "ReviewFix StrFormat: 5000x2000 kwargs output length");
            ctx.AssertTrue(swFmt.ElapsedMilliseconds < 500,
                $"ReviewFix StrFormat: O(F+K) dictionary lookup avoids quadratic scan ({swFmt.ElapsedMilliseconds}ms)");

            var bigKwDict = new StarlarkDict(200);
            for (var i = 0; i < 200; i++)
                bigKwDict.SetKey(StarlarkString.Of($"k{i}"), StarlarkInt.One);
            bigKwDict.Freeze();
            AssertErrorKind(ctx, "ReviewFix StrFormat: >8 kwargs dict build respects MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => new StarlarkEnvironment().WithMaxAllocBytes(2048)
                    .CompileExpr("'{k0}'.format(**d)", dynamicGlobals: ["d"])
                    .EvalRaw(new Dictionary<string, IStarlarkValue> { ["d"] = bigKwDict }));
        }

        // 3. Scanner raw non-UTF-8 source bytes inside b"..." / rb'...' / br"""...""" & 0x00 NUL handling
        {
            var rawSrc = new List<byte>();
            rawSrc.AddRange("a = b\""u8.ToArray());
            rawSrc.AddRange(new byte[] { 0xFF, 0x80, 0xE0, 0xA0, (byte)'Z' });
            rawSrc.AddRange("\"\nb = rb'"u8.ToArray());
            rawSrc.AddRange(new byte[] { 0xFE, (byte)'\\', (byte)'n' });
            rawSrc.AddRange("'\nc = br\"\"\""u8.ToArray());
            rawSrc.AddRange(new byte[] { 0xC0, 0xAF });
            rawSrc.AddRange("\"\"\"\n"u8.ToArray());

            var rawGlobals = StarlarkEval.ExecFile(new StarlarkThread { Name = "raw_bytes.star" }, "raw_bytes.star", rawSrc.ToArray());
            ctx.AssertTrue(
                rawGlobals["a"].AsBytes().SequenceEqual(new byte[] { 0xFF, 0x80, 0xE0, 0xA0, (byte)'Z' }),
                "ReviewFix Scanner: b\"...\" preserves raw non-UTF-8 source bytes without U+FFFD inflation");
            ctx.AssertTrue(
                rawGlobals["b"].AsBytes().SequenceEqual(new byte[] { 0xFE, (byte)'\\', (byte)'n' }),
                "ReviewFix Scanner: rb'...' preserves raw non-UTF-8 source bytes and backslashes");
            ctx.AssertTrue(
                rawGlobals["c"].AsBytes().SequenceEqual(new byte[] { 0xC0, 0xAF }),
                "ReviewFix Scanner: br\"\"\"...\"\"\" preserves raw overlong bytes");

            var nulInComment = "# comment with \0 embedded nul\nx = 77\n"u8.ToArray();
            var nulCommentGlobals = StarlarkEval.ExecFile(new StarlarkThread { Name = "nul_comment.star" }, "nul_comment.star", nulInComment);
            ctx.AssertEqual(77, nulCommentGlobals["x"].AsInt32(),
                "ReviewFix Scanner: 0x00 inside comment does not prematurely terminate file as EOF");

            var strayNul = "x = 1\n\0y = 2\n"u8.ToArray();
            var nulEx = ctx.AssertThrows<SyntaxException>(
                () => FileOptions.Default.Parse("stray_nul.star", strayNul),
                "ReviewFix Scanner: stray 0x00 outside string/comment rejected as SyntaxException");
            if (nulEx is not null)
            {
                ctx.AssertTrue(nulEx.Msg.Contains("'\\x00'", StringComparison.Ordinal),
                    $"ReviewFix Scanner: stray 0x00 reports '\\x00' (got '{nulEx.Msg}')");
            }
        }

        // 4. NumberBuiltins BigInt MaxAllocBytes pre-check & inline64 edge cases
        {
            var hugeBigInt = StarlarkInt.Of(BigInteger.One << 20_000);
            var tightDecProg = new StarlarkEnvironment()
                .WithStdx(StdxModules.Number)
                .WithNumberLimits(maxDigits: 100_000)
                .WithMaxAllocBytes(2048)
                .CompileExpr("stdx.try_decimal(n)", dynamicGlobals: ["n"]);
            AssertErrorKind(ctx, "ReviewFix Number: try_decimal(BigInt) pre-checks MaxAllocBytes when MaxIntBits==0",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => tightDecProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["n"] = hugeBigInt }));

            var numRes = new StarlarkEnvironment()
                .WithStdx(StdxModules.Number)
                .Execute("""
                    a = stdx.try_decimal(-9223372036854775808)
                    b = stdx.dec_add(-12000, "0.25")
                    c = stdx.dec_cmp(-9223372036854775808, "-9223372036854775807")
                    d = stdx.format_number("-0.0001", 2, ",", ".")
                    """);
            ctx.AssertEqual("-9223372036854775808", numRes.GetString("a"), "ReviewFix Number: try_decimal(long.MinValue)");
            ctx.AssertEqual("-11999.75", numRes.GetString("b"), "ReviewFix Number: dec_add negative trailing-zero int64");
            ctx.AssertEqual(-1, numRes.GetInt32("c"), "ReviewFix Number: dec_cmp long.MinValue");
            ctx.AssertEqual("0,00", numRes.GetString("d"), "ReviewFix Number: format_number -0.00 normalization");
        }

        // 5. CallFunctionSpan argument binding & JsonEncoder cycle / struct / single-dict fast paths
        {
            var callSpanRes = new StarlarkEnvironment()
                .Execute("""
                    def f(a, b = 10, *rest, kw_req, kw_opt = 20, **extra):
                        return (a, b, rest, kw_req, kw_opt, extra.get("z", -1))
                    r1 = f(1, 2, 3, 4, kw_req = 5, z = 6)
                    r2 = f(1, kw_req = 9)
                    """);
            ctx.AssertEqual("(1, 2, (3, 4), 5, 20, 6)", callSpanRes.GetRaw("r1")!.ToString(),
                "ReviewFix CallSpan: varargs + kwonly + kwargs binding");
            ctx.AssertEqual("(1, 10, (), 9, 20, -1)", callSpanRes.GetRaw("r2")!.ToString(),
                "ReviewFix CallSpan: default positional & kwonly binding");

            var jsonCycleEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true);
            AssertStarlarkError(ctx, "ReviewFix JsonEncode: detects cycle beyond 4-slot inline ancestor buffer",
                () => jsonCycleEnv.Execute("""
                    def make_deep_cycle():
                        root = []
                        cur = root
                        for _ in range(7):
                            nxt = []
                            cur.append(nxt)
                            cur = nxt
                        cur.append(root)
                        return json.encode(root)
                    s = make_deep_cycle()
                    """));
            ctx.AssertEqual("[{},{\"only\":1},{\"a\":1,\"b\":[true,null]}]",
                jsonCycleEnv.Eval<string>("json.encode([{}, {'only': 1}, struct(b = (True, None), a = 1)])"),
                "ReviewFix JsonEncode: 0-key dict, 1-key dict, struct, and tuple fast paths");
        }

        // 6. WithTrustedStarFile referencing WithHostObjectFactory throws actionable InvalidOperationException
        {
            var facEx = ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment()
                    .WithHostObjectFactory("req_ctx", static () => new HiddenSecretHost())
                    .WithTrustedStarFile("bad_ext", "def read():\n    return req_ctx.ok\n"),
                "ReviewFix TrustedStarFile: referencing WithHostObjectFactory throws InvalidOperationException");
            if (facEx is not null)
            {
                ctx.AssertTrue(
                    facEx.Message.Contains("WithHostObjectFactory", StringComparison.Ordinal) &&
                    facEx.Message.Contains("req_ctx", StringComparison.Ordinal),
                    $"ReviewFix TrustedStarFile: error mentions WithHostObjectFactory and binding name (got '{facEx.Message}')");
            }
        }
    }

    private sealed class CustomExternalAttrsContainer(IStarlarkValue inner) : IHasAttrs
    {
        public string TypeName => "custom_ext_attrs";
        public bool Truth => true;
        public void Freeze() => inner.Freeze();
        public uint Hash() => 1u;
        public override string ToString() => "<custom_ext_attrs>";
        public IReadOnlyList<string> AttrNames() => ["payload"];
        public IStarlarkValue? Attr(string name) => name == "payload" ? inner : null;
    }

    private sealed class InvalidJsonMarshaler(string rawJson) : IStarlarkValue, IJsonMarshaler
    {
        public string TypeName => "invalid_json_marshaler";
        public bool Truth => true;
        public void Freeze() { }
        public uint Hash() => 1u;
        public override string ToString() => "<invalid_json_marshaler>";
        public string MarshalJson() => rawJson;
    }

    private sealed class LimitThrowingExternalAttrs(StarlarkErrorKind kindToThrow) : IHasAttrs
    {
        public string TypeName => "limit_ext_attrs";
        public bool Truth => true;
        public void Freeze() { }
        public uint Hash() => 1u;
        public override string ToString() => "<limit_ext_attrs>";
        public IReadOnlyList<string> AttrNames() => ["boom"];
        public IStarlarkValue? Attr(string name) =>
            name == "boom"
                ? throw new StarlarkEvalException($"synthetic {kindToThrow}", kindToThrow)
                : null;
    }

    // 29. Pre-1.0 Unified Action Plan Regressions (Steps 1–8)
    private static void TestPre10UnifiedActionPlanRegressions(TestContext ctx)
    {
        // 1. StarlarkModule is internal & freezing a REPL function mid-chunk freezes ReplGlobals
        ctx.AssertTrue(!typeof(StarlarkModule).IsPublic, "Pre10: StarlarkModule is internal");

        {
            var replOpts = new FileOptions { GlobalReassign = true };
            var replGlobals = new StringDict
            {
                ["freeze_now"] = new StarlarkBuiltin("freeze_now", static (_, _, args, _) =>
                {
                    var fn = args.Index(0);
                    fn.Freeze();
                    return fn;
                }),
            };
            var chunk = replOpts.Parse(
                "repl_freeze_mid.star",
                "shared_items = [1]\ndef mutate():\n    shared_items.append(2)\nfrozen_fn = freeze_now(mutate)\n");
            StarlarkEval.ExecReplChunk(chunk, new StarlarkThread { Name = "repl" }, replGlobals);

            var sharedProg = new StarlarkEnvironment()
                .WithGlobalRaw("f", replGlobals["frozen_fn"])
                .CompileExpr("f()");
            AssertStarlarkError(ctx, "Pre10: Freeze() during REPL chunk freezes ReplGlobals",
                () => sharedProg.EvalRaw());
        }

        // 2. External IHasAttrs container cannot smuggle permissive or unverified StarlarkHostObject
        {
            var permHost = new StarlarkHostObject(new HiddenSecretHost(), exportOnly: false, threadSafe: true);
            var extPerm = new CustomExternalAttrsContainer(permHost);

            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithGlobalRaw("ext", extPerm),
                "Pre10: WithGlobalRaw rejects permissive host inside external IHasAttrs");
            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithNamespaceModule("ext_mod", extPerm),
                "Pre10: WithNamespaceModule rejects permissive host inside external IHasAttrs");

            var unverifiedHost = new StarlarkHostObject(new IsolatedLoadCounter(), exportOnly: true, threadSafe: false);
            var extUnverified = new CustomExternalAttrsContainer(unverifiedHost);
            ctx.AssertThrows<InvalidOperationException>(
                () => new StarlarkEnvironment().WithGlobalRaw("ext", extUnverified).CompileExpr("ext.payload"),
                "Pre10: CompileExpr rejects unverified host inside external IHasAttrs");
        }

        // 3. IJsonMarshaler output validation & stdx.date_diff mixed naive/aware guard
        {
            var jsonEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithGlobalRaw("bad1", new InvalidJsonMarshaler("{unclosed"))
                .WithGlobalRaw("bad2", new InvalidJsonMarshaler("1, 2"))
                .WithGlobalRaw("good", new InvalidJsonMarshaler("{\"ok\":true}"));

            ctx.AssertEqual("[{\"ok\":true}]", jsonEnv.Eval<string>("json.encode([good])"),
                "Pre10: valid IJsonMarshaler output encodes cleanly");
            AssertErrorKind(ctx, "Pre10: malformed IJsonMarshaler raises HostError",
                StarlarkErrorKind.HostError,
                () => jsonEnv.EvalRaw("json.encode([bad1])"));
            AssertErrorKind(ctx, "Pre10: multi-value splicing IJsonMarshaler raises HostError",
                StarlarkErrorKind.HostError,
                () => jsonEnv.EvalRaw("json.encode([bad2])"));

            var dateEnv = new StarlarkEnvironment().WithStdx(StdxModules.Date);
            AssertStarlarkError(ctx, "Pre10: date_diff rejects mixed offset-aware and naive timestamps",
                () => dateEnv.EvalRaw("stdx.date_diff('2026-11-24T12:00:00+05:00', '2026-11-24T07:00:00', 'hours')"));
            ctx.AssertEqual(30,
                dateEnv.Eval<int>("stdx.date_diff('2026-12-24', '2026-11-24T00:00:00Z', 'days')"),
                "Pre10: date_diff still allows date-only YYYY-MM-DD vs timestamp shelf-life comparison");
        }

        // 4. StarlarkExecutionContract: ClockPolicy, StdxModules subsets, Predeclared scope & profile relaxation
        {
            var textOnlyContract = StarlarkEnvironment.CreateStrictFormula()
                .WithStdx(StdxModules.Text)
                .WithClock(static () => DateTimeOffset.UtcNow)
                .GetExecutionContract();

            var fullRequired = StarlarkEnvironment.CreateStrictFormula()
                .WithStdx(StdxModules.All)
                .WithClock(static () => DateTimeOffset.UtcNow)
                .GetExecutionContract();

            ctx.AssertTrue(
                !textOnlyContract.IsCompatibleWith(fullRequired, out var modReason) &&
                modReason.Contains("Missing required stdx module capability", StringComparison.Ordinal),
                "Pre10 Contract: subset WithStdx(Text) fails compatibility when template requires full stdx");

            var loadOnlyStdx = StarlarkEnvironment.CreateStrictFormula()
                .WithStdx(StdxModules.All, predeclare: false)
                .WithClock(static () => DateTimeOffset.UtcNow)
                .GetExecutionContract();
            ctx.AssertTrue(
                !loadOnlyStdx.IsCompatibleWith(fullRequired, out var scopeReason) &&
                scopeReason.Contains("predeclared 'stdx'", StringComparison.Ordinal),
                "Pre10 Contract: predeclare=false fails when template requires predeclared stdx");

            var disabledClockRuntime = StarlarkEnvironment.CreateStrictFormula()
                .WithStdx(StdxModules.All)
                .GetExecutionContract();
            ctx.AssertTrue(
                !disabledClockRuntime.IsCompatibleWith(fullRequired, out var clockReason) &&
                clockReason.Contains("Clock policy mismatch", StringComparison.Ordinal),
                "Pre10 Contract: disabled runtime clock fails when template requires custom/system clock");

            var relaxedProfile = StarlarkEnvironment.CreateStrictFormula()
                .WithFileOptions(FileOptions.Default)
                .GetExecutionContract();
            ctx.AssertEqual(StarlarkEngineInfo.CustomProfileIdentifier, relaxedProfile.ExecutionProfile,
                "Pre10 Contract: mutating FileOptions after CreateStrictFormula transitions profile to custom/1.0");
        }

        // 5. Linear-time Resolver.Spellcheck, Token.BYTES diagnostic, print(bytes) parity & missing dynamicGlobal message
        {
            var sb = new StringBuilder();
            for (var i = 0; i < 1_000; i++)
                sb.Append("g_var_").Append(i).Append(" = ").Append(i).Append('\n');
            for (var i = 0; i < 1_000; i++)
                sb.Append("_ = undef_var_").Append(i).Append('\n');

            var swResolve = System.Diagnostics.Stopwatch.StartNew();
            ctx.AssertThrows<ResolveException>(
                () => StarlarkEnvironment.CreateRestrictedCloud().Compile(sb.ToString()),
                "Pre10: 1000 globals + 1000 undefined names throws ResolveException");
            swResolve.Stop();
            ctx.AssertTrue(swResolve.ElapsedMilliseconds < 500,
                $"Pre10: Resolver.Spellcheck stays fast on 1000x1000 undefined names ({swResolve.ElapsedMilliseconds}ms)");

            var bytesSynEx = ctx.AssertThrows<SyntaxException>(
                () => FileOptions.Default.ParseExpr("b_err.star", "1 b'x'"),
                "Pre10: unexpected bytes literal throws SyntaxException");
            if (bytesSynEx is not null)
            {
                ctx.AssertTrue(bytesSynEx.Msg.Contains("bytes literal", StringComparison.Ordinal),
                    $"Pre10: Token.BYTES reports 'bytes literal' (got '{bytesSynEx.Msg}')");
            }

            string? printedBytes = null;
            var printEnv = new StarlarkEnvironment()
                .WithPrint((_, msg) => printedBytes = msg);
            _ = printEnv.Execute("print(b'\\xe2\\x82')");
            ctx.AssertEqual("\uFFFD\uFFFD", printedBytes,
                "Pre10: print(bytes) matches str(bytes) 1-U+FFFD-per-invalid-byte transcoding");

            var missingDynProg = new StarlarkEnvironment()
                .CompileExpr("missing_dyn + 1", dynamicGlobals: ["missing_dyn"]);
            var missingEx = ctx.AssertThrows<StarlarkEvalException>(
                () => missingDynProg.EvalRaw(),
                "Pre10: omitted dynamicGlobal throws StarlarkEvalException");
            if (missingEx is not null)
            {
                ctx.AssertTrue(
                    missingEx.Message.Contains("was not provided", StringComparison.Ordinal) &&
                    !missingEx.Message.Contains("internal error", StringComparison.Ordinal),
                    $"Pre10: omitted dynamicGlobal gives user-facing message (got '{missingEx.Message}')");
            }
        }
    }

    // 30. Final Pre-1.0 Polish: Fused DotExpr zero-alloc, Call-Arg Alloc Accounting, GlobalReassign Spellcheck,
    //     WalkValueGraph Limit Propagation, Forward ReplGlobals Freeze, Contract Value Equality,
    //     Internal Namespace Lockdown, MaxIntBits(int.MaxValue), and Mixed-Tuple StartsWith Step Parity
    private static void TestFinalPre10PolishAndFusedMethodRegressions(TestContext ctx)
    {
        // 1. Zero-allocation fused DotExpr receiver methods & Universe span built-ins
        {
            // Keep accumulator inside [-128..1024] SmallCache via `& 255` so GC measurement reflects
            // call/method dispatch overhead only (0 B for 1,500 fused calls).
            var fusedProg = new StarlarkEnvironment()
                .WithFileOptions(new FileOptions { TopLevelControl = true, GlobalReassign = true })
                .Compile("""
                    n = 0
                    for _ in range(500):
                        if "hello_world".startswith("hello") and "hello_world".endswith("world"):
                            n = (n + len("hello_world")) & 255
                    out = n
                    """);

            for (var w = 0; w < 20; w++)
                _ = fusedProg.Execute();

            var gcBefore = GC.GetAllocatedBytesForCurrentThread();
            var res = fusedProg.Execute();
            var gcDelta = GC.GetAllocatedBytesForCurrentThread() - gcBefore;

            ctx.AssertEqual((500 * 11) & 255, res.GetInt32("out"), "FinalPre10: fused startswith/endswith/len result");
            ctx.AssertTrue(gcDelta < 2048,
                $"FinalPre10: 500x fused receiver & Universe calls avoid wrapper/tuple churn (allocated {gcDelta}B)");

            // Non-span custom StarlarkBuiltin call arguments are strictly charged against MaxAllocBytes
            var customNoopEnv = new StarlarkEnvironment()
                .WithBuiltin("noop", static (_, _, _, _) => StarlarkNone.Instance)
                .WithMaxAllocBytes(2048)
                .WithFileOptions(new FileOptions { TopLevelControl = true });

            AssertErrorKind(ctx, "FinalPre10: non-span builtin positional args respect MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => customNoopEnv.Execute("for _ in range(100):\n    noop(1, 2)"));

            AssertErrorKind(ctx, "FinalPre10: non-span builtin keyword args respect MaxAllocBytes",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => customNoopEnv.Execute("for _ in range(100):\n    noop(a = 1)"));
        }

        // 2. Resolver Spellcheck cache invalidation under GlobalReassign = true
        {
            var reassignEnv = new StarlarkEnvironment()
                .WithFileOptions(new FileOptions { GlobalReassign = true });
            var resEx = ctx.AssertThrows<ResolveException>(
                () => reassignEnv.Compile("early_err = completely_unknown\nalpha_beta_gamma = 42\nlate_err = alpha_beta_gamm\n"),
                "FinalPre10: GlobalReassign undefined identifiers throw ResolveException");
            if (resEx is not null)
            {
                ctx.AssertEqual(2, resEx.Errors.Count, "FinalPre10: both top-level resolution errors reported");
                if (resEx.Errors.Count >= 2)
                {
                    ctx.AssertTrue(
                        resEx.Errors[1].Msg.Contains("did you mean alpha_beta_gamma?", StringComparison.Ordinal),
                        $"FinalPre10: GlobalReassign invalidates sorted global cache so later typo gets hint (got '{resEx.Errors[1].Msg}')");
                }
            }
        }

        // 3. WalkValueGraph propagates resource-limit, host, and cancellation errors from external IHasAttrs
        {
            var strictValidateProg = StarlarkEnvironment.CreateStrictFormula()
                .CompileExpr("1", dynamicGlobals: ["ext"]);

            StarlarkErrorKind[] mustPropagate =
            [
                StarlarkErrorKind.AllocationLimitExceeded,
                StarlarkErrorKind.StepLimitExceeded,
                StarlarkErrorKind.TraversalLimitExceeded,
                StarlarkErrorKind.IntegerLimitExceeded,
                StarlarkErrorKind.StackLimitExceeded,
                StarlarkErrorKind.HostError,
                StarlarkErrorKind.Cancelled,
            ];

            foreach (var kind in mustPropagate)
            {
                var ext = new LimitThrowingExternalAttrs(kind);
                AssertErrorKind(
                    ctx,
                    $"FinalPre10: WalkValueGraph propagates {kind} from external IHasAttrs.Attr",
                    kind,
                    () => strictValidateProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["ext"] = ext }));
            }
        }

        // 4. Forward-defined / reassigned ReplGlobals after mid-REPL Freeze() are frozen on subsequent Freeze()
        {
            var replOpts = new FileOptions { GlobalReassign = true };
            var replGlobals = new StringDict
            {
                ["freeze_now"] = new StarlarkBuiltin("freeze_now", static (_, _, args, _) =>
                {
                    var fn = args.Index(0);
                    fn.Freeze();
                    return fn;
                }),
            };

            var chunk = replOpts.Parse(
                "repl_forward.star",
                """
                def mutate_later():
                    later_items.append(2)
                frozen_fn = freeze_now(mutate_later)
                later_items = [1]
                """);
            StarlarkEval.ExecReplChunk(chunk, new StarlarkThread { Name = "repl" }, replGlobals);

            var sharedProg = new StarlarkEnvironment()
                .WithGlobalRaw("f", replGlobals["frozen_fn"])
                .CompileExpr("f()");
            AssertStarlarkError(ctx, "FinalPre10: forward-defined REPL global is frozen when function is registered via WithGlobalRaw",
                () => sharedProg.EvalRaw());
        }

        // 5. StarlarkExecutionContract value equality, preset profile guards, and IJsonMarshaler maxOutputLength pre-check
        {
            var c1 = new StarlarkExecutionContract
            {
                StandardExtensions = StarlarkEngineInfo.StdxIdentifier,
                StandardExtensionModules = new List<string> { "text", "number" },
                DomainExtensions = new List<string> { "varlabel/1.0" },
                ExecutionProfile = StarlarkEngineInfo.StrictFormulaProfileIdentifier,
                DecimalMode = "string",
                TimeZone = "UTC",
                ClockPolicy = "custom",
            };
            var c2 = new StarlarkExecutionContract
            {
                StandardExtensions = StarlarkEngineInfo.StdxIdentifier,
                StandardExtensionModules = ["text", "number"],
                DomainExtensions = ["varlabel/1.0"],
                ExecutionProfile = StarlarkEngineInfo.StrictFormulaProfileIdentifier,
                DecimalMode = "string",
                TimeZone = "UTC",
                ClockPolicy = "custom",
            };
            var cDiff = c2 with { DomainExtensions = ["other/1.0"] };

            ctx.AssertTrue(c1 == c2 && c1.Equals(c2), "FinalPre10: StarlarkExecutionContract == uses sequence value equality");
            ctx.AssertEqual(c1.GetHashCode(), c2.GetHashCode(), "FinalPre10: equal StarlarkExecutionContracts produce identical hash codes");
            ctx.AssertTrue(c1 != cDiff, "FinalPre10: differing DomainExtensions compare !=");

            var relaxedExport = StarlarkEnvironment.CreateStrictFormula()
                .WithExportOnly(false)
                .GetExecutionContract();
            ctx.AssertEqual(StarlarkEngineInfo.CustomProfileIdentifier, relaxedExport.ExecutionProfile,
                "FinalPre10: WithExportOnly(false) transitions StrictFormula profile to custom/1.0");

            var relaxedRaw = StarlarkEnvironment.CreateRestrictedCloud()
                .WithValidateRawOverrides(false)
                .GetExecutionContract();
            ctx.AssertEqual(StarlarkEngineInfo.CustomProfileIdentifier, relaxedRaw.ExecutionProfile,
                "FinalPre10: WithValidateRawOverrides(false) transitions RestrictedCloud profile to custom/1.0");

            var hugeMarshaler = new InvalidJsonMarshaler("\"" + new string('x', 50_000) + "\"");
            var cappedJsonEnv = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithJsonLimits(maxOutputLength: 64)
                .WithGlobalRaw("big_m", hugeMarshaler);
            AssertErrorKind(ctx, "FinalPre10: oversized IJsonMarshaler rejected immediately by maxOutputLength",
                StarlarkErrorKind.AllocationLimitExceeded,
                () => cappedJsonEnv.EvalRaw("json.encode([big_m])"));
        }

        // 6. SharpStarlark.Internal types are non-public, MaxIntBits(int.MaxValue) has no overflow,
        //    and mixed UTF-16/raw-byte tuples in startswith/endswith do not double-charge steps
        {
            var leakedInternalTypes = typeof(StarlarkEnvironment).Assembly
                .GetExportedTypes()
                .Where(static t => t.Namespace is not null &&
                                   (t.Namespace.Equals("SharpStarlark.Internal", StringComparison.Ordinal) ||
                                    t.Namespace.StartsWith("SharpStarlark.Internal.", StringComparison.Ordinal)))
                .Select(static t => t.FullName)
                .ToArray();
            ctx.AssertEqual(0, leakedInternalTypes.Length,
                $"FinalPre10: no public types in SharpStarlark.Internal ({string.Join(", ", leakedInternalTypes)})");

            var maxBitsEnv = new StarlarkEnvironment()
                .WithStdx(StdxModules.Number)
                .WithMaxIntBits(int.MaxValue);
            ctx.AssertEqual((1L << 20) - 1,
                maxBitsEnv.EvalRaw("int('0b' + '1' * 20, 0)").AsInt64(),
                "FinalPre10: int('0b' + '1'*20, 0) succeeds under MaxIntBits(int.MaxValue)");
            ctx.AssertEqual((1L << 20) - 1,
                maxBitsEnv.EvalRaw("int('1' * 20, 2)").AsInt64(),
                "FinalPre10: int('1'*20, 2) succeeds under MaxIntBits(int.MaxValue)");
            ctx.AssertEqual(BigInteger.Pow(10, 24) - 1,
                maxBitsEnv.EvalRaw("stdx.try_int('9' * 24)").AsBigInteger(),
                "FinalPre10: stdx.try_int('9'*24) succeeds under MaxIntBits(int.MaxValue)");

            var hayUtf16 = StarlarkString.Of(new string('z', 256));
            var hayUtf8 = StarlarkString.FromUtf8Bytes(Encoding.UTF8.GetBytes(new string('z', 256)));
            var nonMatchingUtf16 = StarlarkString.Of(new string('a', 200));
            var rawByteStr = StarlarkString.FromUtf8Bytes([0xFF]);
            var mixedTuple = StarlarkTuple.Of(nonMatchingUtf16, nonMatchingUtf16, rawByteStr);
            mixedTuple.Freeze();

            var startsProg = new StarlarkEnvironment()
                .Compile("out = s.startswith(t) or s.endswith(t)", dynamicGlobals: ["s", "t"]);

            var rUtf16 = startsProg.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["s"] = hayUtf16, ["t"] = mixedTuple });
            var rUtf8 = startsProg.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["s"] = hayUtf8, ["t"] = mixedTuple });

            ctx.AssertTrue(!rUtf16.GetBoolean("out") && !rUtf8.GetBoolean("out"),
                "FinalPre10: mixed UTF-16/raw-byte tuple startswith/endswith evaluates False");
            ctx.AssertEqual(rUtf8.Thread.Steps, rUtf16.Thread.Steps,
                "FinalPre10: mixed UTF-16/raw-byte tuple startswith/endswith does not double-charge prefix steps");
        }
    }

    private static void AssertStarlarkError(TestContext ctx, string label, Action action)
    {
        try
        {
            action();
            ctx.Error($"{label}: succeeded unexpectedly");
        }
        catch (StarlarkEvalException)
        {
            ctx.Pass();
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
}