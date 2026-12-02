# <img src="icon.png" alt="" width="36" height="36" align="top" /> SharpStarlark

[![NuGet](https://img.shields.io/nuget/v/SharpStarlark.svg)](https://www.nuget.org/packages/SharpStarlark)
[![License: BSD-3-Clause](https://img.shields.io/badge/License-BSD_3--Clause-blue.svg)](LICENSE.txt)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Zero Dependencies](https://img.shields.io/badge/dependencies-0-brightgreen)](#why-sharpstarlark)

**SharpStarlark** is a fast, deterministic, resource-budgeted [Starlark](https://github.com/bazelbuild/starlark) (Python-dialect) interpreter and sandboxed expression engine for C# / .NET — engineered from the ground up for **CoreCLR**, **NativeAOT**, and **trimmed Browser WebAssembly** with **zero external dependencies**.

Ported and adapted from [`google/starlark-go`](https://github.com/google/starlark-go), SharpStarlark adds strict multi-tenant compilation and runtime memory/CPU/integer-bit budgets, exact base-10 decimal math (`stdx`), lock-free concurrent execution of compiled programs, and bit-identical cross-platform reproducibility.

---

## Why SharpStarlark?

* **Python-Familiar, Deterministic by Design:** Familiar Python expression and function syntax without hidden mutation — top-level globals freeze automatically upon module completion, insertion order is deterministic, and non-deterministic host state (clocks, local timezones) is explicitly controlled.
* **True Multi-Layered Sandboxing:** Fine-grained compile-time caps (`MaxSourceBytes`, `MaxTokens`, `MaxAstNodes`, `MaxBindings`, `MaxLiteralBytes`, `MaxParseDepth`) and per-thread runtime caps (`MaxSteps`, `MaxAllocBytes`, `MaxIntBits`, `MaxCallStackDepth`, `MaxEvalDepth`, `MaxTraversalDepth`, cooperative `CancellationToken`, and timerless monotonic `Timeout`s that work even on single-threaded Browser WASM).
* **NativeAOT & Trimmed WebAssembly Ready:** Ships with `<IsAotCompatible>true</IsAotCompatible>` and `<IsTrimmable>true</IsTrimmable>`. Offers both an ergonomic C# reflection/marshaling API (`WithHostObject`, `WithFunction`, `Eval<TPoco>`) and a 100% reflection-free AOT track (`StarlarkValues`, `StarlarkRowBuffer`, `WithBuiltin`, `StarlarkModuleBuilder`).
* **Lock-Free Multi-Core Scaling:** Compile once into an immutable `StarlarkProgram` (~3.8 μs for expressions, ~15.2 μs for scripts) and execute concurrently across all CPU cores with zero shared locks or engine-pooling boilerplate.
* **Batteries-Included Standard & `stdx` Libraries:**
  * **Standard Starlark modules:** `json`, `math`, `time`, `struct`, `module`.
  * **`stdx` deterministic extensions (44 pure-managed functions):** Exact arbitrary-precision base-10 decimals (`dec_add`, `dec_mul`, `dec_div`, `dec_round`, `format_number`), Unicode code-point text helpers (`len_chars`, `slice_chars`, `strip_accents`, `wrap_chars`, `pad_left`, `truncate`), proleptic ISO-8601 calendar math (`date_parse`, `date_format`, `date_add`, `date_diff`), RFC 4180 CSV/TSV (`csv_read_all`, `csv_read_dicts`, `csv_write_all`), Base64 (`standard`/`url`/raw), and pure-managed digests (`crc32`, `crc64`, `md5`, `sha1`, `sha256`, `sha512`).
* **Auditable Execution Contracts:** Persist `StarlarkExecutionContract` (`sharpstarlark/1.0`, `stdx/1.0`, profile, decimal mode, clock/timezone policy, and domain extension versions) alongside saved templates so future package updates never silently alter document or formula outputs.

---

## Installation

```bash
dotnet add package SharpStarlark
```

---

## Quick Start

### 1. Evaluate Expressions & Bind POCO Configs (CoreCLR Ergonomic Track)

On standard .NET / CoreCLR runtimes, SharpStarlark marshals primitives, collections, dictionaries, enums, delegates, `[StarlarkExport]` host objects, and C# POCOs automatically using cached expression-tree accessors:

```csharp
using SharpStarlark.Hosting;
using SharpStarlark.Lib;

public sealed class TierRule
{
    public string Tier { get; set; } = "";
    public decimal FinalTotal { get; set; }
    public List<string> Tags { get; set; } = [];
}

var env = new StarlarkEnvironment()
    .WithStandardLibraries()
    .WithStdx()
    .WithDecimalMode(StarlarkDecimalMode.String) // lossless CLR decimal <-> base-10 string
    .WithFunction("tax_rate_for", (string country) => country == "DE" ? 1.19m : 1.07m);

// Compile once; thread-safe to execute concurrently across requests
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

### 2. High-Throughput & NativeAOT / Browser WASM Track (Zero Reflection)

For NativeAOT binaries, trimmed Blazor WebAssembly apps, and high-throughput streaming loops, use `StarlarkValues`, `StarlarkRowBuffer`, `WithBuiltin`, and typed scalar accessors (`GetString`, `GetInt64`, `GetDecimal`, etc.) — zero reflection, zero `IL2026`/`IL3050` warnings, and zero per-row dictionary allocations:

```csharp
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;

// Startup check for trimmed WASM builds (verifies ICU FormD/FormC normalization data is present)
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

// Resolve slot indices once; reuse one StarlarkRowBuffer per worker thread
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

## Exposing Host Objects & Custom Extensions

### Safe-by-Default Host Objects (`[StarlarkExport]`)

By default (`exportOnly: true`), `StarlarkHostObject` exposes **only** properties, fields, and methods explicitly decorated with `[StarlarkExport]`, automatically providing both `snake_case` and C# `PascalCase` names while hiding `System.Object` internals and unexported members transitively:

```csharp
using SharpStarlark.Hosting;

[StarlarkThreadSafe] // Safe to share across concurrent StarlarkProgram executions
public sealed class OrderContext
{
    [StarlarkExport]
    public string CustomerTier => "GOLD";

    [StarlarkExport("discount_bps")]
    public int DiscountBasisPoints => 250;

    public string InternalApiSecret => "never-exposed-to-scripts";
}

var env = new StarlarkEnvironment()
    .WithHostObject("ctx", new OrderContext());

// Use WithHostObjectFactory("ctx", () => new PerRequestContext()) for mutable per-call state.
```

### Reusable Native C# & `.star` Domain Extensions

Build NativeAOT-safe namespace modules with `StarlarkModuleBuilder`, or pre-compile and freeze trusted `.star` helper libraries at startup via `WithTrustedStarFile` (leading `_` symbols stay module-private):

```csharp
var env = StarlarkEnvironment.CreateStrictFormula()
    .WithNamespaceModule("mathx", mod => mod
        .WithConstant("BPS_SCALE", 10_000L)
        .WithBuiltin("clamp", static (thread, fn, args, kwargs) =>
        {
            var x = new ArgBox<long>();
            var lo = new ArgBox<long>();
            var hi = new ArgBox<long>();
            Unpack.Args(fn.Name, args, kwargs, ("x", x), ("lo", lo), ("hi", hi));
            thread.Step();
            return thread.CheckIntLimit(StarlarkInt.Of(Math.Clamp(x.Value, lo.Value, hi.Value)));
        }))
    .WithTrustedStarFile("pricing", """
        _MIN_FEE = 1
        def apply_bps(amount, bps):
            return max(_MIN_FEE, (amount * bps) // mathx.BPS_SCALE)
        """)
    .WithExtensionIdentifier("pricing/1.0");
```

---

## Built-In Security Profiles & Resource Limits

SharpStarlark includes three built-in execution presets and structured `StarlarkErrorKind` diagnostics (`StepLimitExceeded`, `AllocationLimitExceeded`, `IntegerLimitExceeded`, `TraversalLimitExceeded`, `StackLimitExceeded`, `Cancelled`, `TypeError`, `HostError`, `Evaluation`):

| Preset | Dialect & Determinism | Default Resource Caps |
| :--- | :--- | :--- |
| `new StarlarkEnvironment()` | Standard permissive embedding (`load()` enabled, system clock/local TZ). | Unlimited steps, `1 GiB` alloc cap, `4300`-digit int literals. |
| `StarlarkEnvironment.CreateStrictFormula()` | Single-assignment strict formula mode: `DecimalMode.String`, `UTC` timezone, wall clock disabled until `WithClock(...)`, no `load()`/`while`/recursion/top-level loops, deep raw-override validation. | `64 KiB` source, `100k` steps, `4 MiB` alloc, `1024`-bit ints, `32` call stack, `128` parse/eval depth. |
| `StarlarkEnvironment.CreateRestrictedCloud()` | Multi-tenant script sandbox: `set()` & bounded `load()` enabled (up to 16 modules), `UTC` timezone, wall clock disabled, deep raw-override validation. | `256 KiB` source, `500k` steps, `16 MiB` alloc, `2048`-bit ints, `32` call stack, `160` parse/eval depth. |

Per-call `StarlarkExecutionOptions` (`Timeout`, `CancellationToken`, `MaxSteps`, `MaxAllocBytes`, `MaxIntBits`) can **tighten** a compiled program's limits for a single request, and can never silently relax the environment's policy:

```csharp
var result = program.Execute(row, new StarlarkExecutionOptions
{
    Timeout = TimeSpan.FromMilliseconds(25),
    MaxSteps = 10_000,
    MaxAllocBytes = 256 * 1024,
    CancellationToken = httpContext.RequestAborted,
});
```

> **Multi-tenant security note:** Cooperative timeouts and memory budgets bound all Starlark AST evaluation, standard/`stdx` built-ins, and marshaling, but cannot preempt an arbitrary blocking C# delegate supplied by the host. Pair `CreateRestrictedCloud()` with process/container isolation when running untrusted workloads alongside custom host I/O.

---

## Fit by Use Case

| Use Case | Fit | Notes |
| :--- | :--- | :--- |
| **Document templates, VDP labels, pricing, SaaS & financial formulas** | **Best-in-Class** | Exact base-10 `stdx.dec_*` decimals (`0.1 + 0.2 == 0.3`), deterministic dates/Unicode/barcodes, and persisted `StarlarkExecutionContract`s. |
| **Configs, CI/build pipelines, IaC, live filter/query DSLs** | **Excellent** | Starlark's home turf. `3.8 μs` expression compile + `7.7 μs` eval makes even uncached ad-hoc filter expressions instantaneous. |
| **Isomorphic Browser WASM preview + Server batch rendering** | **Excellent** | Runs trimmed in `browser-wasm` with timerless monotonic timeouts and produces bit-identical SHA-256 outputs on Linux/Windows NativeAOT servers. |
| **AI / LLM safe tool-calling & data-transform sandboxes** | **Very Good** | LLMs write Python syntax natively; `[StarlarkExport]` + strict AST/step/byte/int-bit/timeout caps contain execution safely in-process. |
| **App plugins, CLI macros, turn-based/event-driven game rules** | **Very Good** | Ideal for loot tables, card/combat rules, mod manifests, and synchronous host APIs (`8–14 μs` per script). |
| **60 FPS per-frame game loops / AI / cutscenes** | **Poor** | No `yield` coroutines or classes, and AST evaluation allocates per call (~3–8 KB for rich scripts). Prefer Lua or compiled C#. |
| **Async I/O workflows & tight numerical loops (`50k+` iters)** | **Poor** | Starlark is intentionally synchronous with no `async`/`await` or `try`/`except`, and has no JIT for heavy numerical simulations. |

---

## Performance

Measured with BenchmarkDotNet v0.15.8 on `.NET 10.0.15` (Intel Core Ultra 9 285H, Windows 11 x64):

| Benchmark | Mean | Allocated | Notes |
| :--- | ---: | ---: | :--- |
| `Compile_LabelExpr` | **3.83 μs** | `9.38 KB` | ~261,000 expression compiles/sec/core |
| `Compile_LabelScript` | **15.18 μs** | `23.33 KB` | ~65,800 full script compiles/sec/core |
| `Compile_MediumModule_20Functions` | **80.55 μs** | `174.06 KB` | Lex + parse + resolve + slot-index 20 functions |
| `DecimalExact_MulDivFormat` (`stdx`) | **1.05 μs** | `952 B` | Arbitrary-precision `dec_mul` + `dec_div` + `format_number` |
| `SingleRow_EvalRaw` (VDP Expression) | **7.70 μs** | `2.97 KB` | ~130,000 rows/sec/core (exact decimal + date + check digit) |
| `SingleRow_Execute` (Full VDP Script) | **13.72 μs** | `8.21 KB` | JSON decode/encode + exact decimal + Unicode + date + CRC-32 |
| `SingleRow_Execute_ClrMarshal` | **13.79 μs** | `8.23 KB` | `< 1%` reflection overhead vs. raw `IStarlarkValue` slots |
| `ClosureCalls_300` / `ListComp_500` | **46.3 μs** / **62.1 μs** | `18.9 KB` / `12.0 KB` | ~154 ns per Starlark closure call; ~124 ns per comprehension iter |

On a 16-core machine, parallel batch execution of the full VDP script reaches **460,000–570,000 rows/sec** with bit-identical SHA-256 outputs across single-threaded, multi-threaded, NativeAOT, and WebAssembly runs.

---

## Conformance & Verification

SharpStarlark is verified continuously against:
* **Upstream `google/starlark-go` golden suite** (scanner, parser, resolver, core evaluator, `json`, `math`, `time`, and `starlarkstruct`).
* **Live differential & fuzz oracle** against a compiled `google/starlark-go` binary (with intentional `bazelbuild/starlark` spec compliance fixes documented and verified for Unicode `str.istitle()`, `splitlines(True)` on standalone `\r`, and `br"..."` raw-bytes prefixes).
* **2,450+ external ecosystem checks** across `bazelbuild/starlark`, `bazelbuild/bazel`, `bazelbuild/buildtools`, `tilt-dev/tilt`, and `facebook/starlark-rust`.
* **1,100+ adversarial & subprocess-isolated crash probes** verifying stack-overflow immunity, DAG expansion containment, hash-flooding bounds, and CLR heap allocation calibration (`1.01x`–`2.92x` actual-to-tracked ratio).

---

## License & Attribution

Licensed under the [BSD 3-Clause License](LICENSE).

* Copyright (c) 2026 Begench Amanov (`bamanow@gmail.com`)
* Copyright (c) 2017 The Bazel Authors (`go.starlark.net`) — see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

For questions, bug reports, or security disclosures, open an issue on [GitHub](https://github.com/bamanow/SharpStarlark) or contact **bamanow@gmail.com**.