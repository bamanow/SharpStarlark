using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using SharpStarlark.Runtime;

namespace SharpStarlark.Lib;

/// <summary>
/// Pure managed, deterministic, AOT/WASM-ready RFC 4180 CSV/TSV helpers:
/// <c>csv_read_all</c>, <c>csv_write_all</c>, <c>csv_read_row</c>,
/// <c>csv_write_row</c>, <c>csv_read_dicts</c>, and <c>csv_write_dicts</c>.
/// </summary>
public static class CsvBuiltins
{
    /// <summary>
    /// Loadable <c>csv</c> module exposing all helpers as attributes (e.g. <c>csv.csv_read_all(...)</c>).
    /// </summary>
    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule("csv", CreateDictionary());
        module.Freeze();
        return module;
    }

    /// <summary>
    /// Registers all CSV helpers directly into a predeclared <see cref="StringDict"/>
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
        ["csv_read_all"] = new StarlarkBuiltin("csv_read_all", ReadAll),
        ["csv_write_all"] = new StarlarkBuiltin("csv_write_all", WriteAll),
        ["csv_read_row"] = new StarlarkBuiltin("csv_read_row", ReadRow),
        ["csv_write_row"] = new StarlarkBuiltin("csv_write_row", WriteRow),
        ["csv_read_dicts"] = new StarlarkBuiltin("csv_read_dicts", ReadDicts),
        ["csv_write_dicts"] = new StarlarkBuiltin("csv_write_dicts", WriteDicts),
    };

    // -----------------------------------------------------------------------
    // csv_read_all(source, comma=",", comment="", lazy_quotes=False,
    //              trim_leading_space=False, fields_per_record=0, skip=0)
    // -----------------------------------------------------------------------

    public static IStarlarkValue ReadAll(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var source = new ArgBox<string>();
        var commaBox = new ArgBox<string>(",");
        var commentBox = new ArgBox<string>("");
        var lazyQuotes = new ArgBox<bool>(false);
        var trimLeadingSpace = new ArgBox<bool>(false);
        var fieldsPerRecord = new ArgBox<int>(0);
        var skip = new ArgBox<int>(0);

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("source", source),
            ("comma?", commaBox),
            ("comment?", commentBox),
            ("lazy_quotes?", lazyQuotes),
            ("trim_leading_space?", trimLeadingSpace),
            ("fields_per_record?", fieldsPerRecord),
            ("skip?", skip));

        var comma = ParseDelimiter(commaBox.Value, "comma");
        var comment = ParseOptionalComment(commentBox.Value, comma);

        if (skip.Value < 0)
            throw new StarlarkEvalException("csv: skip cannot be negative");

        var reader = new CsvReader(
            thread,
            b.Name,
            source.Value,
            comma,
            comment,
            lazyQuotes.Value,
            trimLeadingSpace.Value,
            fieldsPerRecord.Value);

        thread.ChargeAlloc(AllocCost.ListBaseBytes, b.Name);
        var rows = new List<IStarlarkValue>();
        var skipped = 0;

        while (true)
        {
            var skipping = skipped < skip.Value;
            if (!reader.TryReadRecord(validateFieldCount: !skipping, collectFields: !skipping, out var record))
                break;

            if (skipping)
            {
                skipped++;
                continue;
            }

            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.ListBaseBytes, b.Name);
            var rowElems = new List<IStarlarkValue>(record.Count);
            foreach (var field in record)
            {
                var fieldCost = field.Length == 0
                    ? AllocCost.RefSlotBytes
                    : AllocCost.SaturatingAdd(
                        AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                        (long)field.Length * 2);
                thread.ChargeAlloc(fieldCost, b.Name);
                rowElems.Add(StarlarkString.Of(field));
            }
            rows.Add(StarlarkList.FromOwned(rowElems));
        }

        return StarlarkList.FromOwned(rows);
    }

    // -----------------------------------------------------------------------
    // csv_write_all(source, comma=",")
    // -----------------------------------------------------------------------

    public static IStarlarkValue WriteAll(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var source = new ArgBox<IIterable>();
        var commaBox = new ArgBox<string>(",");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("source", source),
            ("comma?", commaBox));

        var comma = ParseDelimiter(commaBox.Value, "comma");
        var commaStr = comma.ToString();
        var sb = new StringBuilder();

        using var rowIter = source.Value.Iterate();
        var rowIndex = 0;
        var cellStrings = new List<string>();

        while (rowIter.Next(out var rowVal))
        {
            thread.Step();

            if (rowVal is not IIterable rowIterable)
                throw new StarlarkEvalException($"{b.Name}: row {rowIndex} is not iterable: {rowVal.TypeName}");

            CollectRowCells(thread, b.Name, rowIterable, cellStrings);
            WriteRowFields(thread, b.Name, sb, cellStrings, comma, commaStr);

            thread.ChargeAlloc(2, b.Name);
            sb.Append('\n');
            rowIndex++;
        }

        if (sb.Length == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBaseBytes, b.Name);
        return StarlarkString.Of(sb.ToString());
    }

    // -----------------------------------------------------------------------
    // csv_read_row(line, comma=",", lazy_quotes=False, trim_leading_space=False)
    // -----------------------------------------------------------------------

    public static IStarlarkValue ReadRow(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var line = new ArgBox<string>();
        var commaBox = new ArgBox<string>(",");
        var lazyQuotes = new ArgBox<bool>(false);
        var trimLeadingSpace = new ArgBox<bool>(false);

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("line", line),
            ("comma?", commaBox),
            ("lazy_quotes?", lazyQuotes),
            ("trim_leading_space?", trimLeadingSpace));

        var comma = ParseDelimiter(commaBox.Value, "comma");

        var reader = new CsvReader(
            thread,
            b.Name,
            line.Value,
            comma,
            comment: null,
            lazyQuotes.Value,
            trimLeadingSpace.Value,
            fieldsPerRecord: -1);

        thread.ChargeAlloc(AllocCost.ListBaseBytes, b.Name);
        if (!reader.TryReadRecord(validateFieldCount: false, collectFields: true, out var record))
            return new StarlarkList();

        if (reader.TryReadRecord(validateFieldCount: false, collectFields: false, out _))
            throw new StarlarkEvalException($"{b.Name}: input contains more than one CSV record");

        var rowElems = new List<IStarlarkValue>(record.Count);
        foreach (var field in record)
        {
            var fieldCost = field.Length == 0
                ? AllocCost.RefSlotBytes
                : AllocCost.SaturatingAdd(
                    AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                    (long)field.Length * 2);
            thread.ChargeAlloc(fieldCost, b.Name);
            rowElems.Add(StarlarkString.Of(field));
        }

        return StarlarkList.FromOwned(rowElems);
    }

    // -----------------------------------------------------------------------
    // csv_write_row(row, comma=",")
    // -----------------------------------------------------------------------

    public static IStarlarkValue WriteRow(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var row = new ArgBox<IIterable>();
        var commaBox = new ArgBox<string>(",");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("row", row),
            ("comma?", commaBox));

        var comma = ParseDelimiter(commaBox.Value, "comma");
        var commaStr = comma.ToString();
        var cellStrings = new List<string>();
        CollectRowCells(thread, b.Name, row.Value, cellStrings);

        if (cellStrings.Count == 0)
            return StarlarkString.Empty;

        var sb = new StringBuilder();
        WriteRowFields(thread, b.Name, sb, cellStrings, comma, commaStr);

        if (sb.Length == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBaseBytes, b.Name);
        return StarlarkString.Of(sb.ToString());
    }

    // -----------------------------------------------------------------------
    // csv_read_dicts(source, headers=None, comma=",", comment="",
    //                lazy_quotes=False, trim_leading_space=False, skip=0)
    // -----------------------------------------------------------------------

    public static IStarlarkValue ReadDicts(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var source = new ArgBox<string>();
        var headersBox = new ArgBox<IIterable?>();
        var commaBox = new ArgBox<string>(",");
        var commentBox = new ArgBox<string>("");
        var lazyQuotes = new ArgBox<bool>(false);
        var trimLeadingSpace = new ArgBox<bool>(false);
        var skip = new ArgBox<int>(0);

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("source", source),
            ("headers??", headersBox),
            ("comma?", commaBox),
            ("comment?", commentBox),
            ("lazy_quotes?", lazyQuotes),
            ("trim_leading_space?", trimLeadingSpace),
            ("skip?", skip));

        var comma = ParseDelimiter(commaBox.Value, "comma");
        var comment = ParseOptionalComment(commentBox.Value, comma);

        if (skip.Value < 0)
            throw new StarlarkEvalException("csv: skip cannot be negative");

        StarlarkString[]? headerKeys = null;
        var fieldsPerRecord = 0;

        if (headersBox.Value is not null)
        {
            headerKeys = CollectHeaderKeys(thread, b.Name, headersBox.Value);
            if (headerKeys.Length == 0)
                throw new StarlarkEvalException($"{b.Name}: headers must not be empty");
            fieldsPerRecord = headerKeys.Length;
        }

        var reader = new CsvReader(
            thread,
            b.Name,
            source.Value,
            comma,
            comment,
            lazyQuotes.Value,
            trimLeadingSpace.Value,
            fieldsPerRecord);

        thread.ChargeAlloc(AllocCost.ListBaseBytes, b.Name);
        var rows = new List<IStarlarkValue>();
        var skipped = 0;

        while (true)
        {
            var skipping = skipped < skip.Value;
            if (!reader.TryReadRecord(validateFieldCount: !skipping, collectFields: !skipping, out var record))
                break;

            if (skipping)
            {
                skipped++;
                continue;
            }

            if (headerKeys is null)
            {
                headerKeys = new StarlarkString[record.Count];
                for (var i = 0; i < record.Count; i++)
                {
                    var name = record[i];
                    if (name.Length > 0)
                        thread.ChargeAlloc(AllocCost.SaturatingAdd(AllocCost.StringBaseBytes, (long)name.Length * 2), b.Name);
                    headerKeys[i] = StarlarkString.Of(name);
                }
                continue;
            }

            thread.ChargeAlloc(AllocCost.RefSlotBytes + AllocCost.HashTableBaseBytes, b.Name);
            var dict = new StarlarkDict(headerKeys.Length);
            for (var i = 0; i < record.Count; i++)
            {
                var field = record[i];
                if (field.Length > 0)
                    thread.ChargeAlloc(AllocCost.SaturatingAdd(AllocCost.StringBaseBytes, (long)field.Length * 2), b.Name);
                dict.SetKey(headerKeys[i], StarlarkString.Of(field), thread, b.Name);
            }
            rows.Add(dict);
        }

        return StarlarkList.FromOwned(rows);
    }

    // -----------------------------------------------------------------------
    // csv_write_dicts(source, headers, comma=",", write_header=True, missing="")
    // -----------------------------------------------------------------------

    public static IStarlarkValue WriteDicts(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var source = new ArgBox<IIterable>();
        var headersBox = new ArgBox<IIterable>();
        var commaBox = new ArgBox<string>(",");
        var writeHeader = new ArgBox<bool>(true);
        var missing = new ArgBox<string>("");

        Unpack.Args(
            b.Name,
            args,
            kwargs,
            ("source", source),
            ("headers", headersBox),
            ("comma?", commaBox),
            ("write_header?", writeHeader),
            ("missing?", missing));

        var comma = ParseDelimiter(commaBox.Value, "comma");
        var commaStr = comma.ToString();
        var headerKeys = CollectHeaderKeys(thread, b.Name, headersBox.Value);
        if (headerKeys.Length == 0)
            throw new StarlarkEvalException($"{b.Name}: headers must not be empty");

        var sb = new StringBuilder();
        var cellStrings = new List<string>(headerKeys.Length);

        if (writeHeader.Value)
        {
            for (var i = 0; i < headerKeys.Length; i++)
                cellStrings.Add(headerKeys[i].Value);

            WriteRowFields(thread, b.Name, sb, cellStrings, comma, commaStr);
            thread.ChargeAlloc(2, b.Name);
            sb.Append('\n');
        }

        using var rowIter = source.Value.Iterate();
        var rowIndex = 0;

        while (rowIter.Next(out var rowVal))
        {
            thread.Step();

            if (rowVal is not IMapping rowMapping)
                throw new StarlarkEvalException($"{b.Name}: row {rowIndex} is not a mapping: {rowVal.TypeName}");

            cellStrings.Clear();
            long pendingRowBytes = 0;
            var starDict = rowMapping as StarlarkDict;

            for (var i = 0; i < headerKeys.Length; i++)
            {
                thread.Step();
                var found = starDict is not null
                    ? starDict.Ht.TryLookup(headerKeys[i], out var cellVal, thread)
                    : rowMapping.TryGet(headerKeys[i], out cellVal);

                var cellStr = found
                    ? (cellVal is StarlarkString s ? s.Value : StarlarkValueOps.ToString(cellVal, thread))
                    : missing.Value;

                pendingRowBytes = AllocCost.SaturatingAdd(
                    pendingRowBytes,
                    AllocCost.SaturatingAdd(AllocCost.RefSlotBytes, (long)cellStr.Length * 2));
                thread.CheckAlloc(pendingRowBytes, b.Name);
                cellStrings.Add(cellStr);
            }

            WriteRowFields(thread, b.Name, sb, cellStrings, comma, commaStr);
            thread.ChargeAlloc(2, b.Name);
            sb.Append('\n');
            rowIndex++;
        }

        if (sb.Length == 0)
            return StarlarkString.Empty;

        thread.ChargeAlloc(AllocCost.StringBaseBytes, b.Name);
        return StarlarkString.Of(sb.ToString());
    }

    // -----------------------------------------------------------------------
    // Delimiter & Writer Helpers
    // -----------------------------------------------------------------------

    private static Rune ParseDelimiter(string raw, string paramName)
    {
        if (raw.Length == 0 ||
            Rune.DecodeFromUtf16(raw, out var rune, out var consumed) != OperationStatus.Done ||
            consumed != raw.Length ||
            rune.Value is 0 or '"' or '\r' or '\n' or 0xFFFD)
        {
            throw new StarlarkEvalException($"csv: invalid {paramName} delimiter");
        }

        return rune;
    }

    private static Rune? ParseOptionalComment(string raw, Rune comma)
    {
        if (raw.Length == 0)
            return null;

        var c = ParseDelimiter(raw, "comment");
        if (c == comma)
            throw new StarlarkEvalException("csv: invalid field or comment delimiter");
        return c;
    }

    private static StarlarkString[] CollectHeaderKeys(StarlarkThread thread, string fnName, IIterable headers)
    {
        var keys = new List<StarlarkString>();
        using var iter = headers.Iterate();
        while (iter.Next(out var item))
        {
            thread.Step();
            if (item is not StarlarkString hs)
                throw new StarlarkEvalException($"{fnName}: headers must contain strings, got {item.TypeName}");
            thread.ChargeAlloc(AllocCost.RefSlotBytes, fnName);
            keys.Add(hs);
        }
        return [.. keys];
    }

    private static void CollectRowCells(
        StarlarkThread thread, string fnName, IIterable rowIterable, List<string> cellStrings)
    {
        cellStrings.Clear();
        long pendingRowBytes = 0;
        using var cellIter = rowIterable.Iterate();
        while (cellIter.Next(out var cellVal))
        {
            thread.Step();
            var cellStr = cellVal is StarlarkString s ? s.Value : StarlarkValueOps.ToString(cellVal, thread);
            pendingRowBytes = AllocCost.SaturatingAdd(
                pendingRowBytes,
                AllocCost.SaturatingAdd(AllocCost.RefSlotBytes, (long)cellStr.Length * 2));
            thread.CheckAlloc(pendingRowBytes, fnName);
            cellStrings.Add(cellStr);
        }
    }

    private static void WriteRowFields(
        StarlarkThread thread,
        string fnName,
        StringBuilder sb,
        List<string> cellStrings,
        Rune comma,
        string commaStr)
    {
        for (var i = 0; i < cellStrings.Count; i++)
        {
            if (i > 0)
            {
                thread.ChargeAlloc((long)commaStr.Length * 2, fnName);
                sb.Append(commaStr);
            }

            WriteField(
                thread,
                fnName,
                sb,
                cellStrings[i],
                comma,
                isSingleEmptyField: cellStrings.Count == 1 && cellStrings[i].Length == 0);
        }
    }

    private static void WriteField(
        StarlarkThread thread,
        string fnName,
        StringBuilder sb,
        string field,
        Rune comma,
        bool isSingleEmptyField)
    {
        if (!FieldNeedsQuotes(field, comma, isSingleEmptyField))
        {
            if (field.Length > 0)
            {
                thread.Step(StarlarkThread.BulkStepCost(field.Length));
                thread.ChargeAlloc((long)field.Length * 2, fnName);
                sb.Append(field);
            }
            return;
        }

        thread.Step(StarlarkThread.BulkStepCost(field.Length));
        thread.ChargeAlloc(2, fnName);
        sb.Append('"');
        var span = field.AsSpan();
        while (!span.IsEmpty)
        {
            var quoteIdx = span.IndexOf('"');
            if (quoteIdx < 0)
            {
                thread.ChargeAlloc((long)span.Length * 2, fnName);
                sb.Append(span);
                break;
            }

            thread.ChargeAlloc(((long)quoteIdx + 2) * 2, fnName);
            sb.Append(span[..quoteIdx]);
            sb.Append("\"\"");
            span = span[(quoteIdx + 1)..];
        }
        thread.ChargeAlloc(2, fnName);
        sb.Append('"');
    }

    private static bool FieldNeedsQuotes(string field, Rune comma, bool isSingleEmptyField)
    {
        if (field.Length == 0)
            return isSingleEmptyField;

        var first = true;
        foreach (var r in field.EnumerateRunes())
        {
            if (first)
            {
                first = false;
                if (Rune.IsWhiteSpace(r))
                    return true;
            }

            if (r == comma || r.Value is '"' or '\r' or '\n')
                return true;
        }

        return false;
    }

    // -----------------------------------------------------------------------
    // RFC 4180 State-Machine Reader
    // -----------------------------------------------------------------------

    private sealed class CsvReader(
        StarlarkThread thread,
        string fnName,
        string src,
        Rune comma,
        Rune? comment,
        bool lazyQuotes,
        bool trimLeadingSpace,
        int fieldsPerRecord)
    {
        private static readonly List<string> EmptyRecord = [];

        private readonly StarlarkThread _thread = thread;
        private readonly string _fnName = fnName;
        private readonly string _src = src;
        private readonly Rune _comma = comma;
        private readonly Rune? _comment = comment;
        private readonly bool _lazyQuotes = lazyQuotes;
        private readonly bool _trimLeadingSpace = trimLeadingSpace;

        private StringBuilder? _fieldBuf;
        private int _pos;
        private int _numLine;
        private int _expectedFields = fieldsPerRecord;
        private bool _hasExpectedFields = fieldsPerRecord > 0;

        /// <summary>
        /// Reads the next physical line (stripping trailing \r\n or \n) and advances _numLine.
        /// Returns false at EOF when no characters remain.
        /// </summary>
        private bool TryReadLine(out ReadOnlySpan<char> line)
        {
            if (_pos >= _src.Length)
            {
                line = default;
                return false;
            }

            _numLine++;

            var start = _pos;
            var nlIdx = _src.IndexOf('\n', start);
            if (nlIdx < 0)
            {
                _pos = _src.Length;
                line = _src.AsSpan(start);
                _thread.Step(StarlarkThread.BulkStepCost(line.Length));
                return true;
            }

            _pos = nlIdx + 1;
            var end = nlIdx;
            if (end > start && _src[end - 1] == '\r')
                end--;

            line = _src.AsSpan(start, end - start);
            _thread.Step(StarlarkThread.BulkStepCost(line.Length));
            return true;
        }

        public bool TryReadRecord(bool validateFieldCount, bool collectFields, out List<string> record)
        {
            record = EmptyRecord;
            ReadOnlySpan<char> line;

            // Skip empty lines and comment lines before the start of a record.
            while (true)
            {
                if (!TryReadLine(out line))
                    return false;

                if (line.IsEmpty)
                    continue;

                if (_comment.HasValue &&
                    Rune.DecodeFromUtf16(line, out var firstRune, out _) == OperationStatus.Done &&
                    firstRune == _comment.Value)
                {
                    continue;
                }

                break;
            }

            if (collectFields)
                record = [];

            var recordLine = _numLine;
            var col = 1; // 1-based rune column in current physical line
            var fieldCount = 0;
            long recordBytes = AllocCost.RefSlotBytes + AllocCost.ListBaseBytes;
            if (collectFields)
                _thread.CheckAlloc(recordBytes, _fnName);

            while (true)
            {
                _thread.Step();
                var fieldLine = _numLine;

                if (_trimLeadingSpace)
                {
                    while (!line.IsEmpty &&
                           Rune.DecodeFromUtf16(line, out var ws, out var wsLen) == OperationStatus.Done &&
                           Rune.IsWhiteSpace(ws))
                    {
                        line = line[wsLen..];
                        col++;
                    }
                }

                // Unquoted field
                if (line.IsEmpty || line[0] != '"')
                {
                    var idx = 0;
                    var fieldCol = col;
                    while (idx < line.Length)
                    {
                        Rune.DecodeFromUtf16(line[idx..], out var r, out var len);
                        if (r == _comma)
                            break;

                        if (!_lazyQuotes && r.Value == '"')
                            throw ParseError(fieldLine, fieldCol, "bare \" in non-quoted-field");

                        idx += len;
                        fieldCol++;
                    }

                    if (collectFields)
                    {
                        var fieldCost = idx == 0
                            ? AllocCost.RefSlotBytes
                            : AllocCost.SaturatingAdd(
                                AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                                (long)idx * 2);
                        recordBytes = AllocCost.SaturatingAdd(recordBytes, fieldCost);
                        _thread.CheckAlloc(recordBytes, _fnName);
                        record.Add(line[..idx].ToString());
                    }
                    fieldCount++;
                    col = fieldCol;

                    if (idx < line.Length)
                    {
                        // Consumed comma; another field follows (possibly empty at EOL).
                        line = line[(idx + _comma.Utf16SequenceLength)..];
                        col++;
                        continue;
                    }

                    break;
                }

                // Quoted field
                var quoteStartCol = col;
                line = line[1..]; // consume opening '"'
                col++;
                StringBuilder? fieldBuf = null;
                if (collectFields)
                {
                    fieldBuf = _fieldBuf ??= new StringBuilder();
                    fieldBuf.Clear();
                }

                while (true)
                {
                    var quoteIdx = line.IndexOf('"');
                    if (quoteIdx >= 0)
                    {
                        // Append text prior to '"' and count runes for column accuracy
                        var before = line[..quoteIdx];
                        if (fieldBuf is not null)
                        {
                            var pendingBytes = AllocCost.SaturatingAdd(
                                AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                                ((long)fieldBuf.Length + before.Length) * 2);
                            _thread.CheckAlloc(AllocCost.SaturatingAdd(recordBytes, pendingBytes), _fnName);
                            fieldBuf.Append(before);
                        }
                        foreach (var _ in before.EnumerateRunes())
                            col++;

                        line = line[(quoteIdx + 1)..];
                        col++;

                        // Escaped quote ("")
                        if (!line.IsEmpty && line[0] == '"')
                        {
                            if (fieldBuf is not null)
                            {
                                var escBytes = AllocCost.SaturatingAdd(
                                    AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                                    ((long)fieldBuf.Length + 1) * 2);
                                _thread.CheckAlloc(AllocCost.SaturatingAdd(recordBytes, escBytes), _fnName);
                                fieldBuf.Append('"');
                            }
                            line = line[1..];
                            col++;
                            continue;
                        }

                        // Comma immediately following closing quote
                        if (!line.IsEmpty &&
                            Rune.DecodeFromUtf16(line, out var afterRune, out var afterLen) == OperationStatus.Done &&
                            afterRune == _comma)
                        {
                            if (fieldBuf is not null)
                            {
                                var fieldCost = fieldBuf.Length == 0
                                    ? AllocCost.RefSlotBytes
                                    : AllocCost.SaturatingAdd(
                                        AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                                        (long)fieldBuf.Length * 2);
                                recordBytes = AllocCost.SaturatingAdd(recordBytes, fieldCost);
                                _thread.CheckAlloc(recordBytes, _fnName);
                                record.Add(fieldBuf.ToString());
                            }
                            fieldCount++;
                            line = line[afterLen..];
                            col++;
                            goto NextField;
                        }

                        // End of physical line immediately following closing quote
                        if (line.IsEmpty)
                        {
                            if (fieldBuf is not null)
                            {
                                var fieldCost = fieldBuf.Length == 0
                                    ? AllocCost.RefSlotBytes
                                    : AllocCost.SaturatingAdd(
                                        AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                                        (long)fieldBuf.Length * 2);
                                recordBytes = AllocCost.SaturatingAdd(recordBytes, fieldCost);
                                _thread.CheckAlloc(recordBytes, _fnName);
                                record.Add(fieldBuf.ToString());
                            }
                            fieldCount++;
                            goto RecordComplete;
                        }

                        // Non-doubled quote mid-field
                        if (_lazyQuotes)
                        {
                            if (fieldBuf is not null)
                            {
                                var lazyBytes = AllocCost.SaturatingAdd(
                                    AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                                    ((long)fieldBuf.Length + 1) * 2);
                                _thread.CheckAlloc(AllocCost.SaturatingAdd(recordBytes, lazyBytes), _fnName);
                                fieldBuf.Append('"');
                            }
                            continue;
                        }

                        throw ParseError(_numLine, col, "extraneous or missing \" in quoted-field");
                    }

                    // No closing quote on this physical line; append remainder and read next line
                    if (fieldBuf is not null)
                    {
                        var contBytes = AllocCost.SaturatingAdd(
                            AllocCost.RefSlotBytes + AllocCost.StringBaseBytes,
                            ((long)fieldBuf.Length + line.Length + 1) * 2);
                        _thread.CheckAlloc(AllocCost.SaturatingAdd(recordBytes, contBytes), _fnName);
                        fieldBuf.Append(line);
                    }
                    if (!TryReadLine(out line))
                        throw ParseError(fieldLine, quoteStartCol, "extraneous or missing \" in quoted-field");

                    fieldBuf?.Append('\n');
                    col = 1;
                }

            NextField:;
            }

        RecordComplete:
            if (validateFieldCount)
            {
                if (_hasExpectedFields)
                {
                    if (fieldCount != _expectedFields)
                        throw ParseError(recordLine, 1, "wrong number of fields");
                }
                else if (_expectedFields == 0)
                {
                    _expectedFields = fieldCount;
                    _hasExpectedFields = true;
                }
            }

            return true;
        }

        private static StarlarkEvalException ParseError(int line, int column, string reason) =>
            new($"parse error on line {line}, column {column}: {reason}");
    }
}