# <img src="https://raw.githubusercontent.com/bamanow/SharpStarlark/main/icon.png" alt="" width="36" height="36" align="top" /> SharpStarlark

[![NuGet](https://img.shields.io/nuget/v/SharpStarlark.svg)](https://www.nuget.org/packages/SharpStarlark)
[![License: BSD-3-Clause](https://img.shields.io/badge/License-BSD_3--Clause-blue.svg)](https://github.com/bamanow/SharpStarlark/blob/main/LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Zero Dependencies](https://img.shields.io/badge/dependencies-0-brightgreen)](#documentation)

**SharpStarlark** is a deterministic, resource-budgeted [Starlark](https://github.com/bazelbuild/starlark) (Python-dialect) interpreter and expression engine for C# / .NET 10, targeting **CoreCLR**, **NativeAOT**, and **trimmed Browser WebAssembly** with **zero external dependencies**.

Ported and adapted from [`google/starlark-go`](https://github.com/google/starlark-go), SharpStarlark adds compile-time and runtime resource budgets, exact base-10 decimal helpers (`stdx`), lock-free concurrent execution of compiled programs, and cross-platform determinism contracts.

---

## Project Status, Scope & Design

* **Production-driven, shared as-is:** SharpStarlark is built primarily to power my own production system and is shared as-is under the BSD 3-Clause License with no SLA or guarantee of roadmap expansion.
* **Tight scope & bug reports:** To keep the codebase maintainable, scope stays intentionally tight. Bug reports are welcome **only with a minimal `.star` reproduction** (and minimal C# host setup if host interop is involved). Feature requests outside the core Starlark / deterministic formula scope may be declined.
* **AI-assisted development:** This port and its verification suites were developed with heavy AI assistance and validated against **4,957 automated checks (0 failures)** across upstream `starlark-go` golden suites, a live `starlark-go` differential fuzz oracle, external Starlark corpora, adversarial/crash probes, NativeAOT smoke tests, and Browser WebAssembly smoke tests.
* **Tree-walking execution (not a bytecode VM):** Whereas `google/starlark-go` compiles Starlark ASTs into bytecode and executes them on a stack VM, SharpStarlark executes resolved, slot-indexed ASTs directly via a **tree-walking interpreter** (`TreeWalkerBackend`). This keeps the implementation compact, trim/AOT-friendly, and fast for short expressions and templates (`~4.0 μs` compile, `~7.0–13.6 μs` eval), while trading away peak throughput on long compute-heavy loops.

---

## Installation

```bash
dotnet add package SharpStarlark
```

---

## Quick Start

### 1. Ergonomic Track (CoreCLR + Automatic CLR Marshaling)

```csharp
using SharpStarlark.Hosting;

public sealed class TierRule
{
    public string Tier { get; set; } = "";
    public decimal FinalTotal { get; set; }
    public List<string> Tags { get; set; } = [];
}

var env = new StarlarkEnvironment()
    .WithStandardLibraries()
    .WithStdx()
    .WithDecimalMode(StarlarkDecimalMode.String)
    .WithFunction("tax_rate_for", (string country) => country == "DE" ? 1.19m : 1.07m);

StarlarkProgram program = env.CompileExpr(
    """
    {
        "tier": "VIP" if subtotal_eur >= 100 else "STD",
        "final_total": stdx.dec_round(stdx.dec_mul(price, tax_rate_for(country)), 2),
        "tags": [country.lower(), stdx.strip_accents(label)],
    }
    """,
    dynamicGlobals: ["subtotal_eur", "price", "country", "label"]);

TierRule result = program.Eval<TierRule>(new Dictionary<string, object?>
{
    ["subtotal_eur"] = 150,
    ["price"] = 129.95m,
    ["country"] = "DE",
    ["label"] = "München Express",
});
// result.Tier == "VIP", result.FinalTotal == 154.64m, result.Tags == ["de", "Munchen Express"]
```

### 2. Zero-Reflection Track (NativeAOT / Browser WASM / Batch Loops)

```csharp
using SharpStarlark.Hosting;
using SharpStarlark.Lib;

// Verify ICU FormD/FormC normalization data is present (especially in trimmed WASM builds)
TextBuiltins.EnsureUnicodeNormalizationSupported();

var env = StarlarkEnvironment.CreateStrictFormula()
    .WithStandardLibraries()
    .WithStdx()
    .WithClock(() => new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero))
    .WithGlobalRaw("prefix", StarlarkValues.String("SKU"));

StarlarkProgram program = env.Compile(
    """
    gross = stdx.dec_mul(stdx.dec_mul(unit_price, qty), "1.19")
    price_eu = stdx.format_number(gross, 2, ",", ".")
    exp = stdx.date_format(stdx.date_add(mfg_date, days = shelf_days), "YYMMDD")
    out = prefix + "-" + stdx.format_int(serial, 6) + "|" + price_eu + "|" + exp
    """,
    dynamicGlobals: ["serial", "unit_price", "qty", "mfg_date", "shelf_days"]);

StarlarkRowBuffer row = program.CreateRowBuffer();
int sSerial    = row.GetSlot("serial");
int sUnitPrice = row.GetSlot("unit_price");
int sQty       = row.GetSlot("qty");
int sMfgDate   = row.GetSlot("mfg_date");
int sShelfDays = row.GetSlot("shelf_days");

for (int i = 0; i < 10_000; i++)
{
    row.Reset();
    row.Set(sSerial, 100_000 + i)
       .Set(sUnitPrice, 19.95m)
       .Set(sQty, 3)
       .Set(sMfgDate, "2026-11-15")
       .Set(sShelfDays, 180);

    string label = program.Execute(row).GetString("out");
}
```

---

## Fit by Use Case

| Use Case | Assessment | Notes |
| :--- | :--- | :--- |
| **Document templates, VDP labels, pricing, SaaS & financial formulas** | **Fit** | Exact base-10 `stdx.dec_*` decimals (`0.1 + 0.2 == 0.3`), deterministic dates/Unicode, and persisted `StarlarkExecutionContract` checks. |
| **Configs, CI/build pipelines, IaC, live filter/query DSLs** | **Fit** | Starlark's primary domain. Fast compile (`~4.0 μs` expr, `~11.6 μs` script) and eval (`~7.0 μs`) suit both cached and ad-hoc expressions. |
| **Isomorphic Browser WASM preview + Server batch rendering** | **Fit** | Runs trimmed in `browser-wasm` with timerless monotonic timeouts and matches Linux/Windows NativeAOT outputs bit-for-bit on the deterministic subset. |
| **AI / LLM tool-calling & data-transform sandboxes** | **Fit** | Familiar Python-like syntax; `[StarlarkExport]` plus AST, step, allocation, int-bit, and timeout limits keep scripts bounded in-process. |
| **App plugins, CLI macros, turn-based/event-driven rules** | **Fit** | Works well for loot tables, validation rules, mod manifests, and synchronous host APIs. |
| **60 FPS per-frame game loops / AI / cutscenes** | **Poor fit** | No `yield` coroutines or classes, and tree-walking allocates per execution (`~3–8 KB` for rich scripts). Prefer Lua or compiled C#. |
| **Async I/O workflows & tight numerical loops (`50k+` iters)** | **Poor fit** | Starlark is synchronous with no `async`/`await` or `try`/`except`, and tree-walking is not a JIT for heavy numerical simulations. |

---

## Performance & Verification Snapshot

* **Verification:** **4,957 passed, 0 failed** (`189` upstream `starlark-go` golden, `574` synthetic, `2,458` external corpora, `1,106` adversarial/hardening, `537` live `starlark-go` differential oracle, `75` concurrency stress, `18` subprocess-isolated crash probes), plus NativeAOT and trimmed Browser WASM smoke tests.
* **Throughput (BenchmarkDotNet v0.15.8 `MediumRun`, `.NET 10.0.15`, Intel Core Ultra 9 285H):** `3.98 μs` expression compile, `11.56 μs` script compile, `7.02 μs` expression eval (`RowBuffer`), `13.55 μs` full VDP script (`RowBuffer`), and **460,000–570,000 rows/sec** across 16 cores with bit-identical SHA-256 outputs.

See **[Testing, Determinism & Benchmarks](https://github.com/bamanow/SharpStarlark/blob/main/docs/testing-and-benchmarks.md)** for full BenchmarkDotNet tables, allocation calibration ratios (`1.01x`–`2.92x`), and reproducibility commands.

---

## Documentation

| Guide | What It Covers |
| :--- | :--- |
| **[Starlark Examples](https://github.com/bamanow/SharpStarlark/blob/main/docs/starlark-examples.md)** | Expressions, functions, closures, comprehensions, `struct`/`module`, `load()`, and strict formula patterns. |
| **[Hosting, Presets & Resource Limits](https://github.com/bamanow/SharpStarlark/blob/main/docs/hosting-and-configuration.md)** | One-shot vs. compiled (`StarlarkProgram`), CLR marshaling vs. raw/AOT (`StarlarkRowBuffer`), `CreateStrictFormula` & `CreateRestrictedCloud`, all `With*()` methods, and how logical resource limits behave in practice. |
| **[Function & Library Reference](https://github.com/bamanow/SharpStarlark/blob/main/docs/function-reference.md)** | Full signatures for all universal built-ins, type methods, standard modules (`json`, `math`, `time`, `struct`, `module`), and all 44 `stdx` functions with mini-examples. |
| **[Extensibility Guide](https://github.com/bamanow/SharpStarlark/blob/main/docs/extensibility.md)** | Writing reusable `.star` (`varlabel`) and NativeAOT C# (`barcode`) extensions with `WithTrustedStarFile`, `StarlarkModuleBuilder`, and `IStarlarkExtension`. |
| **[Differences from `starlark-go`](https://github.com/bamanow/SharpStarlark/blob/main/docs/starlark-go-differences.md)** | Tree-walker vs. VM architecture, intentional Starlark spec fixes (`str.istitle`, `splitlines`, `br"..."`), and .NET hosting/runtime differences. |
| **[Testing & Benchmarks](https://github.com/bamanow/SharpStarlark/blob/main/docs/testing-and-benchmarks.md)** | Full 4,957-check conformance breakdown, live `starlark-go` differential oracle, NativeAOT/WASM determinism digest, allocation calibration, and BenchmarkDotNet results. |

---

## License & Attribution

Licensed under the [BSD 3-Clause License](https://github.com/bamanow/SharpStarlark/blob/main/LICENSE).

* Copyright (c) 2026 Begench Amanov (`bamanow@gmail.com`)
* Copyright (c) 2017 The Bazel Authors (`go.starlark.net`) — see [THIRD-PARTY-NOTICES.txt](https://github.com/bamanow/SharpStarlark/blob/main/THIRD-PARTY-NOTICES.txt).

For bug reports (with a minimal `.star` reproduction), open an issue on [GitHub](https://github.com/bamanow/SharpStarlark).