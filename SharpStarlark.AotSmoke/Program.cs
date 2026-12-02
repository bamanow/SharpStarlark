using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using SharpStarlark.Determinism;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;
using SharpStarlark.VarLabel;

// Windows x64:
//   Remove-Item -Recurse -Force SharpStarlark\obj, SharpStarlark.AotSmoke\obj -ErrorAction SilentlyContinue
//   dotnet publish SharpStarlark.AotSmoke -c Release -r win-x64
//   SharpStarlark.AotSmoke\bin\Release\net10.0\win-x64\publish\SharpStarlark.AotSmoke.exe
// Linux x64 (Docker / WSL):
//   rm -rf SharpStarlark/obj SharpStarlark.AotSmoke/obj
//   dotnet publish SharpStarlark.AotSmoke -c Release -r linux-x64
//   ./SharpStarlark.AotSmoke/bin/Release/net10.0/linux-x64/publish/SharpStarlark.AotSmoke

var resultPath = System.IO.Path.Combine(AppContext.BaseDirectory, "results_aot_smoke.txt");
var report = new StringBuilder();
report.AppendLine("SharpStarlark Native AOT Smoke Report");
report.AppendLine($"  TimestampUtc: {DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
report.AppendLine($"  Engine:       {StarlarkEngineInfo.EngineIdentifier} / {StarlarkEngineInfo.StdxIdentifier} / {VarLabelExtension.Identifier}");
report.AppendLine($"  Runtime:      {RuntimeInformation.FrameworkDescription}");
report.AppendLine($"  OS:           {RuntimeInformation.OSDescription}");
report.AppendLine($"  RID:          {RuntimeInformation.RuntimeIdentifier} ({RuntimeInformation.ProcessArchitecture})");
report.AppendLine($"  NativeAOT:    {!RuntimeFeature.IsDynamicCodeCompiled}");
report.AppendLine();

int SaveAndReturn(int exitCode)
{
    System.IO.File.WriteAllText(resultPath, report.ToString(), Encoding.UTF8);
    Console.WriteLine($"Saved: {resultPath}");
    return exitCode;
}

int Fail(string message)
{
    Console.Error.WriteLine($"FAIL: {message}");
    report.AppendLine("Status: FAILED");
    report.AppendLine($"FAIL: {message}");
    return SaveAndReturn(1);
}

try
{
    // 1. Startup globalization self-check (guards against silent InvariantGlobalization no-ops)
    TextBuiltins.EnsureUnicodeNormalizationSupported();

    // 2. Core stdlib + stdx + trusted varlabel .star + StarlarkValues + WithStructRaw + ExecuteRaw / StarlarkRowBuffer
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
        .WithGlobalRaw("prefix", StarlarkValues.String("AOT"))
        .WithStructRaw("cfg", new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
        {
            ["tags"] = StarlarkValues.List(["EU", "DE"]),
            ["meta"] = StarlarkValues.Dict([("cold", StarlarkValues.True)]),
        })
        .WithBuiltin("triple", static (_, b, args, kwargs) =>
        {
            var n = new ArgBox<int>();
            Unpack.PositionalArgs(b.Name, args, kwargs, 1, n);
            return StarlarkInt.Of(n.Value * 3);
        });

    var prog = env.Compile(
        """
        payload = json.encode({
            "tag": prefix + "-" + cfg.tags[0] + "-" + stdx.format_int(triple(row), 4),
            "cold": cfg.meta["cold"],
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
        filename: "smoke.star",
        dynamicGlobals: ["row", "unused_col"]);

    var rowBuf = prog.CreateRowBuffer();
    var rowSlot = rowBuf.GetSlot("row");
    var unusedSlot = rowBuf.GetSlot("unused_col");
    if (rowSlot < 0 || unusedSlot != -1)
        return Fail($"Unexpected slot binding indices: row={rowSlot}, unused_col={unusedSlot}");

    rowBuf.Set(rowSlot, 14).Set(unusedSlot, "ignored");
    var res = prog.Execute(rowBuf);

    var output = res.GetString("payload");
    const string expected = "{\"b64_bytes_len\":3,\"b64_dec\":\"hello\",\"b64_enc\":\"aGVsbG8=\",\"b64_ok\":true,\"cold\":true,\"crc32\":\"3610a686\",\"crc64\":\"40544a306137b6ec\",\"csv_all_len\":2,\"csv_qty\":\"3\",\"csv_row\":\"a,\\\"b,c\\\"\",\"gtin_chk\":\"1\",\"hour\":12,\"md5\":\"5d41402abc4b2a76b9719d911017c592\",\"sha1\":\"aaf4c61ddcc5e8a2dabede0f3b482cd9aea9434d\",\"sha256\":\"2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824\",\"sha512\":\"9b71d224bd62f3785d96d46ad3ea3d73319bfbc2890caadae2dff72519673ca72323c3d99ba5c11d7c7acc6e14b8c5da0c4663475c2e5c3adef46f73bcdec043\",\"tag\":\"AOT-EU-0042\",\"today\":\"20261127\",\"total\":\"1,358,024,679,135,802.46\"}";
    if (output != expected)
        return Fail($"core payload mismatch: expected {expected}, got {output}");

    if (res.Get("payload") is not string clrPayload || clrPayload != expected)
        return Fail("AOT-safe ExecutionResult.Get(string) mismatch");

    // 3. CreateStrictFormula + order-independent WithStandardLibraries + ExecutionContract + EvalRaw
    var strictEnv = StarlarkEnvironment.CreateStrictFormula()
        .WithStandardLibraries()
        .WithStdx(StdxModules.Text | StdxModules.Number)
        .WithVarLabel();

    var strictProg = strictEnv.CompileExpr(
        """
        stdx.strip_accents(city) + "|" + stdx.pad_left(stdx.slice_chars(code, 0, 3), 5, "0") + "|" + ",".join(stdx.wrap_chars("alpha beta gamma", 10)) + "|" + varlabel.check_digit_luhn("7992739871") + "|" + str(math.ceil(2.1))
        """,
        filename: "formula.star",
        dynamicGlobals: ["city", "code"]);

    var requiredContract = new StarlarkExecutionContract
    {
        ExpressionEngine = StarlarkEngineInfo.EngineIdentifier,
        StandardExtensions = StarlarkEngineInfo.StdxIdentifier,
        StandardExtensionModules = ["text", "number"],
        DomainExtensions = [VarLabelExtension.Identifier],
        ExecutionProfile = StarlarkEngineInfo.StrictFormulaProfileIdentifier,
        DecimalMode = "string",
        TimeZone = "UTC",
        ClockPolicy = "disabled",
    };
    if (!strictProg.ExecutionContract.IsCompatibleWith(requiredContract, out var mismatch))
        return Fail($"StrictFormula contract mismatch: {mismatch}");

    if (strictProg.ExecutionContract != requiredContract)
        return Fail("StrictFormula StarlarkExecutionContract value equality mismatch");

    // Requiring full stdx (all 6 modules) must fail cleanly when runtime only provides Text | Number
    var fullStdxContract = requiredContract with { StandardExtensionModules = ["text", "number", "date"] };
    if (strictProg.ExecutionContract.IsCompatibleWith(fullStdxContract, out var missingDateReason) ||
        !missingDateReason.Contains("date", StringComparison.Ordinal))
    {
        return Fail("StrictFormula subset contract failed to detect missing 'date' module");
    }

    var frozenOverrides = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
    {
        ["city"] = StarlarkString.Of("München"),
        ["code"] = StarlarkString.Of("€10.50"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    var strictOut = strictProg.EvalRaw(frozenOverrides).AsString();
    const string expectedStrict = "Munchen|00€10|alpha beta,gamma|3|3";
    if (strictOut != expectedStrict)
        return Fail($"strict formula mismatch: expected {expectedStrict}, got {strictOut}");

    // 4. CreateRestrictedCloud + json.decode + math + struct + module + set + CallRaw + non-generic Eval
    var cloudEnv = StarlarkEnvironment.CreateRestrictedCloud()
        .WithStandardLibraries(predeclareModules: true);

    var cloudProg = cloudEnv.Compile(
        """
        def compute(raw_json):
            obj = json.decode(raw_json)
            s = struct(a = obj["x"], b = math.ceil(2.1))
            m = module("m", total = s.a + s.b)
            uniq = set([1, 2, 2, 3])
            return m.total + len(uniq)
        """,
        filename: "cloud.star");

    var cloudRes = cloudProg.Execute();
    var callVal = cloudRes.CallRaw("compute", StarlarkTuple.Of(StarlarkString.Of("{\"x\": 10}")));
    if (StarlarkInt.AsInt32(callVal) != 16)
        return Fail($"cloud CallRaw mismatch: expected 16, got {callVal}");

    var evalObj = cloudEnv.CompileExpr("[1, 2, 3]").Eval();
    if (evalObj is not List<object?> list || list.Count != 3 ||
        (long)list[0]! != 1L || (long)list[1]! != 2L || (long)list[2]! != 3L)
    {
        return Fail("AOT-safe StarlarkProgram.Eval() list conversion mismatch");
    }

    // 5. StarlarkExecutionOptions: monotonic Timeout, MaxSteps tightening, CancellationToken
    var loopProg = new StarlarkEnvironment()
        .WithFileOptions(new FileOptions { While = true, TopLevelControl = true, GlobalReassign = true })
        .Compile("i = 0\nwhile True:\n    i += 1", filename: "loop.star");

    try
    {
        _ = loopProg.Execute(new StarlarkExecutionOptions { Timeout = TimeSpan.FromMilliseconds(30) });
        return Fail("Timeout option did not interrupt infinite loop");
    }
    catch (StarlarkEvalException ex) when (ex.Kind == StarlarkErrorKind.Cancelled && ex.Message.Contains("timeout", StringComparison.Ordinal))
    {
        // expected
    }

    try
    {
        _ = loopProg.Execute(new StarlarkExecutionOptions { MaxSteps = 50 });
        return Fail("MaxSteps option did not interrupt infinite loop");
    }
    catch (StarlarkEvalException ex) when (ex.Kind == StarlarkErrorKind.StepLimitExceeded)
    {
        // expected
    }

    using (var cts = new CancellationTokenSource())
    {
        cts.Cancel();
        try
        {
            _ = loopProg.Execute(new StarlarkExecutionOptions { CancellationToken = cts.Token });
            return Fail("Pre-cancelled CancellationToken did not abort Execute");
        }
        catch (StarlarkEvalException ex) when (ex.Kind == StarlarkErrorKind.Cancelled)
        {
            // expected
        }
    }

    // 6. Cross-platform determinism golden SHA-256 digest & contract check
    var det = CrossPlatformDeterminismSuite.Run();
    CrossPlatformDeterminismSuite.VerifyBaseline(det);

    var detRepeat = CrossPlatformDeterminismSuite.Run();
    if (!string.Equals(det.PortableSha256, detRepeat.PortableSha256, StringComparison.Ordinal))
        return Fail($"Determinism suite non-repeatable: {det.PortableSha256} != {detRepeat.PortableSha256}");

    var detLine = $"DETERMINISM[{det.EngineIdentifier} + {det.StdxIdentifier} + {string.Join('+', det.ExecutionContract.DomainExtensions)} @ {det.ExecutionContract.ExecutionProfile}] records={det.RecordCount} sha256={det.PortableSha256}";
    Console.WriteLine(detLine);
    report.AppendLine(detLine);

    if (det.SystemIanaChecked)
    {
        var tzLine = $"IANA_TZ sha256={det.SystemIanaSha256}";
        Console.WriteLine(tzLine);
        report.AppendLine(tzLine);
    }

    var okLine = $"OK: {output}";
    Console.WriteLine(okLine);
    report.AppendLine("Status: OK");
    report.AppendLine(okLine);
    return SaveAndReturn(0);
}
catch (Exception ex)
{
    return Fail($"Unhandled {ex.GetType().Name}: {ex.Message}");
}