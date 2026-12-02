# Function & Library Reference

> See also: [Starlark Examples](starlark-examples.md) | [Hosting & Configuration](hosting-and-configuration.md) | [Extensibility Guide](extensibility.md)

---

## 1. Universal Built-Ins & Constants

Constants: `None`, `True`, `False`.

| Function | Signature | Notes |
| :--- | :--- | :--- |
| `abs` | `abs(x)` | Absolute value of `int` or `float`. |
| `all` | `all(iterable)` | `True` if all elements are truthy (or iterable is empty). |
| `any` | `any(iterable)` | `True` if any element is truthy. |
| `bool` | `bool(x = False)` | Truth value of `x`. |
| `bytes` | `bytes(x)` | From `bytes`, `string` (UTF-8 transcoded), or iterable of byte ints (`0..255`). |
| `chr` | `chr(i)` | Single-code-point UTF-8 string for `0 <= i <= 0x10FFFF`. |
| `dict` | `dict(pairs_or_mapping = ..., **kwargs)` | New insertion-ordered dictionary. |
| `dir` | `dir(x)` | Sorted list of attribute names of `x`. |
| `enumerate` | `enumerate(iterable, start = 0)` | List of `(index, elem)` tuples. |
| `fail` | `fail(*args, sep = " ")` | Aborts execution with a `StarlarkRuntimeException`. |
| `float` | `float(x = 0.0)` | Converts `bool`, `int`, `float`, or numeric string (including `inf`/`nan`). |
| `getattr` | `getattr(x, name, default = ...)` | Reads attribute `x.name`, returning `default` if absent. |
| `hasattr` | `hasattr(x, name)` | `True` if `x` has attribute `name` (does not invoke CLR property getters). |
| `hash` | `hash(x)` | Deterministic hash (`int`) of `string` (Java hashCode) or `bytes` (FNV-1a 32-bit). |
| `int` | `int(x, base = ...)` | Converts `int`, `bool`, finite `float`, or string (`base` 0 or 2..36). |
| `len` | `len(x)` | Length of `string` (UTF-8 bytes), `bytes`, `list`, `tuple`, `dict`, `set`, `range`. |
| `list` | `list(iterable = ...)` | New mutable list. |
| `max` | `max(*args, key = ...)` | Largest item of an iterable or 2+ positional arguments. |
| `min` | `min(*args, key = ...)` | Smallest item of an iterable or 2+ positional arguments. |
| `ord` | `ord(x)` | Code point of 1-rune `string` or byte value of 1-byte `bytes`. |
| `print` | `print(*args, sep = " ")` | Emits formatted text to `StarlarkThread.Print` (or stderr). |
| `range` | `range(stop)` / `range(start, stop, step = 1)` | Lazy immutable integer sequence (`int32` parameters). |
| `repr` | `repr(x)` | Starlark string representation of `x`. |
| `reversed` | `reversed(iterable)` | New list with elements in reverse order. |
| `set` | `set(iterable = ...)` | New insertion-ordered set (requires `FileOptions.Set = true`). |
| `sorted` | `sorted(iterable, key = ..., reverse = False)` | New stably sorted list. |
| `str` | `str(x)` | String form of `x` (`bytes` transcoded with `U+FFFD` per invalid byte). |
| `tuple` | `tuple(iterable = ...)` | New immutable tuple. |
| `type` | `type(x)` | Type name string (e.g. `"int"`, `"string"`, `"dict"`, `"struct"`). |
| `zip` | `zip(*iterables)` | List of tuples pairing elements across iterables (truncated to shortest). |

---

## 2. Built-In Type Methods

### `string` (35 methods)
* **Case & predicates:** `capitalize()`, `lower()`, `upper()`, `title()`, `isalnum()`, `isalpha()`, `isdigit()`, `islower()`, `isspace()`, `istitle()`, `isupper()`
* **Search & count (byte indices):** `count(sub, start = 0, end = len)`, `find(sub, start = 0, end = len)`, `index(sub, start = 0, end = len)`, `rfind(sub, start = 0, end = len)`, `rindex(sub, start = 0, end = len)`, `startswith(prefix, start = 0, end = len)`, `endswith(suffix, start = 0, end = len)` (`prefix`/`suffix` may be a string or tuple of strings)
* **Transform & split:** `format(*args, **kwargs)`, `join(iterable)`, `strip(chars = None)`, `lstrip(chars = None)`, `rstrip(chars = None)`, `removeprefix(prefix)`, `removesuffix(suffix)`, `replace(old, new, count = -1)`, `partition(sep)`, `rpartition(sep)`, `split(sep = None, maxsplit = -1)`, `rsplit(sep = None, maxsplit = -1)`, `splitlines(keepends = False)`
* **Iteration views:** `elems()`, `elem_ords()`, `codepoints()`, `codepoint_ords()`

### `bytes` (1 method)
* `elems()` — Iterable of integer byte values (`0..255`).

### `list` (7 methods)
* `append(x)`, `clear()`, `extend(iterable)`, `index(x, start = 0, end = len)`, `insert(index, x)`, `pop(index = -1)`, `remove(x)`

### `dict` (9 methods)
* `clear()`, `get(key, default = None)`, `items()`, `keys()`, `pop(key, default = ...)`, `popitem()`, `setdefault(key, default = None)`, `update(pairs_or_mapping = ..., **kwargs)`, `values()`

### `set` (12 methods)
* `add(x)`, `clear()`, `difference(iterable)`, `discard(x)`, `intersection(iterable)`, `issubset(iterable)`, `issuperset(iterable)`, `pop()`, `remove(x)`, `symmetric_difference(iterable)`, `union(*iterables)`, `update(*iterables)`

---

## 3. Standard Library Modules (`WithStandardLibraries()`)

### `struct` & `module` (predeclared globals)
* `struct(**kwargs)` — Immutable record supporting `.attr`, `==`, `!=`, and `+` (merging structs with matching constructors).
* `module(name, **kwargs)` — Named immutable module container.

```python
cfg = struct(host = "api.local", port = 8080)
cfg2 = cfg + struct(port = 9090)   # cfg2.host == "api.local", cfg2.port == 9090
m = module("demo", answer = 42)    # m.answer == 42
```

### `json`
| Function | Signature | Notes |
| :--- | :--- | :--- |
| `json.encode` | `json.encode(x)` | Compact JSON with sorted object keys and HTML-safe escapes (`<`, `>`, `&`). |
| `json.encode_indent` | `json.encode_indent(x, prefix = "", indent = "\t")` | Pretty-printed JSON. |
| `json.decode` | `json.decode(x, default = ...)` | Parses RFC 8259 JSON (`x` is positional-only). Returns `default` on syntax errors (never swallows resource limits). |
| `json.indent` | `json.indent(x, prefix = "", indent = "\t")` | Re-indents an existing JSON string. |

```python
obj = json.decode('{"b": 2, "a": [1, true]}')
text = json.encode_indent(obj, indent = "  ")
safe = json.decode("{invalid", default = {})   # {}
```

### `math`
* **Constants:** `math.e`, `math.pi`
* **Rounding & power:** `math.ceil(x)`, `math.floor(x)`, `math.round(x)` (midpoint away from zero), `math.fabs(x)`, `math.copysign(x, y)`, `math.mod(x, y)`, `math.remainder(x, y)`, `math.pow(x, y)`, `math.exp(x)`, `math.sqrt(x)`, `math.log(x, base = math.e)`, `math.gamma(x)`
* **Trigonometry:** `math.sin(x)`, `math.cos(x)`, `math.tan(x)`, `math.asin(x)`, `math.acos(x)`, `math.atan(x)`, `math.atan2(y, x)`, `math.hypot(x, y)`, `math.degrees(x)`, `math.radians(x)`
* **Hyperbolic:** `math.sinh(x)`, `math.cosh(x)`, `math.tanh(x)`, `math.asinh(x)`, `math.acosh(x)`, `math.atanh(x)`

```python
area = math.round(math.pi * math.pow(3, 2))   # 28.0
boxes = math.ceil(17 / 5)                     # 4 (int)
log2_8 = math.log(8, 2)                       # 3.0
```

### `time`
* **Duration constants:** `time.nanosecond`, `time.microsecond`, `time.millisecond`, `time.second`, `time.minute`, `time.hour`
* **Functions:**
  * `time.now()` — Current `time.time` (uses `WithClock` / `WithoutClock` / `WithDefaultTimeZone`).
  * `time.from_timestamp(sec, nsec = 0)` — `time.time` from Unix epoch seconds + nanoseconds.
  * `time.time(year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0, nanosecond = 0, location = "")` — Keyword-only constructor with Go calendar normalization.
  * `time.parse_time(x, format = "2006-01-02T15:04:05Z07:00", location = "UTC")` — Parses Go reference-time layouts.
  * `time.parse_duration(d)` — Parses Go duration strings (e.g. `"1h30m"`, `"250ms"`).
  * `time.is_valid_timezone(name)` — Returns `bool`.
* **`time.time` attributes/methods:** `.year`, `.month`, `.day`, `.hour`, `.minute`, `.second`, `.nanosecond`, `.unix`, `.unix_nano`, `.format(layout)`, `.in_location(location)`. Supports `+ duration`, `- duration`, `t1 - t2 -> duration`.
* **`time.duration` attributes:** `.hours`, `.minutes`, `.seconds` (floats); `.milliseconds`, `.microseconds`, `.nanoseconds` (ints). Supports `+`, `-`, `* int`, `/`, `//`.

```python
t = time.parse_time("2026-11-27T09:00:00Z")
later = t + time.parse_duration("2h30m")
label = later.format("2006-01-02 15:04")       # "2026-11-27 11:30"
secs = (later - t).seconds                     # 9000.0
```

---

## 4. `stdx` Standard Extensions (`WithStdx()`, 44 Functions)

Enable all groups with `.WithStdx()` or select a subset with `StdxModules` flags (e.g. `StdxModules.Text | StdxModules.Number`).

### 4.1 `StdxModules.Text` (9 functions — Unicode code-point safe)
| Function | Signature | Notes |
| :--- | :--- | :--- |
| `stdx.len_chars` | `stdx.len_chars(s)` | Unicode scalar value (rune) count (unlike `len(s)` which counts UTF-8 bytes). |
| `stdx.slice_chars` | `stdx.slice_chars(s, start, end = None)` | Code-point slice supporting negative indices and `None`. |
| `stdx.pad_left` | `stdx.pad_left(s, width, fill = " ")` | Left-pads to `width` code points (`fill` must be 1 Unicode char). |
| `stdx.pad_right` | `stdx.pad_right(s, width, fill = " ")` | Right-pads to `width` code points. |
| `stdx.truncate` | `stdx.truncate(s, max_chars, suffix = "")` | Truncates to `max_chars` code points, appending `suffix` only when truncated. |
| `stdx.keep_chars` | `stdx.keep_chars(s, allowed)` | Keeps only code points present in `allowed`. |
| `stdx.digits_only` | `stdx.digits_only(s)` | Keeps only ASCII digits `'0'..'9'`. |
| `stdx.strip_accents` | `stdx.strip_accents(s)` | Removes combining diacritical marks via NFD → strip → NFC. |
| `stdx.wrap_chars` | `stdx.wrap_chars(s, max_chars)` | Word-wraps (hard-wrapping overlong words) into a `list` of lines. |

```python
stdx.len_chars("€10😀")                        # 4  (len("€10😀") == 9)
stdx.slice_chars("€10.50", 0, 3)               # "€10"
stdx.pad_left("42", 5, "0")                    # "00042"
stdx.truncate("Café München 250g", 10, "...")  # "Café Mü..."
stdx.strip_accents("Café München São Paulo")   # "Cafe Munchen Sao Paulo"
stdx.digits_only("+998 (71) 200-12-34")        # "998712001234"
stdx.wrap_chars("The quick brown fox", 10)     # ["The quick", "brown fox"]
```

### 4.2 `StdxModules.Number` (12 functions — formatting & exact base-10 decimals)
Rounding modes accepted by `format_number`, `dec_div`, and `dec_round`: `"half_up"`, `"half_even"`, `"half_down"`, `"up"`, `"down"` (alias `"truncate"`), `"floor"`, `"ceil"` (alias `"ceiling"`).

`dec_*` functions strictly accept exact base-10 `string` or `int` inputs and reject binary `float` values to prevent silent IEEE-754 drift.

| Function | Signature | Notes |
| :--- | :--- | :--- |
| `stdx.format_int` | `stdx.format_int(val, width = 0, fill = "0", base = 10, upper = True)` | Formats `int` (including `BigInteger`) in base `2..36`. |
| `stdx.format_number` | `stdx.format_number(val, decimals = 2, dec_sep = ".", thousands_sep = "", rounding = "half_up")` | Locale-independent fixed-decimal formatter for `int`, `float`, or exact decimal `string`. |
| `stdx.try_int` | `stdx.try_int(val, default = None)` | Safe base-10 int parser (ASCII digits only; rejects `bool`, `NaN`/`Inf`). |
| `stdx.try_float` | `stdx.try_float(val, default = None)` | Safe finite float parser (invariant `.` decimal point; rejects `NaN`/`Inf`). |
| `stdx.try_decimal` | `stdx.try_decimal(val, default = None)` | Normalizes `int` or ASCII decimal `string` to canonical base-10 string (rejects `float`). |
| `stdx.dec_add` | `stdx.dec_add(a, b)` | Exact `a + b` → canonical decimal string. |
| `stdx.dec_sub` | `stdx.dec_sub(a, b)` | Exact `a - b` → canonical decimal string. |
| `stdx.dec_mul` | `stdx.dec_mul(a, b)` | Exact `a * b` → canonical decimal string. |
| `stdx.dec_div` | `stdx.dec_div(a, b, decimals = 6, rounding = "half_up")` | Exact `a / b` rounded to `decimals` places. |
| `stdx.dec_round` | `stdx.dec_round(val, decimals = 0, rounding = "half_up")` | Rounds exact decimal to `decimals` places. |
| `stdx.dec_abs` | `stdx.dec_abs(val)` | Exact absolute value. |
| `stdx.dec_cmp` | `stdx.dec_cmp(a, b)` | Exact numeric comparison → `-1`, `0`, or `1`. |

```python
stdx.format_int(255, width = 4, base = 16)                # "00FF"
stdx.dec_add("0.1", "0.2")                                # "0.3"
gross = stdx.dec_mul("1234567890123456.78", "1.19")       # "1469135789246913.5682"
stdx.format_number(gross, 2, ",", ".", "half_even")       # "1.469.135.789.246.913,57"
stdx.dec_div("1", "3", 4)                                 # "0.3333"
stdx.try_int("not-a-num", 0)                              # 0
```

### 4.3 `StdxModules.Date` (5 functions — locale-independent ISO-8601)
Numeric pattern tokens only (locale-dependent names like `MMM` or `dddd` are rejected): `YYYY`, `YY`, `GGGG`/`GG` (ISO week-year), `MM`/`M`, `DD`/`D`, `DDD` (day of year), `WW` (ISO week), `E` (ISO day of week `1=Mon..7=Sun`), `HH`/`H`, `mm`, `ss`, and `'literal'` (with `''` for literal apostrophe).

| Function | Signature | Notes |
| :--- | :--- | :--- |
| `stdx.date_now` | `stdx.date_now(utc = False)` | Whole-second ISO-8601 timestamp (`...Z` when `utc = True`, else `...±HH:mm`). |
| `stdx.date_parse` | `stdx.date_parse(text, pattern)` | Parses formatted date/datetime into canonical ISO-8601 (`YYYY-MM-DD` or `YYYY-MM-DDTHH:mm:ss`). |
| `stdx.date_format` | `stdx.date_format(iso, pattern)` | Formats an ISO-8601 date or timestamp using `pattern`. |
| `stdx.date_add` | `stdx.date_add(iso, years = 0, months = 0, days = 0, hours = 0, minutes = 0, seconds = 0)` | Calendar addition with end-of-month clamping (e.g. `2026-01-31 + 1m → 2026-02-28`). |
| `stdx.date_diff` | `stdx.date_diff(iso_a, iso_b, unit = "days")` | Whole-unit signed `iso_a - iso_b` (`"days"`, `"hours"`, `"minutes"`, `"seconds"`), truncated toward zero. Rejects mixing offset-aware and offset-naive timestamps. |

```python
iso = stdx.date_parse("24/11/2026", "DD/MM/YYYY")         # "2026-11-24"
exp = stdx.date_add(iso, months = 6)                      # "2027-05-24"
stdx.date_format(exp, "YYMMDD")                           # "270524"
stdx.date_format("2025-12-29", "GGGG-'W'WW-E")            # "2026-W01-1"
stdx.date_diff(exp, iso, "days")                          # 181
```

### 4.4 `StdxModules.Checksum` (6 functions — pure-managed lowercase hex)
All functions accept `string` (UTF-8 bytes) or `bytes`. `md5` and `sha1` are provided for legacy checksums/compatibility only, not cryptographic authentication.

| Function | Signature | Output |
| :--- | :--- | :--- |
| `stdx.crc32` | `stdx.crc32(data)` | 8-char IEEE 802.3 CRC-32 hex. |
| `stdx.crc64` | `stdx.crc64(data, variant = "ecma")` | 16-char CRC-64 hex (`"ecma"`, `"xz"`, `"iso"`, `"go_iso"`). |
| `stdx.md5` | `stdx.md5(data)` | 32-char MD5 hex. |
| `stdx.sha1` | `stdx.sha1(data)` | 40-char SHA-1 hex. |
| `stdx.sha256` | `stdx.sha256(data)` | 64-char SHA-256 hex. |
| `stdx.sha512` | `stdx.sha512(data)` | 128-char SHA-512 hex. |

```python
stdx.crc32("hello")                                       # "3610a686"
stdx.crc64("123456789", variant = "xz")                   # "995dc9bbdf1939fa"
stdx.sha256(b"hello")                                     # "2cf24dba..."
```

### 4.5 `StdxModules.Base64` (6 functions — RFC 4648)
`encoding` accepts `"standard"` (default), `"standard_raw"` (unpadded), `"url"`, or `"url_raw"`. Inputs may be `string` or `bytes`.

| Function | Signature | Returns |
| :--- | :--- | :--- |
| `stdx.base64_encode` | `stdx.base64_encode(src, encoding = "standard")` | `string` |
| `stdx.base64_decode` | `stdx.base64_decode(src, encoding = "standard")` | `string` (fails on invalid data) |
| `stdx.base64_decode_bytes` | `stdx.base64_decode_bytes(src, encoding = "standard")` | `bytes` (lossless binary) |
| `stdx.base64_try_decode` | `stdx.base64_try_decode(src, default = None, encoding = "standard")` | `string` or `default` |
| `stdx.base64_try_decode_bytes` | `stdx.base64_try_decode_bytes(src, default = None, encoding = "standard")` | `bytes` or `default` |
| `stdx.base64_is_valid` | `stdx.base64_is_valid(src, encoding = "standard")` | `bool` (zero-alloc check) |

```python
tok = stdx.base64_encode("subjects?_d=1", "url_raw")      # "c3ViamVjdHM_X2Q9MQ"
stdx.base64_decode(tok, "url_raw")                        # "subjects?_d=1"
stdx.base64_decode_bytes("AP+A")                          # b"\x00\xff\x80"
stdx.base64_try_decode("!!!", default = "")               # ""
```

### 4.6 `StdxModules.Csv` (6 functions — RFC 4180 CSV/TSV)
| Function | Signature | Notes |
| :--- | :--- | :--- |
| `stdx.csv_read_all` | `stdx.csv_read_all(source, comma = ",", comment = "", lazy_quotes = False, trim_leading_space = False, fields_per_record = 0, skip = 0)` | Returns `list` of `list[string]`. `fields_per_record = 0` infers from row 1; `-1` allows variable widths. |
| `stdx.csv_write_all` | `stdx.csv_write_all(source, comma = ",")` | Formats iterable of rows with `\n` line endings. |
| `stdx.csv_read_row` | `stdx.csv_read_row(line, comma = ",", lazy_quotes = False, trim_leading_space = False)` | Parses a single CSV record into `list[string]`. |
| `stdx.csv_write_row` | `stdx.csv_write_row(row, comma = ",")` | Formats a single row without a trailing newline. |
| `stdx.csv_read_dicts` | `stdx.csv_read_dicts(source, headers = None, comma = ",", comment = "", lazy_quotes = False, trim_leading_space = False, skip = 0)` | Returns `list[dict]`. Uses row 1 as headers when `headers = None`. |
| `stdx.csv_write_dicts` | `stdx.csv_write_dicts(source, headers, comma = ",", write_header = True, missing = "")` | Serializes iterable of mappings in `headers` column order. |

```python
rows = stdx.csv_read_dicts("sku,qty\nA-1,3\nB-2,5\n")
# [{"sku": "A-1", "qty": "3"}, {"sku": "B-2", "qty": "5"}]

tsv = stdx.csv_write_dicts(rows, ["sku", "qty"], comma = "\t")
# "sku\tqty\nA-1\t3\nB-2\t5\n"

line = stdx.csv_write_row(["a", "b,c"])
# 'a,"b,c"'
```