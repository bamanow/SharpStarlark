using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using SharpStarlark.Determinism;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;
using SharpStarlark.VarLabel;

namespace SharpStarlark.WasmSmoke;

public static class Program
{
    //rm -rf SharpStarlark/obj SharpStarlark/bin SharpStarlark.WasmSmoke/obj SharpStarlark.WasmSmoke/bin    
    //dotnet publish SharpStarlark.WasmSmoke -c Release
    //node SharpStarlark.WasmSmoke/run-wasm-node.mjs
    //rm -rf SharpStarlark.WasmSmoke/obj SharpStarlark.WasmSmoke/bin
    //dotnet publish SharpStarlark.WasmSmoke -c Release -p:WasmAot=true
    //node SharpStarlark.WasmSmoke/run-wasm-node.mjs
    //dotnet publish SharpStarlark.WasmSmoke -c Release -p:WasmAot=true
    //node SharpStarlark.WasmSmoke/run-wasm-node.mjs SharpStarlark.WasmSmoke/bin/Release/net10.0/publish/wwwroot/_framework/dotnet.js
    public static void Main()
    {
        // Entry point invoked when dotnet.runMain() is used; JS hosts call WasmSmokeEntry.RunSmoke() directly.
    }
}

[SupportedOSPlatform("browser")]
public static partial class WasmSmokeEntry
{
    private const string ExpectedCorePayload =
        "{\"b64_bytes_len\":3,\"b64_dec\":\"hello\",\"b64_enc\":\"aGVsbG8=\",\"b64_ok\":true,\"crc32\":\"3610a686\",\"crc64\":\"40544a306137b6ec\",\"csv_all_len\":2,\"csv_qty\":\"3\",\"csv_row\":\"a,\\\"b,c\\\"\",\"gtin_chk\":\"1\",\"hour\":12,\"md5\":\"5d41402abc4b2a76b9719d911017c592\",\"sha1\":\"aaf4c61ddcc5e8a2dabede0f3b482cd9aea9434d\",\"sha256\":\"2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824\",\"sha512\":\"9b71d224bd62f3785d96d46ad3ea3d73319bfbc2890caadae2dff72519673ca72323c3d99ba5c11d7c7acc6e14b8c5da0c4663475c2e5c3adef46f73bcdec043\",\"tag\":\"WASM-0042\",\"today\":\"20261127\",\"total\":\"1,358,024,679,135,802.46\"}";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? ExpectSyntaxError(Action action, string label)
    {
        try
        {
            action();
            return $"{label}: succeeded unexpectedly (expected SyntaxException).";
        }
        catch (SyntaxException)
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? ExpectStarlarkError(
        Action action,
        StarlarkErrorKind expectedKind,
        string label,
        string? requiredSubstring = null)
    {
        try
        {
            action();
            return $"{label}: succeeded unexpectedly (expected {expectedKind}).";
        }
        catch (StarlarkEvalException ex)
        {
            if (ex.Kind != expectedKind)
                return $"{label}: expected {expectedKind}, got {ex.Kind} ('{ex.Message}').";
            if (requiredSubstring is not null && !ex.Message.Contains(requiredSubstring, StringComparison.Ordinal))
                return $"{label}: expected '{requiredSubstring}' in '{ex.Message}'.";
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? VerifyWasmDirectoryLoaderAndHardening()
    {
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wasm_loader_" + Guid.NewGuid().ToString("N"));
        var subDir = System.IO.Path.Combine(tempDir, "sub");
        System.IO.Directory.CreateDirectory(subDir);

        try
        {
            var ticks = 0;
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "shared.star"), "X = tick() * 10\n", Encoding.UTF8);
            System.IO.File.WriteAllText(System.IO.Path.Combine(subDir, "helper.star"), "load('shared.star', 'X')\nY = X + 2\n", Encoding.UTF8);

            var dirEnv = new StarlarkEnvironment()
                .WithBuiltin("tick", (_, _, _, _) => StarlarkInt.Of(++ticks))
                .WithDirectoryLoader(tempDir, allowSubdirectories: true);

            var dirRes = dirEnv.Execute("""
                load("shared.star", a = "X")
                load("./shared.star", b = "X")
                load("sub/helper.star", "Y")
                out = a + b + Y
                """);

            if (dirRes.GetInt32("out") != 32 || ticks != 1)
                return $"MEMFS WithDirectoryLoader mismatch: out={dirRes.GetInt32("out")} (want 32), ticks={ticks} (want 1).";

            if (ExpectStarlarkError(
                () => _ = dirEnv.Execute("load('../escape.star', 'Z')"),
                StarlarkErrorKind.Evaluation,
                "MEMFS WithDirectoryLoader traversal block") is { } travErr)
            {
                return travErr;
            }
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, recursive: true);
        }

        // Verify bounded Spell.Nearest and >8 kwargs str.format on single-threaded WASM
        var sbA = new StringBuilder(50_000);
        var sbB = new StringBuilder(50_000);
        for (var i = 0; i < 25_000; i++)
        {
            sbA.Append("ab");
            sbB.Append("ba");
        }

        var spellEnv = StarlarkEnvironment.CreateStrictFormula()
            .WithGlobalRaw("st", StarlarkValues.Struct([(sbA.ToString(), (IStarlarkValue)StarlarkInt.One)]))
            .WithGlobalRaw("probe", StarlarkString.Of(sbB.ToString()));

        var swSpell = Stopwatch.StartNew();
        var spellErr = ExpectStarlarkError(
            () => _ = spellEnv.EvalRaw("getattr(st, probe)"),
            StarlarkErrorKind.Evaluation,
            "Bounded Spell.Nearest");
        swSpell.Stop();

        if (spellErr is not null)
            return spellErr;
        if (swSpell.ElapsedMilliseconds > 1000)
            return $"Spell.Nearest took {swSpell.ElapsedMilliseconds}ms on WASM (expected bounded fast return).";

        var fmtRes = new StarlarkEnvironment()
            .Execute("kw = {'k' + str(i): str(i) for i in range(16)}\nout = '{k0}:{k15}'.format(**kw)")
            .GetString("out");
        if (fmtRes != "0:15")
            return $"WASM str.format >8 kwargs mismatch: got '{fmtRes}', want '0:15'.";

        return null;
    }

    [JSExport]
    public static string RunSmoke()
    {
        var report = new StringBuilder();
        var swTotal = Stopwatch.StartNew();

        report.AppendLine("SharpStarlark Browser WASM Smoke Report");
        report.AppendLine("  SmokeRev:     v3-flat-eh");
        report.AppendLine($"  TimestampUtc: {DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
        report.AppendLine($"  Engine:       {StarlarkEngineInfo.EngineIdentifier} / {StarlarkEngineInfo.StdxIdentifier}");
        report.AppendLine($"  Runtime:      {RuntimeInformation.FrameworkDescription}");
        report.AppendLine($"  OS:           {RuntimeInformation.OSDescription}");
        report.AppendLine($"  Arch:         {RuntimeInformation.ProcessArchitecture}");
        report.AppendLine($"  IsBrowser:    {OperatingSystem.IsBrowser()}");
        report.AppendLine($"  DynCodeComp:  {RuntimeFeature.IsDynamicCodeCompiled}");
        report.AppendLine();

        string Fail(string message)
        {
            report.AppendLine("Status: FAILED");
            report.AppendLine($"FAIL: {message}");
            return "FAIL\n" + report;
        }

        try
        {
            // 1. Verify runtime identity and ICU Unicode normalization
            if (!OperatingSystem.IsBrowser())
                return Fail("OperatingSystem.IsBrowser() returned false.");

            TextBuiltins.EnsureUnicodeNormalizationSupported();
            report.AppendLine("[OK] 1. IsBrowser=true & ICU Unicode normalization verified");

            // 2. Verify browser-specific safety defaults (MaxEvalDepth=256, parser depth=200)
            var defaultThread = new StarlarkThread();
            if (defaultThread.MaxEvalDepth != 256)
                return Fail($"Expected browser default MaxEvalDepth=256, got {defaultThread.MaxEvalDepth}.");

            if (ExpectSyntaxError(
                static () => _ = FileOptions.Default.ParseExpr("wasm_deep_parse.star", new string('(', 250) + "1" + new string(')', 250)),
                "Browser ParseDepth(200)") is { } parseErr)
            {
                return Fail(parseErr);
            }

            if (ExpectStarlarkError(
                static () => _ = new StarlarkEnvironment().WithMaxEvalDepth(64).EvalRaw(new string('(', 90) + "1" + new string(')', 90)),
                StarlarkErrorKind.StackLimitExceeded,
                "MaxEvalDepth(64)") is { } evalDepthErr)
            {
                return Fail(evalDepthErr);
            }

            report.AppendLine("[OK] 2. Browser depth guards (MaxEvalDepth=256, ParseDepth=200) verified without WASM stack crash");

            // 3. Core stdlib + pure-managed stdx + trusted varlabel .star + custom TZ + ExecuteRaw / GetString / Get
            var customTz = TimeZoneInfo.CreateCustomTimeZone("Custom/UTC3", TimeSpan.FromHours(3), "C3", "C3");
            var env = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithStdx()
                .WithVarLabel()
                .WithDecimalMode(StarlarkDecimalMode.String)
                .WithNumberLimits(maxDigits: 64)
                .WithClock(static () => new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero))
                .WithTimeZoneLoader(id => id == "Custom/UTC3" ? customTz : null)
                .WithMaxEvalDepth(128)
                .WithGlobalRaw("prefix", StarlarkString.Of("WASM"))
                .WithBuiltin("triple", static (_, b, args, kwargs) =>
                {
                    var n = new ArgBox<int>();
                    Unpack.PositionalArgs(b.Name, args, kwargs, 1, n);
                    return StarlarkInt.Of(n.Value * 3);
                });

            var prog = env.Compile(
                """
                payload = json.encode({
                    "tag": prefix + "-" + stdx.format_int(triple(row), 4),
                    "gtin_chk": varlabel.check_digit_gs1("400638133393"),
                    "hour": time.parse_time("2026-11-27T09:00:00Z").in_location("Custom/UTC3").hour,
                    "today": stdx.date_format(stdx.date_now(utc = True), "YYYYMMDD"),
                    "total": stdx.format_number(stdx.dec_mul("1234567890123456.78", "1.1"), 2, ".", ","),
                    "crc32": stdx.crc32("hello"),
                    "crc64": stdx.crc64("hello"),
                    "md5": stdx.md5("hello"),
                    "sha1": stdx.sha1("hello"),
                    "sha256": stdx.sha256("hello"),
                    "sha512": stdx.sha512("hello"),
                    "b64_enc": stdx.base64_encode("hello"),
                    "b64_dec": stdx.base64_decode("aGVsbG8="),
                    "b64_ok": stdx.base64_is_valid("aGVsbG8="),
                    "b64_bytes_len": len(stdx.base64_decode_bytes("AP+A")),
                    "csv_all_len": len(stdx.csv_read_all("a,b\n1,2\n")),
                    "csv_qty": stdx.csv_read_dicts("name,qty\nApple,3\n")[0]["qty"],
                    "csv_row": stdx.csv_write_row(["a", "b,c"]),
                })
                """,
                filename: "wasm_smoke.star",
                dynamicGlobals: ["row"]);

            var res = prog.ExecuteRaw(new Dictionary<string, IStarlarkValue>
            {
                ["row"] = StarlarkInt.Of(14),
            });

            var output = res.GetString("payload");
            if (output != ExpectedCorePayload)
                return Fail($"Core payload mismatch: expected {ExpectedCorePayload}, got {output}");

            if (res.Get("payload") is not string clrPayload || clrPayload != ExpectedCorePayload)
                return Fail("AOT/WASM-safe ExecutionResult.Get(string) mismatch.");

            report.AppendLine("[OK] 3. Core stdlib + stdx + varlabel (.star) verified");

            // 4. Single-threaded WASM monotonic deadline preemption (Execute + CallRaw + MaxSteps + CancellationToken)
            var loopProg = new StarlarkEnvironment()
                .WithFileOptions(new FileOptions { While = true, TopLevelControl = true, GlobalReassign = true })
                .Compile("i = 0\nwhile True:\n    i += 1", filename: "wasm_loop.star");

            var swLoop = Stopwatch.StartNew();
            var loopErr = ExpectStarlarkError(
                () => _ = loopProg.Execute(new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(40) }),
                StarlarkErrorKind.Cancelled,
                "Monotonic Execute Timeout",
                requiredSubstring: "timeout");
            swLoop.Stop();
            if (loopErr is not null)
                return Fail(loopErr);

            var callSpinProg = new StarlarkEnvironment()
                .WithFileOptions(new FileOptions { While = true })
                .Compile("def spin():\n    i = 0\n    while True:\n        i += 1\n    return i", filename: "wasm_call_spin.star");
            var callSpinRes = callSpinProg.Execute();

            var swCall = Stopwatch.StartNew();
            var callErr = ExpectStarlarkError(
                () => _ = callSpinRes.CallRaw("spin", StarlarkTuple.Empty, options: new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(40) }),
                StarlarkErrorKind.Cancelled,
                "Monotonic CallRaw Timeout",
                requiredSubstring: "timeout");
            swCall.Stop();
            if (callErr is not null)
                return Fail(callErr);

            if (ExpectStarlarkError(
                () => _ = loopProg.Execute(new StarlarkExecutionOptions { MaxSteps = 50 }),
                StarlarkErrorKind.StepLimitExceeded,
                "MaxSteps(50)") is { } maxStepsErr)
            {
                return Fail(maxStepsErr);
            }

            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                if (ExpectStarlarkError(
                    () => _ = loopProg.Execute(new StarlarkExecutionOptions { CancellationToken = cts.Token }),
                    StarlarkErrorKind.Cancelled,
                    "Pre-cancelled CancellationToken") is { } cancelErr)
                {
                    return Fail(cancelErr);
                }
            }

            report.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[OK] 4. Single-threaded WASM monotonic Timeout verified (Execute={swLoop.ElapsedMilliseconds}ms, CallRaw={swCall.ElapsedMilliseconds}ms)"));

            // 5. MEMFS WithDirectoryLoader + bounded Spell.Nearest + str.format >8 kwargs
            if (VerifyWasmDirectoryLoaderAndHardening() is { } loaderOrHardeningErr)
                return Fail(loaderOrHardeningErr);

            report.AppendLine("[OK] 5. MEMFS WithDirectoryLoader & review hardening checks verified");

            // 6. Cross-platform determinism golden SHA-256 verification against Windows/Linux Native AOT baseline
            var swDet = Stopwatch.StartNew();
            var det = CrossPlatformDeterminismSuite.Run();
            swDet.Stop();

            CrossPlatformDeterminismSuite.VerifyBaseline(det);

            var detRepeat = CrossPlatformDeterminismSuite.Run();
            if (!string.Equals(det.PortableSha256, detRepeat.PortableSha256, StringComparison.Ordinal))
                return Fail($"Determinism suite non-repeatable: {det.PortableSha256} != {detRepeat.PortableSha256}");

            report.AppendLine($"[OK] 6. Cross-platform SHA-256 matches Win64 & Linux64 Native AOT bit-for-bit ({swDet.ElapsedMilliseconds}ms)");
            report.AppendLine();
            report.AppendLine($"DETERMINISM[{det.EngineIdentifier} + {det.StdxIdentifier}] records={det.RecordCount} sha256={det.PortableSha256}");
            if (det.SystemIanaChecked)
                report.AppendLine($"IANA_TZ sha256={det.SystemIanaSha256}");
            else
                report.AppendLine("IANA_TZ skipped (OS tzdata unavailable in this WASM host)");

            swTotal.Stop();
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"ElapsedMs: {swTotal.ElapsedMilliseconds}"));
            report.AppendLine("Status: OK");
            return "PASS\n" + report;
        }
        catch (Exception ex)
        {
            var kindTag = ex is StarlarkEvalException se ? $" [Kind={se.Kind}]" : "";
            return Fail($"Unhandled {ex.GetType().Name}{kindTag}: {ex.Message}\n{ex.StackTrace}");
        }
    }
}