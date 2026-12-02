using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Resolve;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Tests;

/// <summary>
/// Paranoid red-team adversarial tests and deterministic evaluator crash-freedom fuzzer.
/// </summary>
public static class ParanoidAdversarialTests
{
    public static void RunAll(TestContext ctx)
    {
        TestChunk1CoreFixRegressions(ctx);
        TestHashFloodingDoS(ctx);
        TestTryAndDefaultNeverSwallowLimits(ctx);
        TestLoadAndOneShotTimeouts(ctx);
        TestFrozenClosuresAndPostExecImmutability(ctx);
        TestMutationDuringIterationAndDoublingBombs(ctx);
        TestDirectoryLoaderSecurityMatrix(ctx);
        TestHostObjectSecurityMatrix(ctx);
        TestOverlayNullOverridesAndTighteningMatrix(ctx);
        TestExtremeNumericCollectionAndStdxEdges(ctx);
        TestDeterministicEvaluatorFuzzer(ctx, iterations: 600);
    }

    // -----------------------------------------------------------------------
    // 1. Chunk 1 Core Fix Regressions (JsonDecoder steps + HasAttr propagation)
    // -----------------------------------------------------------------------

    private sealed class ThrowingAttrKindObject(StarlarkErrorKind kindToThrow) : IHasAttrs
    {
        public string TypeName => "throwing_attr_obj";
        public override string ToString() => "<throwing_attr_obj>";
        public void Freeze() { }
        public bool Truth => true;
        public uint Hash() => 1u;
        public IReadOnlyList<string> AttrNames() => ["boom", "missing_ex"];

        public IStarlarkValue? Attr(string name)
        {
            if (name == "missing_ex")
                throw new NoSuchAttrException("no .missing_ex");
            if (name == "boom")
                throw new StarlarkEvalException($"synthetic {kindToThrow}", kindToThrow);
            return null;
        }
    }

    private static void TestChunk1CoreFixRegressions(TestContext ctx)
    {
        // 1a. JsonDecoder.SkipSpace leading & trailing whitespace bombs respect MaxSteps
        var tightStepEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithMaxSteps(100);

        var leadSpaces = new Dictionary<string, IStarlarkValue>
        {
            ["s"] = StarlarkString.Of(new string(' ', 200_000) + "1"),
        };
        var trailSpaces = new Dictionary<string, IStarlarkValue>
        {
            ["s"] = StarlarkString.Of("1" + new string(' ', 200_000)),
        };

        AssertErrorKind(ctx, "Paranoid: json.decode leading whitespace respects MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("json.decode(s)", dynamicGlobals: ["s"]).EvalRaw(leadSpaces));

        AssertErrorKind(ctx, "Paranoid: json.decode trailing whitespace respects MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("json.decode(s)", dynamicGlobals: ["s"]).EvalRaw(trailSpaces));

        // 1b. JsonDecoder.ParseNumber huge float & huge BigInteger (with MaxIntBits == 0) respect MaxSteps
        var hugeFloat = new Dictionary<string, IStarlarkValue>
        {
            ["s"] = StarlarkString.Of("1." + new string('0', 200_000)),
        };
        var hugeBigInt = new Dictionary<string, IStarlarkValue>
        {
            ["s"] = StarlarkString.Of(new string('9', 15_000)),
        };

        AssertErrorKind(ctx, "Paranoid: json.decode huge float literal respects MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("json.decode(s)", dynamicGlobals: ["s"]).EvalRaw(hugeFloat));

        AssertErrorKind(ctx, "Paranoid: json.decode huge BigInteger (MaxIntBits=0) respects MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("json.decode(s)", dynamicGlobals: ["s"]).EvalRaw(hugeBigInt));

        // 1c. hasattr() on plain IHasAttrs propagates resource-limit & host errors instead of swallowing them
        StarlarkErrorKind[] mustPropagate =
        [
            StarlarkErrorKind.AllocationLimitExceeded,
            StarlarkErrorKind.IntegerLimitExceeded,
            StarlarkErrorKind.TraversalLimitExceeded,
            StarlarkErrorKind.StepLimitExceeded,
            StarlarkErrorKind.StackLimitExceeded,
            StarlarkErrorKind.Cancelled,
            StarlarkErrorKind.HostError,
        ];

        foreach (var kind in mustPropagate)
        {
            var env = new StarlarkEnvironment()
                .WithGlobalRaw("obj", new ThrowingAttrKindObject(kind));

            AssertErrorKind(ctx, $"Paranoid: hasattr propagates {kind} from IHasAttrs.Attr",
                kind,
                () => env.EvalRaw("hasattr(obj, 'boom')"));
        }

        var missingAttrEnv = new StarlarkEnvironment()
            .WithGlobalRaw("obj", new ThrowingAttrKindObject(StarlarkErrorKind.HostError));
        ctx.AssertTrue(!missingAttrEnv.Eval<bool>("hasattr(obj, 'missing_ex')"),
            "Paranoid: hasattr returns False for NoSuchAttrException");
        ctx.AssertTrue(!missingAttrEnv.Eval<bool>("hasattr(obj, 'absent')"),
            "Paranoid: hasattr returns False for null Attr");
    }

    // -----------------------------------------------------------------------
    // 2. Hash-Flooding DoS (Colliding StarlarkInt Hash Buckets)
    // -----------------------------------------------------------------------

    private static void TestHashFloodingDoS(TestContext ctx)
    {
        // StarlarkInt.Hash() masks |x| & ulong.MaxValue and casts (uint)(lo + 3),
        // so k << 32 for k = 1..N all collide into the exact same hash bucket.
        var k1 = StarlarkInt.Of(1L << 32);
        var k2 = StarlarkInt.Of(2L << 32);
        var k3 = StarlarkInt.Of(3L << 32);
        ctx.AssertTrue(k1.Hash() == k2.Hash() && k2.Hash() == k3.Hash(),
            "Paranoid: verified colliding StarlarkInt keys share identical 32-bit hash");

        // Correctness under collisions within budget
        var okEnv = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { Set = true, TopLevelControl = true });
        var okRes = okEnv.Execute("""
            d = {}
            for i in range(1, 51):
                d[i << 32] = i
            ok_len = len(d)
            ok_lookup = d[25 << 32]
            ok_pop = d.pop(10 << 32)
            ok_missing = (10 << 32) in d
            ok_after = len(d)
            """);
        ctx.AssertEqual(50, okRes.Get<int>("ok_len"), "Paranoid: colliding dict stores all 50 distinct keys");
        ctx.AssertEqual(25, okRes.Get<int>("ok_lookup"), "Paranoid: colliding dict lookup exact");
        ctx.AssertEqual(10, okRes.Get<int>("ok_pop"), "Paranoid: colliding dict pop exact");
        ctx.AssertTrue(!okRes.Get<bool>("ok_missing"), "Paranoid: popped colliding key absent");
        ctx.AssertEqual(49, okRes.Get<int>("ok_after"), "Paranoid: colliding dict len after pop");

        // Containment: 2,000 colliding inserts = ~2,000,000 bucket-chain comparisons -> bounded by MaxSteps
        var floodEnv = new StarlarkEnvironment()
            .WithMaxSteps(20_000)
            .WithFileOptions(new FileOptions { Set = true, TopLevelControl = true });

        AssertErrorKind(ctx, "Paranoid: dict hash-flooding attack bounded by MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => floodEnv.Execute("""
                d = {}
                for i in range(1, 2000):
                    d[i << 32] = i
                """));

        AssertErrorKind(ctx, "Paranoid: set hash-flooding attack bounded by MaxSteps",
            StarlarkErrorKind.StepLimitExceeded,
            () => floodEnv.Execute("""
                s = set()
                for i in range(1, 2000):
                    s.add(i << 32)
                """));
    }

    // -----------------------------------------------------------------------
    // 3. try_* / default= Limit-Swallowing Matrix
    // -----------------------------------------------------------------------

    private static void TestTryAndDefaultNeverSwallowLimits(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithJsonLimits(maxDepth: 8, maxOutputLength: 512)
            .WithNumberLimits(maxDigits: 12)
            .WithMaxAllocBytes(4096)
            .WithMaxIntBits(64)
            .WithMaxSteps(50_000);

        // Sanity: syntax errors DO return default
        ctx.AssertEqual(99, env.Eval<int>("json.decode('{broken', default = 99)"),
            "Paranoid: json.decode returns default on malformed JSON");

        // json.decode(..., default=...) MUST NOT swallow resource/traversal/int/step/cancel limits
        AssertErrorKind(ctx, "Paranoid: json.decode(default=...) does not swallow TraversalLimitExceeded",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => env.EvalRaw("json.decode('[[[[[[[[[[1]]]]]]]]]]', default = 0)"));

        var bigArr = new Dictionary<string, IStarlarkValue>
        {
            ["s"] = StarlarkString.Of("[" + string.Join(',', Enumerable.Repeat("1", 5000)) + "]"),
        };
        AssertErrorKind(ctx, "Paranoid: json.decode(default=...) does not swallow AllocationLimitExceeded",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => env.CompileExpr("json.decode(s, default = 0)", dynamicGlobals: ["s"]).EvalRaw(bigArr));

        AssertErrorKind(ctx, "Paranoid: json.decode(default=...) does not swallow IntegerLimitExceeded",
            StarlarkErrorKind.IntegerLimitExceeded,
            () => env.EvalRaw("json.decode('999999999999999999999999999', default = 0)"));

        var tightStepEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithMaxSteps(30);

        var bigSpaces = new Dictionary<string, IStarlarkValue>
        {
            ["s"] = StarlarkString.Of(new string(' ', 50_000) + "bad"),
        };
        AssertErrorKind(ctx, "Paranoid: json.decode(default=...) does not swallow StepLimitExceeded",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("json.decode(s, default = 0)", dynamicGlobals: ["s"]).EvalRaw(bigSpaces));

        // stdx.try_* MUST NOT swallow StepLimitExceeded, IntegerLimitExceeded, AllocationLimitExceeded, or Cancelled
        var bigInvalid = new Dictionary<string, IStarlarkValue>
        {
            ["s"] = StarlarkString.Of(new string('x', 50_000)),
        };

        AssertErrorKind(ctx, "Paranoid: stdx.try_int does not swallow StepLimitExceeded",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("stdx.try_int(s, -1)", dynamicGlobals: ["s"]).EvalRaw(bigInvalid));

        AssertErrorKind(ctx, "Paranoid: stdx.try_float does not swallow StepLimitExceeded",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("stdx.try_float(s, -1.0)", dynamicGlobals: ["s"]).EvalRaw(bigInvalid));

        AssertErrorKind(ctx, "Paranoid: stdx.try_decimal does not swallow StepLimitExceeded",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("stdx.try_decimal(s, 'bad')", dynamicGlobals: ["s"]).EvalRaw(bigInvalid));

        AssertErrorKind(ctx, "Paranoid: stdx.try_decimal does not swallow MaxDigits AllocationLimitExceeded",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => env.EvalRaw("stdx.try_decimal('123456789012345', 'bad')"));

        AssertErrorKind(ctx, "Paranoid: stdx.base64_try_decode does not swallow StepLimitExceeded",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("stdx.base64_try_decode(s, 'bad')", dynamicGlobals: ["s"]).EvalRaw(bigInvalid));

        AssertErrorKind(ctx, "Paranoid: stdx.base64_try_decode_bytes does not swallow StepLimitExceeded",
            StarlarkErrorKind.StepLimitExceeded,
            () => tightStepEnv.CompileExpr("stdx.base64_try_decode_bytes(s, b'')", dynamicGlobals: ["s"]).EvalRaw(bigInvalid));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelOpts = new StarlarkExecutionOptions { CancellationToken = cts.Token };
        AssertErrorKind(ctx, "Paranoid: json.decode(default=...) does not swallow Cancelled",
            StarlarkErrorKind.Cancelled,
            () => env.EvalRaw("json.decode('{bad', default = 0)", options: cancelOpts));
    }

    // -----------------------------------------------------------------------
    // 4. Timeout Enforcement Across load() and ExecuteOneShot Split-Budget
    // -----------------------------------------------------------------------

    private static void TestLoadAndOneShotTimeouts(TestContext ctx)
    {
        // 4a. Slow source loader inside load() trips Timeout
        var slowLoadEnv = new StarlarkEnvironment()
            .WithSourceLoader(name =>
            {
                if (name == "slow.star")
                {
                    Thread.Sleep(60);
                    return "X = 1";
                }
                return null;
            });

        var slowLoadProg = slowLoadEnv.Compile("load('slow.star', 'X')\nout = X");
        AssertErrorKind(ctx, "Paranoid: Timeout aborts slow load() provider with Cancelled",
            StarlarkErrorKind.Cancelled,
            () => slowLoadProg.Execute(new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(20) }));

        // 4b. Infinite loop inside loaded module trips Timeout
        var loopModEnv = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { While = true, TopLevelControl = true, GlobalReassign = true })
            .WithSourceLoader(name => name == "spin.star" ? "i = 0\nwhile True:\n    i += 1\nX = i" : null);

        AssertErrorKind(ctx, "Paranoid: Timeout interrupts infinite loop inside loaded module",
            StarlarkErrorKind.Cancelled,
            () => loopModEnv.Execute(
                "load('spin.star', 'X')",
                options: new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(30) }));

        // 4c. ExecuteOneShot splits timeout across compile + eval (tight timeout on compile+loop)
        var oneShotEnv = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { While = true, TopLevelControl = true, GlobalReassign = true });
        AssertErrorKind(ctx, "Paranoid: ExecuteOneShot enforces Timeout across compile + execute",
            StarlarkErrorKind.Cancelled,
            () => oneShotEnv.Execute(
                "i = 0\nwhile True:\n    i += 1",
                options: new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(25) }));
    }

    // -----------------------------------------------------------------------
    // 5. Frozen Closures & Post-Execution Immutability Attacks
    // -----------------------------------------------------------------------

    private static void TestFrozenClosuresAndPostExecImmutability(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { Set = true });

        var res = env.Execute("""
            g_list = [1, 2]
            g_dict = {"a": 1}
            g_set = set([10])

            def mut_list():
                g_list.append(3)

            def mut_dict():
                g_dict["b"] = 2

            def mut_set():
                g_set.add(20)

            def make_cell_mutator():
                captured = [1]
                def bump():
                    captured.append(2)
                    return len(captured)
                return bump

            cell_mut = make_cell_mutator()

            def make_pure_adder(base):
                return lambda x: base + x

            add5 = make_pure_adder(5)
            """);

        AssertStarlarkError(ctx, "Paranoid: frozen closure cannot mutate captured global list via CallRaw",
            () => res.CallRaw("mut_list", StarlarkTuple.Empty));
        AssertStarlarkError(ctx, "Paranoid: frozen closure cannot mutate captured global dict via CallRaw",
            () => res.CallRaw("mut_dict", StarlarkTuple.Empty));
        AssertStarlarkError(ctx, "Paranoid: frozen closure cannot mutate captured global set via CallRaw",
            () => res.CallRaw("mut_set", StarlarkTuple.Empty));
        AssertStarlarkError(ctx, "Paranoid: frozen closure cannot mutate captured StarlarkCell list via CallRaw",
            () => res.CallRaw("cell_mut", StarlarkTuple.Empty));

        // Pure closure still works cleanly after module freeze
        var pureOut = res.CallRaw("add5", StarlarkTuple.Of(StarlarkInt.Of(37)));
        ctx.AssertEqual(42, StarlarkInt.AsInt32(pureOut), "Paranoid: pure frozen closure executes cleanly via CallRaw");
    }

    // -----------------------------------------------------------------------
    // 6. Mutation-During-Iteration Matrix & Exponential Doubling Bombs
    // -----------------------------------------------------------------------

    private static void TestMutationDuringIterationAndDoublingBombs(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithMaxAllocBytes(8192)
            .WithFileOptions(new FileOptions { Set = true, TopLevelControl = true, GlobalReassign = true });

        string[] listMutations =
        [
            "xs.append(9)",
            "xs.pop()",
            "xs.insert(0, 9)",
            "xs.clear()",
            "xs.remove(1)",
            "xs.extend([9])",
            "xs[0] = 9",
            "xs += [9]",
        ];
        foreach (var mut in listMutations)
        {
            AssertStarlarkError(ctx, $"Paranoid: list mutation '{mut}' blocked during iteration",
                () => env.Execute($"xs = [1, 2, 3]\nfor _ in xs:\n    {mut}"));
        }

        string[] dictMutations =
        [
            "d['z'] = 9",
            "d.pop('a')",
            "d.popitem()",
            "d.clear()",
            "d.setdefault('z', 9)",
            "d.update({'z': 9})",
            "d |= {'z': 9}",
        ];
        foreach (var mut in dictMutations)
        {
            AssertStarlarkError(ctx, $"Paranoid: dict mutation '{mut}' blocked during iteration",
                () => env.Execute($"d = {{'a': 1, 'b': 2}}\nfor _ in d:\n    {mut}"));
        }

        string[] setMutations =
        [
            "s.add(9)",
            "s.remove(1)",
            "s.discard(1)",
            "s.pop()",
            "s.clear()",
            "s.update([9])",
        ];
        foreach (var mut in setMutations)
        {
            AssertStarlarkError(ctx, $"Paranoid: set mutation '{mut}' blocked during iteration",
                () => env.Execute($"s = set([1, 2, 3])\nfor _ in s:\n    {mut}"));
        }

        // Nested iteration: inner loop breaking must NOT unlock outer loop's iterator guard
        AssertStarlarkError(ctx, "Paranoid: list remains locked for outer loop after inner break",
            () => env.Execute("""
                xs = [1, 2, 3]
                for _ in xs:
                    for _ in xs:
                        break
                    xs.append(4)
                """));

        AssertStarlarkError(ctx, "Paranoid: dict remains locked for outer loop after inner break",
            () => env.Execute("""
                d = {"a": 1, "b": 2}
                for _ in d:
                    for _ in d:
                        break
                    d["c"] = 3
                """));

        // After nested loops exit cleanly, container is mutable again
        ctx.AssertEqual(4,
            env.Execute("""
                xs = [1, 2, 3]
                for _ in xs:
                    for _ in xs:
                        break
                xs.append(4)
                out = len(xs)
                """).Get<int>("out"),
            "Paranoid: list unlocks cleanly after nested iteration completes");

        // Exception inside for body must unwind iterator count (verify via caught error in Starlark)
        var rawList = new StarlarkList([StarlarkInt.One, StarlarkInt.Of(2)]);
        var unwindProg = env.Compile("""
            def boom(xs):
                for _ in xs:
                    fail("stop")
            """, filename: "unwind.star");
        var unwindRes = unwindProg.Execute();
        AssertStarlarkError(ctx, "Paranoid: fail() inside for loop throws",
            () => unwindRes.CallRaw("boom", StarlarkTuple.Of(rawList)));
        rawList.Append(StarlarkInt.Of(3));
        ctx.AssertEqual(3, rawList.Len, "Paranoid: exception inside for loop unwinds list _iterCount cleanly");

        // Self-update edge cases & exponential doubling bombs
        ctx.AssertEqual(2,
            env.Execute("d = {'a': 1, 'b': 2}\nd.update(d)\nout = len(d)").Get<int>("out"),
            "Paranoid: d.update(d) is a safe no-op");

        AssertStarlarkError(ctx, "Paranoid: s.update(s) blocked during self-iteration",
            () => env.Execute("s = set([1, 2])\ns.update(s)"));

        AssertErrorKind(ctx, "Paranoid: a += a exponential doubling bomb bounded by MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => env.Execute("a = [1]\nfor _ in range(25):\n    a += a"));

        AssertErrorKind(ctx, "Paranoid: a.extend(a) exponential doubling bomb bounded by MaxAllocBytes",
            StarlarkErrorKind.AllocationLimitExceeded,
            () => env.Execute("a = [1]\nfor _ in range(25):\n    a.extend(a)"));
    }

    // -----------------------------------------------------------------------
    // 7. Paranoid WithDirectoryLoader Security Matrix
    // -----------------------------------------------------------------------

    private static void TestDirectoryLoaderSecurityMatrix(TestContext ctx)
    {
        var baseTmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sharpstarlark_sec_" + Guid.NewGuid().ToString("N"));
        var rootDir = System.IO.Path.Combine(baseTmp, "root");
        var siblingEvilDir = System.IO.Path.Combine(baseTmp, "root_evil");
        var subDir = System.IO.Path.Combine(rootDir, "sub");
        System.IO.Directory.CreateDirectory(subDir);
        System.IO.Directory.CreateDirectory(siblingEvilDir);

        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(rootDir, "ok.star"), "OK = 1");
            System.IO.File.WriteAllText(System.IO.Path.Combine(subDir, "nested.star"), "N = 2");
            System.IO.File.WriteAllText(System.IO.Path.Combine(siblingEvilDir, "secret.star"), "SECRET = 999");

            var dirEnv = new StarlarkEnvironment().WithDirectoryLoader(rootDir, allowSubdirectories: true);

            // Baseline valid loads
            ctx.AssertEqual(3,
                dirEnv.Execute("load('ok.star', 'OK')\nload('sub/nested.star', 'N')\nout = OK + N").Get<int>("out"),
                "Paranoid DirLoader: baseline root + subdir load succeeds");

            // Null byte injection
            AssertStarlarkError(ctx, "Paranoid DirLoader: blocks null byte in module path",
                () => dirEnv.Execute("load('ok.star\\x00', 'OK')"));

            // Rooted absolute path (even pointing to an existing file inside root)
            var absInside = System.IO.Path.Combine(rootDir, "ok.star").Replace("\\", "\\\\");
            AssertStarlarkError(ctx, "Paranoid DirLoader: blocks absolute rooted path",
                () => dirEnv.Execute($"load('{absInside}', 'OK')"));

            // Sibling prefix-confusion attack (../root_evil/secret.star)
            AssertStarlarkError(ctx, "Paranoid DirLoader: blocks sibling prefix-confusion '../root_evil/secret.star'",
                () => dirEnv.Execute("load('../root_evil/secret.star', 'SECRET')"));

            // Nested traversal & backslash traversal
            AssertStarlarkError(ctx, "Paranoid DirLoader: blocks 'sub/../../root_evil/secret.star'",
                () => dirEnv.Execute("load('sub/../../root_evil/secret.star', 'SECRET')"));
            AssertStarlarkError(ctx, "Paranoid DirLoader: blocks backslash traversal '..\\\\root_evil\\\\secret.star'",
                () => dirEnv.Execute("load('..\\\\root_evil\\\\secret.star', 'SECRET')"));

            // Symlink escape (best-effort when OS grants symlink privilege)
            var fileLink = System.IO.Path.Combine(rootDir, "link_secret.star");
            var dirLink = System.IO.Path.Combine(rootDir, "link_dir");
            var createdFileLink = false;
            var createdDirLink = false;
            try
            {
                System.IO.File.CreateSymbolicLink(fileLink, System.IO.Path.Combine(siblingEvilDir, "secret.star"));
                createdFileLink = true;
                System.IO.Directory.CreateSymbolicLink(dirLink, siblingEvilDir);
                createdDirLink = true;
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Non-elevated Windows without Developer Mode cannot create symlinks; skip only symlink sub-probe.
            }

            if (createdFileLink)
            {
                AssertStarlarkError(ctx, "Paranoid DirLoader: blocks file symlink escaping root",
                    () => dirEnv.Execute("load('link_secret.star', 'SECRET')"));
            }
            if (createdDirLink)
            {
                AssertStarlarkError(ctx, "Paranoid DirLoader: blocks directory symlink escaping root",
                    () => dirEnv.Execute("load('link_dir/secret.star', 'SECRET')"));
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(baseTmp))
                System.IO.Directory.Delete(baseTmp, recursive: true);
        }
    }

    // -----------------------------------------------------------------------
    // 8. Paranoid StarlarkHostObject Security Matrix
    // -----------------------------------------------------------------------

    private sealed class SecretChildHost
    {
        [StarlarkExport]
        public string Ok => "ok";

        public string Secret => "top-secret";
    }

    private sealed class SecurityAuditHost
    {
        public static string StaticSecret => "static-secret";
        public static string StaticMethod() => "static-call";
        private string PrivateSecret => "private";
        internal string InternalSecret => "internal";

        [StarlarkExport]
        public string PublicProp { get; set; } = "pub";

        [StarlarkExport]
        public List<object> GetChildList() => [new SecretChildHost()];

        [StarlarkExport]
        public Dictionary<string, object> GetChildDict() => new() { ["c"] = new SecretChildHost() };

        [StarlarkExport]
        public object[] GetChildArray() => [new SecretChildHost()];

        [StarlarkExport]
        public Func<object> GetChildDelegate() => static () => new SecretChildHost();

        public override string ToString() => "audit-host";
    }

    private static void TestHostObjectSecurityMatrix(TestContext ctx)
    {
        var strictEnv = new StarlarkEnvironment()
            .WithHostObject("h", new SecurityAuditHost()); // exportOnly: true (default)

        var permEnv = new StarlarkEnvironment()
            .WithHostObject("h", new SecurityAuditHost(), exportOnly: false);

        // System.Object & non-public/static members must NEVER be exposed even in exportOnly: false mode
        string[] forbiddenMembers =
        [
            "GetType", "get_type",
            "MemberwiseClone", "memberwise_clone",
            "Finalize", "finalize",
            "Equals", "equals",
            "GetHashCode", "get_hash_code",
            "ToString", "to_string",
            "StaticSecret", "static_secret",
            "StaticMethod", "static_method",
            "PrivateSecret", "private_secret",
            "InternalSecret", "internal_secret",
        ];

        foreach (var member in forbiddenMembers)
        {
            ctx.AssertTrue(!strictEnv.Eval<bool>($"hasattr(h, '{member}')"),
                $"Paranoid Host (strict): hides '{member}'");
            ctx.AssertTrue(!permEnv.Eval<bool>($"hasattr(h, '{member}')"),
                $"Paranoid Host (permissive): hides '{member}'");
        }

        // Field/property mutation from Starlark is forbidden
        AssertStarlarkError(ctx, "Paranoid Host: Starlark cannot assign to CLR host property",
            () => permEnv.Execute("h.public_prop = 'hacked'"));

        // Transitive exportOnly enforcement across List, Dict, Array, and Delegate returns
        var res = strictEnv.Execute("""
            l = h.get_child_list()
            d = h.get_child_dict()
            a = h.get_child_array()
            f = h.get_child_delegate()
            fc = f()
            ok_all = (l[0].ok, d["c"].ok, a[0].ok, fc.ok)
            leaked_any = (
                hasattr(l[0], "secret") or
                hasattr(d["c"], "secret") or
                hasattr(a[0], "secret") or
                hasattr(fc, "secret")
            )
            """);

        ctx.AssertEqual("(\"ok\", \"ok\", \"ok\", \"ok\")", res.GetRaw("ok_all")!.ToString(),
            "Paranoid Host: exported child members accessible across List/Dict/Array/Delegate");
        ctx.AssertTrue(!res.Get<bool>("leaked_any"),
            "Paranoid Host: exportOnly propagates transitively through List/Dict/Array/Delegate returns");
    }

    // -----------------------------------------------------------------------
    // 9. PredeclaredOverlay, null Overrides & Tightening-Only All Limits
    // -----------------------------------------------------------------------

    private static void TestOverlayNullOverridesAndTighteningMatrix(TestContext ctx)
    {
        var prog = new StarlarkEnvironment()
            .WithGlobalRaw("base_k", StarlarkInt.Of(10))
            .CompileExpr("base_k + dyn_k", dynamicGlobals: ["dyn_k"]);

        // null IStarlarkValue rejected on both Dictionary and FrozenDictionary fast paths
        ctx.AssertThrows<ArgumentException>(
            () => prog.EvalRaw(new Dictionary<string, IStarlarkValue> { ["dyn_k"] = null! }),
            "Paranoid Overlay: null value in Dictionary rawOverrides throws ArgumentException");

        var frozenNull = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal) { ["dyn_k"] = null! }
            .ToFrozenDictionary(StringComparer.Ordinal);
        ctx.AssertThrows<ArgumentException>(
            () => prog.EvalRaw(frozenNull),
            "Paranoid Overlay: null value in FrozenDictionary rawOverrides throws ArgumentException");

        // Factory must NOT be invoked when shadowed by an explicit raw or CLR override
        var factoryCalls = 0;
        var shadowProg = new StarlarkEnvironment()
            .WithHostObjectFactory("svc", () =>
            {
                Interlocked.Increment(ref factoryCalls);
                return new SecretChildHost();
            })
            .CompileExpr("svc");

        var rawShadowOut = shadowProg.EvalRaw(new Dictionary<string, IStarlarkValue> { ["svc"] = StarlarkInt.Of(77) });
        ctx.AssertEqual(77, StarlarkInt.AsInt32(rawShadowOut), "Paranoid Overlay: raw override shadows host factory");
        ctx.AssertEqual(0, factoryCalls, "Paranoid Overlay: shadowed host factory was never invoked (raw)");

        var clrShadowOut = shadowProg.Eval<int>(new Dictionary<string, object?> { ["svc"] = 88 });
        ctx.AssertEqual(88, clrShadowOut, "Paranoid Overlay: CLR override shadows host factory");
        ctx.AssertEqual(0, factoryCalls, "Paranoid Overlay: shadowed host factory was never invoked (CLR)");

        // Tightening-only semantics for MaxCallStackDepth, MaxTraversalDepth, and MaxEvalDepth
        var depthProg = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { Recursion = true, TopLevelControl = true, GlobalReassign = true })
            .WithMaxCallStackDepth(6)
            .WithMaxTraversalDepth(8)
            .WithMaxEvalDepth(20)
            .Compile("""
                def rec(n):
                    return 0 if n == 0 else rec(n - 1)
                r = rec(depth)
                x = 1
                for _ in range(nest):
                    x = [x]
                s = str(x)
                """,
                dynamicGlobals: ["depth", "nest"]);

        // Relaxing MaxCallStackDepth above compiled 6 still fails
        AssertErrorKind(ctx, "Paranoid Tighten: cannot relax compiled MaxCallStackDepth",
            StarlarkErrorKind.StackLimitExceeded,
            () => depthProg.Execute(
                new Dictionary<string, object?> { ["depth"] = 10, ["nest"] = 1 },
                options: new StarlarkExecutionOptions { MaxCallStackDepth = 100 }));

        // Tightening MaxCallStackDepth below compiled 6 takes effect
        AssertErrorKind(ctx, "Paranoid Tighten: can tighten compiled MaxCallStackDepth",
            StarlarkErrorKind.StackLimitExceeded,
            () => depthProg.Execute(
                new Dictionary<string, object?> { ["depth"] = 4, ["nest"] = 1 },
                options: new StarlarkExecutionOptions { MaxCallStackDepth = 2 }));

        // Relaxing MaxTraversalDepth above compiled 8 still fails
        AssertErrorKind(ctx, "Paranoid Tighten: cannot relax compiled MaxTraversalDepth",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => depthProg.Execute(
                new Dictionary<string, object?> { ["depth"] = 1, ["nest"] = 12 },
                options: new StarlarkExecutionOptions { MaxTraversalDepth = 100 }));

        // Tightening MaxTraversalDepth below compiled 8 takes effect
        AssertErrorKind(ctx, "Paranoid Tighten: can tighten compiled MaxTraversalDepth",
            StarlarkErrorKind.TraversalLimitExceeded,
            () => depthProg.Execute(
                new Dictionary<string, object?> { ["depth"] = 1, ["nest"] = 6 },
                options: new StarlarkExecutionOptions { MaxTraversalDepth = 3 }));

        // Relaxing vs tightening MaxEvalDepth
        var parenProg = new StarlarkEnvironment()
            .WithMaxEvalDepth(16)
            .CompileExpr(new string('(', 20) + "1" + new string(')', 20));
        AssertErrorKind(ctx, "Paranoid Tighten: cannot relax compiled MaxEvalDepth",
            StarlarkErrorKind.StackLimitExceeded,
            () => parenProg.EvalRaw(new StarlarkExecutionOptions { MaxEvalDepth = 200 }));

        var parenOkProg = new StarlarkEnvironment()
            .WithMaxEvalDepth(32)
            .CompileExpr(new string('(', 12) + "1" + new string(')', 12));
        ctx.AssertEqual(1, StarlarkInt.AsInt32(parenOkProg.EvalRaw()), "Paranoid Tighten: baseline MaxEvalDepth succeeds");
        AssertErrorKind(ctx, "Paranoid Tighten: can tighten compiled MaxEvalDepth",
            StarlarkErrorKind.StackLimitExceeded,
            () => parenOkProg.EvalRaw(new StarlarkExecutionOptions { MaxEvalDepth = 6 }));
    }

    // -----------------------------------------------------------------------
    // 10. Extreme Numeric, Cross-Type Key, Range, CSV & Rounding Boundaries
    // -----------------------------------------------------------------------

    private static void TestExtremeNumericCollectionAndStdxEdges(TestContext ctx)
    {
        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithFileOptions(new FileOptions { Set = true });

        // 10a. Exact int vs float precision boundary at 2^53 & subnormal double.Epsilon (5e-324)
        var exactRes = env.Execute("""
            p53 = 1 << 53
            eq_exact = (p53 == float(p53))
            neq_plus1 = ((p53 + 1) != float(p53))
            gt_plus1 = ((p53 + 1) > float(p53))
            eps = 5e-324
            zero_lt_eps = (0 < eps)
            zero_gt_neg_eps = (0 > -eps)
            huge = (((1 << 500) << 500) << 500) << 500
            huge_gt_maxflt = (huge > 1.7976931348623157e+308)
            huge_lt_inf = (huge < float("inf"))
            huge_lt_nan = (huge < float("nan"))
            """);
        ctx.AssertTrue(exactRes.Get<bool>("eq_exact"), "Paranoid Numeric: 2^53 == float(2^53)");
        ctx.AssertTrue(exactRes.Get<bool>("neq_plus1"), "Paranoid Numeric: 2^53 + 1 != float(2^53)");
        ctx.AssertTrue(exactRes.Get<bool>("gt_plus1"), "Paranoid Numeric: 2^53 + 1 > float(2^53)");
        ctx.AssertTrue(exactRes.Get<bool>("zero_lt_eps"), "Paranoid Numeric: 0 < 5e-324 (subnormal)");
        ctx.AssertTrue(exactRes.Get<bool>("zero_gt_neg_eps"), "Paranoid Numeric: 0 > -5e-324 (subnormal)");
        ctx.AssertTrue(exactRes.Get<bool>("huge_gt_maxflt"), "Paranoid Numeric: 2^2000 > double.MaxValue");
        ctx.AssertTrue(exactRes.Get<bool>("huge_lt_inf"), "Paranoid Numeric: 2^2000 < +inf");
        ctx.AssertTrue(exactRes.Get<bool>("huge_lt_nan"), "Paranoid Numeric: 2^2000 < nan");

        // 10b. Cross-type numeric dict/set keys vs. bool distinctness
        AssertStarlarkError(ctx, "Paranoid Dict: {1: 'a', 1.0: 'b'} rejected as duplicate key",
            () => env.EvalRaw("{1: 'a', 1.0: 'b'}"));

        var keyRes = env.Execute("""
            d = {1: "a"}
            d[1.0] = "b"
            d_len = len(d)
            d_val = d[1]
            d_has_flt = (1.0 in d)
            b_dict = {True: "t", 1: "i"}
            b_len = len(b_dict)
            s = set([1, 1.0, True])
            s_len = len(s)
            """);
        ctx.AssertEqual(1, keyRes.Get<int>("d_len"), "Paranoid Dict: 1 and 1.0 share one dict slot");
        ctx.AssertEqual("b", keyRes.Get<string>("d_val"), "Paranoid Dict: d[1.0] updates d[1]");
        ctx.AssertTrue(keyRes.Get<bool>("d_has_flt"), "Paranoid Dict: 1.0 in {1: ...} is True");
        ctx.AssertEqual(2, keyRes.Get<int>("b_len"), "Paranoid Dict: True and 1 are distinct keys in Starlark");
        ctx.AssertEqual(2, keyRes.Get<int>("s_len"), "Paranoid Set: set([1, 1.0, True]) has 2 elements");

        // 10c. range overflow & float membership
        AssertStarlarkError(ctx, "Paranoid Range: range(-2147483648, 2147483647) rejects length > int.MaxValue",
            () => env.EvalRaw("range(-2147483648, 2147483647)"));
        ctx.AssertTrue(!env.Eval<bool>("1 in range(0, 10, 2)"), "Paranoid Range: odd not in even step range");
        ctx.AssertTrue(env.Eval<bool>("2.0 in range(0, 10, 2)"), "Paranoid Range: 2.0 in range(0, 10, 2)");
        ctx.AssertTrue(!env.Eval<bool>("2.5 in range(0, 10, 2)"), "Paranoid Range: 2.5 not in range(0, 10, 2)");
        ctx.AssertTrue(!env.Eval<bool>("float('nan') in range(0, 10)"), "Paranoid Range: NaN not in range");

        // 10d. CSV duplicate header names & non-ASCII multi-byte delimiter
        ctx.AssertEqual("[{\"a\": \"2\"}]",
            env.EvalRaw("stdx.csv_read_dicts('a,a\\n1,2\\n')").ToString(),
            "Paranoid CSV: duplicate header names resolve deterministically (last wins)");
        ctx.AssertEqual("[[\"x\", \"y\"]]",
            env.EvalRaw("stdx.csv_read_all('x€y\\n', comma = '€')").ToString(),
            "Paranoid CSV: multi-byte Unicode delimiter supported");

        // 10e. Complete 7-mode decimal rounding matrix on negative & positive half-ties
        (string Val, string Mode, string Want)[] roundMatrix =
        [
            ("0.5", "half_up", "1"), ("-0.5", "half_up", "-1"),
            ("1.5", "half_up", "2"), ("-1.5", "half_up", "-2"),
            ("0.5", "half_even", "0"), ("-0.5", "half_even", "0"),
            ("1.5", "half_even", "2"), ("-1.5", "half_even", "-2"),
            ("2.5", "half_even", "2"), ("-2.5", "half_even", "-2"),
            ("0.5", "half_down", "0"), ("-0.5", "half_down", "0"),
            ("1.5", "half_down", "1"), ("-1.5", "half_down", "-1"),
            ("0.1", "up", "1"), ("-0.1", "up", "-1"),
            ("0.9", "down", "0"), ("-0.9", "down", "0"),
            ("0.1", "floor", "0"), ("-0.1", "floor", "-1"),
            ("0.1", "ceil", "1"), ("-0.1", "ceil", "0"),
        ];
        var roundProg = env.CompileExpr("stdx.dec_round(v, 0, m)", dynamicGlobals: ["v", "m"]);
        foreach (var (v, m, want) in roundMatrix)
        {
            var actual = ((StarlarkString)roundProg.EvalRaw(new Dictionary<string, IStarlarkValue>
            {
                ["v"] = StarlarkString.Of(v),
                ["m"] = StarlarkString.Of(m),
            })).Value;
            ctx.AssertEqual(want, actual, $"Paranoid Decimal: dec_round({v}, 0, {m})");
        }
    }

    // -----------------------------------------------------------------------
    // 11. Deterministic Evaluator Crash-Freedom Fuzzer (Fixed Seed)
    // -----------------------------------------------------------------------

    private static void TestDeterministicEvaluatorFuzzer(TestContext ctx, int iterations)
    {
        const int Seed = 0x7A91C3E5;
        var rng = new Random(Seed);

        var env = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithPrint(static (_, _) => { })
            .WithClock(static () => new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero))
            .WithDefaultTimeZone(TimeZoneInfo.Utc)
            .WithMaxSteps(2_500)
            .WithMaxAllocBytes(16_384)
            .WithMaxIntBits(256)
            .WithMaxEvalDepth(32)
            .WithMaxCallStackDepth(16)
            .WithMaxTraversalDepth(16)
            .WithMaxCompareDepth(8)
            .WithJsonLimits(maxDepth: 12, maxOutputLength: 2048)
            .WithTextLimits(maxPadWidth: 64)
            .WithNumberLimits(maxWidth: 64, maxDecimals: 12, maxDigits: 64)
            .WithFileOptions(new FileOptions
            {
                Set = true,
                While = true,
                TopLevelControl = true,
                GlobalReassign = true,
                Recursion = true,
            });

        string[] atoms =
        [
            "None", "True", "False", "0", "1", "-1", "2", "42", "999999999999999999999",
            "0.0", "-0.0", "1.5", "-3.25", "1e100", "float('nan')", "float('inf')", "float('-inf')",
            "''", "'a'", "'€10'", "'😀'", "'1,2,3'", "'2026-11-28'", "'aGVsbG8='",
            "b''", "b'\\x00\\xff'", "[]", "[1, 2]", "()", "(1,)", "{}", "{'a': 1}",
            "set([1, 2])", "range(5)", "struct(a = 1, b = 'x')", "time.second",
        ];

        string[] binOps =
        [
            "+", "-", "*", "/", "//", "%", "==", "!=", "<", "<=", ">", ">=",
            "|", "&", "^", "<<", ">>", "in", "not in", "and", "or",
        ];

        string[] unOps = ["+", "-", "~", "not "];

        string[] unaryCalls =
        [
            "str", "repr", "len", "bool", "type", "dir", "hash", "abs", "list", "tuple", "set",
            "sorted", "reversed", "any", "all", "json.encode", "json.decode",
            "stdx.len_chars", "stdx.digits_only", "stdx.strip_accents", "stdx.crc32",
            "stdx.sha256", "stdx.base64_encode", "stdx.base64_is_valid", "stdx.try_int",
            "stdx.try_float", "stdx.try_decimal", "stdx.dec_abs", "stdx.csv_read_all",
        ];

        string[] binaryCalls =
        [
            "stdx.dec_add", "stdx.dec_sub", "stdx.dec_mul", "stdx.dec_cmp",
            "stdx.format_number", "stdx.format_int", "stdx.pad_left", "stdx.truncate",
            "stdx.slice_chars", "stdx.keep_chars", "stdx.wrap_chars", "stdx.date_format",
            "stdx.date_diff", "math.pow", "math.copysign", "zip", "getattr", "hasattr",
        ];

        string GenExpr(int depth)
        {
            if (depth <= 0)
                return atoms[rng.Next(atoms.Length)];

            return rng.Next(10) switch
            {
                0 => atoms[rng.Next(atoms.Length)],
                1 => $"({unOps[rng.Next(unOps.Length)]}({GenExpr(depth - 1)}))",
                2 => $"({GenExpr(depth - 1)} {binOps[rng.Next(binOps.Length)]} {GenExpr(depth - 1)})",
                3 => $"{unaryCalls[rng.Next(unaryCalls.Length)]}({GenExpr(depth - 1)})",
                4 => $"{binaryCalls[rng.Next(binaryCalls.Length)]}({GenExpr(depth - 1)}, {GenExpr(depth - 1)})",
                5 => $"({GenExpr(depth - 1)})[{GenExpr(0)}]",
                6 => $"({GenExpr(depth - 1)})[{GenExpr(0)}:{GenExpr(0)}:{GenExpr(0)}]",
                7 => $"[{GenExpr(depth - 1)} for _x in {GenExpr(0)} if {GenExpr(0)}]",
                8 => $"({GenExpr(depth - 1)} if {GenExpr(0)} else {GenExpr(depth - 1)})",
                _ => $"(lambda _a, _b = {GenExpr(0)}: {_a_or_b(rng)})({GenExpr(depth - 1)})",
            };
        }

        static string _a_or_b(Random r) => r.Next(3) switch
        {
            0 => "_a",
            1 => "_b",
            _ => "_a + _b",
        };

        var opts = new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(150) };
        var failures = 0;

        for (var i = 0; i < iterations; i++)
        {
            var isStmtMode = (i & 1) == 1;
            var code = isStmtMode
                ? $"x = {GenExpr(2)}\ny = {GenExpr(2)}\ndef _f(v):\n    return {GenExpr(2)}\nz = _f(x)"
                : GenExpr(3);

            var sw = Stopwatch.StartNew();
            try
            {
                if (isStmtMode)
                    _ = env.Execute(code, $"fuzz_eval_{i}.star", opts);
                else
                    _ = env.EvalRaw(code, $"fuzz_eval_{i}.star", opts);
            }
            catch (SyntaxException) { }
            catch (ResolveException) { }
            catch (StarlarkEvalException) { }
            catch (Exception ex)
            {
                ctx.Error($"[FuzzEval iter={i}] UNEXPECTED {ex.GetType().Name}: {ex.Message} | code={code}");
                if (++failures >= 10) return;
            }

            sw.Stop();
            if (sw.ElapsedMilliseconds > 2000)
            {
                ctx.Error($"[FuzzEval iter={i}] runaway execution ({sw.ElapsedMilliseconds}ms) | code={code}");
                if (++failures >= 10) return;
            }
        }

        if (failures == 0)
            ctx.Pass();
    }

    // -----------------------------------------------------------------------
    // Local Assertion Helpers
    // -----------------------------------------------------------------------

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
}