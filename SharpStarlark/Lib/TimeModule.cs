using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Threading;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Lib;

/// <summary>
/// Starlark <c>time</c> standard library module (ported from go.starlark.net/lib/time/time.go).
/// <para>
/// <b>Cross-platform determinism note:</b> <c>time.format("MST")</c> maps 18 common IANA zones
/// (<c>UTC</c>, major US/EU/APAC zones) to fixed abbreviations; all other zones fall back to host OS/ICU
/// <see cref="TimeZoneInfo.StandardName"/> / <see cref="TimeZoneInfo.DaylightName"/>, which may vary across
/// Windows, Linux, and browser WASM. For reproducible documents across platforms, prefer numeric offset
/// layouts (<c>Z07:00</c>, <c>-0700</c>), a custom <see cref="SetLocationLoader"/>, or <c>stdx.date_*</c>.
/// </para>
/// </summary>
public static class TimeModule
{
    public const string Rfc3339Layout = "2006-01-02T15:04:05Z07:00";
    private const string DefaultTimeLayout = "2006-01-02 15:04:05.999999999 -0700 MST";
    private const string NowLocalKey = "time.now";
    private const string LocationLoaderLocalKey = "time.location_loader";
    private const string DefaultTimeZoneLocalKey = "time.default_timezone";

    private static readonly object DisabledClockSentinel = new();
    private static readonly Func<DateTimeOffset> DefaultNowFunc = static () => DateTimeOffset.Now;

    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule(
            "time",
            new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
            {
                ["from_timestamp"] = new StarlarkBuiltin("from_timestamp", FromTimestamp),
                ["is_valid_timezone"] = new StarlarkBuiltin("is_valid_timezone", IsValidTimezone),
                ["now"] = new StarlarkBuiltin("now", NowBuiltin),
                ["parse_duration"] = new StarlarkBuiltin("parse_duration", ParseDurationBuiltin),
                ["parse_time"] = new StarlarkBuiltin("parse_time", ParseTimeBuiltin),
                ["time"] = new StarlarkBuiltin("time", NewTimeBuiltin),

                ["nanosecond"] = StarlarkDuration.Nanosecond,
                ["microsecond"] = StarlarkDuration.Microsecond,
                ["millisecond"] = StarlarkDuration.Millisecond,
                ["second"] = StarlarkDuration.Second,
                ["minute"] = StarlarkDuration.Minute,
                ["hour"] = StarlarkDuration.Hour,
            });
        module.Freeze();
        return module;
    }

    /// <summary>
    /// Sets or clears the thread-local clock function used by <c>time.now()</c>.
    /// Passing <c>null</c> restores the default OS clock for <paramref name="thread"/>.
    /// </summary>
    public static void SetNow(StarlarkThread thread, Func<DateTimeOffset>? nowFunc)
    {
        ArgumentNullException.ThrowIfNull(thread);
        thread.SetLocal(NowLocalKey, nowFunc);
    }

    /// <summary>
    /// Disables <c>time.now()</c> on <paramref name="thread"/> so calls raise a Starlark evaluation error.
    /// </summary>
    public static void DisableNow(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        thread.SetLocal(NowLocalKey, DisabledClockSentinel);
    }

    /// <summary>
    /// Gets the thread-local clock function associated with <paramref name="thread"/>, if any.
    /// </summary>
    public static Func<DateTimeOffset>? GetNow(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(NowLocalKey, out var val)
            ? val as Func<DateTimeOffset>
            : thread.Config?.Clock;
    }

    /// <summary>
    /// Returns <c>true</c> if <c>time.now()</c> has been disabled on <paramref name="thread"/>.
    /// </summary>
    public static bool IsNowDisabled(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(NowLocalKey, out var val)
            ? ReferenceEquals(val, DisabledClockSentinel)
            : thread.Config?.DisableClock == true;
    }

    /// <summary>
    /// Sets or clears a thread-local default timezone used in place of <see cref="TimeZoneInfo.Local"/>
    /// by <c>time.from_timestamp()</c>, <c>time.now()</c>, and <c>"Local"</c> location lookups.
    /// </summary>
    public static void SetDefaultTimeZone(StarlarkThread thread, TimeZoneInfo? timeZone)
    {
        ArgumentNullException.ThrowIfNull(thread);
        thread.SetLocal(DefaultTimeZoneLocalKey, timeZone);
    }

    /// <summary>
    /// Gets the thread-local default timezone associated with <paramref name="thread"/>, if any.
    /// </summary>
    public static TimeZoneInfo? GetDefaultTimeZone(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(DefaultTimeZoneLocalKey, out var val)
            ? val as TimeZoneInfo
            : thread.Config?.DefaultTimeZone;
    }

    /// <summary>
    /// Sets or clears a thread-local timezone resolver used by <c>time.time</c>, <c>time.parse_time</c>,
    /// <c>time.is_valid_timezone</c>, and <c>time.in_location</c> (including <c>"Local"</c>).
    /// When configured, returning <c>null</c> reports the timezone as unknown instead of falling back to
    /// OS tzdata, making it suitable for browser WASM or deterministic sandboxes without bundled tzdata/ICU.
    /// </summary>
    public static void SetLocationLoader(StarlarkThread thread, Func<string, TimeZoneInfo?>? loader)
    {
        ArgumentNullException.ThrowIfNull(thread);
        thread.SetLocal(LocationLoaderLocalKey, loader);
    }

    /// <summary>
    /// Gets the thread-local timezone resolver associated with <paramref name="thread"/>, if any.
    /// </summary>
    public static Func<string, TimeZoneInfo?>? GetLocationLoader(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(LocationLoaderLocalKey, out var val)
            ? val as Func<string, TimeZoneInfo?>
            : thread.Config?.TimeZoneLoader;
    }

    // -----------------------------------------------------------------------
    // Module Functions
    // -----------------------------------------------------------------------

    private static IStarlarkValue ParseDurationBuiltin(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var d = new DurationUnpacker(defaultValue: null, thread);
        Unpack.PositionalArgs("parse_duration", args, kwargs, 1, d);
        return d.Value;
    }

    /// <summary>
    /// Argument unpacker for <see cref="StarlarkDuration"/> values and Go duration strings.
    /// </summary>
    public sealed class DurationUnpacker : IUnpacker
    {
        private readonly StarlarkThread? _thread;

        public StarlarkDuration Value { get; private set; }

        public DurationUnpacker(StarlarkDuration? defaultValue = null)
            : this(defaultValue, thread: null)
        {
        }

        internal DurationUnpacker(StarlarkDuration? defaultValue, StarlarkThread? thread)
        {
            Value = defaultValue ?? StarlarkDuration.Zero;
            _thread = thread;
        }

        public void Unpack(IStarlarkValue v)
        {
            switch (v)
            {
                case StarlarkDuration d:
                    Value = d;
                    return;
                case StarlarkString s:
                    Value = new StarlarkDuration(StarlarkDuration.ParseGoDuration(s.Value, _thread));
                    return;
                default:
                    throw new StarlarkEvalException($"got {v.TypeName}, want a duration, string, or int");
            }
        }
    }

    private static IStarlarkValue IsValidTimezone(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var s = new ArgBox<string>();
        Unpack.PositionalArgs("is_valid_timezone", args, kwargs, 1, s);
        return StarlarkBool.Of(TryLoadLocation(s.Value, out _, thread));
    }

    private static IStarlarkValue ParseTimeBuiltin(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var x = new ArgBox<string>();
        var format = new ArgBox<string>(Rfc3339Layout);
        var location = new ArgBox<string>("UTC");
        Unpack.Args("parse_time", args, kwargs, ("x", x), ("format?", format), ("location?", location));

        thread.Step(StarlarkThread.BulkStepCost((long)x.Value.Length + format.Value.Length));

        if (location.Value == "UTC")
            return GoTimeLayout.Parse(format.Value, x.Value, TimeZoneInfo.Utc, inLocation: false);

        var loc = LoadLocation(location.Value, thread);
        return GoTimeLayout.Parse(format.Value, x.Value, loc, inLocation: true);
    }

    private static IStarlarkValue FromTimestamp(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var sec = new ArgBox<long>();
        var nsec = new ArgBox<long>(0);
        Unpack.PositionalArgs("from_timestamp", args, kwargs, 1, sec, nsec);
        var zone = GetDefaultTimeZone(thread) ?? TimeZoneInfo.Local;
        return StarlarkTime.FromUnix(sec.Value, nsec.Value, zone);
    }

    private static IStarlarkValue NowBuiltin(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        Unpack.PositionalArgs("now", args, kwargs, 0);

        if (IsNowDisabled(thread))
            throw new StarlarkEvalException("time.now() is not available");

        var customClock = GetNow(thread);
        var defaultTz = GetDefaultTimeZone(thread);
        var clock = customClock ?? DefaultNowFunc;

        var dto = clock();
        if (defaultTz is not null)
        {
            // When an explicit default timezone is configured, convert/attach deterministically without consulting OS Local.
            if (customClock is null)
                return StarlarkTime.FromDateTimeOffset(TimeZoneInfo.ConvertTime(dto, defaultTz), defaultTz);

            if (dto.Offset == defaultTz.GetUtcOffset(dto))
                return StarlarkTime.FromDateTimeOffset(dto, defaultTz);

            if (dto.Offset == TimeSpan.Zero)
                return StarlarkTime.FromDateTimeOffset(dto, TimeZoneInfo.Utc);

            return StarlarkTime.FromDateTimeOffset(
                dto,
                TimeZoneInfo.Utc,
                fixedAbbreviation: "fixed",
                fixedOffset: dto.Offset);
        }

        if (dto.Offset == TimeSpan.Zero)
            return StarlarkTime.FromDateTimeOffset(dto, TimeZoneInfo.Utc);

        // When a custom clock is injected without a default timezone, never probe TimeZoneInfo.Local
        // so formatting does not drift across Windows/Linux/WASM hosts whose local offset happens to match.
        if (customClock is null && dto.Offset == TimeZoneInfo.Local.GetUtcOffset(dto))
            return StarlarkTime.FromDateTimeOffset(dto, TimeZoneInfo.Local);

        return StarlarkTime.FromDateTimeOffset(
            dto,
            TimeZoneInfo.Utc,
            fixedAbbreviation: "fixed",
            fixedOffset: dto.Offset);
    }

    private static IStarlarkValue NewTimeBuiltin(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var year = new ArgBox<int>(0);
        var month = new ArgBox<int>(0);
        var day = new ArgBox<int>(0);
        var hour = new ArgBox<int>(0);
        var minute = new ArgBox<int>(0);
        var second = new ArgBox<int>(0);
        var nanosecond = new ArgBox<int>(0);
        var location = new ArgBox<string>("");

        Unpack.Args(
            "time",
            args,
            kwargs,
            ("year?", year),
            ("month?", month),
            ("day?", day),
            ("hour?", hour),
            ("minute?", minute),
            ("second?", second),
            ("nanosecond?", nanosecond),
            ("location?", location));

        if (args.Len > 0)
            throw new StarlarkEvalException("time: unexpected positional arguments");

        var loc = LoadLocation(location.Value, thread);
        return StarlarkTime.FromDate(
            year.Value,
            month.Value,
            day.Value,
            hour.Value,
            minute.Value,
            second.Value,
            nanosecond.Value,
            loc);
    }

    internal static TimeZoneInfo LoadLocation(string name, StarlarkThread? thread = null)
    {
        if (!TryLoadLocation(name, out var tz, thread))
            throw new StarlarkEvalException($"unknown time zone {name}");
        return tz;
    }

    internal static bool TryLoadLocation(string name, out TimeZoneInfo tz, StarlarkThread? thread = null)
    {
        if (string.IsNullOrEmpty(name) || name == "UTC")
        {
            tz = TimeZoneInfo.Utc;
            return true;
        }
        // Reject directory traversal or Windows-only display names that Go's IANA tzdata rejects.
        if (name.Contains('\\') || name.StartsWith('/') || name.Contains(".."))
        {
            tz = TimeZoneInfo.Utc;
            return false;
        }

        if (thread is not null && GetLocationLoader(thread) is { } customLoader)
        {
            TimeZoneInfo? custom;
            try
            {
                custom = customLoader(name);
            }
            catch (Exception ex) when (ex is not StarlarkEvalException)
            {
                throw new StarlarkEvalException(
                    $"time zone resolver failed for {name}: {ex.Message}",
                    StarlarkErrorKind.HostError,
                    ex);
            }

            if (custom is not null)
            {
                tz = custom;
                return true;
            }

            if (name == "Local" && GetDefaultTimeZone(thread) is { } defaultTz)
            {
                tz = defaultTz;
                return true;
            }

            tz = TimeZoneInfo.Utc;
            return false;
        }

        if (name == "Local")
        {
            tz = thread is not null && GetDefaultTimeZone(thread) is { } defaultTz
                ? defaultTz
                : TimeZoneInfo.Local;
            return true;
        }

        try
        {
            tz = TimeZoneInfo.FindSystemTimeZoneById(name);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or PlatformNotSupportedException)
        {
            // Fallback for canonical UTC aliases in minimal/WASM environments lacking system tzdata.
            if (name is "Etc/UTC" or "Etc/GMT" or "GMT")
            {
                tz = TimeZoneInfo.Utc;
                return true;
            }

            tz = TimeZoneInfo.Utc;
            return false;
        }
    }

    // -----------------------------------------------------------------------
    // StarlarkDuration (time.duration)
    // -----------------------------------------------------------------------

    public sealed class StarlarkDuration : IStarlarkValue, IHasAttrs, ITotallyOrdered, IHasBinary
    {
        public static readonly StarlarkDuration Zero = new(0);
        public static readonly StarlarkDuration Nanosecond = new(1L);
        public static readonly StarlarkDuration Microsecond = new(1_000L);
        public static readonly StarlarkDuration Millisecond = new(1_000_000L);
        public static readonly StarlarkDuration Second = new(1_000_000_000L);
        public static readonly StarlarkDuration Minute = new(60_000_000_000L);
        public static readonly StarlarkDuration Hour = new(3_600_000_000_000L);

        private static readonly ulong[] Pow10Table =
        [
            1UL,
            10UL,
            100UL,
            1_000UL,
            10_000UL,
            100_000UL,
            1_000_000UL,
            10_000_000UL,
            100_000_000UL,
            1_000_000_000UL,
            10_000_000_000UL,
            100_000_000_000UL,
            1_000_000_000_000UL,
            10_000_000_000_000UL,
            100_000_000_000_000UL,
            1_000_000_000_000_000UL,
            10_000_000_000_000_000UL,
            100_000_000_000_000_000UL,
            1_000_000_000_000_000_000UL,
        ];

        private static readonly IReadOnlyList<string> AttrNameList = Array.AsReadOnly(new[]
        {
            "hours",
            "minutes",
            "seconds",
            "milliseconds",
            "microseconds",
            "nanoseconds",
        });

        public long Nanoseconds { get; }

        public StarlarkDuration(long nanoseconds) => Nanoseconds = nanoseconds;

        public override string ToString() => FormatGoDuration(Nanoseconds);
        public string TypeName => "time.duration";
        public void Freeze() { }
        public bool Truth => Nanoseconds != 0;
        public uint Hash() => unchecked((uint)Nanoseconds ^ (uint)(Nanoseconds >> 32));

        public IStarlarkValue? Attr(string name) => name switch
        {
            "hours" => new StarlarkFloat(Nanoseconds / 3_600_000_000_000.0),
            "minutes" => new StarlarkFloat(Nanoseconds / 60_000_000_000.0),
            "seconds" => new StarlarkFloat(Nanoseconds / 1_000_000_000.0),
            "milliseconds" => StarlarkInt.Of(Nanoseconds / 1_000_000L),
            "microseconds" => StarlarkInt.Of(Nanoseconds / 1_000L),
            "nanoseconds" => StarlarkInt.Of(Nanoseconds),
            _ => throw new NoSuchAttrException($"unrecognized {TypeName} attribute \"{name}\""),
        };

        public IReadOnlyList<string> AttrNames() => AttrNameList;

        public int Cmp(IStarlarkValue other, int depth)
        {
            var y = (StarlarkDuration)other;
            return Nanoseconds.CompareTo(y.Nanoseconds);
        }

        public IStarlarkValue? Binary(Token op, IStarlarkValue y, Side side)
        {
            switch (op)
            {
                case Token.PLUS:
                    if (y is StarlarkDuration dy)
                        return new StarlarkDuration(unchecked(Nanoseconds + dy.Nanoseconds));
                    if (y is StarlarkTime ty)
                        return ty.AddDuration((Int128)Nanoseconds);
                    break;

                case Token.MINUS:
                    if (side == Side.Left && y is StarlarkDuration dSub)
                        return new StarlarkDuration(unchecked(Nanoseconds - dSub.Nanoseconds));
                    break;

                case Token.SLASH:
                    switch (y)
                    {
                        case StarlarkDuration dDiv:
                            if (dDiv.Nanoseconds == 0)
                                throw new StarlarkEvalException($"{TypeName} division by zero");
                            return new StarlarkFloat((double)Nanoseconds / (double)dDiv.Nanoseconds);

                        case StarlarkInt iDiv:
                            if (side == Side.Right)
                                throw new StarlarkEvalException("unsupported operation");
                            if (!iDiv.TryToInt64(out var i))
                                throw new StarlarkEvalException("int value out of range (want signed 64-bit value)");
                            if (i == 0)
                                throw new StarlarkEvalException($"{TypeName} division by zero");
                            if (Nanoseconds == long.MinValue && i == -1)
                                throw new StarlarkEvalException($"{TypeName} division overflow");
                            return new StarlarkDuration(Nanoseconds / i);

                        case StarlarkFloat fDiv:
                            if (side == Side.Right)
                                throw new StarlarkEvalException("unsupported operation");
                            if (fDiv.Value == 0.0)
                                throw new StarlarkEvalException($"{TypeName} division by zero");
                            var quotient = Nanoseconds / fDiv.Value;
                            if (!double.IsFinite(quotient) ||
                                quotient < -9223372036854775808.0 ||
                                quotient >= 9223372036854775808.0)
                            {
                                throw new StarlarkEvalException($"{TypeName} division overflow");
                            }
                            return new StarlarkDuration((long)quotient);
                    }
                    break;

                case Token.SLASHSLASH:
                    if (y is StarlarkDuration dFloor)
                    {
                        if (dFloor.Nanoseconds == 0)
                            throw new StarlarkEvalException($"{TypeName} division by zero");
                        if (Nanoseconds == long.MinValue && dFloor.Nanoseconds == -1)
                            return StarlarkInt.Of(new BigInteger(long.MaxValue) + 1);
                        return StarlarkInt.Of(Nanoseconds / dFloor.Nanoseconds);
                    }
                    break;

                case Token.STAR:
                    if (y is StarlarkInt iMul)
                    {
                        if (!iMul.TryToInt64(out var i))
                            throw new StarlarkEvalException("int value out of range (want signed 64-bit value)");
                        return new StarlarkDuration(unchecked(Nanoseconds * i));
                    }
                    break;
            }

            return null;
        }

        /// <summary>
        /// Formats nanoseconds identically to Go's <c>time.Duration.String()</c>.
        /// </summary>
        public static string FormatGoDuration(long d)
        {
            if (d == 0)
                return "0s";

            var sb = new StringBuilder();
            ulong u;
            if (d < 0)
            {
                sb.Append('-');
                u = unchecked((ulong)-(d + 1) + 1UL);
            }
            else
            {
                u = (ulong)d;
            }

            if (u < 1_000_000_000UL)
            {
                if (u < 1_000UL)
                {
                    sb.Append(u.ToString(CultureInfo.InvariantCulture));
                    sb.Append("ns");
                }
                else if (u < 1_000_000UL)
                {
                    AppendScaledFraction(sb, u, 3);
                    sb.Append("\u00b5s");
                }
                else
                {
                    AppendScaledFraction(sb, u, 6);
                    sb.Append("ms");
                }
                return sb.ToString();
            }

            var totalSeconds = u / 1_000_000_000UL;
            var fracNanos = u % 1_000_000_000UL;
            var sec = totalSeconds % 60UL;
            var totalMinutes = totalSeconds / 60UL;
            var min = totalMinutes % 60UL;
            var hours = totalMinutes / 60UL;

            if (hours > 0)
            {
                sb.Append(hours.ToString(CultureInfo.InvariantCulture));
                sb.Append('h');
            }
            if (hours > 0 || min > 0)
            {
                sb.Append(min.ToString(CultureInfo.InvariantCulture));
                sb.Append('m');
            }

            sb.Append(sec.ToString(CultureInfo.InvariantCulture));
            if (fracNanos > 0)
            {
                var fracStr = fracNanos.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0');
                sb.Append('.');
                sb.Append(fracStr);
            }
            sb.Append('s');
            return sb.ToString();
        }

        private static void AppendScaledFraction(StringBuilder sb, ulong val, int prec)
        {
            ulong scale = prec == 3 ? 1_000UL : 1_000_000UL;
            var whole = val / scale;
            var frac = val % scale;
            sb.Append(whole.ToString(CultureInfo.InvariantCulture));
            if (frac > 0)
            {
                var fracStr = frac.ToString(prec == 3 ? "D3" : "D6", CultureInfo.InvariantCulture).TrimEnd('0');
                sb.Append('.');
                sb.Append(fracStr);
            }
        }

        /// <summary>
        /// Parses a Go duration string identically to Go's <c>time.ParseDuration</c>.
        /// </summary>
        public static long ParseGoDuration(string orig) => ParseGoDuration(orig, thread: null);

        internal static long ParseGoDuration(string orig, StarlarkThread? thread)
        {
            thread?.Step(StarlarkThread.BulkStepCost(orig.Length));

            var s = orig.AsSpan();
            if (s.IsEmpty)
                throw InvalidDuration(orig);

            var neg = false;
            if (s[0] is '-' or '+')
            {
                neg = s[0] == '-';
                s = s[1..];
            }

            if (s.SequenceEqual("0"))
                return 0;
            if (s.IsEmpty)
                throw InvalidDuration(orig);

            const ulong MaxAbsLimit = (ulong)long.MaxValue + 1UL; // 2^63 (fits -long.MinValue)
            UInt128 total = 0;

            while (!s.IsEmpty)
            {
                thread?.Step();

                var i = 0;
                var hasDigits = false;
                while (i < s.Length && s[i] is >= '0' and <= '9')
                {
                    hasDigits = true;
                    i++;
                }

                var intPart = s[..i];
                ReadOnlySpan<char> fracPart = default;
                if (i < s.Length && s[i] == '.')
                {
                    i++;
                    var fracStart = i;
                    while (i < s.Length && s[i] is >= '0' and <= '9')
                    {
                        hasDigits = true;
                        i++;
                    }
                    fracPart = s[fracStart..i];
                }

                if (!hasDigits)
                    throw InvalidDuration(orig);

                s = s[i..];

                var uEnd = 0;
                while (uEnd < s.Length && s[uEnd] is not ('.' or >= '0' and <= '9'))
                    uEnd++;

                if (uEnd == 0)
                    throw new StarlarkEvalException($"time: missing unit in duration \"{FormatShort(orig)}\"");

                var unitSpan = s[..uEnd];
                s = s[uEnd..];

                ulong unitScale = unitSpan switch
                {
                    "ns" => 1UL,
                    "us" or "\u00b5s" or "\u03bcs" => 1_000UL,
                    "ms" => 1_000_000UL,
                    "s" => 1_000_000_000UL,
                    "m" => 60_000_000_000UL,
                    "h" => 3_600_000_000_000UL,
                    _ => throw new StarlarkEvalException(
                        $"time: unknown unit \"{FormatShort(unitSpan)}\" in duration \"{FormatShort(orig)}\""),
                };

                UInt128 v = 0;
                if (!intPart.IsEmpty)
                {
                    var nz = 0;
                    while (nz < intPart.Length && intPart[nz] == '0')
                        nz++;
                    var sigInt = intPart[nz..];

                    if (!sigInt.IsEmpty)
                    {
                        // Any duration magnitude >= 10^19 ns overflows signed 64-bit nanoseconds regardless of unit.
                        if (sigInt.Length > 19 ||
                            !ulong.TryParse(sigInt, NumberStyles.None, CultureInfo.InvariantCulture, out var intVal))
                        {
                            throw InvalidDuration(orig);
                        }

                        v = (UInt128)intVal * unitScale;
                        if (v > MaxAbsLimit)
                            throw InvalidDuration(orig);
                    }
                }

                if (!fracPart.IsEmpty)
                {
                    var take = Math.Min(fracPart.Length, 18);
                    var fracNum = ulong.Parse(fracPart[..take], NumberStyles.None, CultureInfo.InvariantCulture);
                    v += ((UInt128)fracNum * unitScale) / Pow10Table[take];
                }

                total += v;
                if (total > MaxAbsLimit)
                    throw InvalidDuration(orig);
            }

            if (neg)
            {
                if (total == MaxAbsLimit)
                    return long.MinValue;
                return -(long)total;
            }

            if (total > (ulong)long.MaxValue)
                throw InvalidDuration(orig);
            return (long)total;
        }

        private static StarlarkEvalException InvalidDuration(string orig) =>
            new($"time: invalid duration \"{FormatShort(orig)}\"");

        private static string FormatShort(ReadOnlySpan<char> s) =>
            s.Length <= 128 ? s.ToString() : string.Concat(s[..128], "...");
    }

    // -----------------------------------------------------------------------
    // StarlarkTime (time.time)
    // -----------------------------------------------------------------------

    public sealed class StarlarkTime : IStarlarkValue, IHasAttrs, ITotallyOrdered, IHasBinary
    {
        private const long GoZeroTimeUnixSeconds = -62_135_596_800L; // 0001-01-01T00:00:00Z
        private const long MinDotNetUnixSeconds = -62_135_596_800L;  // 0001-01-01T00:00:00Z
        private const long MaxDotNetUnixSeconds = 253_402_300_799L;  // 9999-12-31T23:59:59Z

        internal readonly record struct ZonedComponents(
            long Year,
            int Month,
            int Day,
            DayOfWeek DayOfWeek,
            int Hour,
            int Minute,
            int Second,
            TimeSpan Offset);

        private static readonly IReadOnlyList<string> AllAttrNames = Array.AsReadOnly(new[]
        {
            "format",
            "in_location",
            "year",
            "month",
            "day",
            "hour",
            "minute",
            "second",
            "nanosecond",
            "unix",
            "unix_nano",
        });

        /// <summary>Seconds since 1970-01-01T00:00:00Z.</summary>
        public long UnixSeconds { get; }

        /// <summary>Nanosecond offset within the second [0, 999_999_999].</summary>
        public int SubsecondNanos { get; }

        /// <summary>Associated timezone location.</summary>
        public TimeZoneInfo Zone { get; }

        /// <summary>Optional fixed abbreviation when parsed from an offset-only string.</summary>
        internal string? FixedAbbreviation { get; }

        /// <summary>Optional fixed UTC offset (avoids .NET TimeZoneInfo +/-14h and whole-minute limits).</summary>
        internal TimeSpan? FixedOffset { get; }

        internal StarlarkTime(
            long unixSeconds,
            int subsecondNanos,
            TimeZoneInfo zone,
            string? fixedAbbreviation = null,
            TimeSpan? fixedOffset = null)
        {
            if (subsecondNanos is < 0 or >= 1_000_000_000)
            {
                var carry = Math.DivRem(subsecondNanos, 1_000_000_000, out var rem);
                if (rem < 0)
                {
                    rem += 1_000_000_000;
                    carry--;
                }
                var adjusted = (Int128)unixSeconds + carry;
                if (adjusted < long.MinValue || adjusted > long.MaxValue)
                    throw new StarlarkEvalException("time.time overflow");
                unixSeconds = (long)adjusted;
                subsecondNanos = rem;
            }

            UnixSeconds = unixSeconds;
            SubsecondNanos = subsecondNanos;
            Zone = zone;
            FixedAbbreviation = fixedAbbreviation;
            FixedOffset = fixedOffset;
        }

        public static StarlarkTime FromUnix(long sec, long nsec, TimeZoneInfo zone)
        {
            var carry = Math.DivRem(nsec, 1_000_000_000L, out var rem);
            if (rem < 0)
            {
                rem += 1_000_000_000L;
                carry--;
            }
            var adjusted = (Int128)sec + carry;
            if (adjusted < long.MinValue || adjusted > long.MaxValue)
                throw new StarlarkEvalException("time.time overflow");
            return new StarlarkTime((long)adjusted, (int)rem, zone);
        }

        public static StarlarkTime FromDateTimeOffset(
            DateTimeOffset dto,
            TimeZoneInfo zone,
            string? fixedAbbreviation = null,
            TimeSpan? fixedOffset = null)
        {
            var unixSeconds = dto.ToUnixTimeSeconds();
            var subTicks = dto.UtcTicks - (DateTime.UnixEpoch.Ticks + unixSeconds * TimeSpan.TicksPerSecond);
            var nanos = (int)(subTicks * 100);
            return new StarlarkTime(unixSeconds, nanos, zone, fixedAbbreviation, fixedOffset);
        }

        /// <summary>
        /// Constructs a <see cref="StarlarkTime"/> using Go's <c>time.Date</c> calendar normalization rules.
        /// </summary>
        public static StarlarkTime FromDate(
            int year, int month, int day, int hour, int minute, int second, int nanosecond, TimeZoneInfo zone)
        {
            var secCarry = Math.DivRem(nanosecond, 1_000_000_000, out var normNano);
            if (normNano < 0)
            {
                normNano += 1_000_000_000;
                secCarry--;
            }

            long m0 = (long)month - 1;
            var yearCarry = Math.DivRem(m0, 12L, out var normM0);
            if (normM0 < 0)
            {
                normM0 += 12;
                yearCarry--;
            }
            var normYear = year + yearCarry;
            var normMonth = (int)normM0 + 1;

            var daysSinceEpoch = (Int128)DaysFromCivil(normYear, normMonth, 1) + ((long)day - 1);
            var totalWallSeconds = daysSinceEpoch * 86_400
                                   + (Int128)hour * 3_600
                                   + (Int128)minute * 60
                                   + second
                                   + secCarry;

            TimeSpan offset;
            if (zone == TimeZoneInfo.Utc || zone.Id is "UTC" or "Etc/UTC" or "GMT")
            {
                offset = TimeSpan.Zero;
            }
            else if (totalWallSeconds < MinDotNetUnixSeconds + 86_400L)
            {
                offset = zone.GetUtcOffset(DateTime.MinValue);
            }
            else if (totalWallSeconds > MaxDotNetUnixSeconds - 86_400L)
            {
                offset = zone.GetUtcOffset(DateTime.MaxValue);
            }
            else
            {
                var wallTicks = DateTime.UnixEpoch.Ticks + (long)totalWallSeconds * TimeSpan.TicksPerSecond;
                var wallDateTime = new DateTime(wallTicks, DateTimeKind.Unspecified);
                offset = zone.GetUtcOffset(wallDateTime);
            }

            var unixSeconds = totalWallSeconds - (long)offset.TotalSeconds;
            if (unixSeconds < long.MinValue || unixSeconds > long.MaxValue)
                throw new StarlarkEvalException("time.time overflow");

            return new StarlarkTime((long)unixSeconds, normNano, zone);
        }

        private static long DaysFromCivil(long y, int m, int d)
        {
            y -= m <= 2 ? 1 : 0;
            var era = (y >= 0 ? y : y - 399) / 400;
            var yoe = y - era * 400;
            var doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
            var doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
            return era * 146097 + doe - 719468;
        }

        private static (long Year, int Month, int Day, DayOfWeek DayOfWeek) CivilFromDays(long z)
        {
            var dow = (DayOfWeek)(((z + 4) % 7 + 7) % 7);

            z += 719468;
            var era = (z >= 0 ? z : z - 146096) / 146097;
            var doe = z - era * 146097;
            var yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
            var y = yoe + era * 400;
            var doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
            var mp = (5 * doy + 2) / 153;
            var d = (int)(doy - (153 * mp + 2) / 5 + 1);
            var m = (int)(mp + (mp < 10 ? 3 : -9));
            y += m <= 2 ? 1 : 0;
            return (y, m, d, dow);
        }

        internal bool IsWithinDotNetRange =>
            UnixSeconds is >= MinDotNetUnixSeconds + 86_400L and <= MaxDotNetUnixSeconds - 86_400L;

        private static ZonedComponents ComponentsFromOffset(long unixSeconds, TimeSpan offset)
        {
            var localSeconds = (Int128)unixSeconds + (long)offset.TotalSeconds;
            var days = (long)(localSeconds / 86_400);
            var secOfDay = (int)(localSeconds % 86_400);
            if (secOfDay < 0)
            {
                secOfDay += 86_400;
                days--;
            }

            var (year, month, day, dow) = CivilFromDays(days);
            var hour = secOfDay / 3_600;
            var remHour = secOfDay % 3_600;
            return new ZonedComponents(year, month, day, dow, hour, remHour / 60, remHour % 60, offset);
        }

        internal ZonedComponents GetZonedComponents()
        {
            if (FixedOffset.HasValue)
                return ComponentsFromOffset(UnixSeconds, FixedOffset.Value);

            if (IsWithinDotNetRange)
            {
                var utcTicks = DateTime.UnixEpoch.Ticks + UnixSeconds * TimeSpan.TicksPerSecond + (SubsecondNanos / 100);
                var utcDto = new DateTimeOffset(utcTicks, TimeSpan.Zero);
                var zoned = TimeZoneInfo.ConvertTime(utcDto, Zone);
                return new ZonedComponents(
                    zoned.Year,
                    zoned.Month,
                    zoned.Day,
                    zoned.DayOfWeek,
                    zoned.Hour,
                    zoned.Minute,
                    zoned.Second,
                    zoned.Offset);
            }

            TimeSpan offset;
            if (Zone == TimeZoneInfo.Utc || Zone.Id is "UTC" or "Etc/UTC" or "GMT")
                offset = TimeSpan.Zero;
            else if (UnixSeconds < MinDotNetUnixSeconds + 86_400L)
                offset = Zone.GetUtcOffset(DateTime.MinValue);
            else
                offset = Zone.GetUtcOffset(DateTime.MaxValue);

            return ComponentsFromOffset(UnixSeconds, offset);
        }

        internal StarlarkTime AddDuration(Int128 deltaNanos)
        {
            var totalNanos = (Int128)SubsecondNanos + deltaNanos;
            var secDelta = totalNanos / 1_000_000_000;
            var remNanos = totalNanos % 1_000_000_000;
            if (remNanos < 0)
            {
                remNanos += 1_000_000_000;
                secDelta--;
            }

            var newUnix = (Int128)UnixSeconds + secDelta;
            if (newUnix < long.MinValue || newUnix > long.MaxValue)
                throw new StarlarkEvalException("time.time overflow");

            return new StarlarkTime((long)newUnix, (int)remNanos, Zone, FixedAbbreviation, FixedOffset);
        }

        internal long SubTime(StarlarkTime other)
        {
            var diff = ((Int128)UnixSeconds - other.UnixSeconds) * 1_000_000_000
                       + (SubsecondNanos - other.SubsecondNanos);
            if (diff > long.MaxValue) return long.MaxValue;
            if (diff < long.MinValue) return long.MinValue;
            return (long)diff;
        }

        public override string ToString() => GoTimeLayout.Format(DefaultTimeLayout, this, thread: null);
        public string TypeName => "time.time";
        public void Freeze() { }
        public bool Truth => UnixSeconds != GoZeroTimeUnixSeconds || SubsecondNanos != 0;

        public uint Hash()
        {
            var un = unchecked(UnixSeconds * 1_000_000_000L + SubsecondNanos);
            return unchecked((uint)un ^ (uint)(un >> 32));
        }

        public IStarlarkValue? Attr(string name)
        {
            switch (name)
            {
                case "year":
                    return StarlarkInt.Of(GetZonedComponents().Year);
                case "month":
                    return StarlarkInt.Of(GetZonedComponents().Month);
                case "day":
                    return StarlarkInt.Of(GetZonedComponents().Day);
                case "hour":
                    return StarlarkInt.Of(GetZonedComponents().Hour);
                case "minute":
                    return StarlarkInt.Of(GetZonedComponents().Minute);
                case "second":
                    return StarlarkInt.Of(GetZonedComponents().Second);
                case "nanosecond":
                    return StarlarkInt.Of(SubsecondNanos);
                case "unix":
                    return StarlarkInt.Of(UnixSeconds);
                case "unix_nano":
                    {
                        var nanos = (BigInteger)UnixSeconds * 1_000_000_000 + SubsecondNanos;
                        return StarlarkInt.Of(nanos);
                    }
                case "format":
                    return new StarlarkBuiltin("format", FormatMethod, this);
                case "in_location":
                    return new StarlarkBuiltin("in_location", InLocationMethod, this);
                default:
                    return null;
            }
        }

        public IReadOnlyList<string> AttrNames() => AllAttrNames;

        public int Cmp(IStarlarkValue other, int depth)
        {
            var y = (StarlarkTime)other;
            var cmp = UnixSeconds.CompareTo(y.UnixSeconds);
            return cmp != 0 ? cmp : SubsecondNanos.CompareTo(y.SubsecondNanos);
        }

        public IStarlarkValue? Binary(Token op, IStarlarkValue y, Side side)
        {
            switch (op)
            {
                case Token.PLUS:
                    if (y is StarlarkDuration dPlus)
                        return AddDuration((Int128)dPlus.Nanoseconds);
                    break;

                case Token.MINUS:
                    if (side == Side.Left)
                    {
                        if (y is StarlarkDuration dMinus)
                            return AddDuration(-(Int128)dMinus.Nanoseconds);
                        if (y is StarlarkTime tMinus)
                            return new StarlarkDuration(SubTime(tMinus));
                    }
                    break;
            }
            return null;
        }

        private static IStarlarkValue FormatMethod(
            StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
        {
            var layout = new ArgBox<string>();
            Unpack.PositionalArgs("format", args, kwargs, 1, layout);
            var recv = (StarlarkTime)b.Receiver!;
            var formatted = GoTimeLayout.Format(layout.Value, recv, thread);
            return formatted.Length == 0 ? StarlarkString.Empty : StarlarkString.Of(formatted);
        }

        private static IStarlarkValue InLocationMethod(
            StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
        {
            var locName = new ArgBox<string>();
            Unpack.PositionalArgs("in_location", args, kwargs, 1, locName);
            var loc = LoadLocation(locName.Value, thread);
            var recv = (StarlarkTime)b.Receiver!;
            return new StarlarkTime(recv.UnixSeconds, recv.SubsecondNanos, loc);
        }
    }

    // -----------------------------------------------------------------------
    // Go Reference-Time Layout Formatter & Parser
    // -----------------------------------------------------------------------

    private static class GoTimeLayout
    {
        private static readonly string[] LongMonths =
        [
            "January", "February", "March", "April", "May", "June",
            "July", "August", "September", "October", "November", "December"
        ];

        private static readonly string[] ShortMonths =
        [
            "Jan", "Feb", "Mar", "Apr", "May", "Jun",
            "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"
        ];

        private static readonly string[] LongDays =
        [
            "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"
        ];

        private static readonly string[] ShortDays =
        [
            "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"
        ];

        public static string Format(string layout, StarlarkTime t, StarlarkThread? thread = null)
        {
            thread?.Step();

            var zc = t.GetZonedComponents();
            var sb = new StringBuilder(Math.Min(layout.Length + 16, 4096));
            var i = 0;
            var ops = 0;
            long chargedChars = 0;

            void CommitOutput(bool force = false)
            {
                if (thread is null)
                    return;
                var delta = sb.Length - chargedChars;
                if (delta > 0 && (force || delta >= 64))
                {
                    thread.ChargeAlloc(delta * 2, "time.format");
                    chargedChars = sb.Length;
                }
            }

            while (i < layout.Length)
            {
                if (thread is not null && (++ops & 63) == 0)
                    thread.Step();

                // Fractional seconds: .000... or .999... (up to 9 digits)
                if (layout[i] == '.' && i + 1 < layout.Length && layout[i + 1] is '0' or '9')
                {
                    var ch = layout[i + 1];
                    var j = i + 1;
                    while (j < layout.Length && layout[j] == ch && j - (i + 1) < 9)
                        j++;
                    var width = j - (i + 1);
                    var fullFrac = t.SubsecondNanos.ToString("D9", CultureInfo.InvariantCulture);
                    var sub = fullFrac[..width];
                    if (ch == '9')
                    {
                        sub = sub.TrimEnd('0');
                        if (sub.Length > 0)
                        {
                            sb.Append('.');
                            sb.Append(sub);
                        }
                    }
                    else
                    {
                        sb.Append('.');
                        sb.Append(sub);
                    }
                    i = j;
                    CommitOutput();
                    continue;
                }

                if (StartsWith(layout, i, "2006"))
                {
                    if (zc.Year < 0)
                    {
                        sb.Append('-');
                        sb.Append((-zc.Year).ToString("D4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(zc.Year.ToString("D4", CultureInfo.InvariantCulture));
                    }
                    i += 4;
                }
                else if (StartsWith(layout, i, "06"))
                {
                    sb.Append((Math.Abs(zc.Year) % 100).ToString("D2", CultureInfo.InvariantCulture));
                    i += 2;
                }
                else if (StartsWith(layout, i, "January"))
                {
                    sb.Append(LongMonths[zc.Month - 1]);
                    i += 7;
                }
                else if (StartsWith(layout, i, "Jan"))
                {
                    sb.Append(ShortMonths[zc.Month - 1]);
                    i += 3;
                }
                else if (StartsWith(layout, i, "01"))
                {
                    sb.Append(zc.Month.ToString("D2", CultureInfo.InvariantCulture));
                    i += 2;
                }
                else if (StartsWith(layout, i, "Monday"))
                {
                    sb.Append(LongDays[(int)zc.DayOfWeek]);
                    i += 6;
                }
                else if (StartsWith(layout, i, "Mon"))
                {
                    sb.Append(ShortDays[(int)zc.DayOfWeek]);
                    i += 3;
                }
                else if (StartsWith(layout, i, "02"))
                {
                    sb.Append(zc.Day.ToString("D2", CultureInfo.InvariantCulture));
                    i += 2;
                }
                else if (StartsWith(layout, i, "_2"))
                {
                    sb.Append(zc.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2, ' '));
                    i += 2;
                }
                else if (StartsWith(layout, i, "15"))
                {
                    sb.Append(zc.Hour.ToString("D2", CultureInfo.InvariantCulture));
                    i += 2;
                }
                else if (StartsWith(layout, i, "03"))
                {
                    var h12 = zc.Hour % 12;
                    if (h12 == 0) h12 = 12;
                    sb.Append(h12.ToString("D2", CultureInfo.InvariantCulture));
                    i += 2;
                }
                else if (StartsWith(layout, i, "04"))
                {
                    sb.Append(zc.Minute.ToString("D2", CultureInfo.InvariantCulture));
                    i += 2;
                }
                else if (StartsWith(layout, i, "05"))
                {
                    sb.Append(zc.Second.ToString("D2", CultureInfo.InvariantCulture));
                    i += 2;
                }
                else if (StartsWith(layout, i, "PM"))
                {
                    sb.Append(zc.Hour >= 12 ? "PM" : "AM");
                    i += 2;
                }
                else if (StartsWith(layout, i, "pm"))
                {
                    sb.Append(zc.Hour >= 12 ? "pm" : "am");
                    i += 2;
                }
                else if (StartsWith(layout, i, "MST"))
                {
                    sb.Append(GetZoneAbbreviation(t, zc));
                    i += 3;
                }
                else if (StartsWith(layout, i, "Z07:00:00"))
                {
                    AppendOffset(sb, zc.Offset, colon: true, zulu: true, seconds: true);
                    i += 9;
                }
                else if (StartsWith(layout, i, "Z070000"))
                {
                    AppendOffset(sb, zc.Offset, colon: false, zulu: true, seconds: true);
                    i += 7;
                }
                else if (StartsWith(layout, i, "-07:00:00"))
                {
                    AppendOffset(sb, zc.Offset, colon: true, zulu: false, seconds: true);
                    i += 9;
                }
                else if (StartsWith(layout, i, "-070000"))
                {
                    AppendOffset(sb, zc.Offset, colon: false, zulu: false, seconds: true);
                    i += 7;
                }
                else if (StartsWith(layout, i, "Z07:00"))
                {
                    AppendOffset(sb, zc.Offset, colon: true, zulu: true, seconds: false);
                    i += 6;
                }
                else if (StartsWith(layout, i, "Z0700"))
                {
                    AppendOffset(sb, zc.Offset, colon: false, zulu: true, seconds: false);
                    i += 5;
                }
                else if (StartsWith(layout, i, "Z07"))
                {
                    AppendOffset(sb, zc.Offset, colon: false, zulu: true, seconds: false, shortHour: true);
                    i += 3;
                }
                else if (StartsWith(layout, i, "-07:00"))
                {
                    AppendOffset(sb, zc.Offset, colon: true, zulu: false, seconds: false);
                    i += 6;
                }
                else if (StartsWith(layout, i, "-0700"))
                {
                    AppendOffset(sb, zc.Offset, colon: false, zulu: false, seconds: false);
                    i += 5;
                }
                else if (StartsWith(layout, i, "-07"))
                {
                    AppendOffset(sb, zc.Offset, colon: false, zulu: false, seconds: false, shortHour: true);
                    i += 3;
                }
                else if (layout[i] == '1' && !IsDigitNext(layout, i))
                {
                    sb.Append(zc.Month.ToString(CultureInfo.InvariantCulture));
                    i++;
                }
                else if (layout[i] == '2' && !IsDigitNext(layout, i))
                {
                    sb.Append(zc.Day.ToString(CultureInfo.InvariantCulture));
                    i++;
                }
                else if (layout[i] == '3' && !IsDigitNext(layout, i))
                {
                    var h12 = zc.Hour % 12;
                    if (h12 == 0) h12 = 12;
                    sb.Append(h12.ToString(CultureInfo.InvariantCulture));
                    i++;
                }
                else if (layout[i] == '4' && !IsDigitNext(layout, i))
                {
                    sb.Append(zc.Minute.ToString(CultureInfo.InvariantCulture));
                    i++;
                }
                else if (layout[i] == '5' && !IsDigitNext(layout, i))
                {
                    sb.Append(zc.Second.ToString(CultureInfo.InvariantCulture));
                    i++;
                }
                else
                {
                    sb.Append(layout[i]);
                    i++;
                }

                CommitOutput();
            }

            CommitOutput(force: true);
            if (sb.Length > 0)
                thread?.ChargeAlloc(AllocCost.StringBaseBytes, "time.format");

            return sb.ToString();
        }

        private static int DaysInMonthProleptic(int year, int month) => month switch
        {
            2 => (year % 4 == 0 && (year % 100 != 0 || year % 400 == 0)) ? 29 : 28,
            4 or 6 or 9 or 11 => 30,
            _ => 31,
        };

        public static StarlarkTime Parse(string layout, string value, TimeZoneInfo loc, bool inLocation)
        {
            var year = 0;
            var month = 1;
            var day = 1;
            var hour = 0;
            var minute = 0;
            var second = 0;
            var nanosecond = 0;
            var isPm = false;
            var hasAmPm = false;
            TimeSpan? parsedOffset = null;
            string? parsedZoneName = null;

            var li = 0;
            var vi = 0;

            void Fail() => throw new StarlarkEvalException($"parsing time \"{value}\" as \"{layout}\"");

            while (li < layout.Length)
            {
                if (layout[li] == '.' && li + 1 < layout.Length && layout[li + 1] is '0' or '9')
                {
                    var ch = layout[li + 1];
                    var lj = li + 1;
                    while (lj < layout.Length && layout[lj] == ch && lj - (li + 1) < 9)
                        lj++;
                    var width = lj - (li + 1);

                    if (ch == '0')
                    {
                        if (vi >= value.Length || value[vi] != '.')
                            Fail();
                        vi++;
                        if (vi + width > value.Length)
                            Fail();
                        var digits = value.AsSpan(vi, width);
                        for (var k = 0; k < width; k++)
                        {
                            if (digits[k] is < '0' or > '9')
                                Fail();
                        }
                        nanosecond = ParseNanoFraction(digits);
                        vi += width;
                    }
                    else if (vi < value.Length && value[vi] == '.')
                    {
                        vi++;
                        var fracStart = vi;
                        while (vi < value.Length && vi - fracStart < width && value[vi] is >= '0' and <= '9')
                            vi++;
                        var digits = value.AsSpan(fracStart, vi - fracStart);
                        if (digits.IsEmpty)
                            Fail();
                        nanosecond = ParseNanoFraction(digits);
                    }

                    li = lj;
                    continue;
                }

                if (StartsWith(layout, li, "2006"))
                {
                    year = ReadFixedInt(value, ref vi, 4, Fail);
                    li += 4;
                }
                else if (StartsWith(layout, li, "06"))
                {
                    var yy = ReadFixedInt(value, ref vi, 2, Fail);
                    year = yy >= 69 ? 1900 + yy : 2000 + yy;
                    li += 2;
                }
                else if (StartsWith(layout, li, "January"))
                {
                    month = ReadMonthName(value, ref vi, LongMonths, Fail);
                    li += 7;
                }
                else if (StartsWith(layout, li, "Jan"))
                {
                    month = ReadMonthName(value, ref vi, ShortMonths, Fail);
                    li += 3;
                }
                else if (StartsWith(layout, li, "01"))
                {
                    month = ReadFixedInt(value, ref vi, 2, Fail);
                    li += 2;
                }
                else if (StartsWith(layout, li, "Monday"))
                {
                    SkipDayName(value, ref vi, LongDays, Fail);
                    li += 6;
                }
                else if (StartsWith(layout, li, "Mon"))
                {
                    SkipDayName(value, ref vi, ShortDays, Fail);
                    li += 3;
                }
                else if (StartsWith(layout, li, "02"))
                {
                    day = ReadFixedInt(value, ref vi, 2, Fail);
                    li += 2;
                }
                else if (StartsWith(layout, li, "_2"))
                {
                    if (vi < value.Length && value[vi] == ' ')
                    {
                        vi++;
                        day = ReadVarInt(value, ref vi, 1, 2, Fail);
                    }
                    else
                    {
                        day = ReadFixedInt(value, ref vi, 2, Fail);
                    }
                    li += 2;
                }
                else if (StartsWith(layout, li, "15"))
                {
                    hour = ReadFixedInt(value, ref vi, 2, Fail);
                    li += 2;
                }
                else if (StartsWith(layout, li, "03"))
                {
                    hour = ReadFixedInt(value, ref vi, 2, Fail);
                    li += 2;
                }
                else if (StartsWith(layout, li, "04"))
                {
                    minute = ReadFixedInt(value, ref vi, 2, Fail);
                    li += 2;
                }
                else if (StartsWith(layout, li, "05"))
                {
                    second = ReadFixedInt(value, ref vi, 2, Fail);
                    li += 2;
                    if (layout == Rfc3339Layout && vi < value.Length && value[vi] == '.')
                    {
                        vi++;
                        var fracStart = vi;
                        while (vi < value.Length && value[vi] is >= '0' and <= '9')
                            vi++;
                        var digits = value.AsSpan(fracStart, vi - fracStart);
                        if (digits.IsEmpty || digits.Length > 9)
                            Fail();
                        nanosecond = ParseNanoFraction(digits);
                    }
                }
                else if (StartsWith(layout, li, "PM") || StartsWith(layout, li, "pm"))
                {
                    if (vi + 2 > value.Length) Fail();
                    var tok = value.AsSpan(vi, 2);
                    if (tok.Equals("PM", StringComparison.OrdinalIgnoreCase)) { hasAmPm = true; isPm = true; }
                    else if (tok.Equals("AM", StringComparison.OrdinalIgnoreCase)) { hasAmPm = true; isPm = false; }
                    else Fail();
                    vi += 2;
                    li += 2;
                }
                else if (StartsWith(layout, li, "MST"))
                {
                    var zStart = vi;
                    while (vi < value.Length && char.IsLetter(value[vi]))
                        vi++;
                    if (vi == zStart) Fail();
                    parsedZoneName = value[zStart..vi];
                    if (parsedZoneName is "UTC" or "GMT" or "Z")
                        parsedOffset = TimeSpan.Zero;
                    li += 3;
                }
                else if (StartsWith(layout, li, "Z07:00:00") || StartsWith(layout, li, "Z070000") ||
                         StartsWith(layout, li, "Z07:00") || StartsWith(layout, li, "Z0700") || StartsWith(layout, li, "Z07") ||
                         StartsWith(layout, li, "-07:00:00") || StartsWith(layout, li, "-070000") ||
                         StartsWith(layout, li, "-07:00") || StartsWith(layout, li, "-0700") || StartsWith(layout, li, "-07"))
                {
                    var isZ = layout[li] == 'Z';
                    var tokenLen = isZ
                        ? (StartsWith(layout, li, "Z07:00:00") ? 9 : StartsWith(layout, li, "Z070000") ? 7 : StartsWith(layout, li, "Z07:00") ? 6 : StartsWith(layout, li, "Z0700") ? 5 : 3)
                        : (StartsWith(layout, li, "-07:00:00") ? 9 : StartsWith(layout, li, "-070000") ? 7 : StartsWith(layout, li, "-07:00") ? 6 : StartsWith(layout, li, "-0700") ? 5 : 3);
                    parsedOffset = ReadOffset(value, ref vi, allowZ: isZ, allowCompactSeconds: tokenLen == 7, out var wasZulu, Fail);
                    if (wasZulu)
                        parsedZoneName = "UTC";
                    li += tokenLen;
                }
                else if (layout[li] == '1' && !IsDigitNext(layout, li))
                {
                    month = ReadVarInt(value, ref vi, 1, 2, Fail);
                    li++;
                }
                else if (layout[li] == '2' && !IsDigitNext(layout, li))
                {
                    day = ReadVarInt(value, ref vi, 1, 2, Fail);
                    li++;
                }
                else if (layout[li] == '3' && !IsDigitNext(layout, li))
                {
                    hour = ReadVarInt(value, ref vi, 1, 2, Fail);
                    li++;
                }
                else if (layout[li] == '4' && !IsDigitNext(layout, li))
                {
                    minute = ReadVarInt(value, ref vi, 1, 2, Fail);
                    li++;
                }
                else if (layout[li] == '5' && !IsDigitNext(layout, li))
                {
                    second = ReadVarInt(value, ref vi, 1, 2, Fail);
                    li++;
                }
                else
                {
                    if (vi >= value.Length || value[vi] != layout[li])
                        Fail();
                    vi++;
                    li++;
                }
            }

            if (vi != value.Length)
                Fail();

            if (hasAmPm)
            {
                if (hour is < 1 or > 12) Fail();
                if (isPm && hour < 12) hour += 12;
                else if (!isPm && hour == 12) hour = 0;
            }

            if (month is < 1 or > 12 ||
                day < 1 || day > DaysInMonthProleptic(year, month) ||
                hour is < 0 or > 23 ||
                minute is < 0 or > 59 ||
                second is < 0 or > 59)
            {
                Fail();
            }

            if (parsedOffset.HasValue)
            {
                var utcBase = StarlarkTime.FromDate(year, month, day, hour, minute, second, nanosecond, TimeZoneInfo.Utc);
                var instant = utcBase.AddDuration(-(Int128)(long)parsedOffset.Value.TotalSeconds * 1_000_000_000);
                if (inLocation)
                    return new StarlarkTime(instant.UnixSeconds, instant.SubsecondNanos, loc);

                if (parsedOffset.Value == TimeSpan.Zero)
                    return new StarlarkTime(instant.UnixSeconds, instant.SubsecondNanos, TimeZoneInfo.Utc, parsedZoneName ?? "");

                return new StarlarkTime(
                    instant.UnixSeconds,
                    instant.SubsecondNanos,
                    TimeZoneInfo.Utc,
                    parsedZoneName ?? "",
                    parsedOffset.Value);
            }

            return StarlarkTime.FromDate(year, month, day, hour, minute, second, nanosecond, loc);
        }

        private static TimeSpan ReadOffset(string s, ref int idx, bool allowZ, bool allowCompactSeconds, out bool wasZulu, Action fail)
        {
            wasZulu = false;
            if (idx >= s.Length)
                fail();

            if (allowZ && s[idx] is 'Z' or 'z')
            {
                idx++;
                wasZulu = true;
                return TimeSpan.Zero;
            }

            if (s[idx] is not ('+' or '-'))
                fail();

            var sign = s[idx] == '-' ? -1 : 1;
            idx++;

            var hh = ReadFixedInt(s, ref idx, 2, fail);
            var mm = 0;
            var ss = 0;
            if (idx < s.Length && s[idx] == ':')
            {
                idx++;
                mm = ReadFixedInt(s, ref idx, 2, fail);
                if (idx < s.Length && s[idx] == ':')
                {
                    idx++;
                    ss = ReadFixedInt(s, ref idx, 2, fail);
                }
            }
            else if (idx + 2 <= s.Length && s[idx] is >= '0' and <= '9')
            {
                mm = ReadFixedInt(s, ref idx, 2, fail);
                if (allowCompactSeconds && idx + 2 <= s.Length && s[idx] is >= '0' and <= '9')
                    ss = ReadFixedInt(s, ref idx, 2, fail);
            }

            if (hh > 23 || mm > 59 || ss > 59)
                fail();

            return new TimeSpan(sign * hh, sign * mm, sign * ss);
        }

        private static int ParseNanoFraction(ReadOnlySpan<char> digits)
        {
            var ns = 0;
            for (var i = 0; i < digits.Length; i++)
                ns = ns * 10 + (digits[i] - '0');
            for (var i = digits.Length; i < 9; i++)
                ns *= 10;
            return ns;
        }

        private static bool StartsWith(string s, int index, string prefix) =>
            s.AsSpan(index).StartsWith(prefix, StringComparison.Ordinal);

        private static bool IsDigitNext(string s, int index) =>
            index + 1 < s.Length && s[index + 1] is >= '0' and <= '9';

        private static int ReadFixedInt(string s, ref int idx, int len, Action fail)
        {
            if (idx + len > s.Length)
                fail();
            for (var k = 0; k < len; k++)
            {
                if (s[idx + k] is < '0' or > '9')
                    fail();
            }
            var val = int.Parse(s.AsSpan(idx, len), CultureInfo.InvariantCulture);
            idx += len;
            return val;
        }

        private static int ReadVarInt(string s, ref int idx, int minLen, int maxLen, Action fail)
        {
            var start = idx;
            while (idx < s.Length && idx - start < maxLen && s[idx] is >= '0' and <= '9')
                idx++;
            if (idx - start < minLen)
                fail();
            return int.Parse(s.AsSpan(start, idx - start), CultureInfo.InvariantCulture);
        }

        private static int ReadMonthName(string s, ref int idx, string[] names, Action fail)
        {
            for (var m = 0; m < names.Length; m++)
            {
                if (s.AsSpan(idx).StartsWith(names[m], StringComparison.OrdinalIgnoreCase))
                {
                    idx += names[m].Length;
                    return m + 1;
                }
            }
            fail();
            return 1;
        }

        private static void SkipDayName(string s, ref int idx, string[] names, Action fail)
        {
            for (var d = 0; d < names.Length; d++)
            {
                if (s.AsSpan(idx).StartsWith(names[d], StringComparison.OrdinalIgnoreCase))
                {
                    idx += names[d].Length;
                    return;
                }
            }
            fail();
        }

        private static void AppendOffset(StringBuilder sb, TimeSpan offset, bool colon, bool zulu, bool seconds, bool shortHour = false)
        {
            if (zulu && offset == TimeSpan.Zero)
            {
                sb.Append('Z');
                return;
            }

            sb.Append(offset < TimeSpan.Zero ? '-' : '+');
            var abs = offset.Duration();
            sb.Append(abs.Hours.ToString("D2", CultureInfo.InvariantCulture));
            if (shortHour && abs.Minutes == 0 && abs.Seconds == 0)
                return;
            if (colon)
                sb.Append(':');
            sb.Append(abs.Minutes.ToString("D2", CultureInfo.InvariantCulture));
            if (seconds)
            {
                if (colon)
                    sb.Append(':');
                sb.Append(abs.Seconds.ToString("D2", CultureInfo.InvariantCulture));
            }
        }

        private static string GetZoneAbbreviation(StarlarkTime t, StarlarkTime.ZonedComponents zc)
        {
            if (t.FixedAbbreviation is not null)
                return t.FixedAbbreviation;

            var id = t.Zone.Id;
            if (!t.Zone.HasIanaId && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var ianaId))
                id = ianaId;

            var isDst = false;
            if (t.IsWithinDotNetRange)
            {
                var utcTicks = DateTime.UnixEpoch.Ticks + t.UnixSeconds * TimeSpan.TicksPerSecond;
                isDst = t.Zone.IsDaylightSavingTime(new DateTimeOffset(utcTicks, TimeSpan.Zero));
            }

            return id switch
            {
                "UTC" or "Etc/UTC" or "Etc/GMT" or "GMT" => "UTC",
                "America/New_York" => isDst ? "EDT" : "EST",
                "America/Chicago" => isDst ? "CDT" : "CST",
                "America/Denver" => isDst ? "MDT" : "MST",
                "America/Phoenix" => "MST",
                "America/Los_Angeles" => isDst ? "PDT" : "PST",
                "America/Anchorage" => isDst ? "AKDT" : "AKST",
                "Pacific/Honolulu" => "HST",
                "Europe/London" => isDst ? "BST" : "GMT",
                "Europe/Paris" or "Europe/Berlin" or "Europe/Rome" or "Europe/Madrid" => isDst ? "CEST" : "CET",
                "Asia/Tokyo" => "JST",
                "Asia/Shanghai" or "Asia/Hong_Kong" => "CST",
                "Asia/Kolkata" => "IST",
                "Australia/Sydney" => isDst ? "AEDT" : "AEST",
                _ => GetFallbackAbbreviation(t.Zone, zc.Offset, isDst),
            };
        }

        private static string GetFallbackAbbreviation(TimeZoneInfo zone, TimeSpan offset, bool isDst)
        {
            var raw = isDst ? zone.DaylightName : zone.StandardName;
            // If Windows returns a multi-word name like "Eastern Standard Time", abbreviate initials -> "EST"
            if (raw.Contains(' '))
            {
                var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var abbr = new StringBuilder(parts.Length);
                    foreach (var p in parts)
                    {
                        if (char.IsUpper(p[0]))
                            abbr.Append(p[0]);
                    }
                    if (abbr.Length >= 2)
                        return abbr.ToString();
                }
            }

            if (raw.Length is >= 2 and <= 5 && !raw.Contains(' '))
                return raw;

            var sign = offset < TimeSpan.Zero ? "-" : "+";
            var abs = offset.Duration();
            return abs.Minutes == 0
                ? $"UTC{sign}{abs.Hours}"
                : $"UTC{sign}{abs.Hours}:{abs.Minutes:D2}";
        }
    }
}

/// <summary>
/// Shared <c>IHasAttrs</c> module container for standard and extension library modules
/// (<c>time</c>, <c>math</c>, <c>json</c>, <c>stdx</c>, etc.).
/// </summary>
public sealed class StarlarkLibModule : IHasAttrs, IFreezableContainer
{
    private readonly string _name;
    private readonly FrozenDictionary<string, IStarlarkValue> _members;
    private readonly IReadOnlyList<string> _sortedNames;
    private int _frozen;

    public StarlarkLibModule(string name, IReadOnlyDictionary<string, IStarlarkValue> members)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(members);
        _name = name;
        _members = members.ToFrozenDictionary(StringComparer.Ordinal);
        var names = new string[_members.Count];
        var i = 0;
        foreach (var key in _members.Keys)
            names[i++] = key;
        Array.Sort(names, StringComparer.Ordinal);
        _sortedNames = Array.AsReadOnly(names);
    }

    public string Name => _name;
    internal FrozenDictionary<string, IStarlarkValue> Members => _members;

    public string TypeName => "module";
    public bool Truth => true;
    public override string ToString() => $"<module {QuoteUtil.Quote(_name)}>";
    public uint Hash() => throw new StarlarkEvalException($"unhashable: {TypeName}");

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);
    bool IFreezableContainer.IsFrozen => Volatile.Read(ref _frozen) != 0;
    int IFreezableContainer.ChildCount => _members.Count;

    bool IFreezableContainer.TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    void IFreezableContainer.RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist)
    {
        foreach (var v in _members.Values)
            worklist.Push(v);
    }

    public IStarlarkValue? Attr(string name) =>
        _members.TryGetValue(name, out var val) ? val : null;

    public IReadOnlyList<string> AttrNames() => _sortedNames;
}