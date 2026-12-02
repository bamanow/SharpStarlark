using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using SharpStarlark.Runtime;

namespace SharpStarlark.Lib;

/// <summary>
/// Locale-independent, deterministic ISO-8601 date and civil calendar helpers:
/// <c>date_now</c>, <c>date_parse</c>, <c>date_format</c>, <c>date_add</c>, and <c>date_diff</c>.
/// </summary>
public static class DateBuiltins
{
    private static readonly string[] DateNowParams = ["utc"];
    private static readonly string[] DateParseParams = ["text", "pattern"];
    private static readonly string[] DateFormatParams = ["iso", "pattern"];
    private static readonly string[] DateAddParams = ["iso", "years", "months", "days", "hours", "minutes", "seconds"];
    private static readonly string[] DateDiffParams = ["iso_a", "iso_b", "unit"];

    private const string NowLocalKey = "date.now";

    private static readonly object DisabledClockSentinel = new();
    private static readonly Func<DateTimeOffset> DefaultNowFunc = static () => DateTimeOffset.Now;

    /// <summary>
    /// Optional <c>date</c> module exposing all helpers as attributes (e.g. <c>date.date_format(...)</c>).
    /// </summary>
    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule("date", CreateDictionary());
        module.Freeze();
        return module;
    }

    /// <summary>
    /// Sets or clears a deterministic thread-local clock for <c>date_now()</c>.
    /// Passing <c>null</c> restores the default OS clock for <paramref name="thread"/>.
    /// <para>
    /// <b>Precedence:</b> When a custom clock is configured, the <see cref="DateTimeOffset"/> (including its
    /// UTC offset) returned by <paramref name="nowFunc"/> is formatted directly and
    /// <see cref="TimeModule.SetDefaultTimeZone"/> is not applied. For multi-record batch jobs, capture a single
    /// timestamp at job start and supply it via a fixed clock so records spanning midnight remain consistent.
    /// </para>
    /// </summary>
    public static void SetNow(StarlarkThread thread, Func<DateTimeOffset>? nowFunc)
    {
        ArgumentNullException.ThrowIfNull(thread);
        thread.SetLocal(NowLocalKey, nowFunc);
    }

    /// <summary>
    /// Disables <c>date_now()</c> on <paramref name="thread"/> so calls raise a Starlark evaluation error.
    /// </summary>
    public static void DisableNow(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        thread.SetLocal(NowLocalKey, DisabledClockSentinel);
    }

    /// <summary>
    /// Gets the thread-local clock associated with <paramref name="thread"/>, if any.
    /// </summary>
    public static Func<DateTimeOffset>? GetNow(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(NowLocalKey, out var val)
            ? val as Func<DateTimeOffset>
            : thread.Config?.Clock;
    }

    /// <summary>
    /// Returns <c>true</c> if <c>date_now()</c> has been disabled on <paramref name="thread"/>.
    /// </summary>
    public static bool IsNowDisabled(StarlarkThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return thread.TryGetLocal(NowLocalKey, out var val)
            ? ReferenceEquals(val, DisabledClockSentinel)
            : thread.Config?.DisableClock == true;
    }

    /// <summary>
    /// Registers all date helpers directly into a predeclared <see cref="StringDict"/>
    /// so leaf expressions can call them without <c>load()</c>.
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

    private static Dictionary<string, IStarlarkValue> CreateDictionary() => new(StringComparer.Ordinal)
    {
        ["date_now"] = new StarlarkBuiltin("date_now", DateNow, DateNowSpan),
        ["date_parse"] = new StarlarkBuiltin("date_parse", DateParse, DateParseSpan),
        ["date_format"] = new StarlarkBuiltin("date_format", DateFormat, DateFormatSpan),
        ["date_add"] = new StarlarkBuiltin("date_add", DateAdd, DateAddSpan),
        ["date_diff"] = new StarlarkBuiltin("date_diff", DateDiff, DateDiffSpan),
    };

    private static ReadOnlySpan<(string Key, IStarlarkValue Value)> KwargsAsSpan(
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (kwargs.Count == 0)
            return [];
        if (kwargs is (string, IStarlarkValue)[] arr)
            return arr;
        if (kwargs is List<(string, IStarlarkValue)> list)
            return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

        var copy = new (string, IStarlarkValue)[kwargs.Count];
        for (var i = 0; i < copy.Length; i++)
            copy[i] = kwargs[i];
        return copy;
    }

    /// <summary>
    /// Returns the current whole-second ISO-8601 timestamp:
    /// <c>"2026-11-24T13:44:05+05:00"</c> (<c>utc=False</c>) or <c>"2026-11-24T08:44:05Z"</c> (<c>utc=True</c>).
    /// </summary>
    public static IStarlarkValue DateNow(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DateNowSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DateNowSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var utc = false;
        if (!args.IsEmpty || !kwargs.IsEmpty)
        {
            if (args.Length > 1)
                throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 1");

            var hasUtc = false;
            if (args.Length == 1)
            {
                hasUtc = true;
                utc = Unpack.ExpectBool(fnName, "utc", args[0]);
            }

            for (var i = 0; i < kwargs.Length; i++)
            {
                var (k, v) = kwargs[i];
                if (!string.Equals(k, "utc", StringComparison.Ordinal))
                    throw Unpack.UnexpectedKwarg(fnName, k, DateNowParams);
                if (hasUtc)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument utc");
                hasUtc = true;
                utc = Unpack.ExpectBool(fnName, "utc", v);
            }
        }

        thread.Step();

        if (IsNowDisabled(thread))
            throw new StarlarkEvalException("date_now() is not available");

        var customClock = GetNow(thread);
        var now = (customClock ?? DefaultNowFunc)();
        if (customClock is null && TimeModule.GetDefaultTimeZone(thread) is { } defaultTz)
            now = TimeZoneInfo.ConvertTime(now, defaultTz);

        string formatted;
        if (utc)
        {
            var u = now.ToUniversalTime();
            formatted = FormatIsoDateTime(u.DateTime, hasOffset: true, isZulu: true, TimeSpan.Zero);
        }
        else
        {
            formatted = FormatIsoDateTime(now.DateTime, hasOffset: true, isZulu: false, now.Offset);
        }

        thread.ChargeAlloc(AllocCost.StringBytes(formatted.Length), fnName);
        return StarlarkString.Of(formatted);
    }

    // -----------------------------------------------------------------------
    // date_parse(text, pattern)
    // -----------------------------------------------------------------------
    public static IStarlarkValue DateParse(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DateParseSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DateParseSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (textVal, patternVal) = Unpack.UnpackTwoRequiredSpan(fnName, args, kwargs, "text", "pattern", DateParseParams);
        var src = Unpack.ExpectString(fnName, "text", textVal);
        var pat = Unpack.ExpectString(fnName, "pattern", patternVal);
        thread.Step(StarlarkThread.BulkStepCost((long)src.Length + pat.Length));

        int? year = null;
        int? month = null;
        int? day = null;
        int? dayOfYear = null;
        int? isoYear = null;
        int? isoWeek = null;
        int? isoDow = null;
        int? hour = null;
        int? minute = null;
        int? second = null;
        var hasTime = false;

        var pi = 0;
        var ti = 0;

        [DoesNotReturn] //otherwise item may be null here error
        void Fail(string detail) =>
            throw new StarlarkEvalException($"{fnName}: cannot parse \"{src}\" with pattern \"{pat}\": {detail}");

        void SetPart(ref int? slot, int value, string name)
        {
            if (slot.HasValue && slot.Value != value)
                Fail($"conflicting values for {name}");
            slot = value;
        }

        while (pi < pat.Length)
        {
            var ch = pat[pi];
            if (ch == '\'')
            {
                var lit = ReadQuotedLiteral(pat, ref pi, fnName, thread);
                if (!src.AsSpan(ti).StartsWith(lit, StringComparison.Ordinal))
                    Fail($"expected literal \"{lit}\" at position {ti}");
                ti += lit.Length;
                continue;
            }

            if (IsAsciiLetter(ch))
            {
                var runEnd = pi + 1;
                while (runEnd < pat.Length && pat[runEnd] == ch)
                    runEnd++;

                var token = pat.AsSpan(pi, runEnd - pi);
                pi = runEnd;

                switch (token)
                {
                    case "YYYY":
                        SetPart(ref year, ReadFixedDigits(src, ref ti, 4, Fail), "year");
                        break;
                    case "YY":
                        SetPart(ref year, PivotTwoDigitYear(ReadFixedDigits(src, ref ti, 2, Fail)), "year");
                        break;
                    case "GGGG":
                        SetPart(ref isoYear, ReadFixedDigits(src, ref ti, 4, Fail), "ISO week-year");
                        break;
                    case "GG":
                        SetPart(ref isoYear, PivotTwoDigitYear(ReadFixedDigits(src, ref ti, 2, Fail)), "ISO week-year");
                        break;
                    case "MM":
                        SetPart(ref month, ReadFixedDigits(src, ref ti, 2, Fail), "month");
                        break;
                    case "M":
                        SetPart(ref month, ReadVarDigits(src, ref ti, 1, 2, Fail), "month");
                        break;
                    case "DDD":
                        SetPart(ref dayOfYear, ReadFixedDigits(src, ref ti, 3, Fail), "day-of-year");
                        break;
                    case "DD":
                        SetPart(ref day, ReadFixedDigits(src, ref ti, 2, Fail), "day");
                        break;
                    case "D":
                        SetPart(ref day, ReadVarDigits(src, ref ti, 1, 2, Fail), "day");
                        break;
                    case "WW":
                        SetPart(ref isoWeek, ReadFixedDigits(src, ref ti, 2, Fail), "ISO week");
                        break;
                    case "E":
                        {
                            var e = ReadFixedDigits(src, ref ti, 1, Fail);
                            if (e is < 1 or > 7)
                                Fail($"invalid ISO day of week {e} (want 1..7)");
                            SetPart(ref isoDow, e, "ISO day of week");
                            break;
                        }
                    case "HH":
                        SetPart(ref hour, ReadFixedDigits(src, ref ti, 2, Fail), "hour");
                        hasTime = true;
                        break;
                    case "H":
                        SetPart(ref hour, ReadVarDigits(src, ref ti, 1, 2, Fail), "hour");
                        hasTime = true;
                        break;
                    case "mm":
                        SetPart(ref minute, ReadFixedDigits(src, ref ti, 2, Fail), "minute");
                        hasTime = true;
                        break;
                    case "ss":
                        SetPart(ref second, ReadFixedDigits(src, ref ti, 2, Fail), "second");
                        hasTime = true;
                        break;
                    case "MMMM" or "MMM" or "dddd" or "ddd" or "EEEE" or "EEE":
                        throw new StarlarkEvalException(
                            $"{fnName}: locale-dependent token \"{token}\" is not supported; use numeric tokens only");
                    default:
                        throw new StarlarkEvalException(
                            $"{fnName}: unrecognized pattern token \"{token}\" (quote literal text with '...')");
                }
                continue;
            }

            if (ti >= src.Length || src[ti] != ch)
                Fail($"expected '{ch}' at position {ti}");
            ti++;
            pi++;
        }

        if (ti != src.Length)
            Fail($"unexpected trailing characters at position {ti}");

        DateTime baseDate;

        if (dayOfYear.HasValue)
        {
            if (!year.HasValue || year.Value is < 1 or > 9999)
                Fail("missing or invalid year for DDD pattern");

            var maxDoy = DateTime.IsLeapYear(year.Value) ? 366 : 365;
            if (dayOfYear.Value < 1 || dayOfYear.Value > maxDoy)
                Fail($"invalid day-of-year {dayOfYear.Value} for year {year.Value:D4}");

            baseDate = new DateTime(year.Value, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).AddDays(dayOfYear.Value - 1);
        }
        else if (month.HasValue || day.HasValue)
        {
            if (!year.HasValue || year.Value is < 1 or > 9999)
                Fail("missing or invalid year");
            if (!month.HasValue || !day.HasValue)
                Fail("pattern must include both month (MM/M) and day (DD/D)");

            if (month.Value is < 1 or > 12 || day.Value < 1 || day.Value > DateTime.DaysInMonth(year.Value, month.Value))
                Fail($"invalid calendar date {year.Value:D4}-{month.Value:D2}-{day.Value:D2}");

            baseDate = new DateTime(year.Value, month.Value, day.Value, 0, 0, 0, DateTimeKind.Unspecified);
        }
        else if (isoYear.HasValue || isoWeek.HasValue)
        {
            if (!isoYear.HasValue || isoYear.Value is < 1 or > 9999)
                Fail("ISO week date requires GGGG or GG");
            if (!isoWeek.HasValue)
                Fail("ISO week date requires WW");
            if (!isoDow.HasValue)
                Fail("ISO week date requires E (day of week 1..7)");

            var weeksInYear = ISOWeek.GetWeeksInYear(isoYear.Value);
            if (isoWeek.Value < 1 || isoWeek.Value > weeksInYear)
                Fail($"invalid ISO week {isoWeek.Value:D2} for ISO week-year {isoYear.Value:D4}");

            try
            {
                baseDate = ISOWeek.ToDateTime(isoYear.Value, isoWeek.Value, FromIsoDayOfWeek(isoDow.Value));
            }
            catch (ArgumentOutOfRangeException)
            {
                Fail($"ISO week date {isoYear.Value:D4}-W{isoWeek.Value:D2}-{isoDow.Value} out of range");
                return StarlarkNone.Instance;
            }
        }
        else
        {
            Fail("pattern must specify a date (YYYY/YY with MM/DD or DDD, or GGGG/GG with WW and E)");
            return StarlarkNone.Instance;
        }

        if (year.HasValue && baseDate.Year != year.Value)
            Fail($"year {year.Value:D4} does not match resolved date {FormatIsoDate(baseDate)}");
        if (month.HasValue && baseDate.Month != month.Value)
            Fail($"month {month.Value:D2} does not match resolved date {FormatIsoDate(baseDate)}");
        if (day.HasValue && baseDate.Day != day.Value)
            Fail($"day {day.Value:D2} does not match resolved date {FormatIsoDate(baseDate)}");
        if (dayOfYear.HasValue && baseDate.DayOfYear != dayOfYear.Value)
            Fail($"day-of-year {dayOfYear.Value:D3} does not match resolved date {FormatIsoDate(baseDate)}");
        if (isoYear.HasValue && ISOWeek.GetYear(baseDate) != isoYear.Value)
            Fail($"ISO week-year {isoYear.Value:D4} does not match resolved date {FormatIsoDate(baseDate)}");
        if (isoWeek.HasValue && ISOWeek.GetWeekOfYear(baseDate) != isoWeek.Value)
            Fail($"ISO week {isoWeek.Value:D2} does not match resolved date {FormatIsoDate(baseDate)}");
        if (isoDow.HasValue && ToIsoDayOfWeek(baseDate.DayOfWeek) != isoDow.Value)
            Fail($"ISO day of week {isoDow.Value} does not match resolved date {FormatIsoDate(baseDate)}");

        var hVal = hour ?? 0;
        var minVal = minute ?? 0;
        var sVal = second ?? 0;
        if (hVal is < 0 or > 23 || minVal is < 0 or > 59 || sVal is < 0 or > 59)
            Fail($"invalid time {hVal:D2}:{minVal:D2}:{sVal:D2}");

        var dt = new DateTime(baseDate.Year, baseDate.Month, baseDate.Day, hVal, minVal, sVal, DateTimeKind.Unspecified);
        var formatted = hasTime
            ? FormatIsoDateTime(dt, hasOffset: false, isZulu: false, TimeSpan.Zero)
            : FormatIsoDate(dt);
        thread.ChargeAlloc(AllocCost.StringBytes(formatted.Length), fnName);
        return StarlarkString.Of(formatted);
    }

    // -----------------------------------------------------------------------
    // date_format(iso, pattern)
    // -----------------------------------------------------------------------
    public static IStarlarkValue DateFormat(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DateFormatSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DateFormatSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (isoVal, patternVal) = Unpack.UnpackTwoRequiredSpan(fnName, args, kwargs, "iso", "pattern", DateFormatParams);
        var isoStr = Unpack.ExpectString(fnName, "iso", isoVal);
        var pat = Unpack.ExpectString(fnName, "pattern", patternVal);
        thread.Step(StarlarkThread.BulkStepCost((long)isoStr.Length + pat.Length));

        var parsed = ParseIso(fnName, isoStr);
        var dt = parsed.Civil;

        var sb = new StringBuilder(Math.Min(pat.Length + 8, 256));
        var pi = 0;
        long chargedChars = 0;

        void CommitOutput()
        {
            var delta = sb.Length - chargedChars;
            if (delta > 0)
            {
                thread.ChargeAlloc(delta * 2, fnName);
                chargedChars = sb.Length;
            }
        }

        while (pi < pat.Length)
        {
            var ch = pat[pi];
            if (ch == '\'')
            {
                sb.Append(ReadQuotedLiteral(pat, ref pi, fnName, thread));
                CommitOutput();
                continue;
            }

            if (IsAsciiLetter(ch))
            {
                var runEnd = pi + 1;
                while (runEnd < pat.Length && pat[runEnd] == ch)
                    runEnd++;

                var token = pat.AsSpan(pi, runEnd - pi);
                pi = runEnd;

                switch (token)
                {
                    case "YYYY":
                        sb.Append(dt.Year.ToString("D4", CultureInfo.InvariantCulture));
                        break;
                    case "YY":
                        sb.Append((dt.Year % 100).ToString("D2", CultureInfo.InvariantCulture));
                        break;
                    case "GGGG":
                        sb.Append(ISOWeek.GetYear(dt).ToString("D4", CultureInfo.InvariantCulture));
                        break;
                    case "GG":
                        sb.Append((ISOWeek.GetYear(dt) % 100).ToString("D2", CultureInfo.InvariantCulture));
                        break;
                    case "MM":
                        sb.Append(dt.Month.ToString("D2", CultureInfo.InvariantCulture));
                        break;
                    case "M":
                        sb.Append(dt.Month.ToString(CultureInfo.InvariantCulture));
                        break;
                    case "DDD":
                        sb.Append(dt.DayOfYear.ToString("D3", CultureInfo.InvariantCulture));
                        break;
                    case "DD":
                        sb.Append(dt.Day.ToString("D2", CultureInfo.InvariantCulture));
                        break;
                    case "D":
                        sb.Append(dt.Day.ToString(CultureInfo.InvariantCulture));
                        break;
                    case "WW":
                        sb.Append(ISOWeek.GetWeekOfYear(dt).ToString("D2", CultureInfo.InvariantCulture));
                        break;
                    case "E":
                        sb.Append(ToIsoDayOfWeek(dt.DayOfWeek).ToString(CultureInfo.InvariantCulture));
                        break;
                    case "HH":
                        sb.Append(dt.Hour.ToString("D2", CultureInfo.InvariantCulture));
                        break;
                    case "H":
                        sb.Append(dt.Hour.ToString(CultureInfo.InvariantCulture));
                        break;
                    case "mm":
                        sb.Append(dt.Minute.ToString("D2", CultureInfo.InvariantCulture));
                        break;
                    case "ss":
                        sb.Append(dt.Second.ToString("D2", CultureInfo.InvariantCulture));
                        break;
                    case "MMMM" or "MMM" or "dddd" or "ddd" or "EEEE" or "EEE":
                        throw new StarlarkEvalException(
                            $"{fnName}: locale-dependent token \"{token}\" is not supported; use numeric tokens only");
                    default:
                        throw new StarlarkEvalException(
                            $"{fnName}: unrecognized pattern token \"{token}\" (quote literal text with '...')");
                }

                CommitOutput();
                continue;
            }

            sb.Append(ch);
            pi++;
            CommitOutput();
        }

        if (sb.Length == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBaseBytes, fnName);
        return StarlarkString.Of(sb.ToString());
    }

    // -----------------------------------------------------------------------
    // date_add(iso, years=0, months=0, days=0, hours=0, minutes=0, seconds=0)
    // -----------------------------------------------------------------------
    public static IStarlarkValue DateAdd(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DateAddSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DateAddSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 7)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 7");

        string? isoStr = null;
        var years = 0;
        var months = 0;
        var days = 0;
        var hours = 0;
        var minutes = 0;
        var seconds = 0;
        var assignedMask = 0;

        if (args.Length >= 1)
        {
            assignedMask |= 1 << 0;
            isoStr = Unpack.ExpectString(fnName, "iso", args[0]);
            if (args.Length >= 2) { assignedMask |= 1 << 1; years = Unpack.ExpectInt32(fnName, "years", args[1]); }
            if (args.Length >= 3) { assignedMask |= 1 << 2; months = Unpack.ExpectInt32(fnName, "months", args[2]); }
            if (args.Length >= 4) { assignedMask |= 1 << 3; days = Unpack.ExpectInt32(fnName, "days", args[3]); }
            if (args.Length >= 5) { assignedMask |= 1 << 4; hours = Unpack.ExpectInt32(fnName, "hours", args[4]); }
            if (args.Length >= 6) { assignedMask |= 1 << 5; minutes = Unpack.ExpectInt32(fnName, "minutes", args[5]); }
            if (args.Length == 7) { assignedMask |= 1 << 6; seconds = Unpack.ExpectInt32(fnName, "seconds", args[6]); }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            switch (k)
            {
                case "iso":
                    if ((assignedMask & (1 << 0)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument iso");
                    assignedMask |= 1 << 0;
                    isoStr = Unpack.ExpectString(fnName, "iso", v);
                    break;
                case "years":
                    if ((assignedMask & (1 << 1)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument years");
                    assignedMask |= 1 << 1;
                    years = Unpack.ExpectInt32(fnName, "years", v);
                    break;
                case "months":
                    if ((assignedMask & (1 << 2)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument months");
                    assignedMask |= 1 << 2;
                    months = Unpack.ExpectInt32(fnName, "months", v);
                    break;
                case "days":
                    if ((assignedMask & (1 << 3)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument days");
                    assignedMask |= 1 << 3;
                    days = Unpack.ExpectInt32(fnName, "days", v);
                    break;
                case "hours":
                    if ((assignedMask & (1 << 4)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument hours");
                    assignedMask |= 1 << 4;
                    hours = Unpack.ExpectInt32(fnName, "hours", v);
                    break;
                case "minutes":
                    if ((assignedMask & (1 << 5)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument minutes");
                    assignedMask |= 1 << 5;
                    minutes = Unpack.ExpectInt32(fnName, "minutes", v);
                    break;
                case "seconds":
                    if ((assignedMask & (1 << 6)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument seconds");
                    assignedMask |= 1 << 6;
                    seconds = Unpack.ExpectInt32(fnName, "seconds", v);
                    break;
                default:
                    throw Unpack.UnexpectedKwarg(fnName, k, DateAddParams);
            }
        }

        if ((assignedMask & 1) == 0)
            throw new StarlarkEvalException($"{fnName}: missing argument for iso");

        thread.Step(StarlarkThread.BulkStepCost(isoStr!.Length));

        var parsed = ParseIso(fnName, isoStr);
        var dt = parsed.Civil;

        var zeroBasedMonth = (long)(dt.Year - 1) * 12L + (dt.Month - 1) + (long)years * 12L + months;
        var yearOffset = Math.DivRem(zeroBasedMonth, 12L, out var newMonth0);
        if (newMonth0 < 0)
        {
            newMonth0 += 12L;
            yearOffset--;
        }

        var newYearLong = yearOffset + 1L;
        if (newYearLong is < 1 or > 9999)
            throw new StarlarkEvalException($"{fnName}: resulting year {newYearLong} out of range [0001..9999]");

        var newYear = (int)newYearLong;
        var newMonth = (int)newMonth0 + 1;
        var newDay = Math.Min(dt.Day, DateTime.DaysInMonth(newYear, newMonth));
        var stepped = new DateTime(newYear, newMonth, newDay, dt.Hour, dt.Minute, dt.Second, DateTimeKind.Unspecified);

        long deltaSeconds;
        long newTicks;
        try
        {
            deltaSeconds = checked(
                (long)days * 86_400L +
                (long)hours * 3_600L +
                (long)minutes * 60L +
                seconds);
            newTicks = checked(stepped.Ticks + deltaSeconds * TimeSpan.TicksPerSecond);
        }
        catch (OverflowException)
        {
            throw new StarlarkEvalException($"{fnName}: resulting date out of range [0001..9999]");
        }

        if (newTicks < DateTime.MinValue.Ticks || newTicks > DateTime.MaxValue.Ticks)
            throw new StarlarkEvalException($"{fnName}: resulting date out of range [0001..9999]");

        var resultDt = new DateTime(newTicks, DateTimeKind.Unspecified);
        var emitTime = parsed.HasTime || hours != 0 || minutes != 0 || seconds != 0;

        var formatted = emitTime
            ? FormatIsoDateTime(resultDt, parsed.HasOffset, parsed.IsZulu, parsed.Offset)
            : FormatIsoDate(resultDt);
        thread.ChargeAlloc(AllocCost.StringBytes(formatted.Length), fnName);
        return StarlarkString.Of(formatted);
    }

    /// <summary>
    /// Returns the whole-unit signed difference <c>iso_a - iso_b</c> as an <c>int</c> (truncated toward zero).
    /// <para>
    /// <b>Offset &amp; civil-date semantics:</b> When both inputs are timestamps (<c>YYYY-MM-DDTHH:mm:ss...</c>),
    /// they must either both include an explicit UTC offset (<c>Z</c> or <c>±HH:mm</c>) or both be naive civil
    /// datetimes; mixing an offset-aware timestamp with a naive timestamp raises an evaluation error.
    /// When either input is a date-only string (<c>YYYY-MM-DD</c>), comparison is performed on civil calendar
    /// coordinates (<c>00:00:00</c> for date-only values) so shelf-life checks like <c>date_diff(exp_date, date_now())</c>
    /// compare against the timestamp's civil date/time directly.
    /// </para>
    /// </summary>
    public static IStarlarkValue DateDiff(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DateDiffSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DateDiffSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (args.Length > 3)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want at most 3");

        string? isoA = null;
        string? isoB = null;
        var unit = "days";
        var assignedMask = 0;

        if (args.Length >= 1)
        {
            assignedMask |= 1 << 0;
            isoA = Unpack.ExpectString(fnName, "iso_a", args[0]);
            if (args.Length >= 2)
            {
                assignedMask |= 1 << 1;
                isoB = Unpack.ExpectString(fnName, "iso_b", args[1]);
                if (args.Length == 3)
                {
                    assignedMask |= 1 << 2;
                    unit = Unpack.ExpectString(fnName, "unit", args[2]);
                }
            }
        }

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            switch (k)
            {
                case "iso_a":
                    if ((assignedMask & (1 << 0)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument iso_a");
                    assignedMask |= 1 << 0;
                    isoA = Unpack.ExpectString(fnName, "iso_a", v);
                    break;
                case "iso_b":
                    if ((assignedMask & (1 << 1)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument iso_b");
                    assignedMask |= 1 << 1;
                    isoB = Unpack.ExpectString(fnName, "iso_b", v);
                    break;
                case "unit":
                    if ((assignedMask & (1 << 2)) != 0)
                        throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument unit");
                    assignedMask |= 1 << 2;
                    unit = Unpack.ExpectString(fnName, "unit", v);
                    break;
                default:
                    throw Unpack.UnexpectedKwarg(fnName, k, DateDiffParams);
            }
        }

        if ((assignedMask & (1 << 0)) == 0)
            throw new StarlarkEvalException($"{fnName}: missing argument for iso_a");
        if ((assignedMask & (1 << 1)) == 0)
            throw new StarlarkEvalException($"{fnName}: missing argument for iso_b");

        thread.Step(StarlarkThread.BulkStepCost((long)isoA!.Length + isoB!.Length));

        var a = ParseIso(fnName, isoA);
        var bVal = ParseIso(fnName, isoB);

        if (a.HasTime && bVal.HasTime && a.HasOffset != bVal.HasOffset)
        {
            throw new StarlarkEvalException(
                $"{fnName}: cannot compare offset-aware and offset-naive timestamps (\"{isoA}\" vs \"{isoB}\")");
        }

        long diffTicks;
        if (a.HasOffset && bVal.HasOffset)
            diffTicks = (a.Civil.Ticks - a.Offset.Ticks) - (bVal.Civil.Ticks - bVal.Offset.Ticks);
        else
            diffTicks = a.Civil.Ticks - bVal.Civil.Ticks;

        var diffSeconds = diffTicks / TimeSpan.TicksPerSecond;

        var result = unit switch
        {
            "seconds" => diffSeconds,
            "minutes" => diffSeconds / 60L,
            "hours" => diffSeconds / 3_600L,
            "days" => diffSeconds / 86_400L,
            _ => throw new StarlarkEvalException(
                $"{fnName}: unknown unit \"{unit}\" (want days, hours, minutes, or seconds)"),
        };

        return StarlarkEval.CheckIntLimit(thread, StarlarkInt.Of(result));
    }

    // -----------------------------------------------------------------------
    // ISO-8601 Parser, Formatter, and Token Helpers
    // -----------------------------------------------------------------------

    private readonly record struct ParsedIso(
        DateTime Civil,
        bool HasTime,
        bool HasOffset,
        bool IsZulu,
        TimeSpan Offset);

    private static ParsedIso ParseIso(string fnName, string s)
    {
        void Fail() => throw new StarlarkEvalException($"{fnName}: invalid ISO-8601 date/time \"{s}\"");

        var i = 0;
        var year = ReadFixedDigits(s, ref i, 4, _ => Fail());
        if (i >= s.Length || s[i++] != '-') Fail();
        var month = ReadFixedDigits(s, ref i, 2, _ => Fail());
        if (i >= s.Length || s[i++] != '-') Fail();
        var day = ReadFixedDigits(s, ref i, 2, _ => Fail());

        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            Fail();

        if (i == s.Length)
        {
            return new ParsedIso(
                new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified),
                HasTime: false,
                HasOffset: false,
                IsZulu: false,
                Offset: TimeSpan.Zero);
        }

        if (s[i] != 'T')
            Fail();
        i++;

        var hour = ReadFixedDigits(s, ref i, 2, _ => Fail());
        if (i >= s.Length || s[i++] != ':') Fail();
        var minute = ReadFixedDigits(s, ref i, 2, _ => Fail());
        if (i >= s.Length || s[i++] != ':') Fail();
        var second = ReadFixedDigits(s, ref i, 2, _ => Fail());

        if (hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
            Fail();

        // Accept optional fractional seconds on input (normalized to whole seconds).
        if (i < s.Length && s[i] == '.')
        {
            i++;
            var fracStart = i;
            while (i < s.Length && s[i] is >= '0' and <= '9')
                i++;
            if (i == fracStart)
                Fail();
        }

        var hasOffset = false;
        var isZulu = false;
        var offset = TimeSpan.Zero;

        if (i < s.Length)
        {
            if (s[i] == 'Z')
            {
                i++;
                hasOffset = true;
                isZulu = true;
            }
            else if (s[i] is '+' or '-')
            {
                var sign = s[i++] == '-' ? -1 : 1;
                var offH = ReadFixedDigits(s, ref i, 2, _ => Fail());
                if (i >= s.Length || s[i++] != ':') Fail();
                var offM = ReadFixedDigits(s, ref i, 2, _ => Fail());
                if (offH is < 0 or > 23 || offM is < 0 or > 59)
                    Fail();

                hasOffset = true;
                offset = new TimeSpan(sign * offH, sign * offM, 0);
            }
            else
            {
                Fail();
            }
        }

        if (i != s.Length)
            Fail();

        return new ParsedIso(
            new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified),
            HasTime: true,
            HasOffset: hasOffset,
            IsZulu: isZulu,
            Offset: offset);
    }

    private static int PivotTwoDigitYear(int yy) => yy >= 69 ? 1900 + yy : 2000 + yy;

    private static int ToIsoDayOfWeek(DayOfWeek dow) =>
        dow == DayOfWeek.Sunday ? 7 : (int)dow;

    private static DayOfWeek FromIsoDayOfWeek(int isoDow) =>
        isoDow == 7 ? DayOfWeek.Sunday : (DayOfWeek)isoDow;

    private static string FormatIsoDate(DateTime dt) =>
        $"{dt.Year:D4}-{dt.Month:D2}-{dt.Day:D2}";

    private static string FormatIsoDateTime(DateTime dt, bool hasOffset, bool isZulu, TimeSpan offset)
    {
        var core = $"{dt.Year:D4}-{dt.Month:D2}-{dt.Day:D2}T{dt.Hour:D2}:{dt.Minute:D2}:{dt.Second:D2}";
        if (!hasOffset)
            return core;
        if (isZulu)
            return core + "Z";

        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return $"{core}{sign}{abs.Hours:D2}:{abs.Minutes:D2}";
    }

    private static int ReadFixedDigits(string s, ref int index, int length, Action<string> fail)
    {
        if (index + length > s.Length)
        {
            fail($"expected {length} digits at position {index}");
            return 0;
        }

        var value = 0;
        for (var k = 0; k < length; k++)
        {
            var ch = s[index + k];
            if (ch is < '0' or > '9')
            {
                fail($"expected digit at position {index + k}");
                return 0;
            }
            value = value * 10 + (ch - '0');
        }

        index += length;
        return value;
    }

    private static int ReadVarDigits(string s, ref int index, int minLen, int maxLen, Action<string> fail)
    {
        var start = index;
        var value = 0;
        while (index < s.Length && index - start < maxLen && s[index] is >= '0' and <= '9')
        {
            value = value * 10 + (s[index] - '0');
            index++;
        }

        if (index - start < minLen)
        {
            fail($"expected {minLen}..{maxLen} digits at position {start}");
            return 0;
        }

        return value;
    }

    private static string ReadQuotedLiteral(string pattern, ref int index, string fnName, StarlarkThread? thread)
    {
        index++; // consume opening '\''
        // Standalone '' outside a quoted span escapes a single literal apostrophe (LDML / SimpleDateFormat).
        if (index < pattern.Length && pattern[index] == '\'')
        {
            index++;
            return "'";
        }

        var sb = new StringBuilder();
        while (index < pattern.Length)
        {
            var ch = pattern[index++];
            if (ch == '\'')
            {
                if (index < pattern.Length && pattern[index] == '\'')
                {
                    sb.Append('\'');
                    thread?.CheckAlloc((long)sb.Length * 2, fnName);
                    index++;
                    continue;
                }
                return sb.ToString();
            }
            sb.Append(ch);
            thread?.CheckAlloc((long)sb.Length * 2, fnName);
        }

        throw new StarlarkEvalException($"{fnName}: unterminated quoted literal in pattern \"{pattern}\"");
    }

    private static bool IsAsciiLetter(char ch) =>
        ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
}