using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;
using SharpStarlark.VarLabel;

namespace SharpStarlark.Determinism;

/// <summary>
/// AOT- and browser-WASM-compatible cross-platform determinism verification suite.
/// Produces a canonical SHA-256 digest over length-prefixed UTF-8 records covering core Starlark,
/// exact decimals, Unicode normalization/slicing, calendar math, checksums, Base64, CSV, JSON,
/// custom timezones, trusted <c>varlabel</c> Starlark helpers, and a 200-row VDP batch.
/// </summary>
public static class CrossPlatformDeterminismSuite
{
    public const string ExpectedEngineIdentifier = "sharpstarlark/1.0";
    public const string ExpectedStdxIdentifier = "stdx/1.0";
    public const string ExpectedVarLabelIdentifier = VarLabelExtension.Identifier;
    public const string ExpectedProfileIdentifier = StarlarkEngineInfo.StrictFormulaProfileIdentifier;
    public const int ExpectedPortableRecordCount = 207;

    /// <summary>
    /// Canonical SHA-256 baseline verified across Windows x64 Native AOT, Linux x64 Native AOT,
    /// CoreCLR (.NET 10), and browser WebAssembly.
    /// </summary>
    public const string ExpectedPortableSha256 =
        "231f332261af714675cc692296f50f91ecb9b753bb5b1cba3cc1fbc36d7b6de0";

    /// <summary>
    /// Canonical persisted template execution contract verified by <see cref="VerifyBaseline"/>.
    /// </summary>
    public static StarlarkExecutionContract ExpectedTemplateContract { get; } = new()
    {
        ExpressionEngine = ExpectedEngineIdentifier,
        StandardExtensions = ExpectedStdxIdentifier,
        DomainExtensions = [ExpectedVarLabelIdentifier],
        ExecutionProfile = ExpectedProfileIdentifier,
        DecimalMode = "string",
        TimeZone = "UTC",
        ClockPolicy = "custom",
    };

    private static readonly (string Key, string ExpectedValue)[] ExpectedCoreRecords =
    [
        ("r_dec", "0.3|0.01|1469135789246913.5682|0.333333|0|2|-3|0|1|-1|1.234.567.890.123.456,78|-00042|00ff"),
        ("r_unicode", "9|4|10😀|Cafe Munchen Sao Paulo Angstrom e ßøł|€10.…|00042|€😀😀😀|Café;München;São Paulo"),
        ("r_dates", "2025-12-29/2026-W01-1|2027-01-01/2026-W53-5|2024-02-29|2026-02-28|25|2026-11-27T12:00:00+03:00 C3"),
        ("r_barcodes", "1|3|W"),
        ("r_digests", "e3808e08|40544a306137b6ec|9b1edae5dbb937b1|53c1111d27800000|3c3eeee2d8100000|9c4a6843587282ac492300632cbb2f31|d425fa4bbfd2969e6683a8fa91db130c915d032e|35eb4a508df42f7e60d59cae1721511c954d436529801ff913ec5b829402d192|3abd7e5b7e1c794cfa7d97350ff51d6cdbce0bb693ecd1415def21f4903e00867b09da22f5aab06b365c121a3a69a03469de4b8816f6133a270c46cd833b7bcf"),
        ("r_codecs", "c3ViamVjdHM_X2Q9MQ|subjects?_d=1|3|a,b\n\"x,y\",\"q\"\"r\"\n"),
        ("r_core", "1.005|1000000000000000.500000|-0.000000e+00|{\n  \"a\": \"\\u003c\\u003e\\u0026€\",\n  \"b\": [\n    1,\n    2\n  ]\n}|[(1, \"a\"), (2, \"b\"), (2, \"a\")]"),
    ];

    public sealed record DeterminismReport(
        string EngineIdentifier,
        string StdxIdentifier,
        int RecordCount,
        string PortableSha256,
        bool SystemIanaChecked,
        string? SystemIanaSha256,
        IReadOnlyList<(string Key, string Value)> Records)
    {
        public StarlarkExecutionContract ExecutionContract { get; init; } = ExpectedTemplateContract;
    }

    public static DeterminismReport Run()
    {
        TextBuiltins.EnsureUnicodeNormalizationSupported();

        var customTz = TimeZoneInfo.CreateCustomTimeZone("Custom/UTC3", TimeSpan.FromHours(3), "C3", "C3");
        var fixedClock = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        var env = StarlarkEnvironment.CreateStrictFormula()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithVarLabel()
            .WithClock(() => fixedClock)
            .WithTimeZoneLoader(id => id == "Custom/UTC3" ? customTz : null)
            .WithGlobalRaw("prefix", StarlarkString.Of("DET"));

        var records = new List<(string Key, string Value)>();

        // 1. Core + stdx + varlabel + stdlib deterministic corpus (zero OS tzdata / locale dependence)
        var coreProg = env.Compile(
            """
            r_dec = "|".join([
                stdx.dec_add("0.1", "0.2"),
                stdx.dec_sub("10.00", "9.99"),
                stdx.dec_mul("1234567890123456.78", "1.19"),
                stdx.dec_div("1", "3", 6, "half_up"),
                stdx.dec_div("1", "2", 0, "half_even"),
                stdx.dec_div("3", "2", 0, "half_even"),
                stdx.dec_round("-2.5", 0, "half_up"),
                stdx.dec_round("-0.004", 2, "half_up"),
                stdx.dec_round("0.1", 0, "ceil"),
                stdx.dec_round("-0.1", 0, "floor"),
                stdx.format_number("1234567890123456.785", 2, ",", ".", "half_even"),
                stdx.format_int(-42, 6, "0", 10),
                stdx.format_int(255, 4, "0", 16, False),
            ])

            r_unicode = "|".join([
                str(len("€10😀")),
                str(stdx.len_chars("€10😀")),
                stdx.slice_chars("€10😀!", 1, 4),
                stdx.strip_accents("Café München São Paulo Ångström e\u0301 ßøł"),
                stdx.truncate("€10.50 EUR", 5, "…"),
                stdx.pad_left("42", 5, "0"),
                stdx.pad_right("€", 4, "😀"),
                ";".join(stdx.wrap_chars("Café München São Paulo", 10)),
            ])

            r_dates = "|".join([
                stdx.date_format("2025-12-29", "YYYY-MM-DD/GGGG-'W'WW-E"),
                stdx.date_format("2027-01-01", "YYYY-MM-DD/GGGG-'W'WW-E"),
                stdx.date_add("2024-01-31", months = 1),
                stdx.date_add("2026-01-31", months = 1),
                str(stdx.date_diff("2026-12-24", stdx.date_now(utc = True), "days")),
                time.parse_time("2026-11-27T09:00:00Z").in_location("Custom/UTC3").format("2006-01-02T15:04:05Z07:00 MST"),
            ])

            r_barcodes = "|".join([
                varlabel.check_digit_gs1("400638133393"),
                varlabel.check_digit_luhn("7992739871"),
                varlabel.check_digit_mod43("CODE39"),
            ])

            r_digests = "|".join([
                stdx.crc32("€10"),
                stdx.crc64("hello", "ecma"),
                stdx.crc64("hello", "xz"),
                stdx.crc64("hello", "iso"),
                stdx.crc64("hello", "go_iso"),
                stdx.md5("€10"),
                stdx.sha1("€10"),
                stdx.sha256("€10"),
                stdx.sha512("€10"),
            ])

            r_codecs = "|".join([
                stdx.base64_encode("subjects?_d=1", "url_raw"),
                stdx.base64_decode("c3ViamVjdHM_X2Q9MQ", "url_raw"),
                str(len(stdx.base64_decode_bytes("AP+A"))),
                stdx.csv_write_all(stdx.csv_read_all('a,b\n"x,y","q""r"\n')),
            ])

            r_core = "|".join([
                "%g|%f|%e" % (1.005, 1000000000000000.5, -0.0),
                json.encode_indent({"b": [1, 2], "a": "<>&€"}, indent = "  "),
                str(sorted([(2, "b"), (1, "a"), (2, "a")], key = lambda x: x[0])),
            ])
            """,
            filename: "golden_core.star");

        var coreRes = coreProg.Execute();
        string[] coreKeys = ["r_dec", "r_unicode", "r_dates", "r_barcodes", "r_digests", "r_codecs", "r_core"];
        foreach (var k in coreKeys)
            records.Add((k, coreRes.GetString(k)));

        // 2. Deterministic 200-row VDP batch (verified across both FrozenDictionary and StarlarkRowBuffer)
        var rowProg = env.Compile(
            """
            meta = json.decode(meta_json)
            gtin13 = gtin12 + varlabel.check_digit_gs1(gtin12)
            sku = prefix + "-" + meta["origin"] + "-" + stdx.format_int(serial, 6)
            gross = stdx.dec_mul(stdx.dec_mul(unit_price, qty), tax_rate)
            price = stdx.format_number(gross, 2, ",", ".")
            exp = stdx.date_format(stdx.date_add(mfg_date, days = shelf_days), "YYMMDD")
            name = stdx.truncate(stdx.strip_accents(product_name), 24, "...")
            payload = json.encode({"sku": sku, "gtin13": gtin13, "price": price, "exp": exp, "name": name})
            out = payload + "#" + stdx.crc32(payload)
            """,
            filename: "golden_vdp_row.star",
            dynamicGlobals: ["serial", "product_name", "gtin12", "unit_price", "qty", "tax_rate", "mfg_date", "shelf_days", "meta_json"]);

        var rowBuf = rowProg.CreateRowBuffer();
        var sSerial = rowBuf.GetSlot("serial");
        var sProduct = rowBuf.GetSlot("product_name");
        var sGtin12 = rowBuf.GetSlot("gtin12");
        var sUnitPrice = rowBuf.GetSlot("unit_price");
        var sQty = rowBuf.GetSlot("qty");
        var sTaxRate = rowBuf.GetSlot("tax_rate");
        var sMfgDate = rowBuf.GetSlot("mfg_date");
        var sShelfDays = rowBuf.GetSlot("shelf_days");
        var sMetaJson = rowBuf.GetSlot("meta_json");

        string[] products =
        [
            "Café Espresso Résumé 250g — München",
            "Crème Brûlée Dessert 180g",
            "São Paulo Single-Origin 500g",
            "Ångström Thermal Labels 100×50mm",
        ];
        string[] origins = ["DE", "FR", "BR", "SE"];
        decimal[] taxes = [1.07m, 1.19m, 1.20m, 1.05m];

        for (var i = 0; i < 200; i++)
        {
            var serial = 100_000 + i;
            var product = products[i % products.Length];
            var gtin12 = string.Create(CultureInfo.InvariantCulture, $"400638{i:D6}");
            var unitPrice = 1.25m + (i % 97) * 0.37m;
            var qty = 1 + (i % 12);
            var taxRate = taxes[i % taxes.Length];
            const string mfgDate = "2026-11-15";
            var shelfDays = 30 + (i % 6) * 30;
            var metaJson = $"{{\"origin\":\"{origins[i % origins.Length]}\"}}";

            var row = new Dictionary<string, IStarlarkValue>(9, StringComparer.Ordinal)
            {
                ["serial"] = StarlarkInt.Of(serial),
                ["product_name"] = StarlarkString.Of(product),
                ["gtin12"] = StarlarkString.Of(gtin12),
                ["unit_price"] = StarlarkString.Of(unitPrice.ToString(CultureInfo.InvariantCulture)),
                ["qty"] = StarlarkInt.Of(qty),
                ["tax_rate"] = StarlarkString.Of(taxRate.ToString(CultureInfo.InvariantCulture)),
                ["mfg_date"] = StarlarkString.Of(mfgDate),
                ["shelf_days"] = StarlarkInt.Of(shelfDays),
                ["meta_json"] = StarlarkString.Of(metaJson),
            }.ToFrozenDictionary(StringComparer.Ordinal);

            var rendered = RequireRowOutput(rowProg.ExecuteRaw(row), i, "ExecuteRaw/FrozenDictionary");

            rowBuf.Reset();
            rowBuf.Set(sSerial, serial)
                  .Set(sProduct, product)
                  .Set(sGtin12, gtin12)
                  .Set(sUnitPrice, unitPrice)
                  .Set(sQty, qty)
                  .Set(sTaxRate, taxRate)
                  .Set(sMfgDate, mfgDate)
                  .Set(sShelfDays, shelfDays)
                  .Set(sMetaJson, metaJson);
            var renderedViaBuffer = RequireRowOutput(rowProg.Execute(rowBuf), i, "Execute/RowBuffer");
            if (!string.Equals(rendered, renderedViaBuffer, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"StarlarkRowBuffer output mismatch on row {i}:\n  FrozenDict: {rendered}\n  RowBuffer:  {renderedViaBuffer}");
            }

            records.Add((string.Create(CultureInfo.InvariantCulture, $"row_{i:D3}"), rendered));
        }

        var portableDigest = ComputeRecordsSha256(records);
        var (ianaChecked, ianaDigest) = VerifySystemIanaTimeZones();

        return new DeterminismReport(
            StarlarkEngineInfo.EngineIdentifier,
            StarlarkEngineInfo.StdxIdentifier,
            records.Count,
            portableDigest,
            ianaChecked,
            ianaDigest,
            records)
        {
            ExecutionContract = rowProg.ExecutionContract,
        };
    }

    /// <summary>
    /// Verifies engine/stdx/varlabel/profile execution contract metadata, individual golden core records,
    /// record count, and the canonical portable SHA-256 baseline. Throws <see cref="InvalidOperationException"/> on drift.
    /// </summary>
    public static void VerifyBaseline(DeterminismReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (!string.Equals(report.EngineIdentifier, ExpectedEngineIdentifier, StringComparison.Ordinal))
            throw new InvalidOperationException($"Engine identifier drift: expected '{ExpectedEngineIdentifier}', got '{report.EngineIdentifier}'.");

        if (!string.Equals(report.StdxIdentifier, ExpectedStdxIdentifier, StringComparison.Ordinal))
            throw new InvalidOperationException($"Stdx identifier drift: expected '{ExpectedStdxIdentifier}', got '{report.StdxIdentifier}'.");

        if (!report.ExecutionContract.IsCompatibleWith(ExpectedTemplateContract, out var contractMismatch))
            throw new InvalidOperationException($"Execution contract drift: {contractMismatch}");

        if (report.RecordCount != ExpectedPortableRecordCount || report.Records.Count != ExpectedPortableRecordCount)
            throw new InvalidOperationException($"Determinism record count drift: expected {ExpectedPortableRecordCount}, got {report.RecordCount}.");

        for (var i = 0; i < ExpectedCoreRecords.Length; i++)
        {
            var (wantKey, wantVal) = ExpectedCoreRecords[i];
            var (gotKey, gotVal) = report.Records[i];
            if (!string.Equals(gotKey, wantKey, StringComparison.Ordinal) ||
                !string.Equals(gotVal, wantVal, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Determinism drift in record '{wantKey}':\n  Expected: {wantVal}\n  Actual:   {gotVal}");
            }
        }

        if (!string.Equals(report.PortableSha256, ExpectedPortableSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Portable SHA-256 baseline drift (VDP batch rows):\n  Expected: {ExpectedPortableSha256}\n  Actual:   {report.PortableSha256}");
        }
    }

    private static (bool Checked, string? Digest) VerifySystemIanaTimeZones()
    {
        // Skip gracefully on stripped runtimes (e.g. minimal browser WASM without OS tzdata).
        if (!TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Berlin", out _) ||
            !TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Tokyo", out _) ||
            !TimeZoneInfo.TryFindSystemTimeZoneById("Europe/London", out _) ||
            !TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out _))
        {
            return (false, null);
        }

        var tzEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithDefaultTimeZone(TimeZoneInfo.Utc);

        (string Id, string WinterIso, string SummerIso, string ExpectedWinter, string ExpectedSummer)[] probes =
        [
            ("Europe/Berlin", "2026-01-15T12:00:00Z", "2026-07-15T12:00:00Z", "2026-01-15T13:00:00+01:00 CET", "2026-07-15T14:00:00+02:00 CEST"),
            ("Asia/Tokyo", "2026-01-15T12:00:00Z", "2026-07-15T12:00:00Z", "2026-01-15T21:00:00+09:00 JST", "2026-07-15T21:00:00+09:00 JST"),
            ("Europe/London", "2026-01-15T12:00:00Z", "2026-07-15T12:00:00Z", "2026-01-15T12:00:00Z GMT", "2026-07-15T13:00:00+01:00 BST"),
            ("America/New_York", "2026-01-15T12:00:00Z", "2026-07-15T12:00:00Z", "2026-01-15T07:00:00-05:00 EST", "2026-07-15T08:00:00-04:00 EDT"),
        ];

        var prog = tzEnv.CompileExpr(
            "time.parse_time(ts).in_location(tz).format('2006-01-02T15:04:05Z07:00 MST')",
            filename: "iana_probe.star",
            dynamicGlobals: ["ts", "tz"]);

        var tzRecords = new List<(string Key, string Value)>(probes.Length * 2);
        foreach (var (id, winterIso, summerIso, wantW, wantS) in probes)
        {
            var winter = ((StarlarkString)prog.EvalRaw(new Dictionary<string, IStarlarkValue>
            {
                ["ts"] = StarlarkString.Of(winterIso),
                ["tz"] = StarlarkString.Of(id),
            })).Value;

            if (!string.Equals(winter, wantW, StringComparison.Ordinal))
                throw new InvalidOperationException($"IANA winter formatting drift for {id}: expected '{wantW}', got '{winter}'.");

            var summer = ((StarlarkString)prog.EvalRaw(new Dictionary<string, IStarlarkValue>
            {
                ["ts"] = StarlarkString.Of(summerIso),
                ["tz"] = StarlarkString.Of(id),
            })).Value;

            if (!string.Equals(summer, wantS, StringComparison.Ordinal))
                throw new InvalidOperationException($"IANA summer formatting drift for {id}: expected '{wantS}', got '{summer}'.");

            tzRecords.Add(($"{id}:W", winter));
            tzRecords.Add(($"{id}:S", summer));
        }

        return (true, ComputeRecordsSha256(tzRecords));
    }

    /// <summary>
    /// Computes a platform-independent SHA-256 digest over length-prefixed UTF-8 key/value records
    /// using SharpStarlark's pure-managed SHA-256 implementation (safe on NativeAOT and browser WASM).
    /// </summary>
    public static string ComputeRecordsSha256(IReadOnlyList<(string Key, string Value)> records)
    {
        using var ms = new MemoryStream(records.Count * 128);
        Span<byte> lenBuf = stackalloc byte[4];

        static void WriteUtf8Prefixed(MemoryStream dest, Span<byte> lenScratch, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            BinaryPrimitives.WriteInt32LittleEndian(lenScratch, bytes.Length);
            dest.Write(lenScratch);
            dest.Write(bytes);
        }

        for (var i = 0; i < records.Count; i++)
        {
            WriteUtf8Prefixed(ms, lenBuf, records[i].Key);
            WriteUtf8Prefixed(ms, lenBuf, records[i].Value);
        }

        var thread = new StarlarkThread { Name = "determinism_sha256" };
        var builtin = new StarlarkBuiltin("sha256", ChecksumBuiltins.Sha256);
        var digest = (StarlarkString)ChecksumBuiltins.Sha256(
            thread,
            builtin,
            StarlarkTuple.Of(StarlarkBytes.Of(ms.ToArray())),
            []);
        return digest.Value;
    }

    private static string RequireRowOutput(StarlarkExecutionResult result, int rowIndex, string executionPath)
    {
        if (result.TryGetString("out", out var output))
            return output;

        var message = new StringBuilder();

        message.AppendLine("VDP execution returned an invalid result.");
        message.AppendLine($"Row: {rowIndex}");
        message.AppendLine($"Path: {executionPath}");
        message.AppendLine($"Globals.Count: {result.Globals.Count}");
        message.AppendLine(
            $"Globals.ContainsKey(out): {result.Globals.ContainsKey("out")}");
        message.AppendLine("Available globals:");

        foreach (var (key, value) in result.Globals)
        {
            message.AppendLine($"  {key}: {value.TypeName}");
        }

        throw new InvalidOperationException(message.ToString());
    }
}