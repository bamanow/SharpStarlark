# Testing, Determinism & Benchmarks

> See also: [Hosting & Configuration](hosting-and-configuration.md) | [Differences from `starlark-go`](starlark-go-differences.md)

---

## 1. Conformance & Security Test Results

Snapshot recorded on **December 2, 2026** (`.NET 10.0.15`, Windows 11 x64, Go `1.27.4` for the live differential oracle):

| Suite | Passed | Failed | Scope & Notes |
| :--- | ---: | ---: | :--- |
| **`Golden`** (`google/starlark-go`) | **189** | 0 | Upstream scanner, parser, resolver, core evaluator, `json`, `math`, `time`, and `starlarkstruct` suites (pinned commit `4f4267fb140d1e8b91c9bce55cee2f809e8840dd`). |
| **`Synthetic`** | **574** | 0 | Unit tests for `stdx` (44 functions), `StarlarkProgram`, `StarlarkRowBuffer`, `StarlarkValues`, host interop, `WithTrustedStarFile`, `StarlarkModuleBuilder`, REPL, and resource limits. |
| **`External`** (5 corpora) | **2,458** | 0 | `bazelbuild/bazel` (**1,335**), `bazelbuild/starlark` (**428**), `facebook/starlark-rust` (**394**), `bazelbuild/buildtools` (**223**), `tilt-dev/tilt` (**78**). |
| **`Adversarial`** (13 sub-suites) | **1,106** | 0 | Sandbox bypasses (**200**), paranoid red-team (**177**), audit regressions (**342**), boundary/hardening suites (**297**), fuzz crash-freedom (**9**), host edges (**32**), stdlib edges (**23**), allocation calibration (**17**), concurrency (**9**). |
| **`DiffGo`** (Live `starlark-go` oracle) | **537** | 0 | **534** differential cases (**448** matched canonical values; **86** matched errors: 4 syntax, 5 resolve, 77 eval) + **3/3** documented spec fixes verified; **0** unexpected mismatches. |
| **`Concurrency`** (25 rounds) | **75** | 0 | Multi-threaded stress on host caches, literal caches, per-thread `MaxIntBits`, shared `StarlarkProgram`, and per-thread clock isolation. |
| **`CrashProbes`** (Subprocess-isolated) | **18** | 0 | Each probe runs in a fresh child process to verify zero `StackOverflowException`, OOM, or fatal CLR aborts (deep freeze/format/hash/parse/resolve/eval/JSON, 2²⁸ DAG bombs, 20k-term spines, deep `elif`/dot chains). |
| **Total (`SharpStarlark.Testing`)** | **4,957** | **0** | **Status: OK** |

* **Pinned `google/starlark-go` archive:** `starlark-go-master-2026-11-25-upstream.zip` (commit `4f4267fb140d1e8b91c9bce55cee2f809e8840dd`, SHA-256 `21fa80b9f298c1a3ccb4608787ecca7f4258830dfc6d71e6d7848f5701b22003`).
* **NativeAOT & Browser WASM smoke projects:** `SharpStarlark.AotSmoke` (published `win-x64` / `linux-x64` NativeAOT) and `SharpStarlark.WasmSmoke` (trimmed `browser-wasm` Mono interpreter & `WasmAot=true`) additionally verify trim/AOT safety, ICU normalization, browser depth defaults, and single-threaded monotonic timeout preemption.

---

## 2. Cross-Platform Determinism Baseline

`CrossPlatformDeterminismSuite` executes 207 deterministic records (core Starlark, `stdx` exact decimals, Unicode normalization/slicing, calendar math, digests, Base64, CSV, JSON, custom timezone, trusted `varlabel` `.star` helpers, and a 200-row VDP batch) under `CreateStrictFormula()` and computes a canonical SHA-256 over length-prefixed UTF-8 records:

* **Contract:** `sharpstarlark/1.0` + `stdx/1.0` + `varlabel/1.0` @ `strict-formula/1.0` (`decimal=string`, `tz=UTC`, `clock=custom`)
* **Verified SHA-256 (207 records):** `231f332261af714675cc692296f50f91ecb9b753bb5b1cba3cc1fbc36d7b6de0`
* **Verified bit-identical across:** Windows x64 CoreCLR, Windows x64 NativeAOT, Linux x64 NativeAOT, and trimmed Browser WebAssembly.

---

## 3. Allocation Budget Calibration & Containment

`AdversarialAndFuzzTests.TestAllocationCalibration` measures `StarlarkThread.AllocatedBytes` (logical accounting) against actual `GC.GetAllocatedBytesForCurrentThread()` in steady state:

### Steady-State Tracking Ratio (`actualGC / tracked`)

| Workload | Tracked (`AllocatedBytes`) | Actual CLR GC | Actual / Tracked |
| :--- | ---: | ---: | ---: |
| `string_repeat_64k` | 65,560 B | 66,024 B | **1.01x** |
| `list_repeat_8000` | 64,072 B | 64,600 B | **1.01x** |
| `bigint_mul_loop` | 40,204 B | 43,376 B | **1.08x** |
| `string_concat_loop` | 109,144 B | 121,960 B | **1.12x** |
| `list_comp_4000` | 127,264 B | 161,560 B | **1.27x** |
| `list_ints_4000` | 127,264 B | 161,560 B | **1.27x** |
| `struct_1000` | 152,064 B | 202,360 B | **1.33x** |
| `set_growth_2000` | 159,288 B | 225,488 B | **1.42x** |
| `dict_growth_1500` | 154,296 B | 250,328 B | **1.62x** |
| `json_decode_encode` | 171,508 B | 397,672 B | **2.32x** |
| `csv_read_write` | 125,240 B | 365,416 B | **2.92x** |

### Adversarial Containment (`MaxAllocBytes = 128 KiB`, Cap = `2 MiB`)

| Attack Probe | Result Kind | Actual CLR GC on Abort | Budget |
| :--- | :--- | ---: | ---: |
| `string_loop_10mb` | `AllocationLimitExceeded` | 136,552 B (~133 KiB) | 131,072 B |
| `json_decode_50k` | `AllocationLimitExceeded` | 174,152 B (~170 KiB) | 131,072 B |
| `dict_loop_15mb` | `AllocationLimitExceeded` | 211,816 B (~207 KiB) | 131,072 B |
| `dag_output_marshal` | `AllocationLimitExceeded` | 299,864 B (~293 KiB) | 131,072 B |

See [Hosting & Resource Limits](hosting-and-configuration.md#5-honest-guide-to-resource-limiting-logical-units-vs-real-hardware) for why logical accounting differs from exact GC/RSS bytes.

---

## 4. BenchmarkDotNet Results

Measured with **BenchmarkDotNet v0.15.8** (`Job=MediumRun`, `IterationCount=15`, `LaunchCount=2`, `WarmupCount=10`) on **.NET 10.0.15** (X64 RyuJIT x86-64-v3), **Intel Core Ultra 9 285H** (16 physical/logical cores), Windows 11 (`sharpstarlark/1.0` / `stdx/1.0`, recorded `2026-12-02`).

### Compilation (`CompilationBenchmarks`)

| Method | Mean | Error | StdDev | Ratio | Allocated |
| :--- | ---: | ---: | ---: | ---: | ---: |
| `Compile_LabelExpr` | **3.982 μs** | 0.0378 μs | 0.0554 μs | 1.00 | 9.38 KB |
| `Compile_LabelScript` | **11.561 μs** | 0.0968 μs | 0.1357 μs | 2.90 | 23.33 KB |
| `Compile_MediumModule_20Functions` | **80.371 μs** | 0.5945 μs | 0.8715 μs | 20.19 | 174.06 KB |

### Core Interpreter (`InterpreterCoreBenchmarks`)

| Method | Mean | Error | StdDev | Ratio | Allocated |
| :--- | ---: | ---: | ---: | ---: | ---: |
| `StringJoinReplaceSplit_100` | **15.31 μs** | 0.328 μs | 0.470 μs | 0.25 | 31.41 KB |
| `SetAlgebra_200` | **26.81 μs** | 0.435 μs | 0.651 μs | 0.43 | 106.32 KB |
| `ClosureCalls_300` | **37.71 μs** | 0.500 μs | 0.733 μs | 0.61 | 18.91 KB |
| `DictBuildAndLookup_200` | **38.31 μs** | 0.621 μs | 0.891 μs | 0.62 | 36.14 KB |
| `ListComp_500` | **41.34 μs** | 0.278 μs | 0.416 μs | 0.67 | 11.99 KB |
| `ArithLoop_500` | **61.80 μs** | 0.238 μs | 0.356 μs | 1.00 | 25.49 KB |

### Standard Library & `stdx` (`StdlibAndStdxBenchmarks`)

| Method | Mean | Error | StdDev | Ratio | Allocated |
| :--- | ---: | ---: | ---: | ---: | ---: |
| `DecimalExact_MulDivFormat` | **1.139 μs** | 0.0155 μs | 0.0232 μs | 0.25 | 952 B |
| `TextUnicode_AccentTruncWrap` | **1.482 μs** | 0.0170 μs | 0.0250 μs | 0.32 | 2,024 B |
| `DateAndBarcode_Single` | **4.657 μs** | 0.2000 μs | 0.2804 μs | 1.00 | 1,352 B |
| `Crc32_4KiB` | **7.001 μs** | 0.0678 μs | 0.1015 μs | 1.51 | 552 B |
| `Sha256_4KiB` | **15.033 μs** | 1.0285 μs | 1.5076 μs | 3.24 | 664 B |
| `Csv_ReadWrite_50Rows` | **16.872 μs** | 0.3951 μs | 0.5914 μs | 3.63 | 40,400 B |
| `Base64_RoundTrip_4KiB` | **17.570 μs** | 0.5377 μs | 0.8048 μs | 3.78 | 15,840 B |
| `Json_DecodeEncode_50Objs` | **33.494 μs** | 0.9259 μs | 1.2980 μs | 7.21 | 65,216 B |

### Single-Row VDP Hosting (`VdpRawAndHostingBenchmarks`)

| Method | Mean | Error | StdDev | Ratio | Allocated |
| :--- | ---: | ---: | ---: | ---: | ---: |
| `SingleRow_EvalRaw_RowBuffer` | **7.019 μs** | 0.2893 μs | 0.4149 μs | 0.93 | 2.89 KB |
| `SingleRow_EvalRaw_FrozenDict` | **7.596 μs** | 0.2140 μs | 0.3203 μs | 1.00 | 2.97 KB |
| `SingleRow_Execute_RowBuffer` | **13.550 μs** | 0.1504 μs | 0.2252 μs | 1.79 | 8.27 KB |
| `SingleRow_ExecuteRaw_DictCopy` | **13.648 μs** | 0.2257 μs | 0.3378 μs | 1.80 | 8.21 KB |
| `SingleRow_ExecuteRaw_FrozenDict` | **13.727 μs** | 0.1841 μs | 0.2755 μs | 1.81 | 8.21 KB |
| `SingleRow_Execute_ClrMarshal` | **13.781 μs** | 0.1531 μs | 0.2291 μs | 1.82 | 8.23 KB |
| `SingleRow_ExecuteRaw_HostObject` | **14.605 μs** | 0.2067 μs | 0.3029 μs | 1.93 | 8.39 KB |

### 1,000-Row Batch (`VdpRawBatchBenchmarks`, Reflection-Free AOT Suite)

| Method | Rows | Mean | Error | StdDev | Ratio | Allocated |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| `Batch_Sequential_ExecuteRaw` | 1,000 | **13.700 ms** | 0.3259 ms | 0.4878 ms | 1.00 | 8.09 MB |
| `Batch_Sequential_RowBuffer` | 1,000 | **13.597 ms** | 0.1975 ms | 0.2955 ms | 0.99 | 8.09 MB |
| `Batch_Parallel_ExecuteRaw` | 1,000 | **3.095 ms** | 0.0937 ms | 0.1402 ms | 0.23 | 8.09 MB |
| `Batch_Parallel_RowBuffer` | 1,000 | **2.438 ms** | 0.0461 ms | 0.0690 ms | 0.18 | 8.10 MB |

---

## 5. End-to-End 10,000-Row VDP Batch Benchmark (`--bench-vdp`)

Measured on `.NET 10.0.15`, Windows 11, 16 cores (`strict-formula/1.0`, `sharpstarlark/1.0` + `stdx/1.0` + `varlabel/1.0`), comparing `.star` vs. managed C# (`Mgd`) `varlabel` check-digit implementations:

| Scenario | Total | Rows/sec | Mean | p50 | p95 | p99 | Alloc / Row | GC 0/1/2 |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `EvalRaw (FrozenDict)` | 102.2 ms | 97,802 | 10.2 μs | 8.3 μs | 13.8 μs | 21.8 μs | 3,049 B | 0/0/0 |
| `EvalRaw (RowBuffer)` | 86.8 ms | 115,209 | 8.7 μs | 8.2 μs | 10.6 μs | 17.1 μs | 3,261 B | 0/0/0 |
| `ExecuteRaw (FrozenDict)` | 168.4 ms | 59,391 | 16.8 μs | 15.4 μs | 20.3 μs | 25.1 μs | 8,365 B | 1/0/0 |
| `ExecuteRaw (Dict copy)` | 159.7 ms | 62,609 | 16.0 μs | 14.2 μs | 17.1 μs | 28.3 μs | 8,365 B | 5/1/0 |
| `Execute (RowBuffer)` | 141.6 ms | 70,639 | 14.2 μs | 13.3 μs | 14.6 μs | 18.6 μs | 8,753 B | 6/0/0 |
| `Execute (RowBuffer + Mgd)` | 87.4 ms | 114,388 | 8.7 μs | 8.1 μs | 9.0 μs | 16.3 μs | 8,497 B | 4/1/0 |
| `Execute (CLR Marshal)` | 150.2 ms | 66,574 | 15.0 μs | 13.2 μs | 15.6 μs | 22.4 μs | 8,393 B | 5/0/0 |
| `Parallel ExecuteRaw (16T)` | 43.8 ms | 228,439 | 4.4 μs | — | — | — | 8,372 B | 5/0/0 |
| `Parallel RowBuffer (16T)` | 21.7 ms | **460,889** | 2.2 μs | — | — | — | 8,755 B | 5/1/0 |
| `Parallel RowBuf+Mgd (16T)` | 17.5 ms | **569,814** | 1.8 μs | — | — | — | 8,498 B | 5/1/0 |

**10,000-row output parity (SHA-256 over length-prefixed UTF-8 records):**
* Both expression scenarios (`EvalRaw`): `b40c5746b8e5c49e0a00c79741856ca2749f75418b44024ebd593b8c878eff0f`
* All 8 full-script scenarios (single-threaded, parallel, CLR marshal, `RowBuffer`, `.star` vs. managed `varlabel`): `71b9cd822d875f5522fc171c05e4a00d686afc366b9c41720b112e049bb95dd9`

---

## 6. Reproducing Tests & Benchmarks

```bash
# Core test suites (use --strict-corpus to require all external zip archives)
dotnet run --project SharpStarlark.Testing -- --strict-corpus

# Live google/starlark-go differential oracle (requires Go on PATH)
dotnet run --project SharpStarlark.Testing -- --suite diffgo --diff-go

# 10,000-row end-to-end VDP benchmark
dotnet run -c Release --project SharpStarlark.Testing -- --bench-vdp

# Full BenchmarkDotNet suites
dotnet run -c Release --project SharpStarlark.Benchmarks -- --filter "*"

# Compare CoreCLR vs. NativeAOT on AOT-compatible batch benchmarks
dotnet run -c Release --project SharpStarlark.Benchmarks -- --filter "*VdpRawBatch*" --runtimes net10.0 nativeaot10.0

# NativeAOT smoke (Windows x64)
dotnet publish SharpStarlark.AotSmoke -c Release -r win-x64
./SharpStarlark.AotSmoke/bin/Release/net10.0/win-x64/publish/SharpStarlark.AotSmoke.exe

# Browser WebAssembly smoke via Node.js
dotnet publish SharpStarlark.WasmSmoke -c Release
node SharpStarlark.WasmSmoke/run-wasm-node.mjs
```