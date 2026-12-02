using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;
using SharpStarlark.VarLabel;

namespace SharpStarlark.Tests;

/// <summary>
/// End-to-end variable-data label (VDP) batch benchmark exercising realistic
/// StrictFormulaMode compilation, single-threaded EvalRaw/ExecuteRaw/RowBuffer/Execute,
/// managed vs. <c>.star</c> <c>varlabel</c> extensions, parallel server-side batch rendering,
/// latency percentiles, and per-row GC pressure.
/// </summary>
public static class VdpLabelBenchmark
{
    public static string PathFor_BenchResult_Vdp =>
        Path.Combine(Shared.BaseFolder, "result_bench_vdp.txt");

    private const string LabelExprSource =
        """
        (
            prefix + "-" + stdx.format_int(serial, 6) + "|" +
            gtin12 + varlabel.check_digit_gs1(gtin12) + "|" +
            stdx.format_number(stdx.dec_mul(stdx.dec_mul(unit_price, qty), tax_rate), 2, ",", ".") + "|" +
            stdx.date_format(stdx.date_add(mfg_date, days = shelf_days), "YYMMDD")
        )
        """;

    private const string LabelScriptSource =
        """
        meta = json.decode(meta_json)
        gtin13 = gtin12 + varlabel.check_digit_gs1(gtin12)
        sku_tag = prefix + "-" + meta["origin"] + "-" + stdx.format_int(serial, 6)
        line_net = stdx.dec_mul(unit_price, qty)
        line_gross = stdx.dec_mul(line_net, tax_rate)
        price_eu = stdx.format_number(line_gross, 2, ",", ".")
        expiry_iso = stdx.date_add(mfg_date, days = shelf_days)
        expiry_gs1 = stdx.date_format(expiry_iso, "YYMMDD")
        printed_on = stdx.date_format(stdx.date_now(utc = True), "YYYY-MM-DD")
        clean_name = stdx.truncate(stdx.strip_accents(product_name), 32, "...")
        desc_lines = stdx.wrap_chars(clean_name, 16)
        payload = json.encode({
            "sku": sku_tag,
            "gtin13": gtin13,
            "price_eu": price_eu,
            "exp": expiry_gs1,
            "printed": printed_on,
            "lines": desc_lines,
            "cold": meta["cold"],
        })
        out = payload + "#" + stdx.crc32(payload)
        """;

    private static readonly string[] ExprGlobals =
    [
        "serial", "gtin12", "unit_price", "qty", "tax_rate", "mfg_date", "shelf_days",
    ];

    private static readonly string[] ScriptGlobals =
    [
        "serial", "product_name", "gtin12", "unit_price", "qty", "tax_rate", "mfg_date", "shelf_days", "meta_json",
    ];

    private readonly record struct ExprSlotBinder(
        StarlarkRowBuffer Buffer,
        int Serial,
        int Gtin12,
        int UnitPrice,
        int Qty,
        int TaxRate,
        int MfgDate,
        int ShelfDays)
    {
        public static ExprSlotBinder Create(StarlarkProgram program)
        {
            var buf = program.CreateRowBuffer();
            return new ExprSlotBinder(
                buf,
                buf.GetSlot("serial"),
                buf.GetSlot("gtin12"),
                buf.GetSlot("unit_price"),
                buf.GetSlot("qty"),
                buf.GetSlot("tax_rate"),
                buf.GetSlot("mfg_date"),
                buf.GetSlot("shelf_days"));
        }

        public StarlarkRowBuffer Bind(RowData row)
        {
            Buffer.Reset();
            return Buffer
                .Set(Serial, row.Serial)
                .Set(Gtin12, row.Gtin12)
                .Set(UnitPrice, row.UnitPrice)
                .Set(Qty, row.Qty)
                .Set(TaxRate, row.TaxRate)
                .Set(MfgDate, row.MfgDate)
                .Set(ShelfDays, row.ShelfDays);
        }
    }

    private readonly record struct ScriptSlotBinder(
        StarlarkRowBuffer Buffer,
        int Serial,
        int ProductName,
        int Gtin12,
        int UnitPrice,
        int Qty,
        int TaxRate,
        int MfgDate,
        int ShelfDays,
        int MetaJson)
    {
        public static ScriptSlotBinder Create(StarlarkProgram program)
        {
            var buf = program.CreateRowBuffer();
            return new ScriptSlotBinder(
                buf,
                buf.GetSlot("serial"),
                buf.GetSlot("product_name"),
                buf.GetSlot("gtin12"),
                buf.GetSlot("unit_price"),
                buf.GetSlot("qty"),
                buf.GetSlot("tax_rate"),
                buf.GetSlot("mfg_date"),
                buf.GetSlot("shelf_days"),
                buf.GetSlot("meta_json"));
        }

        public StarlarkRowBuffer Bind(RowData row)
        {
            Buffer.Reset();
            return Buffer
                .Set(Serial, row.Serial)
                .Set(ProductName, row.ProductName)
                .Set(Gtin12, row.Gtin12)
                .Set(UnitPrice, row.UnitPrice)
                .Set(Qty, row.Qty)
                .Set(TaxRate, row.TaxRate)
                .Set(MfgDate, row.MfgDate)
                .Set(ShelfDays, row.ShelfDays)
                .Set(MetaJson, row.MetaJson);
        }
    }

    private sealed record RowData(
        int Serial,
        string ProductName,
        string Gtin12,
        decimal UnitPrice,
        int Qty,
        decimal TaxRate,
        string MfgDate,
        int ShelfDays,
        string MetaJson,
        Dictionary<string, IStarlarkValue> RawDict,
        FrozenDictionary<string, IStarlarkValue> RawFrozen,
        FrozenDictionary<string, IStarlarkValue> ParallelFrozen,
        Dictionary<string, object?> ClrDict);

    private sealed record ScenarioResult(
        string Name,
        int Rows,
        double ElapsedMs,
        double RowsPerSec,
        double MeanUs,
        double P50Us,
        double P95Us,
        double P99Us,
        double AllocBytesPerRow,
        int Gen0,
        int Gen1,
        int Gen2,
        string OutputDigest);

    public static int Run(int rowCount = 10_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowCount);

        var jobTimestamp = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var env = CreateVdpEnvironment(jobTimestamp, managedVarLabel: false);
        var managedEnv = CreateVdpEnvironment(jobTimestamp, managedVarLabel: true);
        var contract = env.GetExecutionContract();

        var report = new StringBuilder();
        report.AppendLine($"SharpStarlark Variable-Data Label Benchmark ({rowCount:N0} rows)");
        report.AppendLine($"  Engine:   {contract.ExpressionEngine} / {contract.StandardExtensions} / {string.Join('+', contract.DomainExtensions)}");
        report.AppendLine($"  Profile:  {contract.ExecutionProfile} (decimal={contract.DecimalMode}, tz={contract.TimeZone}, clock={contract.ClockPolicy})");
        report.AppendLine($"  Runtime:  {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSDescription})");
        report.AppendLine($"  Cores:    {Environment.ProcessorCount}");
#if DEBUG
        report.AppendLine("  WARNING:  Running in DEBUG configuration! Re-run with `-c Release` for accurate numbers.");
#endif
        report.AppendLine();

        // 1. Cold compilation benchmark (50 iterations each, after Tier-1 warmup)
        for (var w = 0; w < 100; w++)
        {
            _ = env.Compile(LabelScriptSource, "label.star", ScriptGlobals);
            _ = env.CompileExpr(LabelExprSource, "label_expr.star", ExprGlobals);
        }
        Thread.Sleep(25);

        var compileScript = MeasureCompile("Compile(LabelScript)", iterations: 50, () =>
            env.Compile(LabelScriptSource, "label.star", ScriptGlobals));
        var compileExpr = MeasureCompile("CompileExpr(LabelExpr)", iterations: 50, () =>
            env.CompileExpr(LabelExprSource, "label_expr.star", ExprGlobals));

        report.AppendLine("Compilation (50 fresh compiles):");
        report.AppendLine($"  {compileScript.Name,-28} mean={compileScript.MeanUs,7:F1} us  p95={compileScript.P95Us,7:F1} us  alloc={compileScript.AllocBytesPerRow,9:N0} B/compile");
        report.AppendLine($"  {compileExpr.Name,-28} mean={compileExpr.MeanUs,7:F1} us  p95={compileExpr.P95Us,7:F1} us  alloc={compileExpr.AllocBytesPerRow,9:N0} B/compile");
        report.AppendLine();

        // Pre-compile once and warm up all execution paths thoroughly so Dynamic PGO Tier-1
        // recompilation finishes before Scenario 1 begins.
        var exprProg = env.CompileExpr(LabelExprSource, "label_expr.star", ExprGlobals);
        var scriptProg = env.Compile(LabelScriptSource, "label.star", ScriptGlobals);
        var scriptManagedProg = managedEnv.Compile(LabelScriptSource, "label_mgd.star", ScriptGlobals);

        var exprBinder = ExprSlotBinder.Create(exprProg);
        var scriptBinder = ScriptSlotBinder.Create(scriptProg);
        var scriptManagedBinder = ScriptSlotBinder.Create(scriptManagedProg);

        var warmupRows = GenerateRows(64);
        for (var i = 0; i < 4_000; i++)
        {
            var wr = warmupRows[i & 63];
            _ = exprProg.EvalRaw(wr.RawFrozen).AsString();
            _ = exprProg.EvalRaw(exprBinder.Bind(wr)).AsString();
            _ = scriptProg.ExecuteRaw(wr.RawFrozen).GetString("out");
            _ = scriptProg.ExecuteRaw(wr.RawDict).GetString("out");
            _ = scriptProg.Execute(scriptBinder.Bind(wr)).GetString("out");
            _ = scriptManagedProg.Execute(scriptManagedBinder.Bind(wr)).GetString("out");
            _ = scriptProg.Execute(wr.ClrDict).GetString("out");
        }
        Thread.Sleep(80);
        for (var i = 0; i < 512; i++)
        {
            var wr = warmupRows[i & 63];
            _ = exprProg.EvalRaw(wr.RawFrozen).AsString();
            _ = exprProg.EvalRaw(exprBinder.Bind(wr)).AsString();
            _ = scriptProg.ExecuteRaw(wr.RawFrozen).GetString("out");
            _ = scriptProg.ExecuteRaw(wr.RawDict).GetString("out");
            _ = scriptProg.Execute(scriptBinder.Bind(wr)).GetString("out");
            _ = scriptManagedProg.Execute(scriptManagedBinder.Bind(wr)).GetString("out");
            _ = scriptProg.Execute(wr.ClrDict).GetString("out");
        }

        var rows = GenerateRows(rowCount);
        var cores = Environment.ProcessorCount;

        // 2. Execute all scenarios on untouched per-scenario inputs
        var results = new List<ScenarioResult>
        {
            MeasureSingleThread(
                "EvalRaw (FrozenDict)",
                rows,
                row => exprProg.EvalRaw(row.RawFrozen).AsString()),

            MeasureSingleThread(
                "EvalRaw (RowBuffer)",
                rows,
                row => exprProg.EvalRaw(exprBinder.Bind(row)).AsString()),

            MeasureSingleThread(
                "ExecuteRaw (FrozenDict)",
                rows,
                row => scriptProg.ExecuteRaw(row.RawFrozen).GetString("out")),

            MeasureSingleThread(
                "ExecuteRaw (Dict copy)",
                rows,
                row => scriptProg.ExecuteRaw(row.RawDict).GetString("out")),

            MeasureSingleThread(
                "Execute (RowBuffer)",
                rows,
                row => scriptProg.Execute(scriptBinder.Bind(row)).GetString("out")),

            MeasureSingleThread(
                "Execute (RowBuffer + Mgd)",
                rows,
                row => scriptManagedProg.Execute(scriptManagedBinder.Bind(row)).GetString("out")),

            MeasureSingleThread(
                "Execute (CLR Marshal)",
                rows,
                row => scriptProg.Execute(row.ClrDict).GetString("out")),

            MeasureParallel(
                $"Parallel ExecuteRaw ({cores}T)",
                rows,
                row => scriptProg.ExecuteRaw(row.ParallelFrozen).GetString("out")),

            MeasureParallelLocal(
                $"Parallel RowBuffer ({cores}T)",
                rows,
                () => ScriptSlotBinder.Create(scriptProg),
                (row, binder) => scriptProg.Execute(binder.Bind(row)).GetString("out")),

            MeasureParallelLocal(
                $"Parallel RowBuf+Mgd ({cores}T)",
                rows,
                () => ScriptSlotBinder.Create(scriptManagedProg),
                (row, binder) => scriptManagedProg.Execute(binder.Bind(row)).GetString("out")),
        };

        report.AppendLine($"Batch Execution ({rowCount:N0} rows):");
        report.AppendLine($"  {"Scenario",-28} {"Total ms",9} {"Rows/sec",11} {"Mean us",9} {"p50 us",8} {"p95 us",8} {"p99 us",8} {"Alloc B/row",12} {"GC 0/1/2",10}");
        report.AppendLine($"  {new string('-', 28)} {new string('-', 9)} {new string('-', 11)} {new string('-', 9)} {new string('-', 8)} {new string('-', 8)} {new string('-', 8)} {new string('-', 12)} {new string('-', 10)}");

        foreach (var r in results)
        {
            var gcCol = $"{r.Gen0}/{r.Gen1}/{r.Gen2}";
            var p50Str = r.P50Us >= 0 ? $"{r.P50Us:F1}" : "-";
            var p95Str = r.P95Us >= 0 ? $"{r.P95Us:F1}" : "-";
            var p99Str = r.P99Us >= 0 ? $"{r.P99Us:F1}" : "-";
            report.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  {r.Name,-28} {r.ElapsedMs,9:F1} {r.RowsPerSec,11:N0} {r.MeanUs,9:F1} {p50Str,8} {p95Str,8} {p99Str,8} {r.AllocBytesPerRow,12:N0} {gcCol,10}"));
        }

        // 3. Determinism verification across expression scenarios and all 8 full-script scenarios
        var exprDigestExpected = results[0].OutputDigest;
        var scriptDigestExpected = results[2].OutputDigest;

        var deterministicOk = string.Equals(exprDigestExpected, results[1].OutputDigest, StringComparison.Ordinal);
        for (var i = 3; i < results.Count; i++)
        {
            if (!string.Equals(scriptDigestExpected, results[i].OutputDigest, StringComparison.Ordinal))
                deterministicOk = false;
        }

        report.AppendLine();
        report.AppendLine($"Determinism Digest (SHA-256 over length-prefixed UTF-8 records, {rowCount:N0} rows):");
        foreach (var r in results)
            report.AppendLine($"  {r.Name + ":",-28} {r.OutputDigest}");
        report.AppendLine($"  {"Parity Check:",-28} {(deterministicOk ? "OK (matching SHA-256 output digests)" : "FAILED (digest mismatch!)")}");

        var text = report.ToString();
        Console.Write(text);

        var dir = Path.GetDirectoryName(PathFor_BenchResult_Vdp);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(PathFor_BenchResult_Vdp, text, Encoding.UTF8);

        return deterministicOk ? 0 : 1;
    }

    private static StarlarkEnvironment CreateVdpEnvironment(DateTimeOffset fixedJobTime, bool managedVarLabel)
    {
        var env = StarlarkEnvironment.CreateStrictFormula()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithClock(() => fixedJobTime)
            .WithGlobalRaw("prefix", StarlarkString.Of("LBL"));

        return managedVarLabel ? env.WithVarLabelManaged() : env.WithVarLabel();
    }

    private static Dictionary<string, IStarlarkValue> CreateFreshRawRow(
        int serial,
        string productName,
        string gtin12,
        string unitPriceStr,
        int qty,
        string taxRateStr,
        string mfgDate,
        int shelfDays,
        string metaJson) =>
        new(9, StringComparer.Ordinal)
        {
            ["serial"] = StarlarkInt.Of(serial),
            ["product_name"] = StarlarkString.Of(productName),
            ["gtin12"] = StarlarkString.Of(gtin12),
            ["unit_price"] = StarlarkString.Of(unitPriceStr),
            ["qty"] = StarlarkInt.Of(qty),
            ["tax_rate"] = StarlarkString.Of(taxRateStr),
            ["mfg_date"] = StarlarkString.Of(mfgDate),
            ["shelf_days"] = StarlarkInt.Of(shelfDays),
            ["meta_json"] = StarlarkString.Of(metaJson),
        };

    private static RowData[] GenerateRows(int rowCount)
    {
        string[] productTemplates =
        [
            "Café Espresso Résumé 250g — München Edition",
            "Crème Brûlée Vanilla Dessert 180g (Chilled)",
            "São Paulo Single-Origin Roast Beans 500g",
            "Ångström Precision Thermal Labels 100×50mm",
            "Jalapeño Smoked Cheddar Block 400g Export",
            "Naïve Organic Olive Oil Extra Virgin 750ml",
            "Zürich Dark Chocolate 85% Cacao Bar 100g",
            "Piña Colada Sparkling Beverage 330ml Can",
        ];

        string[] origins = ["DE", "FR", "BR", "SE", "US", "ES", "CH", "IT"];
        decimal[] taxRates = [1.07m, 1.19m, 1.20m, 1.05m, 1.10m, 1.21m];
        string[] mfgDates = ["2026-10-01", "2026-10-15", "2026-11-01", "2026-11-15", "2026-11-28"];

        var rows = new RowData[rowCount];
        for (var i = 0; i < rowCount; i++)
        {
            var serial = 100_000 + i;
            var productName = productTemplates[i % productTemplates.Length];
            var gtin12 = string.Create(CultureInfo.InvariantCulture, $"400638{i:D6}");
            var unitPrice = 1.25m + (i % 497) * 0.37m;
            var unitPriceStr = unitPrice.ToString(CultureInfo.InvariantCulture);
            var qty = 1 + (i % 24);
            var taxRate = taxRates[i % taxRates.Length];
            var taxRateStr = taxRate.ToString(CultureInfo.InvariantCulture);
            var mfgDate = mfgDates[i % mfgDates.Length];
            var shelfDays = 30 + (i % 12) * 30;
            var origin = origins[i % origins.Length];
            var cold = (i & 1) == 0 ? "true" : "false";
            var metaJson = $"{{\"origin\":\"{origin}\",\"lot\":\"L{i % 97:D2}\",\"cold\":{cold}}}";

            var rawDict = CreateFreshRawRow(serial, productName, gtin12, unitPriceStr, qty, taxRateStr, mfgDate, shelfDays, metaJson);
            var rawFrozen = CreateFreshRawRow(serial, productName, gtin12, unitPriceStr, qty, taxRateStr, mfgDate, shelfDays, metaJson)
                .ToFrozenDictionary(StringComparer.Ordinal);
            var parallelFrozen = CreateFreshRawRow(serial, productName, gtin12, unitPriceStr, qty, taxRateStr, mfgDate, shelfDays, metaJson)
                .ToFrozenDictionary(StringComparer.Ordinal);

            var clrDict = new Dictionary<string, object?>(9, StringComparer.Ordinal)
            {
                ["serial"] = serial,
                ["product_name"] = productName,
                ["gtin12"] = gtin12,
                ["unit_price"] = unitPrice,
                ["qty"] = qty,
                ["tax_rate"] = taxRate,
                ["mfg_date"] = mfgDate,
                ["shelf_days"] = shelfDays,
                ["meta_json"] = metaJson,
            };

            rows[i] = new RowData(
                serial,
                productName,
                gtin12,
                unitPrice,
                qty,
                taxRate,
                mfgDate,
                shelfDays,
                metaJson,
                rawDict,
                rawFrozen,
                parallelFrozen,
                clrDict);
        }

        return rows;
    }

    private static ScenarioResult MeasureCompile(string name, int iterations, Action compile)
    {
        compile();
        ForceFullGc();

        var samples = new long[iterations];
        var g0Before = GC.CollectionCount(0);
        var g1Before = GC.CollectionCount(1);
        var g2Before = GC.CollectionCount(2);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var totalStart = Stopwatch.GetTimestamp();

        for (var i = 0; i < iterations; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            compile();
            samples[i] = Stopwatch.GetTimestamp() - t0;
        }

        var totalTicks = Stopwatch.GetTimestamp() - totalStart;
        var totalAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        var g0 = GC.CollectionCount(0) - g0Before;
        var g1 = GC.CollectionCount(1) - g1Before;
        var g2 = GC.CollectionCount(2) - g2Before;

        Array.Sort(samples);
        var tickToUs = 1_000_000.0 / Stopwatch.Frequency;
        var elapsedMs = totalTicks * 1_000.0 / Stopwatch.Frequency;

        return new ScenarioResult(
            name,
            iterations,
            elapsedMs,
            iterations / (elapsedMs / 1000.0),
            elapsedMs * 1000.0 / iterations,
            Percentile(samples, 0.50) * tickToUs,
            Percentile(samples, 0.95) * tickToUs,
            Percentile(samples, 0.99) * tickToUs,
            (double)totalAlloc / iterations,
            g0,
            g1,
            g2,
            "");
    }

    private static ScenarioResult MeasureSingleThread(
        string name,
        RowData[] rows,
        Func<RowData, string> executeRow)
    {
        ForceFullGc();

        var n = rows.Length;
        var samples = new long[n];
        var outputs = new string[n];

        var g0Before = GC.CollectionCount(0);
        var g1Before = GC.CollectionCount(1);
        var g2Before = GC.CollectionCount(2);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var totalStart = Stopwatch.GetTimestamp();

        for (var i = 0; i < n; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            outputs[i] = executeRow(rows[i]);
            samples[i] = Stopwatch.GetTimestamp() - t0;
        }

        var totalTicks = Stopwatch.GetTimestamp() - totalStart;
        var totalAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        var g0 = GC.CollectionCount(0) - g0Before;
        var g1 = GC.CollectionCount(1) - g1Before;
        var g2 = GC.CollectionCount(2) - g2Before;

        var digest = ComputeOutputsSha256(outputs);

        Array.Sort(samples);
        var tickToUs = 1_000_000.0 / Stopwatch.Frequency;
        var elapsedMs = totalTicks * 1_000.0 / Stopwatch.Frequency;

        return new ScenarioResult(
            name,
            n,
            elapsedMs,
            n / (elapsedMs / 1000.0),
            elapsedMs * 1000.0 / n,
            Percentile(samples, 0.50) * tickToUs,
            Percentile(samples, 0.95) * tickToUs,
            Percentile(samples, 0.99) * tickToUs,
            (double)totalAlloc / n,
            g0,
            g1,
            g2,
            digest);
    }

    private static ScenarioResult MeasureParallel(
        string name,
        RowData[] rows,
        Func<RowData, string> executeRow)
    {
        ForceFullGc();

        var n = rows.Length;
        var outputs = new string[n];

        var g0Before = GC.CollectionCount(0);
        var g1Before = GC.CollectionCount(1);
        var g2Before = GC.CollectionCount(2);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var totalStart = Stopwatch.GetTimestamp();

        Parallel.For(0, n, i =>
        {
            outputs[i] = executeRow(rows[i]);
        });

        var totalTicks = Stopwatch.GetTimestamp() - totalStart;
        var totalAlloc = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        var g0 = GC.CollectionCount(0) - g0Before;
        var g1 = GC.CollectionCount(1) - g1Before;
        var g2 = GC.CollectionCount(2) - g2Before;

        var digest = ComputeOutputsSha256(outputs);

        var elapsedMs = totalTicks * 1_000.0 / Stopwatch.Frequency;
        return new ScenarioResult(
            name,
            n,
            elapsedMs,
            n / (elapsedMs / 1000.0),
            elapsedMs * 1000.0 / n,
            P50Us: -1,
            P95Us: -1,
            P99Us: -1,
            (double)totalAlloc / n,
            g0,
            g1,
            g2,
            digest);
    }

    private static ScenarioResult MeasureParallelLocal<TLocal>(
        string name,
        RowData[] rows,
        Func<TLocal> localInit,
        Func<RowData, TLocal, string> executeRow)
    {
        ForceFullGc();

        var n = rows.Length;
        var outputs = new string[n];

        var g0Before = GC.CollectionCount(0);
        var g1Before = GC.CollectionCount(1);
        var g2Before = GC.CollectionCount(2);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var totalStart = Stopwatch.GetTimestamp();

        Parallel.For(
            0,
            n,
            localInit,
            (i, _, local) =>
            {
                outputs[i] = executeRow(rows[i], local);
                return local;
            },
            static _ => { });

        var totalTicks = Stopwatch.GetTimestamp() - totalStart;
        var totalAlloc = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        var g0 = GC.CollectionCount(0) - g0Before;
        var g1 = GC.CollectionCount(1) - g1Before;
        var g2 = GC.CollectionCount(2) - g2Before;

        var digest = ComputeOutputsSha256(outputs);

        var elapsedMs = totalTicks * 1_000.0 / Stopwatch.Frequency;
        return new ScenarioResult(
            name,
            n,
            elapsedMs,
            n / (elapsedMs / 1000.0),
            elapsedMs * 1000.0 / n,
            P50Us: -1,
            P95Us: -1,
            P99Us: -1,
            (double)totalAlloc / n,
            g0,
            g1,
            g2,
            digest);
    }

    private static string ComputeOutputsSha256(string[] outputs)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lenBuf = stackalloc byte[4];
        byte[] scratch = new byte[512];

        for (var i = 0; i < outputs.Length; i++)
        {
            var s = outputs[i];
            var byteCount = Encoding.UTF8.GetByteCount(s);
            if (byteCount > scratch.Length)
                scratch = new byte[byteCount];

            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, byteCount);
            hasher.AppendData(lenBuf);

            var written = Encoding.UTF8.GetBytes(s, scratch);
            hasher.AppendData(scratch, 0, written);
        }

        Span<byte> hash = stackalloc byte[32];
        hasher.GetHashAndReset(hash);
        return Convert.ToHexStringLower(hash);
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static long Percentile(long[] sorted, double p)
    {
        var idx = (int)Math.Clamp(Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }
}