using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;
using SharpStarlark.VarLabel;

namespace SharpStarlark.Benchmarks;

[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class VdpRawAndHostingBenchmarks
{
    [StarlarkThreadSafe]
    private sealed class LabelRecordHost(
        int serial,
        string productName,
        string gtin12,
        decimal unitPrice,
        int qty,
        decimal taxRate,
        string mfgDate,
        int shelfDays,
        string metaJson)
    {
        [StarlarkExport] public int Serial { get; } = serial;
        [StarlarkExport] public string ProductName { get; } = productName;
        [StarlarkExport] public string Gtin12 { get; } = gtin12;
        [StarlarkExport] public decimal UnitPrice { get; } = unitPrice;
        [StarlarkExport] public int Qty { get; } = qty;
        [StarlarkExport] public decimal TaxRate { get; } = taxRate;
        [StarlarkExport] public string MfgDate { get; } = mfgDate;
        [StarlarkExport] public int ShelfDays { get; } = shelfDays;
        [StarlarkExport] public string MetaJson { get; } = metaJson;
    }

    private StarlarkProgram _exprProg = null!;
    private StarlarkProgram _scriptProg = null!;
    private StarlarkProgram _hostObjProg = null!;

    private Dictionary<string, IStarlarkValue> _rawDict = null!;
    private FrozenDictionary<string, IStarlarkValue> _rawFrozen = null!;
    private Dictionary<string, object?> _clrDict = null!;
    private Dictionary<string, IStarlarkValue> _hostObjRaw = null!;

    private StarlarkRowBuffer _exprRowBuffer = null!;
    private int _eSerial, _eGtin12, _eUnitPrice, _eQty, _eTaxRate, _eMfgDate, _eShelfDays;

    private StarlarkRowBuffer _scriptRowBuffer = null!;
    private int _sSerial, _sProductName, _sGtin12, _sUnitPrice, _sQty, _sTaxRate, _sMfgDate, _sShelfDays, _sMetaJson;

    private StarlarkInt _vSerial = null!;
    private StarlarkString _vProductName = null!;
    private StarlarkString _vGtin12 = null!;
    private StarlarkString _vUnitPrice = null!;
    private StarlarkInt _vQty = null!;
    private StarlarkString _vTaxRate = null!;
    private StarlarkString _vMfgDate = null!;
    private StarlarkInt _vShelfDays = null!;
    private StarlarkString _vMetaJson = null!;

    [GlobalSetup]
    public void Setup()
    {
        var jobTime = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var env = StarlarkEnvironment.CreateStrictFormula()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithVarLabel()
            .WithClock(() => jobTime)
            .WithGlobalRaw("prefix", StarlarkString.Of("LBL"));

        _exprProg = env.CompileExpr(
            """
            (
                prefix + "-" + stdx.format_int(serial, 6) + "|" +
                gtin12 + varlabel.check_digit_gs1(gtin12) + "|" +
                stdx.format_number(stdx.dec_mul(stdx.dec_mul(unit_price, qty), tax_rate), 2, ",", ".") + "|" +
                stdx.date_format(stdx.date_add(mfg_date, days = shelf_days), "YYMMDD")
            )
            """,
            "expr.star",
            ["serial", "gtin12", "unit_price", "qty", "tax_rate", "mfg_date", "shelf_days"]);

        _scriptProg = env.Compile(
            """
            meta = json.decode(meta_json)
            gtin13 = gtin12 + varlabel.check_digit_gs1(gtin12)
            sku_tag = prefix + "-" + meta["origin"] + "-" + stdx.format_int(serial, 6)
            line_gross = stdx.dec_mul(stdx.dec_mul(unit_price, qty), tax_rate)
            price_eu = stdx.format_number(line_gross, 2, ",", ".")
            expiry_gs1 = stdx.date_format(stdx.date_add(mfg_date, days = shelf_days), "YYMMDD")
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
            """,
            "label.star",
            ["serial", "product_name", "gtin12", "unit_price", "qty", "tax_rate", "mfg_date", "shelf_days", "meta_json"]);

        _hostObjProg = env.Compile(
            """
            meta = json.decode(rec.meta_json)
            gtin13 = rec.gtin12 + varlabel.check_digit_gs1(rec.gtin12)
            sku_tag = prefix + "-" + meta["origin"] + "-" + stdx.format_int(rec.serial, 6)
            line_gross = stdx.dec_mul(stdx.dec_mul(rec.unit_price, rec.qty), rec.tax_rate)
            price_eu = stdx.format_number(line_gross, 2, ",", ".")
            expiry_gs1 = stdx.date_format(stdx.date_add(rec.mfg_date, days = rec.shelf_days), "YYMMDD")
            printed_on = stdx.date_format(stdx.date_now(utc = True), "YYYY-MM-DD")
            clean_name = stdx.truncate(stdx.strip_accents(rec.product_name), 32, "...")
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
            """,
            "label_host.star",
            ["rec"]);

        const int serial = 104242;
        const string productName = "Café Espresso Résumé 250g — München Edition";
        const string gtin12 = "400638004242";
        const decimal unitPrice = 19.95m;
        const int qty = 6;
        const decimal taxRate = 1.19m;
        const string mfgDate = "2026-11-15";
        const int shelfDays = 180;
        const string metaJson = "{\"origin\":\"DE\",\"lot\":\"L42\",\"cold\":true}";

        _vSerial = StarlarkInt.Of(serial);
        _vProductName = StarlarkString.Of(productName);
        _vGtin12 = StarlarkString.Of(gtin12);
        _vUnitPrice = StarlarkString.Of(unitPrice.ToString(CultureInfo.InvariantCulture));
        _vQty = StarlarkInt.Of(qty);
        _vTaxRate = StarlarkString.Of(taxRate.ToString(CultureInfo.InvariantCulture));
        _vMfgDate = StarlarkString.Of(mfgDate);
        _vShelfDays = StarlarkInt.Of(shelfDays);
        _vMetaJson = StarlarkString.Of(metaJson);

        _rawDict = new Dictionary<string, IStarlarkValue>(9, StringComparer.Ordinal)
        {
            ["serial"] = _vSerial,
            ["product_name"] = _vProductName,
            ["gtin12"] = _vGtin12,
            ["unit_price"] = _vUnitPrice,
            ["qty"] = _vQty,
            ["tax_rate"] = _vTaxRate,
            ["mfg_date"] = _vMfgDate,
            ["shelf_days"] = _vShelfDays,
            ["meta_json"] = _vMetaJson,
        };
        _rawFrozen = _rawDict.ToFrozenDictionary(StringComparer.Ordinal);

        _exprRowBuffer = _exprProg.CreateRowBuffer();
        _eSerial = _exprRowBuffer.GetSlot("serial");
        _eGtin12 = _exprRowBuffer.GetSlot("gtin12");
        _eUnitPrice = _exprRowBuffer.GetSlot("unit_price");
        _eQty = _exprRowBuffer.GetSlot("qty");
        _eTaxRate = _exprRowBuffer.GetSlot("tax_rate");
        _eMfgDate = _exprRowBuffer.GetSlot("mfg_date");
        _eShelfDays = _exprRowBuffer.GetSlot("shelf_days");

        _scriptRowBuffer = _scriptProg.CreateRowBuffer();
        _sSerial = _scriptRowBuffer.GetSlot("serial");
        _sProductName = _scriptRowBuffer.GetSlot("product_name");
        _sGtin12 = _scriptRowBuffer.GetSlot("gtin12");
        _sUnitPrice = _scriptRowBuffer.GetSlot("unit_price");
        _sQty = _scriptRowBuffer.GetSlot("qty");
        _sTaxRate = _scriptRowBuffer.GetSlot("tax_rate");
        _sMfgDate = _scriptRowBuffer.GetSlot("mfg_date");
        _sShelfDays = _scriptRowBuffer.GetSlot("shelf_days");
        _sMetaJson = _scriptRowBuffer.GetSlot("meta_json");

        _clrDict = new Dictionary<string, object?>(9, StringComparer.Ordinal)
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

        var hostObj = new StarlarkHostObject(
            new LabelRecordHost(serial, productName, gtin12, unitPrice, qty, taxRate, mfgDate, shelfDays, metaJson),
            exportOnly: true,
            threadSafe: true);
        hostObj.Freeze();
        _hostObjRaw = new Dictionary<string, IStarlarkValue>(1, StringComparer.Ordinal) { ["rec"] = hostObj };
    }

    [Benchmark(Baseline = true)]
    public string SingleRow_EvalRaw_FrozenDict() =>
        ((StarlarkString)_exprProg.EvalRaw(_rawFrozen)).Value;

    [Benchmark]
    public string SingleRow_EvalRaw_RowBuffer()
    {
        _exprRowBuffer.Reset();
        _exprRowBuffer
            .Set(_eSerial, _vSerial)
            .Set(_eGtin12, _vGtin12)
            .Set(_eUnitPrice, _vUnitPrice)
            .Set(_eQty, _vQty)
            .Set(_eTaxRate, _vTaxRate)
            .Set(_eMfgDate, _vMfgDate)
            .Set(_eShelfDays, _vShelfDays);
        return _exprProg.EvalRaw(_exprRowBuffer).AsString();
    }

    [Benchmark]
    public string SingleRow_ExecuteRaw_FrozenDict() =>
        ((StarlarkString)_scriptProg.ExecuteRaw(_rawFrozen).GetRaw("out")!).Value;

    [Benchmark]
    public string SingleRow_ExecuteRaw_DictCopy() =>
        ((StarlarkString)_scriptProg.ExecuteRaw(_rawDict).GetRaw("out")!).Value;

    [Benchmark]
    public string SingleRow_Execute_RowBuffer()
    {
        _scriptRowBuffer.Reset();
        _scriptRowBuffer
            .Set(_sSerial, _vSerial)
            .Set(_sProductName, _vProductName)
            .Set(_sGtin12, _vGtin12)
            .Set(_sUnitPrice, _vUnitPrice)
            .Set(_sQty, _vQty)
            .Set(_sTaxRate, _vTaxRate)
            .Set(_sMfgDate, _vMfgDate)
            .Set(_sShelfDays, _vShelfDays)
            .Set(_sMetaJson, _vMetaJson);
        return _scriptProg.Execute(_scriptRowBuffer).GetString("out");
    }

    [Benchmark]
    public string SingleRow_Execute_ClrMarshal() =>
        ((StarlarkString)_scriptProg.Execute(_clrDict).GetRaw("out")!).Value;

    [Benchmark]
    public string SingleRow_ExecuteRaw_HostObject() =>
        ((StarlarkString)_hostObjProg.ExecuteRaw(_hostObjRaw).GetRaw("out")!).Value;
}

/// <summary>
/// 100% reflection-free AOT-compatible batch benchmarks (safe to compare under --runtimes net10.0 nativeaot10.0).
/// </summary>
[MemoryDiagnoser]
public class VdpRawBatchBenchmarks
{
    private readonly record struct RawRowValues(
        StarlarkInt Serial,
        StarlarkString ProductName,
        StarlarkString Gtin12,
        StarlarkString UnitPrice,
        StarlarkInt Qty,
        StarlarkString TaxRate,
        StarlarkString MfgDate,
        StarlarkInt ShelfDays,
        StarlarkString MetaJson);

    private StarlarkProgram _scriptProg = null!;
    private FrozenDictionary<string, IStarlarkValue>[] _rows = null!;
    private RawRowValues[] _rawRowValues = null!;
    private StarlarkRowBuffer _seqBuffer = null!;
    private int _sSerial, _sProductName, _sGtin12, _sUnitPrice, _sQty, _sTaxRate, _sMfgDate, _sShelfDays, _sMetaJson;

    [Params(1_000)]
    public int RowCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var jobTime = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var env = StarlarkEnvironment.CreateStrictFormula()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithVarLabel()
            .WithClock(() => jobTime)
            .WithGlobalRaw("prefix", StarlarkString.Of("LBL"));

        _scriptProg = env.Compile(
            """
            meta = json.decode(meta_json)
            gtin13 = gtin12 + varlabel.check_digit_gs1(gtin12)
            sku_tag = prefix + "-" + meta["origin"] + "-" + stdx.format_int(serial, 6)
            line_gross = stdx.dec_mul(stdx.dec_mul(unit_price, qty), tax_rate)
            price_eu = stdx.format_number(line_gross, 2, ",", ".")
            expiry_gs1 = stdx.date_format(stdx.date_add(mfg_date, days = shelf_days), "YYMMDD")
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
            """,
            "label.star",
            ["serial", "product_name", "gtin12", "unit_price", "qty", "tax_rate", "mfg_date", "shelf_days", "meta_json"]);

        _seqBuffer = _scriptProg.CreateRowBuffer();
        _sSerial = _seqBuffer.GetSlot("serial");
        _sProductName = _seqBuffer.GetSlot("product_name");
        _sGtin12 = _seqBuffer.GetSlot("gtin12");
        _sUnitPrice = _seqBuffer.GetSlot("unit_price");
        _sQty = _seqBuffer.GetSlot("qty");
        _sTaxRate = _seqBuffer.GetSlot("tax_rate");
        _sMfgDate = _seqBuffer.GetSlot("mfg_date");
        _sShelfDays = _seqBuffer.GetSlot("shelf_days");
        _sMetaJson = _seqBuffer.GetSlot("meta_json");

        _rows = new FrozenDictionary<string, IStarlarkValue>[RowCount];
        _rawRowValues = new RawRowValues[RowCount];

        var vProduct = StarlarkString.Of("Café Espresso Résumé 250g — München Edition");
        var vTax = StarlarkString.Of("1.19");
        var vMfg = StarlarkString.Of("2026-11-15");
        var vShelf = StarlarkInt.Of(180);
        var vMeta = StarlarkString.Of("{\"origin\":\"DE\",\"lot\":\"L42\",\"cold\":true}");

        for (var i = 0; i < RowCount; i++)
        {
            var vSerial = StarlarkInt.Of(100_000 + i);
            var vGtin = StarlarkString.Of(string.Create(CultureInfo.InvariantCulture, $"400638{i:D6}"));
            var vPrice = StarlarkString.Of((1.25m + (i % 497) * 0.37m).ToString(CultureInfo.InvariantCulture));
            var vQty = StarlarkInt.Of(1 + (i % 24));

            _rawRowValues[i] = new RawRowValues(vSerial, vProduct, vGtin, vPrice, vQty, vTax, vMfg, vShelf, vMeta);

            _rows[i] = new Dictionary<string, IStarlarkValue>(9, StringComparer.Ordinal)
            {
                ["serial"] = vSerial,
                ["product_name"] = vProduct,
                ["gtin12"] = vGtin,
                ["unit_price"] = vPrice,
                ["qty"] = vQty,
                ["tax_rate"] = vTax,
                ["mfg_date"] = vMfg,
                ["shelf_days"] = vShelf,
                ["meta_json"] = vMeta,
            }.ToFrozenDictionary(StringComparer.Ordinal);
        }
    }

    [Benchmark(Baseline = true)]
    public int Batch_Sequential_ExecuteRaw()
    {
        var totalLen = 0;
        var rows = _rows;
        for (var i = 0; i < rows.Length; i++)
            totalLen += ((StarlarkString)_scriptProg.ExecuteRaw(rows[i]).GetRaw("out")!).Len;
        return totalLen;
    }

    [Benchmark]
    public int Batch_Sequential_RowBuffer()
    {
        var totalLen = 0;
        var rows = _rawRowValues;
        var buf = _seqBuffer;
        for (var i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            buf.Reset();
            buf.Set(_sSerial, r.Serial)
               .Set(_sProductName, r.ProductName)
               .Set(_sGtin12, r.Gtin12)
               .Set(_sUnitPrice, r.UnitPrice)
               .Set(_sQty, r.Qty)
               .Set(_sTaxRate, r.TaxRate)
               .Set(_sMfgDate, r.MfgDate)
               .Set(_sShelfDays, r.ShelfDays)
               .Set(_sMetaJson, r.MetaJson);
            totalLen += ((StarlarkString)_scriptProg.Execute(buf).GetRaw("out")!).Len;
        }
        return totalLen;
    }

    [Benchmark]
    public int Batch_Parallel_ExecuteRaw()
    {
        var rows = _rows;
        var lengths = new int[rows.Length];
        Parallel.For(0, rows.Length, i =>
        {
            lengths[i] = ((StarlarkString)_scriptProg.ExecuteRaw(rows[i]).GetRaw("out")!).Len;
        });

        var totalLen = 0;
        for (var i = 0; i < lengths.Length; i++)
            totalLen += lengths[i];
        return totalLen;
    }

    [Benchmark]
    public int Batch_Parallel_RowBuffer()
    {
        var rows = _rawRowValues;
        var lengths = new int[rows.Length];
        Parallel.For(
            0,
            rows.Length,
            () => _scriptProg.CreateRowBuffer(),
            (i, _, buf) =>
            {
                var r = rows[i];
                buf.Reset();
                buf.Set(_sSerial, r.Serial)
                   .Set(_sProductName, r.ProductName)
                   .Set(_sGtin12, r.Gtin12)
                   .Set(_sUnitPrice, r.UnitPrice)
                   .Set(_sQty, r.Qty)
                   .Set(_sTaxRate, r.TaxRate)
                   .Set(_sMfgDate, r.MfgDate)
                   .Set(_sShelfDays, r.ShelfDays)
                   .Set(_sMetaJson, r.MetaJson);
                lengths[i] = ((StarlarkString)_scriptProg.Execute(buf).GetRaw("out")!).Len;
                return buf;
            },
            static _ => { });

        var totalLen = 0;
        for (var i = 0; i < lengths.Length; i++)
            totalLen += lengths[i];
        return totalLen;
    }
}