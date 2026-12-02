# Hosting, Configuration & Resource Limits

> See also: [Starlark Examples](starlark-examples.md) | [Extensibility Guide](extensibility.md) | [Testing & Benchmarks](testing-and-benchmarks.md)

---

## 1. One-Shot vs. Compiled Execution

`StarlarkEnvironment` is a **mutable builder** (configure it on a single thread). From it, you can execute scripts in two ways:

| Mode | Entry Points | When to Use |
| :--- | :--- | :--- |
| **One-shot** | `env.Execute(...)`, `env.ExecuteFile(...)`, `env.Eval<T>(...)`, `env.EvalRaw(...)` | Ad-hoc scripts run once. Lexes, parses, resolves, and executes every call. Any `Timeout`/`CancellationToken` spans compile + execution. |
| **Compiled** | `env.Compile(...)`, `env.CompileFile(...)`, `env.CompileExpr(...)` → `StarlarkProgram` | Repeated or concurrent execution. Lexes, parses, resolves, snapshots limits/globals, and slot-indexes variables **once**. |

A compiled `StarlarkProgram` is **immutable and thread-safe**:
* Mutating `StarlarkEnvironment` after `Compile(...)` does not affect previously compiled `StarlarkProgram` instances.
* Declare per-request/per-row variable names in `dynamicGlobals: ["row_id", "price"]` so the static resolver binds them to fast array slots.
* `Compile` / `CompileExpr` rejects unverified `StarlarkHostObject` instances in predeclared globals or modules unless the type carries `[StarlarkThreadSafe]`, implements `IStarlarkFreezable`, passes `threadSafe: true`, or is registered via `WithHostObjectFactory(...)`.

---

## 2. CLR Marshaling vs. Raw (`IStarlarkValue` / `StarlarkRowBuffer`)

SharpStarlark provides two host interop tracks on the same engine:

### CLR Marshaling Track (CoreCLR Ergonomic)
* APIs: `WithGlobal`, `WithStruct`, `WithFunction`, `WithHostObject`, `WithHostObjectFactory`, `program.Execute(IDictionary<string, object?>)`, `program.Eval<T>(...)`, `result.Get<T>(...)`.
* Automatically marshals .NET primitives, `decimal`, `Enum`, `byte[]`, `ReadOnlyMemory<byte>`, `DateTime`/`DateTimeOffset`, `TimeSpan`, collections, dictionaries, delegates, `[StarlarkExport]` host objects, and POCOs/structs.
* Annotated with `[RequiresUnreferencedCode]` / `[RequiresDynamicCode]` (uses cached reflection and expression trees).

### Raw / Zero-Reflection Track (NativeAOT, Trimmed WASM & High-Throughput)
* APIs: `StarlarkValues.*`, `WithGlobalRaw`, `WithStructRaw`, `WithBuiltin`, `StarlarkModuleBuilder`, `StarlarkRowBuffer`, `program.ExecuteRaw(...)`, `program.EvalRaw(...)`, `result.GetString` / `GetInt64` / `GetInt32` / `GetBigInteger` / `GetDouble` / `GetDecimal` / `GetBoolean` / `GetBytes` / `GetBytesSpan` (plus `TryGet*` variants) and `result.CallRaw(...)`.
* 100% reflection-free and trim/NativeAOT-clean (`IL2026`/`IL3050`-free).
* **`StarlarkRowBuffer`** binds variables by integer slot index (`GetSlot("col")`), avoiding per-row dictionary allocations and skipping unreferenced columns (`slot == -1`) with zero allocation. Reuse one `StarlarkRowBuffer` per worker thread and call `Reset()` between rows.
* **Ownership rule for raw containers:** Mutable `IStarlarkValue` graphs passed to `WithGlobalRaw`, `ExecuteRaw`, or `EvalRaw` are frozen in place. Do not share an unfrozen mutable container across threads simultaneously; call `.Freeze()` once before sharing.

---

## 3. Built-In Environment Presets

| Setting | `new StarlarkEnvironment()` | `CreateStrictFormula()` | `CreateRestrictedCloud()` |
| :--- | :--- | :--- | :--- |
| **Profile ID** | `default/1.0` | `strict-formula/1.0` | `restricted-cloud/1.0` |
| **Decimal mode** | `Float` | `String` (lossless base-10) | `Float` |
| **Default timezone** | Host OS local (`"local"`) | `UTC` | `UTC` |
| **Wall clock (`now`)** | System clock | Disabled (until `WithClock`) | Disabled (until `WithClock`) |
| **`ExportOnly` / `ValidateRawOverrides`** | `true` / `false` | `true` / `true` | `true` / `true` |
| **Dialect (`FileOptions`)** | `ModuleLoading=true`, `Set=false`, `While=false`, `TopLevelControl=false`, `GlobalReassign=false`, `Recursion=false` | All `false` (no `load()`, `set()`, `while`, recursion, top-level loops, or global reassign) | `Set=true`, `ModuleLoading=true`; `While`/`TopLevelControl`/`GlobalReassign`/`Recursion` all `false` |
| **`MaxSourceBytes` / `MaxTokens` / `MaxAstNodes`** | Unlimited (`0`) | `64 KiB` / `16,384` / `8,192` | `256 KiB` / `50,000` / `25,000` |
| **`MaxBindings` / `MaxLiteralBytes` / `MaxIntLiteralDigits`** | `0` / `0` / `4,300` | `1,024` / `32 KiB` / `1,000` | `4,096` / `64 KiB` / `1,000` |
| **`MaxParseDepth` / `MaxResolveDepth`** | Platform default (`1000`/`512` desktop; `200`/`200` WASM) | `128` / `128` | `160` / `160` |
| **Module Load Caps (`Modules` / `Depth` / `Aggregate`)** | Unlimited (`0`) | `1` / `1` / `64 KiB` (defense-in-depth; `ModuleLoading=false`) | `16` / `8` / `1 MiB` |
| **`MaxSteps`** | `ulong.MaxValue` | `100,000` | `500,000` |
| **`MaxAllocBytes`** | `1 GiB` | `4 MiB` | `16 MiB` |
| **`MaxIntBits`** | Unlimited (`0`) | `1,024` | `2,048` |
| **`MaxCallStackDepth` / `MaxCompareDepth` / `MaxTraversalDepth` / `MaxEvalDepth`** | `64` / `10` / `128` / `1024` (`256` WASM) | `32` / `10` / `64` / `128` | `32` / `10` / `64` / `160` |
| **Library Limits (`JsonDepth` / `JsonOut` / `TextPad` / `NumWidth` / `NumDec` / `NumDigits`)** | `64` / `16M` / `10k` / `10k` / `100` / `1000` | `32` / `256 KiB` / `1,024` / `1,024` / `28` / `128` | `32` / `1 MiB` / `2,048` / `2,048` / `50` / `256` |

Modifying a preset's dialect (`WithFileOptions`), `WithDecimalMode`, `WithExportOnly(false)`, or `WithValidateRawOverrides(false)` automatically transitions the recorded contract profile to `custom/1.0`.

---

## 4. `StarlarkEnvironment` `With*()` Reference

### Libraries, Modules & Extensions
* **`WithStandardLibraries(bool? predeclareModules = null)`** — Registers `struct`, `module`, and `time`, `math`, `json`. When `predeclareModules` is `null` (default), `time`/`math`/`json` are automatically predeclared as globals whenever `FileOptions.ModuleLoading == false` (independent of call order with `WithFileOptions`).
* **`WithStdx(StdxModules modules = StdxModules.All, bool predeclare = true)`** — Registers the flat `stdx` namespace (`Text`, `Number`, `Date`, `Checksum`, `Base64`, `Csv` flags). Also registers loadable aliases `"stdx"` and `"stdx.star"`.
* **`WithTrustedStarFile(string prefix, string starFileContents, bool predeclare = true, bool merge = true, FileOptions? fileOptions = null, string? filename = null)`** — Compiles, executes, and freezes a trusted `.star` library once at setup time, exposing public top-level symbols (omitting `_` names) under `prefix.*` and `load(prefix, prefix)`. Chainable with `merge: true`. Runtime calls execute on the caller's thread and obey all caller limits.
* **`WithNamespaceModule(string prefix, ...)`** — Registers a frozen C# `IHasAttrs` module or builds one via `Action<StarlarkModuleBuilder>` (supports `predeclare` and `merge`).
* **`WithExtension(IStarlarkExtension)` / `WithExtension<T>()`** — Applies a reusable extension and records its `SemanticIdentifier` in `StarlarkExecutionContract`.
* **`WithModule(string moduleName, IHasAttrs | StringDict)`** — Registers a frozen virtual module for `load(moduleName, ...)`.
* **`WithSourceLoader(Func<string, string?> | Func<string, CancellationToken, string?>)`** — Virtual in-memory loader for `load()`. Preferred for cloud/sandboxed environments.
* **`WithDirectoryLoader(string rootDirectory, bool allowSubdirectories = true)`** — Loads `.star` files from disk while blocking path traversal, null bytes, rooted paths, and symlinks escaping `rootDirectory`. Intended for local/controlled deployments, not as an OS filesystem sandbox against concurrent host mutations.

### Globals, Host Interop & Serialization Policies
* **`WithGlobalRaw(string name, IStarlarkValue value)`** / **`WithStructRaw(...)`** / **`WithBuiltin(string name, StarlarkBuiltinFunc fn)`** — Reflection-free, NativeAOT-safe registrations.
* **`WithGlobal(string name, object? value, bool? exportOnly = null)`** / **`WithStruct(...)`** / **`WithFunction(string name, Delegate fn, bool? exportOnly = null)`** — Reflection-based CLR registrations.
* **`WithHostObject(string name, object instance, string? typeName = null, bool? exportOnly = null, bool threadSafe = false)`** — Exposes a CLR object instance (`exportOnly: true` by default so only `[StarlarkExport]` members are visible).
* **`WithHostObjectFactory(string name, Func<object> factory, ...)`** — Instantiates a fresh, isolated host object per execution (cannot be referenced directly inside `WithTrustedStarFile` top-level code; pass as an argument instead).
* **`WithExportOnly(bool exportOnly = true)`** — Sets default `[StarlarkExport]` policy for subsequent registrations and compiled programs.
* **`WithValidateRawOverrides(bool validate = true)`** — Recursively validates nested containers passed to `ExecuteRaw`/`EvalRaw`/`StarlarkRowBuffer`/`CallRaw` for `MaxIntBits` and `exportOnly` policy.
* **`WithDecimalMode(StarlarkDecimalMode)`** — Controls CLR `decimal` marshaling: `Float` (default) or `String` (lossless base-10 string for `stdx.dec_*`).

### Determinism, Time, Output & Contracts
* **`WithClock(Func<DateTimeOffset> clock)`** — Supplies a deterministic clock for both `time.now()` and `stdx.date_now()`. For multi-row batch jobs, capture one timestamp at job start so rows spanning midnight stay consistent.
* **`WithoutClock()`** — Disables `time.now()` and `stdx.date_now()` so calls raise an evaluation error.
* **`WithDefaultTimeZone(TimeZoneInfo tz)`** — Overrides host OS `TimeZoneInfo.Local` for `time.from_timestamp()`, `time.now()`, `stdx.date_now()` (when using the system clock), and `"Local"` lookups.
* **`WithTimeZoneLoader(Func<string, TimeZoneInfo?> loader)`** — Custom IANA/named timezone resolver (for Browser WASM or deterministic sandboxes without OS tzdata).
* **`WithPrint(Action<StarlarkThread, string> print)`** — Redirects Starlark `print()` output (defaults to `Console.Error`).
* **`WithFileOptions(FileOptions options)`** — Configures dialect flags (`Set`, `While`, `TopLevelControl`, `GlobalReassign`, `LoadBindsGlobally`, `ModuleLoading`, `Recursion`, `MaxIntLiteralDigits`).
* **`WithProfileIdentifier(string)`** / **`WithExtensionIdentifier(string)`** / **`GetExecutionContract()`** — Produces a reflection-free `StarlarkExecutionContract` record that you can persist alongside templates and verify with `IsCompatibleWith(...)`.

### Resource & Library Limits
* **`WithCompilationLimits(StarlarkCompilationLimits)`** / **`WithResourceLimits(StarlarkResourceLimits)`** / **`WithLibraryLimits(StarlarkLibraryLimits)`**
* Individual shortcuts: **`WithMaxSteps(ulong)`**, **`WithMaxAllocBytes(long)`**, **`WithMaxIntBits(int)`**, **`WithMaxCallStackDepth(int)`**, **`WithMaxCompareDepth(int)`**, **`WithMaxTraversalDepth(int)`**, **`WithMaxEvalDepth(int)`**, **`WithJsonLimits(maxDepth, maxOutputLength)`**, **`WithTextLimits(maxPadWidth)`**, **`WithNumberLimits(maxWidth, maxDecimals, maxDigits)`**.

Per-call **`StarlarkExecutionOptions`** (`Timeout`, `CancellationToken`, `MaxSteps`, `MaxAllocBytes`, `MaxIntBits`, `MaxCallStackDepth`, `MaxTraversalDepth`, `MaxEvalDepth`) can only **tighten** a compiled program's limits, never relax them.

---

## 5. Honest Guide to Resource Limiting (Logical Units vs. Real Hardware)

SharpStarlark's `MaxSteps` and `MaxAllocBytes` are **logical accounting units**, not hardware CPU cycle counters or OS/CLR heap byte monitors. They exist to prevent runaway loops, algorithmic DoS, and memory bombs deterministically across CoreCLR, NativeAOT, and WebAssembly—not to act as exact billing meters or OS cgroups.

### How `MaxSteps` Diverges from CPU Time
* **What it actually counts:** Roughly 1 step per AST statement/expression/loop iteration/comparison/lookup, plus `BulkStepCost(workUnits, divisor=64)` (`1 + workUnits / 64`) for linear native operations (hashing, JSON/CSV scanning, string search/copy, Base64), plus quadratic word-cost estimates for `BigInteger` multiplication/division/decimal formatting.
* **Where it diverges from wall-clock CPU:**
  * A single step on `1 + 2` costs a few nanoseconds, whereas a single step entering a `BigInteger` multiply, `str.Normalize(FormD)`, or SHA-512 block takes orders of magnitude longer.
  * Hash-flooding attacks (colliding dictionary keys) trip `MaxSteps` on every collision-chain probe—stopping the attack—but wall-clock time per step is higher than simple arithmetic.
  * Custom C# delegates/host methods do **not** increment `MaxSteps` unless you explicitly call `thread.Step(...)` inside `StarlarkBuiltinFunc`.

### How `MaxAllocBytes` Diverges from Real CLR Memory
* **What it actually counts:** Estimated logical costs (`AllocCost` constants such as 24 B object header, 32 B inline int, 64 B hash entry, UTF-8/UTF-16 string byte estimates) charged **cumulatively** over the lifetime of a `StarlarkThread`.
* **Where it diverges from actual GC / RSS:**
  * **Constant-factor multiplier:** Real CLR heap allocation includes GC object headers, alignment, `List<T>`/`StringBuilder` doubling capacity, and dual UTF-16/UTF-8 string caching. In SharpStarlark's steady-state calibration suite (`AdversarialAndFuzzTests.TestAllocationCalibration`), actual `GC.GetAllocatedBytesForCurrentThread()` typically lands around **1x–3x** of `Thread.AllocatedBytes` for common workloads, and can reach higher multiples on struct-heavy or `BigInteger`-heavy scripts.
  * **Cumulative, not live working set:** Creating and discarding temporary strings inside a loop still accumulates against `MaxAllocBytes` even though the GC reclaims them.
  * **Cached singletons cost 0 B:** Small ints (`-128..1024`), single-byte ASCII strings/bytes, `None`, `True`, `False`, and empty tuples reuse singletons and do not charge `MaxAllocBytes`. Uncached ints (including `range()` elements outside the cache) charge `32 B` each.
  * **Compile-time memory is separate:** `MaxAllocBytes` governs runtime execution (and marshaling); source/AST memory during compilation is bounded separately by `StarlarkCompilationLimits`.

### How `Timeout` & Host Code Behave
* `StarlarkExecutionOptions.Timeout` uses lock-free monotonic `Stopwatch.GetTimestamp()` polling (checked every 64 steps and on bulk operations ≥ 64 units) so timeouts work even on **single-threaded Browser WebAssembly** where background timers cannot preempt execution.
* Because preemption is cooperative, a timeout or `CancellationToken` **cannot forcibly abort a blocking C# host method** (e.g., an HTTP call or `Thread.Sleep` inside a custom delegate). For arbitrary untrusted multi-tenant scripts paired with custom host I/O, always combine `CreateRestrictedCloud()` with OS process/container CPU and memory isolation.