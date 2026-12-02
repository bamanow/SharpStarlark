using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace SharpStarlark.Hosting;

/// <summary>
/// Semantic version identifiers and reproducibility contracts for the SharpStarlark expression engine,
/// <c>stdx</c> standard extensions, and built-in execution profiles.
/// <para>
/// Persist <see cref="StarlarkExecutionContract"/> (or <see cref="EngineIdentifier"/>,
/// <see cref="StdxIdentifier"/>, and <see cref="StrictFormulaProfileIdentifier"/>) in document formats
/// such as variable-data label templates independently of the NuGet/assembly package version so internal
/// optimizations or package updates cannot silently alter existing formula outputs.
/// </para>
/// <para>
/// <b>1. Semantic Compatibility Guarantee (<c>sharpstarlark/1.0</c>, <c>stdx/1.0</c>):</b>
/// Observable Starlark language syntax, lexical resolution, deterministic insertion-order containers,
/// arbitrary-precision integer arithmetic, exact base-10 decimal arithmetic (<c>stdx.dec_*</c>,
/// <c>stdx.try_decimal</c>, <c>stdx.format_number</c>, <c>stdx.format_int</c>), proleptic ISO-8601
/// calendar arithmetic (<c>stdx.date_*</c>), pure-managed checksums/digests (<c>stdx.crc32</c>,
/// <c>stdx.crc64</c>, <c>stdx.md5</c>, <c>stdx.sha1</c>, <c>stdx.sha256</c>, <c>stdx.sha512</c>),
/// Base64 codecs (<c>stdx.base64_*</c>), and RFC 4180 CSV helpers (<c>stdx.csv_*</c>) remain
/// behaviorally compatible within the same major.minor semantic identifier.
/// Domain extensions sharing a semantic identifier (such as <c>.star</c> vs. native C# implementations
/// of <c>varlabel/1.0</c>) guarantee identical return values on valid inputs and failure presence on
/// invalid inputs; reflection-level callable type names (<c>"function"</c> vs. <c>"builtin_function_or_method"</c>),
/// exact error wording, and step/allocation costs are implementation details outside semantic equivalence.
/// </para>
/// <para>
/// <b>2. Portable Byte-Reproducibility Contract (Cross-Platform Deterministic Subset):</b>
/// Byte-identical outputs across Windows, Linux, macOS, ARM64, NativeAOT, and Browser WebAssembly are
/// guaranteed when templates stay within the pure-managed deterministic subset above and configure an
/// explicit clock (<see cref="StarlarkEnvironment.WithClock"/> or <see cref="StarlarkEnvironment.WithoutClock"/>)
/// and explicit timezone (<see cref="StarlarkEnvironment.WithDefaultTimeZone"/>, such as UTC in
/// <see cref="StarlarkEnvironment.CreateStrictFormula"/>). The following operations depend on underlying
/// runtime or host platform data and are outside universal bit-exact equivalence:
/// <list type="bullet">
/// <item><description><c>math.*</c> transcendental functions delegate to <see cref="Math"/> (<c>libm</c>), which may differ by 1 ULP across OS/CPU toolchains.</description></item>
/// <item><description>Unicode character classification, casing (<c>str.upper</c>/<c>lower</c>/<c>title</c>/<c>isalpha</c>), and <c>stdx.strip_accents</c> depend on the runtime's ICU/NLS Unicode data version (call <see cref="Lib.TextBuiltins.EnsureUnicodeNormalizationSupported"/> at startup).</description></item>
/// <item><description>Named IANA timezones in <c>time.*</c> depend on host OS/ICU tzdata revisions unless restricted to <c>UTC</c>, numeric offsets, or a custom <see cref="StarlarkEnvironment.WithTimeZoneLoader"/>.</description></item>
/// <item><description>Host-provided CLR delegates, host objects, and live wall clocks (<c>time.now()</c>, <c>stdx.date_now()</c> without <see cref="StarlarkEnvironment.WithClock"/>) reflect external host state.</description></item>
/// <item><description>Scripts operating immediately adjacent to step or allocation limit boundaries may observe limit-enforcement refinements across runtime releases.</description></item>
/// </list>
/// </para>
/// </summary>
public static class StarlarkEngineInfo
{
    /// <summary>Canonical expression engine name.</summary>
    public const string EngineName = "sharpstarlark";

    /// <summary>Semantic version of observable Starlark language and core runtime behavior.</summary>
    public const string EngineSemanticVersion = "1.0";

    /// <summary>Combined semantic engine identifier (<c>"sharpstarlark/1.0"</c>).</summary>
    public const string EngineIdentifier = $"{EngineName}/{EngineSemanticVersion}";

    /// <summary>Canonical standard-extension library name.</summary>
    public const string StdxName = "stdx";

    /// <summary>Semantic version of observable <c>stdx</c> built-in behavior (rounding, formatting, calendar, digests).</summary>
    public const string StdxSemanticVersion = "1.0";

    /// <summary>Combined semantic <c>stdx</c> identifier (<c>"stdx/1.0"</c>).</summary>
    public const string StdxIdentifier = $"{StdxName}/{StdxSemanticVersion}";

    /// <summary>Canonical name of the permissive default execution profile.</summary>
    public const string DefaultProfileName = "default";

    /// <summary>Canonical name of the <see cref="StarlarkEnvironment.CreateStrictFormula"/> execution profile.</summary>
    public const string StrictFormulaProfileName = "strict-formula";

    /// <summary>Canonical name of the <see cref="StarlarkEnvironment.CreateRestrictedCloud"/> execution profile.</summary>
    public const string RestrictedCloudProfileName = "restricted-cloud";

    /// <summary>Canonical name recorded when a built-in preset's dialect or marshaling options are customized.</summary>
    public const string CustomProfileName = "custom";

    /// <summary>Semantic version of built-in execution profile syntax and limit contracts.</summary>
    public const string ProfileSemanticVersion = "1.0";

    /// <summary>Combined semantic identifier for the default profile (<c>"default/1.0"</c>).</summary>
    public const string DefaultProfileIdentifier = $"{DefaultProfileName}/{ProfileSemanticVersion}";

    /// <summary>Combined semantic identifier for <see cref="StarlarkEnvironment.CreateStrictFormula"/> (<c>"strict-formula/1.0"</c>).</summary>
    public const string StrictFormulaProfileIdentifier = $"{StrictFormulaProfileName}/{ProfileSemanticVersion}";

    /// <summary>Combined semantic identifier for <see cref="StarlarkEnvironment.CreateRestrictedCloud"/> (<c>"restricted-cloud/1.0"</c>).</summary>
    public const string RestrictedCloudProfileIdentifier = $"{RestrictedCloudProfileName}/{ProfileSemanticVersion}";

    /// <summary>Combined semantic identifier for customized profiles (<c>"custom/1.0"</c>).</summary>
    public const string CustomProfileIdentifier = $"{CustomProfileName}/{ProfileSemanticVersion}";
}

/// <summary>
/// Immutable, reflection-free metadata descriptor capturing the semantic execution contract of a
/// <see cref="StarlarkEnvironment"/> or compiled <see cref="StarlarkProgram"/> for persistence alongside
/// saved templates (such as variable-data label designs).
/// </summary>
public sealed record StarlarkExecutionContract
{
    internal static readonly IReadOnlyList<string> AllStdxModuleNames = Array.AsReadOnly(
    [
        "text",
        "number",
        "date",
        "checksum",
        "base64",
        "csv",
    ]);

    private readonly IReadOnlyList<string>? _standardExtensionModules;
    private readonly IReadOnlyList<string>? _domainExtensions;

    /// <summary>Core language and runtime semantic identifier (e.g. <c>"sharpstarlark/1.0"</c>).</summary>
    public string ExpressionEngine { get; init; } = StarlarkEngineInfo.EngineIdentifier;

    /// <summary>Standard extension library semantic identifier (e.g. <c>"stdx/1.0"</c>), or <c>null</c> when <c>stdx</c> is not registered.</summary>
    public string? StandardExtensions { get; init; }

    /// <summary>
    /// Ordered canonical names of enabled <c>stdx</c> module groups (<c>"text"</c>, <c>"number"</c>,
    /// <c>"date"</c>, <c>"checksum"</c>, <c>"base64"</c>, <c>"csv"</c>). When not explicitly initialized,
    /// defaults to all 6 groups whenever <see cref="StandardExtensions"/> is non-null, or empty otherwise.
    /// </summary>
    public IReadOnlyList<string> StandardExtensionModules
    {
        get => _standardExtensionModules ?? (StandardExtensions is not null ? AllStdxModuleNames : []);
        init => _standardExtensionModules = value;
    }

    /// <summary>Whether <c>stdx</c> is predeclared in global scope without requiring <c>load("stdx", "stdx")</c>.</summary>
    public bool StandardExtensionsPredeclared { get; init; } = true;

    /// <summary>Ordered semantic identifiers of registered domain extensions (for example, <c>"varlabel/1.0"</c>).</summary>
    public IReadOnlyList<string> DomainExtensions
    {
        get => _domainExtensions ?? [];
        init => _domainExtensions = value;
    }

    /// <summary>Execution profile semantic identifier (e.g. <c>"strict-formula/1.0"</c>, <c>"restricted-cloud/1.0"</c>, <c>"default/1.0"</c>).</summary>
    public string ExecutionProfile { get; init; } = StarlarkEngineInfo.DefaultProfileIdentifier;

    /// <summary>Canonical CLR <see cref="decimal"/> marshaling mode (<c>"string"</c> or <c>"float"</c>).</summary>
    public string DecimalMode { get; init; } = "float";

    /// <summary>Canonical default timezone identifier (e.g. <c>"UTC"</c>), or <c>"local"</c> when inheriting host OS local time.</summary>
    public string TimeZone { get; init; } = "local";

    /// <summary>Wall-clock availability policy (<c>"disabled"</c>, <c>"custom"</c>, or <c>"system"</c>).</summary>
    public string ClockPolicy { get; init; } = "system";

    /// <summary>
    /// Value-based equality comparing scalar fields and ordered <see cref="StandardExtensionModules"/> /
    /// <see cref="DomainExtensions"/> sequences ordinally.
    /// </summary>
    public bool Equals(StarlarkExecutionContract? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;

        return string.Equals(ExpressionEngine, other.ExpressionEngine, StringComparison.Ordinal) &&
               string.Equals(StandardExtensions, other.StandardExtensions, StringComparison.Ordinal) &&
               StandardExtensionsPredeclared == other.StandardExtensionsPredeclared &&
               string.Equals(ExecutionProfile, other.ExecutionProfile, StringComparison.Ordinal) &&
               string.Equals(DecimalMode, other.DecimalMode, StringComparison.Ordinal) &&
               string.Equals(TimeZone, other.TimeZone, StringComparison.Ordinal) &&
               string.Equals(ClockPolicy, other.ClockPolicy, StringComparison.Ordinal) &&
               SequenceEqualsOrdinal(StandardExtensionModules, other.StandardExtensionModules) &&
               SequenceEqualsOrdinal(DomainExtensions, other.DomainExtensions);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(ExpressionEngine, StringComparer.Ordinal);
        hc.Add(StandardExtensions, StringComparer.Ordinal);
        hc.Add(StandardExtensionsPredeclared);
        hc.Add(ExecutionProfile, StringComparer.Ordinal);
        hc.Add(DecimalMode, StringComparer.Ordinal);
        hc.Add(TimeZone, StringComparer.Ordinal);
        hc.Add(ClockPolicy, StringComparer.Ordinal);

        var stdxMods = StandardExtensionModules;
        hc.Add(stdxMods.Count);
        for (var i = 0; i < stdxMods.Count; i++)
            hc.Add(stdxMods[i], StringComparer.Ordinal);

        var domExts = DomainExtensions;
        hc.Add(domExts.Count);
        for (var i = 0; i < domExts.Count; i++)
            hc.Add(domExts[i], StringComparer.Ordinal);

        return hc.ToHashCode();
    }

    private static bool SequenceEqualsOrdinal(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;

        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Validates whether this runtime execution contract satisfies a persisted <paramref name="required"/>
    /// template capability contract without reflection (trim- and NativeAOT-compatible).
    /// </summary>
    public bool IsCompatibleWith(
        StarlarkExecutionContract required,
        [NotNullWhen(false)] out string? mismatchReason)
    {
        ArgumentNullException.ThrowIfNull(required);

        if (!string.Equals(ExpressionEngine, required.ExpressionEngine, StringComparison.Ordinal))
        {
            mismatchReason = $"Expression engine mismatch: runtime provides '{ExpressionEngine}', template requires '{required.ExpressionEngine}'.";
            return false;
        }

        if (required.StandardExtensions is not null)
        {
            if (!string.Equals(StandardExtensions, required.StandardExtensions, StringComparison.Ordinal))
            {
                mismatchReason = $"Standard extensions mismatch: runtime provides '{StandardExtensions ?? "<none>"}', template requires '{required.StandardExtensions}'.";
                return false;
            }

            if (required.StandardExtensionsPredeclared && !StandardExtensionsPredeclared)
            {
                mismatchReason = "Standard extensions scope mismatch: template requires predeclared 'stdx', but runtime requires explicit load().";
                return false;
            }

            var reqMods = required.StandardExtensionModules;
            var curMods = StandardExtensionModules;
            for (var i = 0; i < reqMods.Count; i++)
            {
                var reqMod = reqMods[i];
                var foundMod = false;
                for (var j = 0; j < curMods.Count; j++)
                {
                    if (string.Equals(curMods[j], reqMod, StringComparison.Ordinal))
                    {
                        foundMod = true;
                        break;
                    }
                }

                if (!foundMod)
                {
                    mismatchReason = $"Missing required stdx module capability '{reqMod}'.";
                    return false;
                }
            }
        }

        for (var i = 0; i < required.DomainExtensions.Count; i++)
        {
            var reqExt = required.DomainExtensions[i];
            var found = false;
            for (var j = 0; j < DomainExtensions.Count; j++)
            {
                if (string.Equals(DomainExtensions[j], reqExt, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                mismatchReason = $"Missing required domain extension '{reqExt}'.";
                return false;
            }
        }

        if (!string.Equals(ExecutionProfile, required.ExecutionProfile, StringComparison.Ordinal))
        {
            mismatchReason = $"Execution profile mismatch: runtime uses '{ExecutionProfile}', template requires '{required.ExecutionProfile}'.";
            return false;
        }

        if (!string.Equals(DecimalMode, required.DecimalMode, StringComparison.Ordinal))
        {
            mismatchReason = $"Decimal mode mismatch: runtime uses '{DecimalMode}', template requires '{required.DecimalMode}'.";
            return false;
        }

        if (!string.Equals(required.TimeZone, "local", StringComparison.Ordinal) &&
            !string.Equals(TimeZone, required.TimeZone, StringComparison.Ordinal))
        {
            mismatchReason = $"Default timezone mismatch: runtime uses '{TimeZone}', template requires '{required.TimeZone}'.";
            return false;
        }

        if (!string.Equals(required.ClockPolicy, "disabled", StringComparison.Ordinal) &&
            string.Equals(ClockPolicy, "disabled", StringComparison.Ordinal))
        {
            mismatchReason = $"Clock policy mismatch: runtime clock is 'disabled', template requires '{required.ClockPolicy}'.";
            return false;
        }

        mismatchReason = null;
        return true;
    }
}