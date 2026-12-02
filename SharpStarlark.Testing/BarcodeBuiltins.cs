using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Runtime;

namespace SharpStarlark.VarLabel;

/// <summary>
/// Managed C# implementation of variable-data label barcode check-digit helpers
/// (<c>check_digit_gs1</c>, <c>check_digit_luhn</c>, and <c>check_digit_mod43</c>).
/// Serves both as a parity oracle for <see cref="VarLabelExtension"/> (<c>.star</c>) and as a
/// reference NativeAOT-compatible custom C# module using <see cref="StarlarkModuleBuilder"/>.
/// </summary>
public static class BarcodeBuiltins
{
    public const string SemanticVersion = "1.0";
    public const string VarLabelIdentifier = $"{VarLabelExtension.Prefix}/{SemanticVersion}";
    public const string BarcodeIdentifier = $"barcode/{SemanticVersion}";

    private const string Mod43Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-. $/+%";

    // Pre-frozen single-character StarlarkStrings (indices 0..9 are "0".."9" for GS1/Luhn as well).
    private static readonly StarlarkString[] Mod43Strings = BuildMod43Strings();

    /// <summary>
    /// Standalone frozen <c>barcode</c> module exposing all helpers as attributes
    /// (e.g. <c>barcode.check_digit_gs1(...)</c>).
    /// </summary>
    public static IHasAttrs Module { get; } = CreateUnqualifiedModule("barcode");

    private static StarlarkString[] BuildMod43Strings()
    {
        var table = new StarlarkString[Mod43Alphabet.Length];
        for (var i = 0; i < Mod43Alphabet.Length; i++)
        {
            var s = StarlarkString.Of(Mod43Alphabet[i].ToString());
            s.Freeze();
            table[i] = s;
        }
        return table;
    }

    /// <summary>
    /// Builds a frozen <see cref="StarlarkLibModule"/> under <paramref name="name"/>
    /// using the public <see cref="StarlarkModuleBuilder"/> API.
    /// </summary>
    public static StarlarkLibModule CreateModule(string name = VarLabelExtension.Prefix)
    {
        var builder = new StarlarkModuleBuilder(name);
        RegisterMembers(builder);
        return builder.Build();
    }

    /// <summary>
    /// Registers <c>check_digit_gs1</c>, <c>check_digit_luhn</c>, and <c>check_digit_mod43</c>
    /// onto <paramref name="builder"/>.
    /// </summary>
    public static void RegisterMembers(StarlarkModuleBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder
            .WithBuiltin("check_digit_gs1", CheckDigitGs1)
            .WithBuiltin("check_digit_luhn", CheckDigitLuhn)
            .WithBuiltin("check_digit_mod43", CheckDigitMod43);
    }

    /// <summary>
    /// Registers all barcode helpers directly into a predeclared <see cref="StringDict"/>
    /// so leaf expressions can call them without a module prefix or <c>load()</c>.
    /// </summary>
    public static void RegisterGlobals(StringDict target)
    {
        ArgumentNullException.ThrowIfNull(target);
        foreach (var name in Module.AttrNames())
        {
            var fn = Module.Attr(name);
            if (fn is not null)
                target[name] = fn;
        }
    }

    private static StarlarkLibModule CreateUnqualifiedModule(string name)
    {
        var builder = new StarlarkModuleBuilder(name);
        builder
            .WithBuiltin("check_digit_gs1", CheckDigitGs1, qualifyDiagnosticName: false)
            .WithBuiltin("check_digit_luhn", CheckDigitLuhn, qualifyDiagnosticName: false)
            .WithBuiltin("check_digit_mod43", CheckDigitMod43, qualifyDiagnosticName: false);
        return builder.Build();
    }

    // -----------------------------------------------------------------------
    // check_digit_gs1(digits) — GS1 Mod-10 (3:1 alternating weights from right)
    // Covers GTIN-8, UPC-A (GTIN-12), EAN-13 (GTIN-13), GTIN-14, SSCC-18, GLN
    // -----------------------------------------------------------------------
    public static IStarlarkValue CheckDigitGs1(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var digits = new ArgBox<string>();
        Unpack.Args(b.Name, args, kwargs, ("digits", digits));

        var s = digits.Value;
        thread.Step(StarlarkThread.BulkStepCost(s.Length));

        if (s.Length == 0)
            throw new StarlarkEvalException($"{b.Name}: digits must not be empty");

        long sum = 0;
        var weight = 3;

        for (var i = s.Length - 1; i >= 0; i--)
        {
            var ch = s[i];
            if (ch is < '0' or > '9')
            {
                throw new StarlarkEvalException(
                    $"{b.Name}: invalid character '{FormatInvalidChar(s, i)}' at index {i} (want ASCII digits 0-9)");
            }

            sum += (ch - '0') * weight;
            weight = weight == 3 ? 1 : 3;
        }

        var check = (int)((10 - (sum % 10)) % 10);
        return Mod43Strings[check];
    }

    // -----------------------------------------------------------------------
    // check_digit_luhn(digits) — Luhn Mod-10
    // Covers IMEI, SIM ICCID, serial/asset numbers, and gift/loyalty cards
    // -----------------------------------------------------------------------
    public static IStarlarkValue CheckDigitLuhn(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var digits = new ArgBox<string>();
        Unpack.Args(b.Name, args, kwargs, ("digits", digits));

        var s = digits.Value;
        thread.Step(StarlarkThread.BulkStepCost(s.Length));

        if (s.Length == 0)
            throw new StarlarkEvalException($"{b.Name}: digits must not be empty");

        long sum = 0;
        var doubleDigit = true;

        for (var i = s.Length - 1; i >= 0; i--)
        {
            var ch = s[i];
            if (ch is < '0' or > '9')
            {
                throw new StarlarkEvalException(
                    $"{b.Name}: invalid character '{FormatInvalidChar(s, i)}' at index {i} (want ASCII digits 0-9)");
            }

            var d = ch - '0';
            if (doubleDigit)
            {
                d *= 2;
                if (d > 9)
                    d -= 9;
            }

            sum += d;
            doubleDigit = !doubleDigit;
        }

        var check = (int)((10 - (sum % 10)) % 10);
        return Mod43Strings[check];
    }

    // -----------------------------------------------------------------------
    // check_digit_mod43(text) — Code 39 / HIBC Mod-43
    // Covers automotive, aerospace, and healthcare (HIBC) Code 39 labels
    // -----------------------------------------------------------------------
    public static IStarlarkValue CheckDigitMod43(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var text = new ArgBox<string>();
        Unpack.Args(b.Name, args, kwargs, ("text", text));

        var s = text.Value;
        thread.Step(StarlarkThread.BulkStepCost(s.Length));

        if (s.Length == 0)
            throw new StarlarkEvalException($"{b.Name}: text must not be empty");

        long sum = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var val = Mod43Value(s[i]);
            if (val < 0)
            {
                throw new StarlarkEvalException(
                    $"{b.Name}: invalid Code 39 character '{FormatInvalidChar(s, i)}' at index {i} (allowed: 0-9, A-Z, -, ., space, $, /, +, %)");
            }

            sum += val;
        }

        return Mod43Strings[(int)(sum % 43)];
    }

    private static int Mod43Value(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'A' and <= 'Z' => ch - 'A' + 10,
        '-' => 36,
        '.' => 37,
        ' ' => 38,
        '$' => 39,
        '/' => 40,
        '+' => 41,
        '%' => 42,
        _ => -1,
    };

    private static string FormatInvalidChar(string s, int index)
    {
        if (char.IsLowSurrogate(s[index]) && index > 0 && char.IsHighSurrogate(s[index - 1]))
            index--;

        return Rune.DecodeFromUtf16(s.AsSpan(index), out var rune, out _) == OperationStatus.Done
            ? rune.ToString()
            : $"\\u{(int)s[index]:X4}";
    }
}

/// <summary>
/// Managed C# counterpart to <see cref="VarLabelExtension"/> exposing the exact same <c>varlabel</c>
/// namespace module (<c>varlabel.check_digit_gs1</c>, <c>varlabel.check_digit_luhn</c>,
/// <c>varlabel.check_digit_mod43</c>) via <see cref="StarlarkEnvironment.WithNamespaceModule(string, Action{StarlarkModuleBuilder}, bool, bool)"/>.
/// </summary>
public sealed class ManagedVarLabelExtension(bool predeclare = true, string prefix = VarLabelExtension.Prefix) : IStarlarkExtension
{
    public ManagedVarLabelExtension() : this(predeclare: true, prefix: VarLabelExtension.Prefix) { }

    public string SemanticIdentifier => $"{prefix}/{BarcodeBuiltins.SemanticVersion}";

    public void Register(StarlarkEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        environment.WithNamespaceModule(prefix, BarcodeBuiltins.RegisterMembers, predeclare);
    }
}

public static class ManagedVarLabelEnvironmentExtensions
{
    /// <summary>
    /// Registers the managed C# <c>varlabel</c> check-digit library as a drop-in alternative
    /// to <see cref="VarLabelEnvironmentExtensions.WithVarLabel"/>.
    /// </summary>
    public static StarlarkEnvironment WithVarLabelManaged(this StarlarkEnvironment environment, bool predeclare = true)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.WithExtension(new ManagedVarLabelExtension(predeclare));
    }

    /// <summary>
    /// Registers the managed C# barcode check-digit library under the <c>barcode</c> namespace.
    /// </summary>
    public static StarlarkEnvironment WithBarcode(this StarlarkEnvironment environment, bool predeclare = true)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return environment.WithExtension(new ManagedVarLabelExtension(predeclare, prefix: "barcode"));
    }
}