using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Lib;

/// <summary>
/// Optional interface for host-defined Starlark values that customize their JSON representation
/// (equivalent to Go's <c>json.Marshaler</c> in <c>lib/json/json.go</c>).
/// </summary>
public interface IJsonMarshaler
{
    string MarshalJson();
}

/// <summary>
/// Starlark <c>json</c> standard library module (ported from go.starlark.net/lib/json/json.go).
/// </summary>
public static class JsonModule
{
    private static readonly string[] DecodeParams = ["x", "default"];
    private const string MaxDepthLocalKey = "json.max_depth";
    private const string MaxOutputLengthLocalKey = "json.max_output_length";
    private const string LowerHexDigits = "0123456789abcdef";

    /// <summary>
    /// Default maximum container nesting depth for <c>json.encode</c>, <c>json.decode</c>, and <c>json.indent</c>
    /// when no per-thread limit is configured via <see cref="SetMaxDepth"/>.
    /// </summary>
    public const int DefaultMaxDepth = 64;

    /// <summary>
    /// Default maximum output string length (in UTF-16 characters) for <c>json.encode</c>,
    /// <c>json.encode_indent</c>, and <c>json.indent</c> when no per-thread limit is configured via
    /// <see cref="SetMaxOutputLength"/>.
    /// </summary>
    public const int DefaultMaxOutputLength = 16 * 1024 * 1024; // 16M chars

    private static readonly StarlarkList ValidateOnlyListSentinel = CreateFrozenEmptyList();
    private static readonly StarlarkDict ValidateOnlyDictSentinel = CreateFrozenEmptyDict();

    private sealed class JsonLimitException(string message, StarlarkErrorKind kind, Exception? inner = null)
        : Exception(message, inner)
    {
        public StarlarkErrorKind Kind { get; } = kind;
    }

    private sealed class JsonDecodeFailureException(string message) : Exception(message);

    private sealed class JsonKeyEntryComparer : IComparer<(StarlarkString Key, IStarlarkValue Value)>
    {
        public static readonly JsonKeyEntryComparer Instance = new();

        public int Compare((StarlarkString Key, IStarlarkValue Value) x, (StarlarkString Key, IStarlarkValue Value) y) =>
            CompareJsonKeys(x.Key, y.Key);
    }

    /// <summary>
    /// Sets or clears a thread-local maximum JSON nesting depth for <paramref name="thread"/>.
    /// </summary>
    public static void SetMaxDepth(StarlarkThread thread, int? maxDepth)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (maxDepth.HasValue)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth.Value, nameof(maxDepth));
        thread.SetLocal(MaxDepthLocalKey, maxDepth);
    }

    /// <summary>
    /// Gets the effective maximum JSON nesting depth for <paramref name="thread"/>.
    /// </summary>
    public static int GetMaxDepth(StarlarkThread thread) =>
        thread.TryGetLocal(MaxDepthLocalKey, out var val)
            ? (val is int d ? d : DefaultMaxDepth)
            : (thread.Config?.JsonMaxDepth ?? DefaultMaxDepth);

    /// <summary>
    /// Sets or clears a thread-local maximum JSON output length (in UTF-16 characters) for <paramref name="thread"/>.
    /// </summary>
    public static void SetMaxOutputLength(StarlarkThread thread, int? maxOutputLength)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (maxOutputLength.HasValue)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutputLength.Value, nameof(maxOutputLength));
        thread.SetLocal(MaxOutputLengthLocalKey, maxOutputLength);
    }

    /// <summary>
    /// Gets the effective maximum JSON output length for <paramref name="thread"/>.
    /// </summary>
    public static int GetMaxOutputLength(StarlarkThread thread) =>
        thread.TryGetLocal(MaxOutputLengthLocalKey, out var val)
            ? (val is int limit ? limit : DefaultMaxOutputLength)
            : (thread.Config?.JsonMaxOutputLength ?? DefaultMaxOutputLength);

    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule(
            "json",
            new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
            {
                ["encode"] = new StarlarkBuiltin("json.encode", Encode, EncodeBuiltinSpan),
                ["encode_indent"] = new StarlarkBuiltin("json.encode_indent", EncodeIndent, EncodeIndentBuiltinSpan),
                ["decode"] = new StarlarkBuiltin("json.decode", Decode, DecodeBuiltinSpan),
                ["indent"] = new StarlarkBuiltin("json.indent", Indent, IndentBuiltinSpan),
            });
        module.Freeze();
        return module;
    }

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

    private static StarlarkList CreateFrozenEmptyList()
    {
        var list = new StarlarkList();
        list.Freeze();
        return list;
    }

    private static StarlarkDict CreateFrozenEmptyDict()
    {
        var dict = new StarlarkDict();
        dict.Freeze();
        return dict;
    }

    private static int CompareJsonKeys(StarlarkString a, StarlarkString b)
    {
        if (ReferenceEquals(a, b))
            return 0;

        if (a.TryGetValidUtf16() is { } s1 && b.TryGetValidUtf16() is { } s2)
        {
            var span1 = s1.AsSpan();
            var span2 = s2.AsSpan();
            var common = span1.CommonPrefixLength(span2);
            if (common == span1.Length || common == span2.Length)
                return span1.Length.CompareTo(span2.Length);

            if (common > 0 && char.IsHighSurrogate(span1[common - 1]))
                common--;

            Rune.DecodeFromUtf16(span1[common..], out var r1, out _);
            Rune.DecodeFromUtf16(span2[common..], out var r2, out _);
            return r1.Value.CompareTo(r2.Value);
        }

        return a.Utf8Bytes.SequenceCompareTo(b.Utf8Bytes);
    }

    // -----------------------------------------------------------------------
    // json.encode, json.encode_indent & json.indent
    // -----------------------------------------------------------------------

    private static IStarlarkValue Encode(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        EncodeBuiltinSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue EncodeBuiltinSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        if (!kwargs.IsEmpty)
            throw new StarlarkEvalException($"{fnName}: unexpected keyword arguments");
        if (args.Length != 1)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want 1");

        var xVal = args[0];
        var maxDepth = GetMaxDepth(thread);
        var maxOutputLength = GetMaxOutputLength(thread);
        var initialCap = xVal is StarlarkDict or StarlarkList or StarlarkStruct or StarlarkTuple
            ? Math.Min(maxOutputLength, 128)
            : Math.Min(maxOutputLength, 16);

        var encoder = new JsonEncoder(thread, fnName, maxDepth, maxOutputLength, new StringBuilder(initialCap));
        try
        {
            var text = encoder.EncodeRoot(xVal);
            return text.Length == 0 ? StarlarkString.Empty : StarlarkString.Of(text);
        }
        catch (JsonLimitException ex)
        {
            throw new StarlarkEvalException($"{fnName}: {ex.Message}", ex.Kind, ex);
        }
        catch (StarlarkEvalException ex)
        {
            if (thread.CancelReason is not null)
                throw;
            throw new StarlarkEvalException($"{fnName}: {ex.Message}", ex);
        }
    }

    private struct JsonEncoder(
        StarlarkThread thread,
        string fnName,
        int maxDepth,
        int maxOutputLength,
        StringBuilder sb)
    {
        private readonly StarlarkThread _thread = thread;
        private readonly string _fnName = fnName;
        private readonly int _maxDepth = maxDepth;
        private readonly int _maxOutputLength = maxOutputLength;
        private readonly StringBuilder _sb = sb;
        private long _chargedChars;
        private IStarlarkValue? _a0;
        private IStarlarkValue? _a1;
        private IStarlarkValue? _a2;
        private IStarlarkValue? _a3;
        private List<IStarlarkValue>? _overflowPath;
        private int _pathCount;

        public string EncodeRoot(IStarlarkValue root)
        {
            Emit(root, 0);
            if (_sb.Length > 0)
                ChargeAllocAsLimit(AllocCost.StringBaseBytes);
            return _sb.ToString();
        }

        private bool TryPushAncestor(IStarlarkValue val)
        {
            for (var i = 0; i < _pathCount; i++)
            {
                var existing = i switch
                {
                    0 => _a0,
                    1 => _a1,
                    2 => _a2,
                    3 => _a3,
                    _ => _overflowPath![i - 4],
                };
                if (ReferenceEquals(existing, val))
                    return false;
            }

            switch (_pathCount)
            {
                case 0: _a0 = val; break;
                case 1: _a1 = val; break;
                case 2: _a2 = val; break;
                case 3: _a3 = val; break;
                default:
                    (_overflowPath ??= new List<IStarlarkValue>(8)).Add(val);
                    break;
            }
            _pathCount++;
            return true;
        }

        private void PopAncestor()
        {
            var idx = --_pathCount;
            switch (idx)
            {
                case 0: _a0 = null; break;
                case 1: _a1 = null; break;
                case 2: _a2 = null; break;
                case 3: _a3 = null; break;
                default:
                    _overflowPath!.RemoveAt(idx - 4);
                    break;
            }
        }

        private readonly void CheckAllocAsLimit(long bytes)
        {
            try
            {
                _thread.CheckAlloc(bytes, _fnName);
            }
            catch (StarlarkEvalException ex)
            {
                throw new JsonLimitException(ex.Message, ex.Kind, ex);
            }
        }

        private readonly void ChargeAllocAsLimit(long bytes)
        {
            try
            {
                _thread.ChargeAlloc(bytes, _fnName);
            }
            catch (StarlarkEvalException ex)
            {
                throw new JsonLimitException(ex.Message, ex.Kind, ex);
            }
        }

        private readonly void CheckOutputLimit(long extraChars)
        {
            var projected = _sb.Length + extraChars;
            if (projected > _maxOutputLength)
                throw new JsonLimitException("exceeded max output length", StarlarkErrorKind.AllocationLimitExceeded);
            var pending = projected - _chargedChars;
            if (pending > 0)
                CheckAllocAsLimit(pending * 2);
        }

        private void CommitOutput()
        {
            if (_sb.Length > _maxOutputLength)
                throw new JsonLimitException("exceeded max output length", StarlarkErrorKind.AllocationLimitExceeded);
            var delta = _sb.Length - _chargedChars;
            if (delta > 0)
            {
                ChargeAllocAsLimit(delta * 2);
                _chargedChars = _sb.Length;
            }
        }

        private readonly void EmitQuotedUtf8(scoped ReadOnlySpan<byte> utf8Bytes, long trailingChars)
        {
            if (utf8Bytes.Length >= 64)
                _thread.Step(StarlarkThread.BulkStepCost(utf8Bytes.Length));
            CheckOutputLimit(MeasureJsonQuotedLength(utf8Bytes) + trailingChars);
            WriteJsonQuotedString(_sb, utf8Bytes);
        }

        private readonly void EmitQuotedText(string text, long trailingChars)
        {
            var byteCount = Encoding.UTF8.GetByteCount(text);
            if (byteCount <= 256)
            {
                Span<byte> buf = stackalloc byte[byteCount];
                Encoding.UTF8.GetBytes(text, buf);
                EmitQuotedUtf8(buf, trailingChars);
                return;
            }

            var rented = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                var written = Encoding.UTF8.GetBytes(text, rented);
                EmitQuotedUtf8(rented.AsSpan(0, written), trailingChars);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private readonly string InvokeAndValidateMarshalJson(
            IStarlarkValue val,
            IJsonMarshaler marshaler,
            int depth)
        {
            string jsonText;
            try
            {
                jsonText = marshaler.MarshalJson()
                           ?? throw new NullReferenceException("MarshalJson() returned null.");
            }
            catch (StarlarkEvalException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new StarlarkEvalException(
                    $"{val.TypeName}.MarshalJson(): {ex.Message}",
                    StarlarkErrorKind.HostError,
                    ex);
            }

            if (jsonText.Length >= 64)
                _thread.Step(StarlarkThread.BulkStepCost(jsonText.Length));

            // Fail fast on oversized output before renting buffers or decoding UTF-8.
            CheckOutputLimit(jsonText.Length);

            var byteCount = Encoding.UTF8.GetByteCount(jsonText);
            byte[]? rented = null;
            Span<byte> utf8 = byteCount <= 512
                ? stackalloc byte[byteCount]
                : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);

            try
            {
                var written = Encoding.UTF8.GetBytes(jsonText, utf8);
                var remainingDepth = Math.Max(0, _maxDepth - depth);
                var validator = new JsonDecoder(_thread, utf8[..written], remainingDepth, validateOnly: true);
                try
                {
                    _ = validator.ParseValue();
                    if (validator.SkipSpace())
                        validator.Fail($"unexpected character {FormatGoByte(validator.Peek())} after value");
                }
                catch (JsonDecodeFailureException ex)
                {
                    throw new StarlarkEvalException(
                        $"{val.TypeName}.MarshalJson(): invalid JSON at offset {validator.Offset}: {ex.Message}",
                        StarlarkErrorKind.HostError,
                        ex);
                }
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }

            return jsonText;
        }

        private readonly IStarlarkValue? ReadAttrValue(IStarlarkValue owner, IHasAttrs attrs, string name)
        {
            try
            {
                return attrs is IHasAttrsWithThread attrsWithThread
                    ? attrsWithThread.Attr(name, _thread)
                    : attrs.Attr(name);
            }
            catch (StarlarkEvalException ex)
            {
                if (_thread.CancelReason is not null)
                    throw;
                throw new StarlarkEvalException($"cannot access attribute {owner.TypeName}.{name}: {ex.Message}", ex);
            }
        }

        private void EmitMapValue(string containerTypeName, StarlarkString k, IStarlarkValue v, int nextDepth)
        {
            try
            {
                Emit(v, nextDepth);
            }
            catch (StarlarkEvalException ex)
            {
                if (_thread.CancelReason is not null)
                    throw;
                throw new StarlarkEvalException($"in {containerTypeName} key {k}: {ex.Message}", ex);
            }
        }

        private void EmitSequenceElement(string containerTypeName, int index, IStarlarkValue elem, int nextDepth)
        {
            try
            {
                Emit(elem, nextDepth);
            }
            catch (StarlarkEvalException ex)
            {
                if (_thread.CancelReason is not null)
                    throw;
                throw new StarlarkEvalException($"at {containerTypeName} index {index}: {ex.Message}", ex);
            }
        }

        private void EmitFieldValue(string fieldName, IStarlarkValue fieldVal, int nextDepth)
        {
            try
            {
                Emit(fieldVal, nextDepth);
            }
            catch (StarlarkEvalException ex)
            {
                if (_thread.CancelReason is not null)
                    throw;
                throw new StarlarkEvalException($"in field .{fieldName}: {ex.Message}", ex);
            }
        }

        private void EmitSortedEntries(
            string containerTypeName,
            (StarlarkString Key, IStarlarkValue Value)[] entries,
            int count,
            int depth)
        {
            Span<byte> keyScratch = stackalloc byte[256];
            for (var i = 0; i < count; i++)
            {
                if (i > 0) _sb.Append(',');
                var (k, v) = entries[i];
                using (var lease = k.BorrowUtf8(keyScratch))
                    EmitQuotedUtf8(lease.Span, trailingChars: 1);
                _sb.Append(':');
                CommitOutput();
                EmitMapValue(containerTypeName, k, v, depth + 1);
            }
        }

        private void Emit(IStarlarkValue val, int depth)
        {
            _thread.Step();

            if (depth > _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new JsonLimitException("exceeded max depth", StarlarkErrorKind.TraversalLimitExceeded);

            var trackCycle = val is not (IJsonMarshaler or StarlarkNone or StarlarkBool or StarlarkInt or StarlarkFloat or StarlarkString)
                             && val is IIterableMapping or IIterable or IHasAttrs;
            if (trackCycle && !TryPushAncestor(val))
                throw new StarlarkEvalException("cycle in JSON structure");

            try
            {
                switch (val)
                {
                    case IJsonMarshaler marshaler:
                        {
                            var jsonText = InvokeAndValidateMarshalJson(val, marshaler, depth);
                            _sb.Append(jsonText);
                            CommitOutput();
                            break;
                        }

                    case StarlarkNone:
                        CheckOutputLimit(4);
                        _sb.Append("null");
                        CommitOutput();
                        break;

                    case StarlarkBool flag:
                        CheckOutputLimit(flag.Value ? 4 : 5);
                        _sb.Append(flag.Value ? "true" : "false");
                        CommitOutput();
                        break;

                    case StarlarkInt iv:
                        if (!iv.TryToInt64(out _))
                        {
                            var bitLen = BigInteger.Abs(iv.ToBigInteger()).GetBitLength();
                            var estDigits = (long)Math.Floor((bitLen - 1) * 0.3010299956639812) + 1;
                            CheckOutputLimit(estDigits + (iv.Sign < 0 ? 1 : 0));
                            var words = (bitLen + 63) >> 6;
                            _thread.Step(StarlarkThread.BulkStepCost(AllocCost.SaturatingMul(words, words), divisor: 16));
                        }
                        var intStr = iv.ToString();
                        CheckOutputLimit(intStr.Length);
                        _sb.Append(intStr);
                        CommitOutput();
                        break;

                    case StarlarkFloat fv:
                        if (!double.IsFinite(fv.Value))
                            throw new StarlarkEvalException($"cannot encode non-finite float {fv}");
                        var floatStr = fv.ToString();
                        CheckOutputLimit(floatStr.Length);
                        _sb.Append(floatStr);
                        CommitOutput();
                        break;

                    case StarlarkString sv:
                        {
                            Span<byte> utf8Scratch = stackalloc byte[512];
                            using var lease = sv.BorrowUtf8(utf8Scratch);
                            EmitQuotedUtf8(lease.Span, trailingChars: 0);
                            CommitOutput();
                            break;
                        }

                    case StarlarkDict starDict:
                        {
                            var dictLen = starDict.Len;
                            if (dictLen == 0)
                            {
                                CheckOutputLimit(2);
                                _sb.Append("{}");
                                CommitOutput();
                                break;
                            }

                            CheckOutputLimit(1);
                            _sb.Append('{');
                            CheckAllocAsLimit(AllocCost.SaturatingMul(dictLen, AllocCost.StructFieldBytes));

                            if (dictLen == 1)
                            {
                                var single = starDict.Ht.Head!;
                                _thread.Step();
                                if (single.Key is not StarlarkString singleKey)
                                    throw new StarlarkEvalException($"{val.TypeName} has {single.Key.TypeName} key, want string");

                                Span<byte> singleScratch = stackalloc byte[256];
                                using (var lease = singleKey.BorrowUtf8(singleScratch))
                                    EmitQuotedUtf8(lease.Span, trailingChars: 1);
                                _sb.Append(':');
                                CommitOutput();
                                EmitMapValue(val.TypeName, singleKey, single.Value, depth + 1);
                            }
                            else
                            {
                                var rented = ArrayPool<(StarlarkString Key, IStarlarkValue Value)>.Shared.Rent(dictLen);
                                try
                                {
                                    var count = 0;
                                    for (var e = starDict.Ht.Head; e is not null; e = e.Next)
                                    {
                                        _thread.Step();
                                        if (e.Key is not StarlarkString ks)
                                            throw new StarlarkEvalException($"{val.TypeName} has {e.Key.TypeName} key, want string");
                                        rented[count++] = (ks, e.Value);
                                    }

                                    Array.Sort(rented, 0, count, JsonKeyEntryComparer.Instance);
                                    EmitSortedEntries(val.TypeName, rented, count, depth);
                                }
                                finally
                                {
                                    ArrayPool<(StarlarkString Key, IStarlarkValue Value)>.Shared.Return(rented, clearArray: true);
                                }
                            }

                            CheckOutputLimit(1);
                            _sb.Append('}');
                            CommitOutput();
                            break;
                        }

                    case IIterableMapping mapping:
                        {
                            CheckOutputLimit(1);
                            _sb.Append('{');
                            var knownLen = StarlarkValueOps.Len(mapping);
                            if (knownLen > 0)
                            {
                                CheckAllocAsLimit(
                                    AllocCost.SaturatingAdd(
                                        AllocCost.ListBaseBytes,
                                        AllocCost.SaturatingMul(
                                            knownLen,
                                            AllocCost.RefSlotBytes + AllocCost.TupleBytes(2) + AllocCost.StructFieldBytes)));
                            }

                            var items = mapping.Items();
                            if (items.Count > 0)
                            {
                                var rented = ArrayPool<(StarlarkString Key, IStarlarkValue Value)>.Shared.Rent(items.Count);
                                try
                                {
                                    var count = 0;
                                    foreach (var pair in items)
                                    {
                                        _thread.Step();
                                        var k = pair.Index(0);
                                        if (k is not StarlarkString ks)
                                            throw new StarlarkEvalException($"{val.TypeName} has {k.TypeName} key, want string");
                                        rented[count++] = (ks, pair.Index(1));
                                    }

                                    Array.Sort(rented, 0, count, JsonKeyEntryComparer.Instance);
                                    EmitSortedEntries(val.TypeName, rented, count, depth);
                                }
                                finally
                                {
                                    ArrayPool<(StarlarkString Key, IStarlarkValue Value)>.Shared.Return(rented, clearArray: true);
                                }
                            }

                            CheckOutputLimit(1);
                            _sb.Append('}');
                            CommitOutput();
                            break;
                        }

                    case StarlarkList list:
                        {
                            CheckOutputLimit(1);
                            _sb.Append('[');
                            var elems = list.Elems;
                            for (var i = 0; i < elems.Count; i++)
                            {
                                if (i > 0)
                                {
                                    CheckOutputLimit(1);
                                    _sb.Append(',');
                                }
                                CommitOutput();
                                EmitSequenceElement(val.TypeName, i, elems[i], depth + 1);
                            }
                            CheckOutputLimit(1);
                            _sb.Append(']');
                            CommitOutput();
                            break;
                        }

                    case StarlarkTuple tuple:
                        {
                            CheckOutputLimit(1);
                            _sb.Append('[');
                            var elems = tuple.Elems;
                            for (var i = 0; i < elems.Length; i++)
                            {
                                if (i > 0)
                                {
                                    CheckOutputLimit(1);
                                    _sb.Append(',');
                                }
                                CommitOutput();
                                EmitSequenceElement(val.TypeName, i, elems[i], depth + 1);
                            }
                            CheckOutputLimit(1);
                            _sb.Append(']');
                            CommitOutput();
                            break;
                        }

                    case IIterable iterable:
                        {
                            CheckOutputLimit(1);
                            _sb.Append('[');
                            using var iter = iterable.Iterate();
                            for (var i = 0; iter.Next(out var elem); i++)
                            {
                                if (i > 0)
                                {
                                    CheckOutputLimit(1);
                                    _sb.Append(',');
                                }
                                CommitOutput();
                                EmitSequenceElement(val.TypeName, i, elem, depth + 1);
                            }
                            CheckOutputLimit(1);
                            _sb.Append(']');
                            CommitOutput();
                            break;
                        }

                    case StarlarkStruct st:
                        {
                            CheckOutputLimit(1);
                            _sb.Append('{');
                            var entries = st.Entries;
                            if (entries.Length > 0)
                                CheckAllocAsLimit(AllocCost.ListBytes(entries.Length));

                            for (var i = 0; i < entries.Length; i++)
                            {
                                var (name, fieldVal) = entries[i];
                                if (i > 0) _sb.Append(',');
                                EmitQuotedText(name, trailingChars: 1);
                                _sb.Append(':');
                                CommitOutput();
                                EmitFieldValue(name, fieldVal, depth + 1);
                            }
                            CheckOutputLimit(1);
                            _sb.Append('}');
                            CommitOutput();
                            break;
                        }

                    case IHasAttrs attrs:
                        {
                            CheckOutputLimit(1);
                            _sb.Append('{');
                            var rawNames = attrs.AttrNames();
                            if (rawNames.Count > 0)
                                CheckAllocAsLimit(AllocCost.ListBytes(rawNames.Count));

                            var names = new List<string>(rawNames);
                            names.Sort(StringComparer.Ordinal);
                            for (var i = 0; i < names.Count; i++)
                            {
                                var name = names[i];
                                var attrVal = ReadAttrValue(val, attrs, name);
                                if (attrVal is null)
                                {
                                    throw new StarlarkEvalException(
                                        $"missing attribute {val.TypeName}.{name} (despite {QuoteUtil.Quote(name)} appearing in dir())");
                                }

                                if (i > 0) _sb.Append(',');
                                EmitQuotedText(name, trailingChars: 1);
                                _sb.Append(':');
                                CommitOutput();
                                EmitFieldValue(name, attrVal, depth + 1);
                            }
                            CheckOutputLimit(1);
                            _sb.Append('}');
                            CommitOutput();
                            break;
                        }

                    default:
                        throw new StarlarkEvalException($"cannot encode {val.TypeName} as JSON", StarlarkErrorKind.TypeError);
                }
            }
            finally
            {
                if (trackCycle)
                    PopAncestor();
            }
        }
    }

    private static string BorrowAndIndent(
        StarlarkThread thread,
        StarlarkString str,
        string prefix,
        string indentStr)
    {
        Span<byte> utf8Scratch = stackalloc byte[512];
        using var lease = str.BorrowUtf8(utf8Scratch);
        return IndentJson(
            thread,
            lease.Span,
            prefix,
            indentStr,
            GetMaxDepth(thread),
            GetMaxOutputLength(thread));
    }

    private static readonly string[] IndentKwargNames = ["prefix", "indent"];

    private static (string Prefix, string Indent) UnpackIndentKwargs(
        string fnName,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        var prefix = "";
        var indent = "\t";
        var hasPrefix = false;
        var hasIndent = false;

        for (var i = 0; i < kwargs.Length; i++)
        {
            var (k, v) = kwargs[i];
            if (string.Equals(k, "prefix", StringComparison.Ordinal))
            {
                if (hasPrefix)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument prefix");
                hasPrefix = true;
                prefix = Unpack.ExpectString(fnName, "prefix", v);
            }
            else if (string.Equals(k, "indent", StringComparison.Ordinal))
            {
                if (hasIndent)
                    throw new StarlarkEvalException($"{fnName}: got multiple values for keyword argument indent");
                hasIndent = true;
                indent = Unpack.ExpectString(fnName, "indent", v);
            }
            else
            {
                throw Unpack.UnexpectedKwarg(fnName, k, IndentKwargNames);
            }
        }

        return (prefix, indent);
    }

    private static IStarlarkValue EncodeIndent(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        EncodeIndentBuiltinSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue EncodeIndentBuiltinSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (prefix, indentStr) = UnpackIndentKwargs(fnName, kwargs);
        var encoded = (StarlarkString)EncodeBuiltinSpan(thread, fnName, null, args, []);
        try
        {
            var formatted = BorrowAndIndent(thread, encoded, prefix, indentStr);
            return StarlarkString.Of(formatted);
        }
        catch (JsonLimitException ex)
        {
            throw new StarlarkEvalException($"{fnName}: {ex.Message}", ex.Kind, ex);
        }
        catch (StarlarkEvalException ex)
        {
            if (thread.CancelReason is not null)
                throw;
            throw new StarlarkEvalException($"{fnName}: {ex.Message}", ex);
        }
    }

    private static IStarlarkValue Indent(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        IndentBuiltinSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue IndentBuiltinSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (prefix, indentStr) = UnpackIndentKwargs(fnName, kwargs);
        if (args.Length != 1)
            throw new StarlarkEvalException($"{fnName}: got {args.Length} arguments, want 1");
        if (args[0] is not StarlarkString str)
            throw new StarlarkEvalException($"{fnName}: for parameter 1: got {args[0].TypeName}, want string");

        try
        {
            var formatted = BorrowAndIndent(thread, str, prefix, indentStr);
            return StarlarkString.Of(formatted);
        }
        catch (JsonLimitException ex)
        {
            throw new StarlarkEvalException($"{fnName}: {ex.Message}", ex.Kind, ex);
        }
        catch (StarlarkEvalException ex)
        {
            if (thread.CancelReason is not null)
                throw;
            throw new StarlarkEvalException($"{fnName}: {ex.Message}", ex);
        }
    }

    private static long MeasureJsonQuotedLength(scoped ReadOnlySpan<byte> utf8Bytes)
    {
        long len = 2; // opening and closing '"'
        var i = 0;
        while (i < utf8Bytes.Length)
        {
            var b = utf8Bytes[i];
            if (b < 0x80)
            {
                len += b switch
                {
                    (byte)'"' or (byte)'\\' or (byte)'\b' or (byte)'\f' or (byte)'\n' or (byte)'\r' or (byte)'\t' => 2,
                    (byte)'<' or (byte)'>' or (byte)'&' or < 0x20 => 6,
                    _ => 1,
                };
                i++;
                continue;
            }

            var (cp, sz) = StarlarkString.DecodeUtf8Rune(utf8Bytes[i..]);
            if ((cp == 0xFFFD && sz == 1) || cp is 0x2028 or 0x2029)
                len += 6;
            else if (cp <= 0xFFFF)
                len += 1;
            else
                len += 2;
            i += sz;
        }
        return len;
    }

    /// <summary>
    /// Encodes a Starlark string's UTF-8 bytes as a JSON string literal matching Go's <c>encoding/json.Marshal</c>.
    /// </summary>
    private static void WriteJsonQuotedString(StringBuilder sb, scoped ReadOnlySpan<byte> utf8Bytes)
    {
        Span<char> utf16 = stackalloc char[2];
        sb.Append('"');
        var i = 0;
        while (i < utf8Bytes.Length)
        {
            var b = utf8Bytes[i];
            if (b < 0x80)
            {
                switch (b)
                {
                    case (byte)'"': sb.Append("\\\""); break;
                    case (byte)'\\': sb.Append("\\\\"); break;
                    case (byte)'\b': sb.Append("\\b"); break;
                    case (byte)'\f': sb.Append("\\f"); break;
                    case (byte)'\n': sb.Append("\\n"); break;
                    case (byte)'\r': sb.Append("\\r"); break;
                    case (byte)'\t': sb.Append("\\t"); break;
                    case (byte)'<': sb.Append("\\u003c"); break;
                    case (byte)'>': sb.Append("\\u003e"); break;
                    case (byte)'&': sb.Append("\\u0026"); break;
                    default:
                        if (b < 0x20)
                        {
                            sb.Append("\\u00");
                            sb.Append(LowerHexDigits[b >> 4]);
                            sb.Append(LowerHexDigits[b & 0xF]);
                        }
                        else
                        {
                            sb.Append((char)b);
                        }
                        break;
                }
                i++;
                continue;
            }

            var (cp, sz) = StarlarkString.DecodeUtf8Rune(utf8Bytes[i..]);
            if (cp == 0xFFFD && sz == 1)
            {
                sb.Append("\\ufffd");
            }
            else if (cp == 0x2028)
            {
                sb.Append("\\u2028");
            }
            else if (cp == 0x2029)
            {
                sb.Append("\\u2029");
            }
            else if (cp <= 0xFFFF)
            {
                sb.Append((char)cp);
            }
            else
            {
                var written = new Rune(cp).EncodeToUtf16(utf16);
                sb.Append(utf16[..written]);
            }
            i += sz;
        }
        sb.Append('"');
    }

    // -----------------------------------------------------------------------
    // json.decode
    // -----------------------------------------------------------------------

    private static string FormatGoByte(byte b) => b switch
    {
        (byte)'\'' => "'\\''",
        (byte)'\\' => "'\\\\'",
        (byte)'\a' => "'\\a'",
        (byte)'\b' => "'\\b'",
        (byte)'\f' => "'\\f'",
        (byte)'\n' => "'\\n'",
        (byte)'\r' => "'\\r'",
        (byte)'\t' => "'\\t'",
        (byte)'\v' => "'\\v'",
        >= 0x20 and < 0x7F => $"'{(char)b}'",
        _ => $"'\\x{b:x2}'",
    };

    private static IStarlarkValue Decode(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        DecodeBuiltinSpan(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue DecodeBuiltinSpan(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (xRaw, dflt) = Unpack.UnpackOneRequiredOneOptionalSpan(fnName, args, kwargs, "x", "default", DecodeParams);
        var s = Unpack.ExpectStarlarkString(fnName, "x", xRaw);

        if (args.Length < 1)
            throw new StarlarkEvalException($"{fnName}: unexpected keyword argument x");

        return BorrowAndDecode(thread, fnName, s, dflt);
    }

    private static IStarlarkValue BorrowAndDecode(
        StarlarkThread thread,
        string fnName,
        StarlarkString s,
        IStarlarkValue? dflt)
    {
        Span<byte> utf8Scratch = stackalloc byte[512];
        using var lease = s.BorrowUtf8(utf8Scratch);
        return DecodeSpan(thread, fnName, lease.Span, dflt);
    }

    private static IStarlarkValue DecodeSpan(
        StarlarkThread thread,
        string fnName,
        ReadOnlySpan<byte> utf8,
        IStarlarkValue? dflt)
    {
        var decoder = new JsonDecoder(thread, utf8, GetMaxDepth(thread), validateOnly: false);
        try
        {
            var val = decoder.ParseValue();
            if (decoder.SkipSpace())
                decoder.Fail($"unexpected character {FormatGoByte(decoder.Peek())} after value");
            return val;
        }
        catch (JsonLimitException ex)
        {
            throw new StarlarkEvalException($"{fnName}: {ex.Message}", ex.Kind, ex);
        }
        catch (JsonDecodeFailureException ex)
        {
            if (dflt is not null)
                return dflt;
            throw new StarlarkEvalException($"{fnName}: at offset {decoder.Offset}, {ex.Message}", ex);
        }
    }

    private ref struct JsonDecoder(StarlarkThread thread, ReadOnlySpan<byte> src, int maxDepth, bool validateOnly)
    {
        private readonly StarlarkThread _thread = thread;
        private readonly ReadOnlySpan<byte> _src = src;
        private readonly int _maxDepth = maxDepth;
        private readonly bool _validateOnly = validateOnly;
        private int _depth = 0;
        private int _i = 0;

        public readonly int Offset => _i;
        public readonly byte Peek() => _src[_i];

        public readonly void Fail(string msg) => throw new JsonDecodeFailureException(msg);

        private void TrackAlloc(long bytes)
        {
            if (_validateOnly)
                return;
            _thread.ChargeAlloc(bytes, "json.decode");
        }

        public bool SkipSpace()
        {
            var start = _i;
            while (_i < _src.Length)
            {
                var b = _src[_i];
                if (b is not ((byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r'))
                {
                    var skipped = _i - start;
                    if (skipped >= 64)
                        _thread.Step(StarlarkThread.BulkStepCost(skipped));
                    return true;
                }
                _i++;
            }

            var trailing = _i - start;
            if (trailing >= 64)
                _thread.Step(StarlarkThread.BulkStepCost(trailing));
            return false;
        }

        private byte Next()
        {
            if (SkipSpace())
                return _src[_i];
            Fail("unexpected end of file");
            return 0;
        }

        public IStarlarkValue ParseValue()
        {
            _thread.Step();

            var b = Next();
            switch (b)
            {
                case (byte)'"':
                    return ParseString();

                case (byte)'n':
                    if (_src[_i..].StartsWith("null"u8))
                    {
                        _i += 4;
                        return StarlarkNone.Instance;
                    }
                    break;

                case (byte)'t':
                    if (_src[_i..].StartsWith("true"u8))
                    {
                        _i += 4;
                        return StarlarkBool.True;
                    }
                    break;

                case (byte)'f':
                    if (_src[_i..].StartsWith("false"u8))
                    {
                        _i += 5;
                        return StarlarkBool.False;
                    }
                    break;

                case (byte)'[':
                    {
                        if (++_depth > _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                            throw new JsonLimitException("exceeded max depth", StarlarkErrorKind.TraversalLimitExceeded);

                        try
                        {
                            TrackAlloc(AllocCost.ListBaseBytes);
                            var elems = _validateOnly ? null : new List<IStarlarkValue>();
                            _i++; // '['
                            b = Next();
                            if (b != (byte)']')
                            {
                                while (true)
                                {
                                    var elem = ParseValue();
                                    if (elems is not null)
                                    {
                                        TrackAlloc(AllocCost.RefSlotBytes);
                                        elems.Add(elem);
                                    }
                                    b = Next();
                                    if (b != (byte)',')
                                    {
                                        if (b != (byte)']')
                                            Fail($"got {FormatGoByte(b)}, want ',' or ']'");
                                        break;
                                    }
                                    _i++; // ','
                                }
                            }
                            _i++; // ']'
                            return _validateOnly ? ValidateOnlyListSentinel : StarlarkList.FromOwned(elems!);
                        }
                        finally
                        {
                            _depth--;
                        }
                    }

                case (byte)'{':
                    {
                        if (++_depth > _maxDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                            throw new JsonLimitException("exceeded max depth", StarlarkErrorKind.TraversalLimitExceeded);

                        try
                        {
                            TrackAlloc(AllocCost.HashTableBaseBytes);
                            var dict = _validateOnly ? null : new StarlarkDict();
                            _i++; // '{'
                            b = Next();
                            if (b != (byte)'}')
                            {
                                while (true)
                                {
                                    var key = ParseValue();
                                    if (key is not StarlarkString)
                                        Fail($"got {key.TypeName} for object key, want string");
                                    b = Next();
                                    if (b != (byte)':')
                                        Fail($"after object key, got {FormatGoByte(b)}, want ':' ");
                                    _i++; // ':'
                                    var value = ParseValue();
                                    if (dict is not null)
                                        dict.SetKey(key, value, _thread, "json.decode");
                                    b = Next();
                                    if (b != (byte)',')
                                    {
                                        if (b != (byte)'}')
                                            Fail($"in object, got {FormatGoByte(b)}, want ',' or '}}'");
                                        break;
                                    }
                                    _i++; // ','
                                }
                            }
                            _i++; // '}'
                            return _validateOnly ? ValidateOnlyDictSentinel : dict!;
                        }
                        finally
                        {
                            _depth--;
                        }
                    }

                default:
                    if (IsDigit(b) || b == (byte)'-')
                        return ParseNumber();
                    break;
            }

            Fail($"unexpected character {FormatGoByte(b)}");
            return StarlarkNone.Instance;
        }

        private StarlarkString ParseString()
        {
            var start = _i;
            var safe = true;
            var closed = false;
            var j = _i + 1;

            while (j < _src.Length)
            {
                var c = _src[j];
                if (c == (byte)'\\')
                {
                    safe = false;
                    j += 2;
                }
                else if (c == (byte)'"')
                {
                    closed = true;
                    j++;
                    break;
                }
                else if (c < 0x20 || c >= 0x80)
                {
                    safe = false;
                    j++;
                }
                else
                {
                    j++;
                }
            }

            if (!closed)
                Fail("unclosed string literal");

            var raw = _src[start..j];
            _i = j;

            if (raw.Length >= 64)
                _thread.Step(StarlarkThread.BulkStepCost(raw.Length));

            if (safe)
            {
                if (_validateOnly)
                    return StarlarkString.Empty;
                var payload = raw[1..^1];
                if (payload.IsEmpty)
                    return StarlarkString.Empty;
                if (payload.Length == 1)
                    return StarlarkString.OfSingleByte(payload[0]);
                TrackAlloc(AllocCost.StringBytes(payload.Length));
                return StarlarkString.FromValidUtf16Concat(Encoding.ASCII.GetString(payload), payload.Length);
            }

            return UnquoteJsonString(raw[1..^1]);
        }

        private StarlarkString UnquoteJsonString(ReadOnlySpan<byte> inner)
        {
            if (!_validateOnly)
                _thread.CheckAlloc(AllocCost.StringBytes(inner.Length), "json.decode");

            var sb = _validateOnly ? null : new StringBuilder(inner.Length);
            Span<char> utf16 = stackalloc char[2];
            var k = 0;
            while (k < inner.Length)
            {
                var c = inner[k];
                if (c < 0x20)
                    Fail($"invalid character {FormatGoByte(c)} in string literal");

                if (c == (byte)'\\')
                {
                    k++;
                    if (k >= inner.Length)
                        Fail("unexpected end of JSON input");

                    switch (inner[k])
                    {
                        case (byte)'"': sb?.Append('"'); k++; break;
                        case (byte)'\\': sb?.Append('\\'); k++; break;
                        case (byte)'/': sb?.Append('/'); k++; break;
                        case (byte)'b': sb?.Append('\b'); k++; break;
                        case (byte)'f': sb?.Append('\f'); k++; break;
                        case (byte)'n': sb?.Append('\n'); k++; break;
                        case (byte)'r': sb?.Append('\r'); k++; break;
                        case (byte)'t': sb?.Append('\t'); k++; break;
                        case (byte)'u':
                            {
                                k++;
                                var u1 = ReadHex4(inner, ref k);
                                if (u1 is >= 0xD800 and <= 0xDBFF &&
                                    k + 6 <= inner.Length &&
                                    inner[k] == (byte)'\\' &&
                                    inner[k + 1] == (byte)'u')
                                {
                                    var saved = k;
                                    k += 2;
                                    var u2 = ReadHex4(inner, ref k);
                                    if (u2 is >= 0xDC00 and <= 0xDFFF)
                                    {
                                        if (sb is not null)
                                        {
                                            var supplementary = 0x10000 + ((u1 - 0xD800) << 10) + (u2 - 0xDC00);
                                            var written = new Rune(supplementary).EncodeToUtf16(utf16);
                                            sb.Append(utf16[..written]);
                                        }
                                        break;
                                    }
                                    k = saved;
                                }

                                sb?.Append(u1 is >= 0xD800 and <= 0xDFFF ? '\uFFFD' : (char)u1);
                                break;
                            }
                        default:
                            Fail($"invalid character {FormatGoByte(inner[k])} in string escape code");
                            break;
                    }
                }
                else if (c < 0x80)
                {
                    sb?.Append((char)c);
                    k++;
                }
                else
                {
                    var (cp, sz) = StarlarkString.DecodeUtf8Rune(inner[k..]);
                    if (sb is not null)
                    {
                        if (cp <= 0xFFFF)
                        {
                            sb.Append((char)cp);
                        }
                        else
                        {
                            var written = new Rune(cp).EncodeToUtf16(utf16);
                            sb.Append(utf16[..written]);
                        }
                    }
                    k += sz;
                }
            }

            if (sb is null || sb.Length == 0)
                return StarlarkString.Empty;

            TrackAlloc(AllocCost.SaturatingAdd(AllocCost.StringBaseBytes, (long)sb.Length * 2));
            return StarlarkString.Of(sb.ToString());
        }

        private readonly int ReadHex4(ReadOnlySpan<byte> buf, ref int k)
        {
            if (k + 4 > buf.Length)
                Fail("in \\u hexadecimal character escape: unexpected end of JSON input");

            var val = 0;
            for (var n = 0; n < 4; n++)
            {
                var ch = buf[k + n];
                int d;
                if (ch is >= (byte)'0' and <= (byte)'9') d = ch - '0';
                else if (ch is >= (byte)'a' and <= (byte)'f') d = ch - 'a' + 10;
                else if (ch is >= (byte)'A' and <= (byte)'F') d = ch - 'A' + 10;
                else
                {
                    Fail($"invalid character {FormatGoByte(ch)} in \\u hexadecimal character escape");
                    return 0;
                }
                val = (val << 4) | d;
            }
            k += 4;
            return val;
        }

        private IStarlarkValue ParseNumber()
        {
            var start = _i;
            var isFloat = false;
            var j = _i + 1;

            while (j < _src.Length)
            {
                var c = _src[j];
                if (IsDigit(c))
                {
                    j++;
                }
                else if (c is (byte)'.' or (byte)'e' or (byte)'E' or (byte)'+' or (byte)'-')
                {
                    isFloat = true;
                    j++;
                }
                else
                {
                    break;
                }
            }

            var numSpan = _src[start..j];
            _i = j;

            if (numSpan.Length >= 64)
                _thread.Step(StarlarkThread.BulkStepCost(numSpan.Length));

            var digitBytes = numSpan[0] == (byte)'-' ? numSpan[1..] : numSpan;
            if (digitBytes.IsEmpty || (digitBytes[0] == (byte)'0' && digitBytes.Length > 1 && IsDigit(digitBytes[1])))
                Fail($"invalid number: {FormatShortNumber(numSpan)}");

            if (!isFloat)
            {
                if (_validateOnly)
                    return StarlarkInt.Zero;

                var maxBits = _thread.MaxIntBits;
                // Fast pre-check before allocating or parsing a huge BigInteger (10^(d-1) has > 3.32*(d-1) bits).
                if (maxBits > 0 && (digitBytes.Length - 1L) * 332 / 100 > maxBits)
                    throw new StarlarkEvalException($"integer exceeds maximum bit length ({maxBits})", StarlarkErrorKind.IntegerLimitExceeded);

                if (digitBytes.Length <= 18)
                {
                    Span<char> smallChars = stackalloc char[numSpan.Length];
                    for (var idx = 0; idx < numSpan.Length; idx++)
                        smallChars[idx] = (char)numSpan[idx];

                    if (long.TryParse(smallChars, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i64))
                    {
                        var i64Bits = GetInt64BitLength(i64);
                        if (maxBits > 0 && i64Bits > maxBits)
                            throw new StarlarkEvalException($"integer exceeds maximum bit length ({maxBits})", StarlarkErrorKind.IntegerLimitExceeded);

                        var smallRes = StarlarkInt.Of(i64);
                        if (!smallRes.IsSmallCached)
                            TrackAlloc(AllocCost.IntObjectBytes);
                        return smallRes;
                    }
                }

                var estBits = (long)digitBytes.Length * 333 / 100 + 1;
                _thread.CheckAlloc(AllocCost.SaturatingAdd(AllocCost.BigIntBytes(estBits), (long)numSpan.Length * 2), "json.decode");
                if (estBits > 64)
                {
                    var words = (estBits + 63) >> 6;
                    _thread.Step(StarlarkThread.BulkStepCost(AllocCost.SaturatingMul(words, words), divisor: 16));
                }

                scoped Span<char> intChars = numSpan.Length <= 128
                    ? stackalloc char[numSpan.Length]
                    : new char[numSpan.Length];
                for (var idx = 0; idx < numSpan.Length; idx++)
                    intChars[idx] = (char)numSpan[idx];

                if (!BigInteger.TryParse(intChars, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var bi))
                    Fail($"invalid number: {FormatShortNumber(numSpan)}");

                var bitLen = BigInteger.Abs(bi).GetBitLength();
                if (maxBits > 0 && bitLen > maxBits)
                    throw new StarlarkEvalException($"integer exceeds maximum bit length ({maxBits})", StarlarkErrorKind.IntegerLimitExceeded);

                var bigRes = StarlarkInt.Of(bi);
                if (!bigRes.IsSmallCached)
                    TrackAlloc(bigRes.IsInline64 ? AllocCost.IntObjectBytes : AllocCost.BigIntBytes(bitLen));

                return bigRes;
            }

            if (numSpan.Length > 128)
                _thread.CheckAlloc((long)numSpan.Length * 2, "json.decode");

            scoped Span<char> numChars = numSpan.Length <= 128
                ? stackalloc char[numSpan.Length]
                : new char[numSpan.Length];
            for (var idx = 0; idx < numSpan.Length; idx++)
                numChars[idx] = (char)numSpan[idx];

            scoped ReadOnlySpan<char> num = numChars;
            scoped ReadOnlySpan<char> digits = num[0] == '-' ? num[1..] : num;

            const NumberStyles floatStyles =
                NumberStyles.AllowLeadingSign |
                NumberStyles.AllowDecimalPoint |
                NumberStyles.AllowExponent;

            double d = 0d;

            if (!IsValidJsonFloat(digits) ||
                !double.TryParse(num, floatStyles, CultureInfo.InvariantCulture, out d) ||
                !double.IsFinite(d))
            {
                Fail($"invalid number: {FormatShortNumber(numSpan)}");
            }
            if (_validateOnly)
                return StarlarkFloat.Zero;
            var floatVal = StarlarkFloat.Of(d);
            if (!ReferenceEquals(floatVal, StarlarkFloat.Zero))
                TrackAlloc(AllocCost.ObjectHeaderBytes);
            return floatVal;
        }

        private static string FormatShortNumber(ReadOnlySpan<byte> numSpan)
        {
            if (numSpan.Length <= 64)
                return Encoding.ASCII.GetString(numSpan);
            return Encoding.ASCII.GetString(numSpan[..64]) + "...";
        }

        private static int GetInt64BitLength(long value)
        {
            if (value == 0)
                return 0;
            var mag = value < 0 ? (ulong)(-(value + 1)) + 1UL : (ulong)value;
            return 64 - BitOperations.LeadingZeroCount(mag);
        }

        private static bool IsValidJsonFloat(scoped ReadOnlySpan<char> digits)
        {
            var idx = 0;
            if (idx >= digits.Length || digits[idx] is < '0' or > '9')
                return false;
            if (digits[idx] == '0')
            {
                idx++;
                if (idx < digits.Length && digits[idx] is >= '0' and <= '9')
                    return false;
            }
            else
            {
                while (idx < digits.Length && digits[idx] is >= '0' and <= '9')
                    idx++;
            }

            if (idx < digits.Length && digits[idx] == '.')
            {
                idx++;
                if (idx >= digits.Length || digits[idx] is < '0' or > '9')
                    return false;
                while (idx < digits.Length && digits[idx] is >= '0' and <= '9')
                    idx++;
            }

            if (idx < digits.Length && digits[idx] is 'e' or 'E')
            {
                idx++;
                if (idx < digits.Length && digits[idx] is '+' or '-')
                    idx++;
                if (idx >= digits.Length || digits[idx] is < '0' or > '9')
                    return false;
                while (idx < digits.Length && digits[idx] is >= '0' and <= '9')
                    idx++;
            }

            return idx == digits.Length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';
    }

    // -----------------------------------------------------------------------
    // RFC 8259 JSON Indenter (ported from Go's encoding/json.Indent)
    // -----------------------------------------------------------------------

    private static string IndentJson(
        StarlarkThread thread,
        ReadOnlySpan<byte> src,
        string prefix,
        string indent,
        int maxDepth,
        int maxOutputLength)
    {
        // Validate full JSON syntax without allocating Starlark objects.
        var validator = new JsonDecoder(thread, src, maxDepth, validateOnly: true);
        try
        {
            _ = validator.ParseValue();
            if (validator.SkipSpace())
                validator.Fail($"unexpected character {FormatGoByte(validator.Peek())} after value");
        }
        catch (JsonDecodeFailureException ex)
        {
            throw new StarlarkEvalException($"invalid character at offset {validator.Offset}: {ex.Message}", ex);
        }

        var initialCap = (int)Math.Min(src.Length, Math.Min(maxOutputLength, 4096));
        var sb = new StringBuilder(initialCap);
        var depth = 0;
        var needIndent = false;
        var i = 0;
        long chargedChars = 0;

        void CheckOutputLimit(long extraChars)
        {
            var projected = sb.Length + extraChars;
            if (projected > maxOutputLength)
                throw new JsonLimitException("exceeded max output length", StarlarkErrorKind.AllocationLimitExceeded);
            var pending = projected - chargedChars;
            if (pending > 0)
            {
                try
                {
                    thread.CheckAlloc(pending * 2, "json.indent");
                }
                catch (StarlarkEvalException ex)
                {
                    throw new JsonLimitException(ex.Message, ex.Kind, ex);
                }
            }
        }

        void CommitOutput()
        {
            if (sb.Length > maxOutputLength)
                throw new JsonLimitException("exceeded max output length", StarlarkErrorKind.AllocationLimitExceeded);
            var delta = sb.Length - chargedChars;
            if (delta > 0)
            {
                try
                {
                    thread.ChargeAlloc(delta * 2, "json.indent");
                }
                catch (StarlarkEvalException ex)
                {
                    throw new JsonLimitException(ex.Message, ex.Kind, ex);
                }
                chargedChars = sb.Length;
            }
        }

        void WriteNewlineIndent(int d)
        {
            var added = 1L + prefix.Length + (long)d * indent.Length;
            CheckOutputLimit(added);

            sb.Append('\n');
            sb.Append(prefix);
            for (var k = 0; k < d; k++)
                sb.Append(indent);
            CommitOutput();
        }

        while (i < src.Length)
        {
            var b = src[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r')
            {
                i++;
                continue;
            }

            if (needIndent && b is not ((byte)'}' or (byte)']'))
            {
                needIndent = false;
                depth++;
                WriteNewlineIndent(depth);
            }

            switch (b)
            {
                case (byte)'{' or (byte)'[':
                    thread.Step();
                    CheckOutputLimit(1);
                    sb.Append((char)b);
                    CommitOutput();
                    needIndent = true;
                    i++;
                    break;

                case (byte)'}' or (byte)']':
                    thread.Step();
                    if (needIndent)
                    {
                        needIndent = false;
                    }
                    else
                    {
                        depth--;
                        WriteNewlineIndent(depth);
                    }
                    CheckOutputLimit(1);
                    sb.Append((char)b);
                    CommitOutput();
                    i++;
                    break;

                case (byte)',':
                    thread.Step();
                    CheckOutputLimit(1);
                    sb.Append(',');
                    CommitOutput();
                    WriteNewlineIndent(depth);
                    i++;
                    break;

                case (byte)':':
                    CheckOutputLimit(2);
                    sb.Append(": ");
                    CommitOutput();
                    i++;
                    break;

                case (byte)'"':
                    {
                        var start = i++;
                        var isAscii = true;
                        while (i < src.Length)
                        {
                            var ch = src[i];
                            if (ch == (byte)'\\')
                            {
                                i += (i + 1 < src.Length) ? 2 : 1;
                            }
                            else if (ch == (byte)'"')
                            {
                                i++;
                                break;
                            }
                            else
                            {
                                if (ch >= 0x80)
                                    isAscii = false;
                                i++;
                            }
                        }

                        var len = i - start;
                        if (len >= 64)
                            thread.Step(StarlarkThread.BulkStepCost(len));

                        if (isAscii)
                        {
                            CheckOutputLimit(len);
                            for (var k = start; k < i; k++)
                                sb.Append((char)src[k]);
                            CommitOutput();
                        }
                        else
                        {
                            CheckOutputLimit(len);
                            sb.Append(StarlarkString.Utf8Transcode(src[start..i]));
                            CommitOutput();
                        }
                        break;
                    }

                default:
                    CheckOutputLimit(1);
                    sb.Append((char)b);
                    CommitOutput();
                    i++;
                    break;
            }
        }

        CommitOutput();
        if (sb.Length > 0)
        {
            try
            {
                thread.ChargeAlloc(AllocCost.StringBaseBytes, "json.indent");
            }
            catch (StarlarkEvalException ex)
            {
                throw new JsonLimitException(ex.Message, ex.Kind, ex);
            }
        }

        return sb.ToString();
    }
}