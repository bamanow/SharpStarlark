# Extensibility Guide (`varlabel` & `barcode` Examples)

SharpStarlark keeps domain-specific logic out of the core NuGet package. In this repository, `SharpStarlark.Testing/VarLabelBuiltins.cs` (`varlabel.*`) and `SharpStarlark.Testing/BarcodeBuiltins.cs` (`barcode.*` / `WithVarLabelManaged`) serve as **reference examples** showing two drop-in ways to build domain extensions with identical semantics and `StarlarkExecutionContract` versions (`varlabel/1.0`).

> See also: [Hosting & Configuration](hosting-and-configuration.md) | [Function Reference](function-reference.md)

---

## Option 1: Trusted `.star` Extension (`WithTrustedStarFile`)

Use `WithTrustedStarFile` when you want domain helpers written directly in Starlark, compiled and frozen once at startup, and automatically bounded by every caller's step/memory/timeout limits at runtime.

* Symbols starting with `_` remain **module-private** (not exported on the namespace).
* Multiple `.star` files can be merged onto the same prefix with `merge: true`.
* Works even on `CreateStrictFormula()` environments where user scripts cannot call `load()`.

```csharp
using SharpStarlark.Hosting;

public sealed class VarLabelExtension(bool predeclare = true) : IStarlarkExtension
{
    public string SemanticIdentifier => "varlabel/1.0";

    private const string Gs1Star = """
        _DIGITS_STR = ("0", "1", "2", "3", "4", "5", "6", "7", "8", "9")

        def check_digit_gs1(digits):
            if type(digits) != "string":
                fail("check_digit_gs1: want string")
            n = len(digits)
            if n == 0:
                fail("check_digit_gs1: digits must not be empty")
            total = 0
            weight = 3 if (n & 1) == 1 else 1
            for b in digits.elem_ords():
                if b < 48 or b > 57:
                    fail("check_digit_gs1: invalid character")
                total += (b - 48) * weight
                weight = 1 if weight == 3 else 3
            return _DIGITS_STR[(10 - (total % 10)) % 10]
        """;

    public void Register(StarlarkEnvironment environment)
    {
        environment
            .WithTrustedStarFile("varlabel", Gs1Star, predeclare, merge: false, filename: "varlabel_gs1.star")
            // Chain additional .star files onto the same namespace:
            .WithTrustedStarFile("varlabel", Mod43Star, predeclare, merge: true, filename: "varlabel_mod43.star");
    }
}
```

Usage from C# and Starlark:

```csharp
var env = StarlarkEnvironment.CreateStrictFormula()
    .WithExtension(new VarLabelExtension());

string chk = env.EvalRaw("varlabel.check_digit_gs1('400638133393')").AsString(); // "1"
```

---

## Option 2: NativeAOT-Safe C# Module (`StarlarkModuleBuilder`)

When a helper is hot-path or needs native C# APIs, implement a `StarlarkBuiltinFunc` and expose it through `StarlarkModuleBuilder` and `WithNamespaceModule`.

Always charge `thread.Step(...)` (and `thread.ChargeAlloc(...)` / `thread.CheckIntLimit(...)` when allocating or returning integers) so your custom built-in honors caller sandboxes:

```csharp
using SharpStarlark.Hosting;
using SharpStarlark.Runtime;

public sealed class BarcodeExtension(bool predeclare = true, string prefix = "barcode") : IStarlarkExtension
{
    public string SemanticIdentifier => $"{prefix}/1.0";

    public void Register(StarlarkEnvironment environment)
    {
        environment.WithNamespaceModule(prefix, mod => mod
            .WithBuiltin("check_digit_gs1", CheckDigitGs1)
            .WithBuiltin("check_digit_luhn", CheckDigitLuhn)
            .WithBuiltin("check_digit_mod43", CheckDigitMod43),
            predeclare);
    }

    private static IStarlarkValue CheckDigitGs1(
        StarlarkThread thread, StarlarkBuiltin fn, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var digits = new ArgBox<string>();
        Unpack.Args(fn.Name, args, kwargs, ("digits", digits));

        var s = digits.Value;
        thread.Step(StarlarkThread.BulkStepCost(s.Length));

        if (s.Length == 0)
            throw new StarlarkEvalException($"{fn.Name}: digits must not be empty");

        long sum = 0;
        var weight = 3;
        for (var i = s.Length - 1; i >= 0; i--)
        {
            var ch = s[i];
            if (ch is < '0' or > '9')
                throw new StarlarkEvalException($"{fn.Name}: invalid character at index {i}");
            sum += (ch - '0') * weight;
            weight = weight == 3 ? 1 : 3;
        }

        var check = (int)((10 - (sum % 10)) % 10);
        return StarlarkString.Of(((char)('0' + check)).ToString());
    }
}
```

### Mixing C# and `.star` on One Prefix
Because both `WithNamespaceModule` and `WithTrustedStarFile` support `merge: true`, you can expose low-level C# primitives and layer higher-level `.star` helpers onto the same namespace:

```csharp
var env = StarlarkEnvironment.CreateStrictFormula()
    .WithNamespaceModule("pricing", mod => mod
        .WithConstant("BPS_SCALE", 10_000L)
        .WithBuiltin("clamp", ClampBuiltin))
    .WithTrustedStarFile("pricing", """
        def apply_bps(amount, bps):
            return pricing.clamp((amount * bps) // pricing.BPS_SCALE, 0, amount)
        """, merge: true)
    .WithExtensionIdentifier("pricing/1.0");
```

---

## Option 3: CoreCLR Host Objects (`[StarlarkExport]`)

On CoreCLR (non-AOT), you can expose existing C# services directly. By default (`exportOnly: true`), only members marked with `[StarlarkExport]` are visible, exposed under both `snake_case` and `PascalCase` names, and `System.Object` methods are always hidden:

```csharp
[StarlarkThreadSafe] // Required to share across concurrent StarlarkProgram executions
public sealed class OrderContext
{
    [StarlarkExport]
    public string CustomerTier => "GOLD";

    [StarlarkExport("discount_bps")]
    public int DiscountBasisPoints => 250;

    [StarlarkIgnore]
    public string DebugNotes => "hidden";

    public string InternalSecret => "hidden in exportOnly mode";
}

// Shared immutable host object:
env.WithHostObject("ctx", new OrderContext());

// Or per-execution isolated mutable host object:
env.WithHostObjectFactory("req", () => new MutableRequestContext());
```