# Differences from `google/starlark-go`

SharpStarlark is ported from [`google/starlark-go`](https://github.com/google/starlark-go) and verified continuously against its upstream golden suite and a live compiled `starlark-go` differential fuzz oracle. Where SharpStarlark diverges, the differences are intentional and documented below.

---

## 1. Execution Architecture: Tree-Walking AST vs. Bytecode VM

* **`google/starlark-go`** compiles resolved ASTs into bytecode (`starlark/internal/compile`) and executes them on a stack-based VM.
* **`SharpStarlark`** executes resolved, slot-indexed ASTs directly using a **tree-walking interpreter** (`TreeWalkerBackend`) with inline span call fast paths, fused built-in receiver dispatch, literal caching, and flat iterative handling of deep left-associative binary chains.
* **Trade-off:** Simpler, zero-dependency, trim/NativeAOT/WASM-friendly runtime with very fast compile times (~3.8 μs expressions), at the cost of lower peak throughput on long compute-heavy loops compared to a bytecode VM or JIT.

---

## 2. Intentional `bazelbuild/starlark` Spec Fixes Over `starlark-go`

These three behavioral divergences are explicitly verified against the live `starlark-go` binary in `DifferentialGoTests.VerifyDocumentedSpecFixes`:

| Area | Example | `starlark-go` | `SharpStarlark` (Spec) |
| :--- | :--- | :--- | :--- |
| **Unicode `str.istitle()`** | `'Éclair'.istitle()` | `False` (misses non-ASCII uppercase `Lu` leading letters) | `True` (also handles Unicode titlecase digraphs like `ǅ` / `Ǆ` / `ǆ` in `title()`, `capitalize()`, and `istitle()`) |
| **`str.splitlines(True)` on `\r`** | `'a\r\nb\rc\n'.splitlines(True)` | `["a\r\n", "b\rc\n"]` (misses standalone `\r`) | `["a\r\n", "b\r", "c\n"]` |
| **Raw-bytes `br` prefix** | `br'a\nb'` | Syntax error (only recognizes `rb'...'`) | `b"a\\nb"` (matches `rb'...'` per Starlark spec) |

---

## 3. Dialect, Limits & Runtime Differences

* **`FileOptions.ModuleLoading`:** SharpStarlark adds a `ModuleLoading` flag (default `true`) so hosts—including `CreateStrictFormula()`—can disable `load()` statically at name-resolution time.
* **`FileOptions.MaxIntLiteralDigits`:** Defaults to `4300` (matching Python's `int_max_str_digits`; hex/octal/binary literals cap at the equivalent bit length). Set to `0` to disable.
* **UTF-16 / UTF-8 string boundary:** Inside Starlark, strings preserve `starlark-go`'s UTF-8 byte indexing/slicing/length semantics (`len("€") == 3`). When C# host strings containing unpaired UTF-16 surrogates enter SharpStarlark, they are canonicalized immediately to `U+FFFD` so hashing and dictionary key equality remain invariant between UTF-16 and UTF-8 views.
* **`IJsonMarshaler` validation:** Custom `IJsonMarshaler.MarshalJson()` return strings are validated as a single RFC 8259 JSON value (within `json` depth/output limits) before insertion, preventing malformed output or multi-value JSON splicing.
* **`math` edge cases:** `math.copysign(x, NaN)` normalizes .NET's negative-sign `double.NaN` to match Go's positive-sign canonical NaN. Transcendental `math.*` functions delegate to .NET `Math` (`libm`), which may differ by 1 ULP across OS/CPU toolchains; `math.gamma` uses a split-power Lanczos approximation to avoid intermediate overflow in `[143, 171.624]`.
* **`time` cross-platform determinism:** `time.format("MST")` maps 18 common IANA zones (`UTC`, major US/EU/APAC zones) to fixed abbreviations; other zones fall back to host OS/ICU names. `WithDefaultTimeZone` and `WithTimeZoneLoader` allow deterministic operation on Windows, Linux, and Browser WASM without OS tzdata drift. Layouts also support second-precision offsets (`Z07:00:00`, `-07:00:00`, `Z070000`, `-070000`).
* **No `lib/proto`:** Protocol Buffers support is intentionally omitted to keep SharpStarlark at zero external dependencies.
* **SharpStarlark-specific additions:** `stdx` (44 pure-managed helpers), `StarlarkEnvironment` / `StarlarkProgram` / `StarlarkRowBuffer`, `CreateStrictFormula()` & `CreateRestrictedCloud()` presets, cumulative `MaxAllocBytes` / `MaxIntBits` / `MaxEvalDepth` / `MaxTraversalDepth` budgets, monotonic timerless timeouts, structured `StarlarkErrorKind`, and `StarlarkExecutionContract`.