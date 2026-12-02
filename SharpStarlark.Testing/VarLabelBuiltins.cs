using System;
using SharpStarlark.Hosting;

namespace SharpStarlark.VarLabel;

/// <summary>
/// Reference Starlark (<c>.star</c>) implementation of variable-data label barcode check-digit helpers
/// (<c>varlabel.check_digit_gs1</c>, <c>varlabel.check_digit_luhn</c>, <c>varlabel.check_digit_mod43</c>),
/// registered via chained <see cref="StarlarkEnvironment.WithTrustedStarFile"/> calls.
/// </summary>
public sealed class VarLabelExtension(bool predeclare = true) : IStarlarkExtension
{
    public const string Prefix = "varlabel";
    public const string SemanticVersion = "1.0";
    public const string Identifier = $"{Prefix}/{SemanticVersion}";

    /// <summary>
    /// Starlark source for GS1 Mod-10 and Luhn Mod-10 check digits.
    /// Leading-underscore tables (<c>_DIGITS_STR</c>, <c>_LUHN_DOUBLE</c>) remain module-private.
    /// </summary>
    public const string Gs1AndLuhnStar =
        """
        _DIGITS_STR = ("0", "1", "2", "3", "4", "5", "6", "7", "8", "9")
        _LUHN_DOUBLE = (0, 2, 4, 6, 8, 1, 3, 5, 7, 9)

        def check_digit_gs1(digits):
            if type(digits) != "string":
                fail("check_digit_gs1: for parameter digits: got " + type(digits) + ", want string")
            n = len(digits)
            if n == 0:
                fail("check_digit_gs1: digits must not be empty")
            total = 0
            weight = 3 if (n & 1) == 1 else 1
            for b in digits.elem_ords():
                if b < 48 or b > 57:
                    fail("check_digit_gs1: invalid character (want ASCII digits 0-9)")
                total += (b - 48) * weight
                weight = 1 if weight == 3 else 3
            return _DIGITS_STR[(10 - (total % 10)) % 10]

        def check_digit_luhn(digits):
            if type(digits) != "string":
                fail("check_digit_luhn: for parameter digits: got " + type(digits) + ", want string")
            n = len(digits)
            if n == 0:
                fail("check_digit_luhn: digits must not be empty")
            total = 0
            dbl = (n & 1) == 1
            for b in digits.elem_ords():
                if b < 48 or b > 57:
                    fail("check_digit_luhn: invalid character (want ASCII digits 0-9)")
                d = b - 48
                total += _LUHN_DOUBLE[d] if dbl else d
                dbl = not dbl
            return _DIGITS_STR[(10 - (total % 10)) % 10]
        """;

    /// <summary>
    /// Starlark source for Code 39 / HIBC Mod-43 check digits, chained onto the same <c>varlabel</c> prefix.
    /// Precomputes a frozen 128-entry ASCII ordinal lookup table once at registration time.
    /// </summary>
    public const string Mod43Star =
        """
        _MOD43_ALPHABET = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-. $/+%"
        _MOD43_CHARS = tuple(_MOD43_ALPHABET.elems())
        _MOD43_BY_ORD = {ord(ch): i for i, ch in enumerate(_MOD43_CHARS)}
        _MOD43_TABLE = tuple([_MOD43_BY_ORD.get(b, -1) for b in range(128)])

        def check_digit_mod43(text):
            if type(text) != "string":
                fail("check_digit_mod43: for parameter text: got " + type(text) + ", want string")
            if len(text) == 0:
                fail("check_digit_mod43: text must not be empty")
            total = 0
            for b in text.elem_ords():
                v = _MOD43_TABLE[b] if b < 128 else -1
                if v < 0:
                    fail("check_digit_mod43: invalid Code 39 character (allowed: 0-9, A-Z, -, ., space, $, /, +, %)")
                total += v
            return _MOD43_CHARS[total % 43]
        """;

    public VarLabelExtension() : this(predeclare: true) { }

    public string SemanticIdentifier => Identifier;

    public void Register(StarlarkEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        environment
            .WithTrustedStarFile(Prefix, Gs1AndLuhnStar, predeclare, merge: false, filename: "varlabel_gs1_luhn.star")
            .WithTrustedStarFile(Prefix, Mod43Star, predeclare, merge: true, filename: "varlabel_mod43.star");
    }
}

public static class VarLabelEnvironmentExtensions
{
    /// <summary>
    /// Registers the <c>varlabel</c> Starlark check-digit library (<c>check_digit_gs1</c>,
    /// <c>check_digit_luhn</c>, <c>check_digit_mod43</c>) via chained <c>WithTrustedStarFile</c> calls.
    /// </summary>
    public static StarlarkEnvironment WithVarLabel(this StarlarkEnvironment environment, bool predeclare = true)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.WithExtension(new VarLabelExtension(predeclare));
    }
}