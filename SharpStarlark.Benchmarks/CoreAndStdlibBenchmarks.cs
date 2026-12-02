using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;
using SharpStarlark.VarLabel;

namespace SharpStarlark.Benchmarks;

[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class CompilationBenchmarks
{
    private StarlarkEnvironment _strictEnv = null!;
    private StarlarkEnvironment _defaultEnv = null!;
    private string _exprSource = null!;
    private string _labelScriptSource = null!;
    private string _mediumModuleSource = null!;

    [GlobalSetup]
    public void Setup()
    {
        _strictEnv = StarlarkEnvironment.CreateStrictFormula()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithVarLabel()
            .WithGlobalRaw("prefix", StarlarkString.Of("LBL"));

        _defaultEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithVarLabel();

        _exprSource =
            """
            (
                prefix + "-" + stdx.format_int(serial, 6) + "|" +
                gtin12 + varlabel.check_digit_gs1(gtin12) + "|" +
                stdx.format_number(stdx.dec_mul(unit_price, qty), 2, ",", ".")
            )
            """;

        _labelScriptSource =
            """
            meta = json.decode(meta_json)
            gtin13 = gtin12 + varlabel.check_digit_gs1(gtin12)
            sku_tag = prefix + "-" + meta["origin"] + "-" + stdx.format_int(serial, 6)
            line_gross = stdx.dec_mul(stdx.dec_mul(unit_price, qty), tax_rate)
            price_eu = stdx.format_number(line_gross, 2, ",", ".")
            expiry = stdx.date_format(stdx.date_add(mfg_date, days = shelf_days), "YYMMDD")
            clean_name = stdx.truncate(stdx.strip_accents(product_name), 32, "...")
            payload = json.encode({"sku": sku_tag, "gtin13": gtin13, "price": price_eu, "exp": expiry, "name": clean_name})
            out = payload + "#" + stdx.crc32(payload)
            """;

        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < 20; i++)
        {
            sb.AppendLine($"def helper_{i}(x, y = {i}):");
            sb.AppendLine($"    acc = [k * x + y for k in range(10) if k % 2 == 0]");
            sb.AppendLine($"    return {{\"id\": {i}, \"sum\": len(acc), \"tag\": str(x) + \"-\" + str(y)}}");
        }
        sb.AppendLine("result = helper_19(42)");
        _mediumModuleSource = sb.ToString();
    }

    [Benchmark(Baseline = true)]
    public StarlarkProgram Compile_LabelExpr() =>
        _strictEnv.CompileExpr(_exprSource, "expr.star", ["serial", "gtin12", "unit_price", "qty"]);

    [Benchmark]
    public StarlarkProgram Compile_LabelScript() =>
        _strictEnv.Compile(
            _labelScriptSource,
            "label.star",
            ["serial", "product_name", "gtin12", "unit_price", "qty", "tax_rate", "mfg_date", "shelf_days", "meta_json"]);

    [Benchmark]
    public StarlarkProgram Compile_MediumModule_20Functions() =>
        _defaultEnv.Compile(_mediumModuleSource, "medium.star");
}

[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class InterpreterCoreBenchmarks
{
    private StarlarkProgram _arithLoop = null!;
    private StarlarkProgram _listComp = null!;
    private StarlarkProgram _dictLookup = null!;
    private StarlarkProgram _closureCalls = null!;
    private StarlarkProgram _stringOps = null!;
    private StarlarkProgram _setOps = null!;

    [GlobalSetup]
    public void Setup()
    {
        var env = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions
            {
                Set = true,
                TopLevelControl = true,
                GlobalReassign = true,
            });

        _arithLoop = env.Compile("""
            def run():
                s = 0
                for i in range(500):
                    s += (i * 3 - 1) // 2
                return s
            out = run()
            """);

        _listComp = env.Compile("out = [i * i for i in range(500) if i % 2 == 0]");

        _dictLookup = env.Compile("""
            def run():
                d = {str(i): i for i in range(200)}
                total = 0
                for i in range(200):
                    total += d[str(i)]
                return total
            out = run()
            """);

        _closureCalls = env.Compile("""
            def make_adder(base):
                return lambda x: base + x
            def run():
                add7 = make_adder(7)
                total = 0
                for i in range(300):
                    total += add7(i)
                return total
            out = run()
            """);

        _stringOps = env.Compile("""
            def run():
                parts = ["SKU-" + str(i) for i in range(100)]
                joined = ",".join(parts)
                return len(joined.replace("SKU", "ITEM").split(","))
            out = run()
            """);

        _setOps = env.Compile("""
            a = set(range(200))
            b = set(range(100, 300))
            out = len((a | b) - (a & b))
            """);
    }

    [Benchmark(Baseline = true)]
    public IStarlarkValue ArithLoop_500() => _arithLoop.Execute().GetRaw("out")!;

    [Benchmark]
    public IStarlarkValue ListComp_500() => _listComp.Execute().GetRaw("out")!;

    [Benchmark]
    public IStarlarkValue DictBuildAndLookup_200() => _dictLookup.Execute().GetRaw("out")!;

    [Benchmark]
    public IStarlarkValue ClosureCalls_300() => _closureCalls.Execute().GetRaw("out")!;

    [Benchmark]
    public IStarlarkValue StringJoinReplaceSplit_100() => _stringOps.Execute().GetRaw("out")!;

    [Benchmark]
    public IStarlarkValue SetAlgebra_200() => _setOps.Execute().GetRaw("out")!;
}

[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class StdlibAndStdxBenchmarks
{
    private StarlarkProgram _jsonRoundTrip = null!;
    private StarlarkProgram _csvRoundTrip = null!;
    private StarlarkProgram _sha256_4K = null!;
    private StarlarkProgram _crc32_4K = null!;
    private StarlarkProgram _base64_4K = null!;
    private StarlarkProgram _decimalBatch = null!;
    private StarlarkProgram _textUnicode = null!;
    private StarlarkProgram _dateAndBarcode = null!;

    private Dictionary<string, IStarlarkValue> _jsonArg = null!;
    private Dictionary<string, IStarlarkValue> _csvArg = null!;
    private Dictionary<string, IStarlarkValue> _payload4KArg = null!;

    [GlobalSetup]
    public void Setup()
    {
        var env = StarlarkEnvironment.CreateStrictFormula()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithVarLabel()
            .WithClock(static () => new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

        var jsonPayload = "[" + string.Join(',', Enumerable.Range(0, 50)
            .Select(i => $"{{\"id\":{i},\"sku\":\"SKU-{i:D4}\",\"price\":\"{12.50m + i}\",\"active\":true}}")) + "]";
        _jsonArg = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
        {
            ["raw"] = StarlarkString.Of(jsonPayload),
        };
        _jsonRoundTrip = env.CompileExpr("json.encode(json.decode(raw))", dynamicGlobals: ["raw"]);

        var csvPayload = "id,sku,name,qty\n" + string.Concat(Enumerable.Range(0, 50)
            .Select(i => $"{i},SKU-{i:D4},\"Product {i}, Special\",{i + 1}\n"));
        _csvArg = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
        {
            ["raw"] = StarlarkString.Of(csvPayload),
        };
        _csvRoundTrip = env.CompileExpr("stdx.csv_write_all(stdx.csv_read_all(raw))", dynamicGlobals: ["raw"]);

        var bytes4K = new byte[4096];
        for (var i = 0; i < bytes4K.Length; i++)
            bytes4K[i] = (byte)((i * 37 + 13) & 0xFF);
        _payload4KArg = new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
        {
            ["data"] = StarlarkBytes.Of(bytes4K),
        };

        _sha256_4K = env.CompileExpr("stdx.sha256(data)", dynamicGlobals: ["data"]);
        _crc32_4K = env.CompileExpr("stdx.crc32(data)", dynamicGlobals: ["data"]);
        _base64_4K = env.CompileExpr("stdx.base64_decode_bytes(stdx.base64_encode(data))", dynamicGlobals: ["data"]);

        _decimalBatch = env.CompileExpr(
            "stdx.format_number(stdx.dec_div(stdx.dec_mul('1234567890123456.78', '1.19'), '3', 4), 2, ',', '.')");

        _textUnicode = env.CompileExpr(
            "stdx.wrap_chars(stdx.truncate(stdx.strip_accents('Café Espresso Résumé 250g — München Edition'), 32, '...'), 16)");

        _dateAndBarcode = env.CompileExpr(
            "stdx.date_format(stdx.date_add('2026-11-28', months = 6, days = 15), 'YYMMDD') + ':' + varlabel.check_digit_gs1('400638133393')");
    }

    [Benchmark(Baseline = true)]
    public IStarlarkValue DateAndBarcode_Single() => _dateAndBarcode.EvalRaw();

    [Benchmark]
    public IStarlarkValue DecimalExact_MulDivFormat() => _decimalBatch.EvalRaw();

    [Benchmark]
    public IStarlarkValue TextUnicode_AccentTruncWrap() => _textUnicode.EvalRaw();

    [Benchmark]
    public IStarlarkValue Crc32_4KiB() => _crc32_4K.EvalRaw(_payload4KArg);

    [Benchmark]
    public IStarlarkValue Sha256_4KiB() => _sha256_4K.EvalRaw(_payload4KArg);

    [Benchmark]
    public IStarlarkValue Base64_RoundTrip_4KiB() => _base64_4K.EvalRaw(_payload4KArg);

    [Benchmark]
    public IStarlarkValue Json_DecodeEncode_50Objs() => _jsonRoundTrip.EvalRaw(_jsonArg);

    [Benchmark]
    public IStarlarkValue Csv_ReadWrite_50Rows() => _csvRoundTrip.EvalRaw(_csvArg);
}