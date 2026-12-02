# Starlark Examples

Starlark is a deterministic, Python-like dialect designed for configuration, build rules, and embedded formulas. Top-level module globals are automatically **frozen** when a script finishes executing, preventing hidden shared mutable state across threads.

> See also: [Hosting & Configuration](hosting-and-configuration.md) | [Function Reference](function-reference.md)

---

## 1. Expressions (Single-Value Formulas)

Standalone expressions compiled with `env.CompileExpr(...)` return a single value directly:

```python
# Conditional expression + string formatting
("VIP-" if subtotal >= 100 else "STD-") + stdx.format_int(order_id, 6)
```

```python
# Dictionary output for POCO binding in C# (Eval<MyDto>)
{
    "eligible": active and score >= 75,
    "discount": "0.15" if tier == "GOLD" else "0.00",
    "tags": [t.strip().lower() for t in raw_tags.split(",") if t.strip()],
}
```

---

## 2. Strict Formula Scripts (`CreateStrictFormula`)

In `CreateStrictFormula()`, `load()`, `while`, recursion, `set()`, global reassignment, and top-level `if`/`for` are disabled so every execution is strictly finite and deterministic. Loops and conditionals live inside `def` functions or comprehensions:

```python
def format_lines(items):
    lines = []
    for i, item in enumerate(items, 1):
        gross = stdx.dec_mul(item["price"], item["qty"])
        lines.append("%d. %s — %s" % (i, item["name"], stdx.format_number(gross, 2)))
    return lines

def total_gross(items):
    acc = "0"
    for item in items:
        acc = stdx.dec_add(acc, stdx.dec_mul(item["price"], item["qty"]))
    return acc

summary = "\n".join(format_lines(cart))
grand_total = stdx.format_number(total_gross(cart), 2, ",", ".")
```

---

## 3. Functions, Default Arguments, `*args`, Keyword-Only Args & Closures

Starlark supports full Python-style parameter lists and lexical closures:

```python
def build_tag(prefix, code, *, sep = "-", upper = True):
    out = prefix + sep + str(code)
    return out.upper() if upper else out.lower()

def make_scaler(factor):
    return lambda x: x * factor

scale10 = make_scaler(10)

tag = build_tag("lot", 42, sep = "_")   # "LOT_42"
scaled = [scale10(n) for n in range(4)] # [0, 10, 20, 30]
```

---

## 4. Comprehensions, Slicing & Unpacking

```python
# Multi-clause list comprehension
pairs = [(x, y) for x in range(4) if x % 2 == 0 for y in range(3) if y != x]
# [(0, 1), (0, 2), (2, 0), (2, 1)]

# Dict comprehension (deterministic insertion order)
squares = {str(n): n * n for n in range(1, 5)}
# {"1": 1, "2": 4, "3": 9, "4": 16}

# Slicing with step and tuple unpacking
rev = "abcdef"[::-1]         # "fedcba"
first, second = ("A", "B")
```

---

## 5. Immutable Structs, Modules & `load()`

When `FileOptions.ModuleLoading = true` (the default in `new StarlarkEnvironment()` and `CreateRestrictedCloud()`), scripts can import frozen symbols via `load()`:

```python
load("math", "math")
load("json", "json")
load("pricing.star", calc = "apply_bps")

cfg = struct(currency = "EUR", min_order = 25)
merged = cfg + struct(min_order = 50, tax = 19)  # merged.min_order == 50

report = json.encode({
    "currency": merged.currency,
    "fee": calc(10000, 250),
    "rounded": math.ceil(12.3),
})
```

---

## 6. Validation & Explicit Failure (`fail`)

Starlark intentionally omits `try`/`except`. Scripts validate inputs and abort cleanly with `fail(...)`, which raises `StarlarkRuntimeException` (with a full Starlark backtrace) to the C# host:

```python
def require_sku(sku):
    if type(sku) != "string" or len(sku) == 0:
        fail("sku must be a non-empty string, got:", sku)
    return sku.upper()
```