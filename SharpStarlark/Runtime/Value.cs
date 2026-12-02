using SharpStarlark.Resolve;
using SharpStarlark.Syntax;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using System.Threading;

namespace SharpStarlark.Runtime;

/// <summary>
/// Machine-readable classification of runtime failures raised via <see cref="StarlarkEvalException"/>.
/// Preserved automatically when exceptions are wrapped in <see cref="StarlarkRuntimeException"/> or built-in context wrappers.
/// </summary>
public enum StarlarkErrorKind
{
    Evaluation = 0,
    TypeError,
    StepLimitExceeded,
    AllocationLimitExceeded,
    IntegerLimitExceeded,
    TraversalLimitExceeded,
    StackLimitExceeded,
    Cancelled,
    HostError,
}

/// <summary>
/// Runtime evaluation error thrown by Starlark operations and built-ins.
/// </summary>
public class StarlarkEvalException : Exception
{
    public StarlarkErrorKind Kind { get; }

    public StarlarkEvalException(string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = inner is StarlarkEvalException evalEx ? evalEx.Kind : StarlarkErrorKind.Evaluation;
    }

    public StarlarkEvalException(string message, StarlarkErrorKind kind, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}

/// <summary>
/// Thrown by HasAttrs.Attr or HasSetField.SetField when an attribute is absent,
/// signaling the runtime to append a spelling suggestion if available.
/// </summary>
public sealed class NoSuchAttrException(string message) : StarlarkEvalException(message);

/// <summary>
/// Forward declaration completed in Eval.cs.
/// </summary>
public sealed partial class StarlarkThread;

// ---------------------------------------------------------------------------
// Core Value & Capability Interfaces
// ---------------------------------------------------------------------------

public interface IStarlarkValue
{
    /// <summary>Returns the Starlark representation of the value (strings are quoted).</summary>
    string ToString();

    /// <summary>Returns a short string describing the value's Starlark type.</summary>
    string TypeName { get; }

    /// <summary>Transitively marks the value and any reachable children as immutable.</summary>
    void Freeze();

    /// <summary>Returns the Starlark truthiness of the value.</summary>
    bool Truth { get; }

    /// <summary>Returns a 32-bit hash consistent with Equal(x, y), or throws if unhashable.</summary>
    uint Hash();
}

internal interface IWriteValue : IStarlarkValue
{
    void WriteValue(StringBuilder outBuf, List<IStarlarkValue>? path, StarlarkThread? thread, int remainingDepth);
}

internal interface IHasHashDepth : IStarlarkValue
{
    uint HashDepth(int remainingDepth, StarlarkThread? thread);
}

internal interface IFreezableContainer : IStarlarkValue
{
    bool IsFrozen { get; }
    int ChildCount { get; }
    bool TryBeginFreeze();
    void RollbackFreeze();
    void PushChildren(Stack<IStarlarkValue> worklist);
}

public interface IComparableValue : IStarlarkValue
{
    bool CompareSameType(Token op, IStarlarkValue other, int depth);
}

internal interface IComparableValueWithThread : IComparableValue
{
    bool CompareSameType(Token op, IStarlarkValue other, int depth, StarlarkThread? thread);
}

public interface ITotallyOrdered : IStarlarkValue
{
    int Cmp(IStarlarkValue other, int depth);
}

public interface ICallable : IStarlarkValue
{
    string Name { get; }
    IStarlarkValue CallInternal(
        StarlarkThread thread,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs);
}

public interface ICallableWithPosition : ICallable
{
    Position Pos { get; }
}

public interface IStarlarkIterator : IDisposable
{
    bool Next(out IStarlarkValue value);
    void Done();
    void IDisposable.Dispose() => Done();
}

public interface IIterable : IStarlarkValue
{
    IStarlarkIterator Iterate();
}

internal interface ISyntheticIntIterable : IIterable;

public interface ISequence : IIterable
{
    int Len { get; }
}

public interface IIndexable : IStarlarkValue
{
    IStarlarkValue Index(int i);
    int Len { get; }
}

public interface ISliceable : IIndexable
{
    IStarlarkValue Slice(int start, int end, int step);
}

public interface IContainer : IStarlarkValue
{
    bool Has(IStarlarkValue y);
}

public interface IHasSetIndex : IIndexable
{
    void SetIndex(int index, IStarlarkValue value);
}

public interface IMapping : IStarlarkValue
{
    bool TryGet(IStarlarkValue key, out IStarlarkValue value);
}

public interface IIterableMapping : IMapping, IIterable
{
    IReadOnlyList<StarlarkTuple> Items();
}

public interface IHasSetKey : IMapping
{
    void SetKey(IStarlarkValue key, IStarlarkValue value);
}

public enum Side : byte
{
    Left = 0,
    Right = 1,
}

public interface IHasBinary : IStarlarkValue
{
    IStarlarkValue? Binary(Token op, IStarlarkValue other, Side side);
}

public interface IHasUnary : IStarlarkValue
{
    IStarlarkValue? Unary(Token op);
}

public interface IHasAttrs : IStarlarkValue
{
    IStarlarkValue? Attr(string name);
    IReadOnlyList<string> AttrNames();
}

internal interface IHasAttrsWithThread : IHasAttrs
{
    IStarlarkValue? Attr(string name, StarlarkThread? thread);
    bool HasAttr(string name);
}

public interface IHasSetField : IHasAttrs
{
    void SetField(string name, IStarlarkValue val);
}

// ---------------------------------------------------------------------------
// Primitive Built-in Types: None, Bool, Float, String, Bytes
// ---------------------------------------------------------------------------

public sealed class StarlarkNone : IStarlarkValue
{
    public static readonly StarlarkNone Instance = new();
    private StarlarkNone() { }

    public override string ToString() => "None";
    public string TypeName => "NoneType";
    public void Freeze() { }
    public bool Truth => false;
    public uint Hash() => 0;
}

public sealed class StarlarkBool : IStarlarkValue, IComparableValue
{
    public static readonly StarlarkBool False = new(false);
    public static readonly StarlarkBool True = new(true);

    public bool Value { get; }
    private StarlarkBool(bool value) => Value = value;

    public static StarlarkBool Of(bool value) => value ? True : False;

    public override string ToString() => Value ? "True" : "False";
    public string TypeName => "bool";
    public void Freeze() { }
    public bool Truth => Value;
    public uint Hash() => Value ? 1u : 0u;

    public bool CompareSameType(Token op, IStarlarkValue other, int depth)
    {
        var y = (StarlarkBool)other;
        return StarlarkValueOps.ThreeWay(op, (Value ? 1 : 0) - (y.Value ? 1 : 0));
    }
}

public sealed class StarlarkFloat : IStarlarkValue, ITotallyOrdered, IHasUnary
{
    public static readonly StarlarkFloat Zero = new(0.0);

    public double Value { get; }
    public StarlarkFloat(double value) => Value = value;

    public static StarlarkFloat Of(double value) =>
        value == 0.0 && BitConverter.DoubleToInt64Bits(value) == 0 ? Zero : new(value);

    public override string ToString()
    {
        var sb = new StringBuilder();
        Format(sb, 'g');
        return sb.ToString();
    }

    internal void Format(StringBuilder buf, char conv)
    {
        var ff = Value;
        if (!IsFinite(ff))
        {
            if (double.IsPositiveInfinity(ff))
                buf.Append("+inf");
            else if (double.IsNegativeInfinity(ff))
                buf.Append("-inf");
            else
                buf.Append("nan");
            return;
        }

        if (conv is 'f' or 'F')
        {
            FormatFixed6(buf, ff);
            return;
        }

        if (conv is 'e' or 'E')
        {
            FormatScientific6(buf, ff, conv);
            return;
        }

        // %g / %G: shortest round-trip digits, switching to scientific notation for exp < -4 or exp >= 6.
        var raw = ff.ToString("G", CultureInfo.InvariantCulture);
        var neg = raw.StartsWith('-');
        var span = neg ? raw.AsSpan(1) : raw.AsSpan();

        string digits;
        int exp;
        var eIdx = span.IndexOf('E');
        if (eIdx >= 0)
        {
            exp = int.Parse(span[(eIdx + 1)..], CultureInfo.InvariantCulture);
            var mant = span[..eIdx].ToString().Replace(".", "", StringComparison.Ordinal);
            digits = mant.TrimEnd('0');
            if (digits.Length == 0) { digits = "0"; exp = 0; }
        }
        else
        {
            var dotIdx = span.IndexOf('.');
            if (dotIdx < 0)
            {
                var s = span.ToString();
                digits = s.TrimEnd('0');
                if (digits.Length == 0) { digits = "0"; exp = 0; }
                else exp = s.Length - 1;
            }
            else
            {
                var intPart = span[..dotIdx].ToString();
                var fracPart = span[(dotIdx + 1)..].ToString();
                if (intPart != "0")
                {
                    exp = intPart.Length - 1;
                    digits = (intPart + fracPart).TrimEnd('0');
                }
                else
                {
                    var lz = 0;
                    while (lz < fracPart.Length && fracPart[lz] == '0')
                        lz++;
                    if (lz == fracPart.Length)
                    {
                        digits = "0";
                        exp = 0;
                    }
                    else
                    {
                        exp = -(lz + 1);
                        digits = fracPart[lz..].TrimEnd('0');
                    }
                }
            }
        }

        if (neg)
            buf.Append('-');

        var expChar = conv == 'G' ? 'E' : 'e';
        if (exp < -4 || exp >= 6)
        {
            buf.Append(digits[0]);
            if (digits.Length > 1)
            {
                buf.Append('.');
                buf.Append(digits.AsSpan(1));
            }
            buf.Append(expChar);
            buf.Append(exp >= 0 ? '+' : '-');
            buf.Append(Math.Abs(exp).ToString("D2", CultureInfo.InvariantCulture));
        }
        else if (exp < 0)
        {
            buf.Append("0.");
            buf.Append('0', -exp - 1);
            buf.Append(digits);
        }
        else if (exp + 1 >= digits.Length)
        {
            buf.Append(digits);
            buf.Append('0', exp + 1 - digits.Length);
            buf.Append(".0");
        }
        else
        {
            buf.Append(digits.AsSpan(0, exp + 1));
            buf.Append('.');
            buf.Append(digits.AsSpan(exp + 1));
        }
    }

    private static void FormatScientific6(StringBuilder buf, double ff, char expChar)
    {
        var bits = BitConverter.DoubleToUInt64Bits(ff);
        if ((bits >> 63) != 0)
            buf.Append('-');

        if (ff == 0.0)
        {
            buf.Append("0.000000");
            buf.Append(expChar);
            buf.Append("+00");
            return;
        }

        var biasedExp = (int)((bits >> 52) & 0x7FF);
        var frac = bits & 0x000F_FFFF_FFFF_FFFFUL;
        ulong mantissa;
        int exp2;

        if (biasedExp == 0)
        {
            mantissa = frac;
            exp2 = -1074;
        }
        else
        {
            mantissa = (1UL << 52) | frac;
            exp2 = biasedExp - 1075;
        }

        var bitLen = 64 - BitOperations.LeadingZeroCount(mantissa);
        var b = exp2 + bitLen - 1;
        var k = (int)Math.Floor(b * 0.3010299956639812);
        var s = 6 - k;

        BigInteger num = mantissa;
        var den = BigInteger.One;

        if (s > 0)
            num *= BigInteger.Pow(5, s);
        else if (s < 0)
            den *= BigInteger.Pow(5, -s);

        var shift2 = exp2 + s;
        if (shift2 > 0)
            num <<= shift2;
        else if (shift2 < 0)
            den <<= -shift2;

        if (num >= den * 10_000_000)
        {
            k++;
            den *= 10;
        }
        else if (num < den * 1_000_000)
        {
            k--;
            num *= 10;
        }

        var quo = BigInteger.DivRem(num, den, out var rem);
        var cmp = (rem << 1).CompareTo(den);
        if (cmp > 0 || (cmp == 0 && !quo.IsEven))
            quo += BigInteger.One;

        if (quo >= 10_000_000)
        {
            quo = 1_000_000;
            k++;
        }

        var q = (uint)quo;
        var lead = q / 1_000_000u;
        var fracDigits = q % 1_000_000u;

        buf.Append((char)('0' + lead));
        buf.Append('.');
        buf.Append(fracDigits.ToString("D6", CultureInfo.InvariantCulture));
        buf.Append(expChar);
        buf.Append(k >= 0 ? '+' : '-');
        var absK = Math.Abs(k);
        buf.Append(absK.ToString(absK >= 100 ? "D3" : "D2", CultureInfo.InvariantCulture));
    }

    private static void FormatFixed6(StringBuilder buf, double ff)
    {
        var bits = BitConverter.DoubleToUInt64Bits(ff);
        if ((bits >> 63) != 0)
            buf.Append('-');

        if (ff == 0.0)
        {
            buf.Append("0.000000");
            return;
        }

        var biasedExp = (int)((bits >> 52) & 0x7FF);
        var frac = bits & 0x000F_FFFF_FFFF_FFFFUL;
        ulong mantissa;
        int exp2;

        if (biasedExp == 0)
        {
            mantissa = frac;
            exp2 = -1074;
        }
        else
        {
            mantissa = (1UL << 52) | frac;
            exp2 = biasedExp - 1075;
        }

        // |ff| >= 2^52 is always an exact integer.
        if (exp2 >= 0)
        {
            var exactInt = new BigInteger(mantissa) << exp2;
            buf.Append(exactInt.ToString(CultureInfo.InvariantCulture));
            buf.Append(".000000");
            return;
        }

        // |ff| < 2^53 * 2^-74 = 2^-21 < 0.5e-6 always rounds to 0.000000.
        if (exp2 <= -74)
        {
            buf.Append("0.000000");
            return;
        }

        // Exact half-to-even rounding of mantissa * 10^6 / 2^(-exp2) using UInt128 (max < 2^73).
        var shift = -exp2;
        var scaled = (UInt128)mantissa * 1_000_000UL;
        var quo = scaled >> shift;
        var half = UInt128.One << (shift - 1);
        var mask = (UInt128.One << shift) - UInt128.One;
        var rem = scaled & mask;

        if (rem > half || (rem == half && (quo & UInt128.One) != 0))
            quo++;

        var intPart = (ulong)(quo / 1_000_000UL);
        var fracPart = (uint)(quo % 1_000_000UL);

        buf.Append(intPart.ToString(CultureInfo.InvariantCulture));
        buf.Append('.');
        buf.Append(fracPart.ToString("D6", CultureInfo.InvariantCulture));
    }

    public string TypeName => "float";
    public void Freeze() { }
    public bool Truth => Value != 0.0;

    public uint Hash()
    {
        if (IsFinite(Value))
        {
            if (Math.Truncate(Value) == Value)
            {
                if (Value >= -9223372036854775808.0 && Value < 9223372036854775808.0)
                    return StarlarkInt.HashInt64((long)Value);

                var bits = BitConverter.DoubleToUInt64Bits(Value);
                var exp2 = (int)((bits >> 52) & 0x7FF) - 1075;
                if (exp2 >= 32)
                    return StarlarkInt.HashLow32(0u);

                var mantissa = (1UL << 52) | (bits & 0x000F_FFFF_FFFF_FFFFUL);
                return StarlarkInt.HashLow32(unchecked((uint)mantissa << exp2));
            }

            return HashFloat64Bits(BitConverter.DoubleToUInt64Bits(Value));
        }

        return 1618033u;
    }

    private static uint HashFloat64Bits(ulong bits)
    {
        bits ^= bits >> 33;
        bits = unchecked(bits * 0xff51afd7ed558ccdUL);
        bits ^= bits >> 33;
        bits = unchecked(bits * 0xc4ceb9fe1a85ec53UL);
        bits ^= bits >> 33;
        return unchecked((uint)bits);
    }

    public static bool IsFinite(double f) => Math.Abs(f) <= double.MaxValue;

    public StarlarkFloat Floor() => new(Math.Floor(Value));

    public StarlarkFloat Mod(StarlarkFloat y)
    {
        var z = Value % y.Value;
        if ((Value < 0) != (y.Value < 0) && z != 0)
            z += y.Value;
        return new(z);
    }

    public int Cmp(IStarlarkValue other, int depth)
    {
        var g = (StarlarkFloat)other;
        return FloatCmp(Value, g.Value);
    }

    internal static int FloatCmp(double x, double y)
    {
        if (x > y) return +1;
        if (x < y) return -1;
        if (x == y) return 0;

        // At least one operand is NaN (Starlark orders NaN > +Inf).
        if (!double.IsNaN(x)) return -1; // y is NaN
        if (!double.IsNaN(y)) return +1; // x is NaN
        return 0; // both NaN
    }

    public static bool TryAsDouble(IStarlarkValue x, out double value)
    {
        switch (x)
        {
            case StarlarkFloat f:
                value = f.Value;
                return true;
            case StarlarkInt i:
                value = i.ToDouble();
                return true;
            default:
                value = 0;
                return false;
        }
    }

    public IStarlarkValue? Unary(Token op) => op switch
    {
        Token.MINUS => new StarlarkFloat(-Value),
        Token.PLUS => new StarlarkFloat(+Value),
        _ => null,
    };
}

internal readonly ref struct Utf8Lease
{
    public readonly ReadOnlySpan<byte> Span;
    private readonly byte[]? _rented;

    public Utf8Lease(ReadOnlySpan<byte> span, byte[]? rented)
    {
        Span = span;
        _rented = rented;
    }

    public void Dispose()
    {
        if (_rented is not null)
            System.Buffers.ArrayPool<byte>.Shared.Return(_rented);
    }
}

public sealed class StarlarkString : IStarlarkValue, IComparableValueWithThread, ISliceable, IContainer, IHasAttrs
{
    public static readonly StarlarkString Empty = new([], "", isValidUtf8: true);
    private static readonly StarlarkString[] SingleByteStrings = BuildSingleByteStrings();

    private readonly int _byteLength;
    private readonly bool _isValidUtf8;
    private byte[]? _utf8Bytes;
    private string? _value;
    private uint _cachedHash;
    private int _hashComputed;

    private static StarlarkString[] BuildSingleByteStrings()
    {
        var table = new StarlarkString[256];
        for (var i = 0; i < 128; i++)
            table[i] = new StarlarkString([(byte)i], ((char)i).ToString(), isValidUtf8: true);
        for (var i = 128; i < 256; i++)
            table[i] = new StarlarkString([(byte)i], "\uFFFD", isValidUtf8: false);
        return table;
    }

    internal byte[] RawUtf8Bytes
    {
        get
        {
            var bytes = Volatile.Read(ref _utf8Bytes);
            if (bytes is not null)
                return bytes;

            var encoded = new byte[_byteLength];
            Encoding.UTF8.GetBytes(_value!, encoded);
            return Interlocked.CompareExchange(ref _utf8Bytes, encoded, null) ?? encoded;
        }
    }

    /// <summary>Read-only span over raw UTF-8 / arbitrary byte storage (matching Go starlark.String, k=8).</summary>
    public ReadOnlySpan<byte> Utf8Bytes => RawUtf8Bytes;

    /// <summary>Returns a fresh copy of the string's raw UTF-8/byte storage.</summary>
    public byte[] ToUtf8ByteArray() => _byteLength == 0 ? [] : Utf8Bytes.ToArray();

    /// <summary>Decoded UTF-16 view for C# interop (always valid UTF-16; unpaired surrogates canonicalized to U+FFFD).</summary>
    public string Value
    {
        get
        {
            var val = Volatile.Read(ref _value);
            if (val is not null)
                return val;

            var decoded = Utf8Transcode(_utf8Bytes!);
            return Interlocked.CompareExchange(ref _value, decoded, null) ?? decoded;
        }
    }

    public StarlarkString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        // Canonicalize malformed host UTF-16 (unpaired surrogates -> U+FFFD) and compute exact
        // UTF-8 byte length in a single pass so Len/ApproxLen are O(1) and representation-independent.
        var canonical = SanitizeSurrogatesAndCountUtf8(value, out var byteLength);
        _value = canonical;
        _byteLength = byteLength;
        _utf8Bytes = byteLength == 0 ? [] : null;
        _isValidUtf8 = true;
    }

    private StarlarkString(string sanitizedValue, int utf8ByteLength)
    {
        _value = sanitizedValue;
        _byteLength = utf8ByteLength;
        _utf8Bytes = utf8ByteLength == 0 ? [] : null;
        _isValidUtf8 = true;
    }

    private StarlarkString(byte[] bytes, string? value, bool isValidUtf8 = false)
    {
        _utf8Bytes = bytes;
        _value = value;
        _byteLength = bytes.Length;
        _isValidUtf8 = isValidUtf8;
    }

    public static StarlarkString Of(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
            return Empty;
        if (value.Length == 1 && value[0] < 0x80)
            return SingleByteStrings[value[0]];
        return new StarlarkString(value);
    }

    internal static StarlarkString FromValidUtf16Concat(string sanitizedValue, int utf8ByteLength)
    {
        if (utf8ByteLength == 0)
            return Empty;
        if (utf8ByteLength == 1)
            return SingleByteStrings[(byte)sanitizedValue[0]];
        return new StarlarkString(sanitizedValue, utf8ByteLength);
    }

    public static StarlarkString FromUtf8Bytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return Empty;
        if (bytes.Length == 1)
            return SingleByteStrings[bytes[0]];
        return new StarlarkString(bytes.ToArray(), value: null);
    }

    internal static StarlarkString FromOwnedUtf8Bytes(byte[] bytes)
    {
        if (bytes.Length == 0)
            return Empty;
        if (bytes.Length == 1)
            return SingleByteStrings[bytes[0]];
        return new StarlarkString(bytes, value: null);
    }

    internal static StarlarkString OfSingleByte(byte b) => SingleByteStrings[b];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal string? TryGetValidUtf16() =>
        _isValidUtf8 ? Volatile.Read(ref _value) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte[]? TryGetCachedUtf8Bytes() =>
        Volatile.Read(ref _utf8Bytes);

    /// <summary>
    /// Borrows a UTF-8 byte span without allocating or mutating <c>_utf8Bytes</c> when this string
    /// is UTF-16-backed (using <paramref name="stackScratch"/> for short strings or <see cref="System.Buffers.ArrayPool{T}"/> for large ones).
    /// </summary>
    internal Utf8Lease BorrowUtf8(Span<byte> stackScratch)
    {
        if (_byteLength == 0)
            return new Utf8Lease([], null);

        if (Volatile.Read(ref _utf8Bytes) is { } cached)
            return new Utf8Lease(cached, null);

        var val = _value!;
        if (_byteLength <= stackScratch.Length)
        {
            var written = Encoding.UTF8.GetBytes(val, stackScratch);
            return new Utf8Lease(stackScratch[..written], null);
        }

        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(_byteLength);
        var rentedWritten = Encoding.UTF8.GetBytes(val, rented);
        return new Utf8Lease(rented.AsSpan(0, rentedWritten), rented);
    }

    internal byte GetByteAt(int i)
    {
        if (Volatile.Read(ref _utf8Bytes) is { } cached)
            return cached[i];

        var utf16 = _value!;
        if (utf16.Length == _byteLength)
            return (byte)utf16[i];

        if (i is >= 0 and < 64 && i < _byteLength)
        {
            Span<byte> utf8 = stackalloc byte[4];
            var bytePos = 0;
            var charPos = 0;
            while (charPos < utf16.Length)
            {
                Rune.DecodeFromUtf16(utf16.AsSpan(charPos), out var rune, out var charsConsumed);
                var byteLen = rune.Utf8SequenceLength;
                if (i < bytePos + byteLen)
                {
                    rune.EncodeToUtf8(utf8);
                    return utf8[i - bytePos];
                }
                bytePos += byteLen;
                charPos += charsConsumed;
            }
        }
        else if (i >= 0 && i < _byteLength && _byteLength - i <= 64)
        {
            Span<byte> utf8 = stackalloc byte[4];
            var bytePos = _byteLength;
            var charEnd = utf16.Length;
            while (charEnd > 0)
            {
                Rune.DecodeLastFromUtf16(utf16.AsSpan(0, charEnd), out var rune, out var charsConsumed);
                var byteLen = rune.Utf8SequenceLength;
                bytePos -= byteLen;
                if (i >= bytePos)
                {
                    rune.EncodeToUtf8(utf8);
                    return utf8[i - bytePos];
                }
                charEnd -= charsConsumed;
            }
        }

        return RawUtf8Bytes[i];
    }

    internal static string SanitizeSurrogatesIfNeeded(string s) =>
        SanitizeSurrogatesAndCountUtf8(s, out _);

    private static string SanitizeSurrogatesAndCountUtf8(string s, out int utf8ByteLength)
    {
        long byteCount = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch < 0x80)
            {
                byteCount += 1;
            }
            else if (ch < 0x800)
            {
                byteCount += 2;
            }
            else if (!char.IsSurrogate(ch))
            {
                byteCount += 3;
            }
            else if (char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                byteCount += 4;
                i++;
            }
            else
            {
                return ReplaceUnpairedSurrogatesAndCountUtf8(s, i, byteCount, out utf8ByteLength);
            }
        }

        if (byteCount > Array.MaxLength)
            throw new StarlarkEvalException("string exceeds maximum UTF-8 byte length", StarlarkErrorKind.AllocationLimitExceeded);

        utf8ByteLength = (int)byteCount;
        return s;
    }

    private static string ReplaceUnpairedSurrogatesAndCountUtf8(
        string s, int firstInvalidIndex, long prefixByteLength, out int utf8ByteLength)
    {
        var sb = new StringBuilder(s.Length);
        if (firstInvalidIndex > 0)
            sb.Append(s, 0, firstInvalidIndex);

        var byteCount = prefixByteLength;
        for (var i = firstInvalidIndex; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch < 0x80)
            {
                sb.Append(ch);
                byteCount += 1;
            }
            else if (ch < 0x800)
            {
                sb.Append(ch);
                byteCount += 2;
            }
            else if (!char.IsSurrogate(ch))
            {
                sb.Append(ch);
                byteCount += 3;
            }
            else if (char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                sb.Append(ch);
                sb.Append(s[++i]);
                byteCount += 4;
            }
            else
            {
                sb.Append('\uFFFD');
                byteCount += 3; // UTF-8 encoding of U+FFFD is 0xEF 0xBF 0xBD
            }
        }

        if (byteCount > Array.MaxLength)
            throw new StarlarkEvalException("string exceeds maximum UTF-8 byte length", StarlarkErrorKind.AllocationLimitExceeded);

        utf8ByteLength = (int)byteCount;
        return sb.ToString();
    }

    /// <summary>
    /// Decodes the next rune from raw UTF-8 bytes using Go's exact utf8.DecodeRune rules
    /// (every invalid byte consumes 1 byte and yields U+FFFD).
    /// </summary>
    internal static (int RuneValue, int Size) DecodeUtf8Rune(ReadOnlySpan<byte> s)
    {
        if (s.IsEmpty)
            return (0xFFFD, 0);

        var b0 = s[0];
        if (b0 < 0x80)
            return (b0, 1);

        if (b0 is >= 0xC2 and <= 0xDF)
        {
            if (s.Length >= 2 && (s[1] & 0xC0) == 0x80)
                return (((b0 & 0x1F) << 6) | (s[1] & 0x3F), 2);
            return (0xFFFD, 1);
        }

        if (b0 is >= 0xE0 and <= 0xEF)
        {
            if (s.Length >= 3 && (s[1] & 0xC0) == 0x80 && (s[2] & 0xC0) == 0x80)
            {
                var cp = ((b0 & 0x0F) << 12) | ((s[1] & 0x3F) << 6) | (s[2] & 0x3F);
                // Reject overlong (< 0x800) and UTF-16 surrogates (0xD800..0xDFFF)
                if (cp >= 0x800 && cp is < 0xD800 or > 0xDFFF)
                    return (cp, 3);
            }
            return (0xFFFD, 1);
        }

        if (b0 is >= 0xF0 and <= 0xF4)
        {
            if (s.Length >= 4 && (s[1] & 0xC0) == 0x80 && (s[2] & 0xC0) == 0x80 && (s[3] & 0xC0) == 0x80)
            {
                var cp = ((b0 & 0x07) << 18) | ((s[1] & 0x3F) << 12) | ((s[2] & 0x3F) << 6) | (s[3] & 0x3F);
                if (cp is >= 0x10000 and <= 0x10FFFF)
                    return (cp, 4);
            }
            return (0xFFFD, 1);
        }

        return (0xFFFD, 1);
    }

    /// <summary>
    /// Decodes the last rune from raw UTF-8 bytes using Go's exact utf8.DecodeLastRune rules.
    /// </summary>
    internal static (int RuneValue, int Size) DecodeLastUtf8Rune(ReadOnlySpan<byte> s)
    {
        var end = s.Length;
        if (end == 0)
            return (0xFFFD, 0);

        var last = s[end - 1];
        if (last < 0x80)
            return (last, 1);

        var lim = Math.Max(0, end - 4);
        var start = end - 1;
        while (start > lim && (s[start] & 0xC0) == 0x80)
            start--;

        var (cp, sz) = DecodeUtf8Rune(s[start..]);
        if (start + sz != end)
            return (0xFFFD, 1);

        return (cp, sz);
    }

    /// <summary>
    /// Transcodes raw UTF-8 bytes into valid UTF-8 bytes, replacing each invalid byte with U+FFFD
    /// (matching Go's utf8Transcode).
    /// </summary>
    internal static byte[] Utf8TranscodeBytes(ReadOnlySpan<byte> bytes)
    {
        if (Utf8.IsValid(bytes))
            return bytes.ToArray();

        var outBytes = new List<byte>(bytes.Length);
        var i = 0;
        while (i < bytes.Length)
        {
            var (cp, sz) = DecodeUtf8Rune(bytes[i..]);
            if (cp == 0xFFFD && sz == 1)
            {
                outBytes.Add(0xEF);
                outBytes.Add(0xBF);
                outBytes.Add(0xBD);
            }
            else
            {
                for (var k = 0; k < sz; k++)
                    outBytes.Add(bytes[i + k]);
            }
            i += sz;
        }
        return [.. outBytes];
    }

    internal static string Utf8Transcode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return "";

        if (Utf8.IsValid(bytes))
            return Encoding.UTF8.GetString(bytes);

        var sb = new StringBuilder(bytes.Length);
        Span<char> utf16 = stackalloc char[2];
        var i = 0;
        while (i < bytes.Length)
        {
            var (cp, sz) = DecodeUtf8Rune(bytes[i..]);
            if (cp <= 0xFFFF)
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
        return sb.ToString();
    }

    internal bool EqualsString(StarlarkString other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (_byteLength != other._byteLength)
            return false;

        if (_isValidUtf8 && other._isValidUtf8 &&
            Volatile.Read(ref _value) is { } v1 &&
            Volatile.Read(ref other._value) is { } v2)
        {
            return string.Equals(v1, v2, StringComparison.Ordinal);
        }

        var xb = Volatile.Read(ref _utf8Bytes);
        var yb = Volatile.Read(ref other._utf8Bytes);
        if (xb is null && yb is null)
            return string.Equals(_value, other._value, StringComparison.Ordinal);

        return (xb ?? RawUtf8Bytes).AsSpan().SequenceEqual(yb ?? other.RawUtf8Bytes);
    }

    private static int CompareValidUtf16AsUtf8(string s1, string s2)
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

    public override string ToString() =>
        Volatile.Read(ref _utf8Bytes) is { } bytes
            ? QuoteUtil.QuoteBytesAsString(bytes)
            : QuoteUtil.Quote(_value!);

    public string TypeName => "string";
    public void Freeze() { }
    public bool Truth => _byteLength > 0;

    public uint Hash()
    {
        if (Volatile.Read(ref _hashComputed) != 0)
            return _cachedHash;

        var h = Volatile.Read(ref _utf8Bytes) is { } bytes
            ? StarlarkHashTable.HashBytes(bytes)
            : StarlarkHashTable.HashString(_value!);
        _cachedHash = h;
        Volatile.Write(ref _hashComputed, 1);
        return h;
    }

    public int Len => _byteLength;

    internal int ApproxLen => _byteLength;

    public IStarlarkValue Index(int i) => SingleByteStrings[GetByteAt(i)];

    public IStarlarkValue Slice(int start, int end, int step)
    {
        if (step == 1)
        {
            var len = end - start;
            if (len <= 0)
                return Empty;
            if (len == 1)
                return SingleByteStrings[GetByteAt(start)];
            if (Volatile.Read(ref _utf8Bytes) is { } cached)
                return FromOwnedUtf8Bytes(cached[start..end]);
            if (_isValidUtf8 && _value!.Length == _byteLength)
                return FromValidUtf16Concat(_value[start..end], len);
            return FromOwnedUtf8Bytes(RawUtf8Bytes[start..end]);
        }

        var sign = Math.Sign(step);
        if (Volatile.Read(ref _utf8Bytes) is null && _isValidUtf8 && _value!.Length == _byteLength)
        {
            var sb = new StringBuilder();
            for (var i = start; Math.Sign(end - i) == sign; i += step)
                sb.Append(_value[i]);
            return FromValidUtf16Concat(sb.ToString(), sb.Length);
        }

        var bytes = RawUtf8Bytes;
        var list = new List<byte>();
        for (var i = start; Math.Sign(end - i) == sign; i += step)
            list.Add(bytes[i]);
        return FromOwnedUtf8Bytes([.. list]);
    }

    public IStarlarkValue? Attr(string name) => StarlarkValueOps.BuiltinAttr(this, name, StarlarkValueOps.StringMethods);
    public IReadOnlyList<string> AttrNames() => StarlarkValueOps.StringAttrNames;

    public bool CompareSameType(Token op, IStarlarkValue other, int depth) =>
        CompareSameType(op, other, depth, thread: null);

    bool IComparableValueWithThread.CompareSameType(
        Token op, IStarlarkValue other, int depth, StarlarkThread? thread) =>
        CompareSameType(op, other, depth, thread);

    private bool CompareSameType(Token op, IStarlarkValue other, int depth, StarlarkThread? thread)
    {
        var y = (StarlarkString)other;
        if (!ReferenceEquals(this, y) && thread is not null)
        {
            var minLen = Math.Min(_byteLength, y._byteLength);
            if (minLen >= 64)
                thread.Step((ulong)(minLen / 64));
        }

        if (op == Token.EQL)
            return EqualsString(y);
        if (op == Token.NEQ)
            return !EqualsString(y);

        if (ReferenceEquals(this, y))
            return StarlarkValueOps.ThreeWay(op, 0);

        if (TryGetValidUtf16() is { } v1 && y.TryGetValidUtf16() is { } v2)
            return StarlarkValueOps.ThreeWay(op, CompareValidUtf16AsUtf8(v1, v2));

        return StarlarkValueOps.ThreeWay(op, Utf8Bytes.SequenceCompareTo(y.Utf8Bytes));
    }

    public bool Has(IStarlarkValue y)
    {
        if (y is not StarlarkString needle)
            throw new StarlarkEvalException($"'in <string>' requires string as left operand, not {y.TypeName}", StarlarkErrorKind.TypeError);

        if (needle._byteLength == 0)
            return true;
        if (needle._byteLength > _byteLength)
            return false;

        if (TryGetValidUtf16() is { } hayUtf16 && needle.TryGetValidUtf16() is { } needleUtf16)
            return hayUtf16.Contains(needleUtf16, StringComparison.Ordinal);

        return Utf8Bytes.IndexOf(needle.Utf8Bytes) >= 0;
    }

    public static bool TryAsString(IStarlarkValue x, out string value)
    {
        if (x is StarlarkString s)
        {
            value = s.Value;
            return true;
        }
        value = "";
        return false;
    }
}

internal sealed class StarlarkStringElems(StarlarkString s, bool ords) : IIterable, IIndexable
{
    public override string ToString() => ords ? $"{s}.elem_ords()" : $"{s}.elems()";
    public string TypeName => "string.elems";
    public void Freeze() { }
    public bool Truth => true;
    public uint Hash() => throw new StarlarkEvalException($"unhashable: {TypeName}");
    public int Len => s.Len;

    public IStarlarkValue Index(int i)
    {
        var b = s.GetByteAt(i);
        return ords ? StarlarkInt.Of(b) : StarlarkString.OfSingleByte(b);
    }

    public IStarlarkIterator Iterate() => new Iter(this);

    private sealed class Iter(StarlarkStringElems parent) : IStarlarkIterator
    {
        private int _i;
        public bool Next(out IStarlarkValue value)
        {
            if (_i >= parent.Len)
            {
                value = StarlarkNone.Instance;
                return false;
            }
            value = parent.Index(_i++);
            return true;
        }
        public void Done() { }
    }
}

internal sealed class StarlarkStringCodepoints(StarlarkString s, bool ords) : ISyntheticIntIterable, IStarlarkValue
{
    public override string ToString() => ords ? $"{s}.codepoint_ords()" : $"{s}.codepoints()";
    public string TypeName => "string.codepoints";
    public void Freeze() { }
    public bool Truth => true;
    public uint Hash() => throw new StarlarkEvalException($"unhashable: {TypeName}");
    public IStarlarkIterator Iterate() => new Iter(s.RawUtf8Bytes, ords);

    private sealed class Iter(byte[] bytes, bool ords) : IStarlarkIterator
    {
        private int _offset;
        public bool Next(out IStarlarkValue value)
        {
            if (_offset >= bytes.Length)
            {
                value = StarlarkNone.Instance;
                return false;
            }

            var (cp, sz) = StarlarkString.DecodeUtf8Rune(bytes.AsSpan(_offset));
            if (ords)
            {
                value = StarlarkInt.Of(cp);
            }
            else if (cp == 0xFFFD && sz == 1)
            {
                value = StarlarkString.Of("\uFFFD");
            }
            else
            {
                value = StarlarkString.FromOwnedUtf8Bytes(bytes[_offset..(_offset + sz)]);
            }

            _offset += sz;
            return true;
        }
        public void Done() { }
    }
}

public sealed class StarlarkBytes : IStarlarkValue, IComparableValueWithThread, ISliceable, IContainer, IHasAttrs
{
    public static readonly StarlarkBytes Empty = new([], adopt: true);
    private static readonly StarlarkBytes[] SingleByteBytes = BuildSingleByteBytes();

    private readonly byte[] _bytes;
    private uint _cachedHash;
    private int _hashComputed;

    private static StarlarkBytes[] BuildSingleByteBytes()
    {
        var table = new StarlarkBytes[256];
        for (var i = 0; i < 256; i++)
            table[i] = new StarlarkBytes([(byte)i], adopt: true);
        return table;
    }

    public ReadOnlySpan<byte> Bytes => _bytes;
    internal byte[] RawBytes => _bytes;

    /// <summary>Returns a fresh copy of the underlying byte sequence.</summary>
    public byte[] ToByteArray() => _bytes.Length == 0 ? [] : _bytes.ToArray();

    public StarlarkBytes(ReadOnlySpan<byte> bytes) =>
        _bytes = bytes.IsEmpty ? [] : bytes.ToArray();

    private StarlarkBytes(byte[] ownedBytes, bool adopt) => _bytes = ownedBytes;

    public static StarlarkBytes Of(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return Empty;
        if (bytes.Length == 1)
            return SingleByteBytes[bytes[0]];
        return new StarlarkBytes(bytes.ToArray(), adopt: true);
    }

    internal static StarlarkBytes FromOwned(byte[] bytes)
    {
        if (bytes.Length == 0)
            return Empty;
        if (bytes.Length == 1)
            return SingleByteBytes[bytes[0]];
        return new StarlarkBytes(bytes, adopt: true);
    }

    public override string ToString() => QuoteUtil.QuoteBytes(_bytes);
    public string TypeName => "bytes";
    public void Freeze() { }
    public bool Truth => _bytes.Length > 0;

    public uint Hash()
    {
        if (Volatile.Read(ref _hashComputed) != 0)
            return _cachedHash;

        var h = StarlarkHashTable.HashBytes(_bytes);
        _cachedHash = h;
        Volatile.Write(ref _hashComputed, 1);
        return h;
    }

    public int Len => _bytes.Length;
    public IStarlarkValue Index(int i) => SingleByteBytes[_bytes[i]];

    public IStarlarkValue Slice(int start, int end, int step)
    {
        if (step == 1)
        {
            var len = end - start;
            if (len <= 0)
                return Empty;
            if (len == 1)
                return SingleByteBytes[_bytes[start]];
            return FromOwned(_bytes[start..end]);
        }

        var sign = Math.Sign(step);
        var list = new List<byte>();
        for (var i = start; Math.Sign(end - i) == sign; i += step)
            list.Add(_bytes[i]);
        return FromOwned([.. list]);
    }

    public IStarlarkValue? Attr(string name) => StarlarkValueOps.BuiltinAttr(this, name, StarlarkValueOps.BytesMethods);
    public IReadOnlyList<string> AttrNames() => StarlarkValueOps.BytesAttrNames;

    public bool CompareSameType(Token op, IStarlarkValue other, int depth) =>
        CompareSameType(op, other, depth, thread: null);

    bool IComparableValueWithThread.CompareSameType(
        Token op, IStarlarkValue other, int depth, StarlarkThread? thread) =>
        CompareSameType(op, other, depth, thread);

    private bool CompareSameType(Token op, IStarlarkValue other, int depth, StarlarkThread? thread)
    {
        var y = (StarlarkBytes)other;
        if (!ReferenceEquals(this, y) && thread is not null)
        {
            var minLen = Math.Min(_bytes.Length, y._bytes.Length);
            if (minLen >= 64)
                thread.Step((ulong)(minLen / 64));
        }
        return StarlarkValueOps.ThreeWay(op, _bytes.AsSpan().SequenceCompareTo(y._bytes));
    }

    public bool Has(IStarlarkValue y)
    {
        switch (y)
        {
            case StarlarkBytes needle:
                return _bytes.AsSpan().IndexOf(needle._bytes) >= 0;
            case StarlarkInt i:
                byte b;
                try
                {
                    b = StarlarkInt.AsByte(i);
                }
                catch (StarlarkEvalException ex)
                {
                    throw new StarlarkEvalException($"int in bytes: {ex.Message}", ex);
                }
                return Array.IndexOf(_bytes, b) >= 0;
            default:
                throw new StarlarkEvalException($"'in bytes' requires bytes or int as left operand, not {y.TypeName}", StarlarkErrorKind.TypeError);
        }
    }
}

// ---------------------------------------------------------------------------
// Collections: List, Tuple, Dict, Set
// ---------------------------------------------------------------------------

public sealed class StarlarkList : IStarlarkValue, IComparableValueWithThread, ISequence, ISliceable, IContainer, IHasSetIndex, IHasAttrs, IFreezableContainer
{
    internal readonly List<IStarlarkValue> Elems;
    private int _frozen;
    private uint _iterCount;

    public StarlarkList() => Elems = [];

    public StarlarkList(IEnumerable<IStarlarkValue> elems)
    {
        ArgumentNullException.ThrowIfNull(elems);
        Elems = [.. elems];
    }

    private StarlarkList(List<IStarlarkValue> ownedElems, bool adopt) => Elems = ownedElems;

    internal static StarlarkList FromOwned(List<IStarlarkValue> elems) => new(elems, adopt: true);

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);

    bool IFreezableContainer.IsFrozen => Volatile.Read(ref _frozen) != 0;
    int IFreezableContainer.ChildCount => Elems.Count;

    bool IFreezableContainer.TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    void IFreezableContainer.RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist)
    {
        for (var i = 0; i < Elems.Count; i++)
            worklist.Push(Elems[i]);
    }

    internal void CheckMutable(string verb)
    {
        if (Volatile.Read(ref _frozen) != 0)
            throw new StarlarkEvalException($"cannot {verb} frozen list");
        if (_iterCount > 0)
            throw new StarlarkEvalException($"cannot {verb} list during iteration");
    }

    public override string ToString() => StarlarkValueOps.ToString(this);
    public string TypeName => "list";
    public uint Hash() => throw new StarlarkEvalException("unhashable type: list");
    public bool Truth => Elems.Count > 0;
    public int Len => Elems.Count;
    public IStarlarkValue Index(int i) => Elems[i];

    public IStarlarkValue Slice(int start, int end, int step)
    {
        if (step == 1)
            return FromOwned(Elems.GetRange(start, end - start));

        var sign = Math.Sign(step);
        var list = new List<IStarlarkValue>();
        for (var i = start; Math.Sign(end - i) == sign; i += step)
            list.Add(Elems[i]);
        return FromOwned(list);
    }

    public IStarlarkValue? Attr(string name) => StarlarkValueOps.BuiltinAttr(this, name, StarlarkValueOps.ListMethods);
    public IReadOnlyList<string> AttrNames() => StarlarkValueOps.ListAttrNames;

    public IStarlarkIterator Iterate()
    {
        var tracked = Volatile.Read(ref _frozen) == 0;
        if (tracked)
            _iterCount++;
        return new ListIterator(this, tracked);
    }

    private sealed class ListIterator(StarlarkList list, bool tracked) : IStarlarkIterator
    {
        private int _i;
        private bool _done;

        public bool Next(out IStarlarkValue value)
        {
            if (_i < list.Elems.Count)
            {
                value = list.Elems[_i++];
                return true;
            }
            value = StarlarkNone.Instance;
            return false;
        }

        public void Done()
        {
            if (!_done)
            {
                _done = true;
                if (tracked)
                    list._iterCount--;
            }
        }
    }

    public bool Has(IStarlarkValue y)
    {
        foreach (var x in Elems)
        {
            if (StarlarkValueOps.Equal(x, y))
                return true;
        }
        return false;
    }

    public bool CompareSameType(Token op, IStarlarkValue other, int depth) =>
        StarlarkValueOps.SliceCompare(op, Elems, ((StarlarkList)other).Elems, depth, thread: null);

    bool IComparableValueWithThread.CompareSameType(
        Token op, IStarlarkValue other, int depth, StarlarkThread? thread) =>
        StarlarkValueOps.SliceCompare(op, Elems, ((StarlarkList)other).Elems, depth, thread);

    public void SetIndex(int index, IStarlarkValue value)
    {
        CheckMutable("assign to element of");
        Elems[index] = value;
    }

    public void Append(IStarlarkValue value)
    {
        CheckMutable("append to");
        Elems.Add(value);
    }

    public void Insert(int index, IStarlarkValue value)
    {
        CheckMutable("insert into");
        Elems.Insert(index, value);
    }

    public void Extend(IEnumerable<IStarlarkValue> values)
    {
        CheckMutable("extend");
        Elems.AddRange(values);
    }

    public IStarlarkValue RemoveAt(int index)
    {
        CheckMutable("pop from");
        var v = Elems[index];
        Elems.RemoveAt(index);
        return v;
    }

    public void Clear()
    {
        CheckMutable("clear");
        Elems.Clear();
    }
}

public sealed class StarlarkTuple
    : IStarlarkValue, IComparableValueWithThread, ISequence, ISliceable, IContainer, IFreezableContainer, IHasHashDepth
{
    public static readonly StarlarkTuple Empty = new([], adopt: true) { _frozen = 1 };

    internal readonly IStarlarkValue[] Elems;
    private int _frozen;

    public StarlarkTuple(ReadOnlySpan<IStarlarkValue> elems) =>
        Elems = elems.IsEmpty ? [] : elems.ToArray();

    private StarlarkTuple(IStarlarkValue[] ownedElems, bool adopt) => Elems = ownedElems;

    public static StarlarkTuple Of(params ReadOnlySpan<IStarlarkValue> elems) =>
        elems.IsEmpty ? Empty : new StarlarkTuple(elems.ToArray(), adopt: true);

    public static StarlarkTuple FromEnumerable(IEnumerable<IStarlarkValue> elems)
    {
        ArgumentNullException.ThrowIfNull(elems);
        var arr = elems is IStarlarkValue[] raw ? raw.ToArray() : [.. elems];
        return arr.Length == 0 ? Empty : new StarlarkTuple(arr, adopt: true);
    }

    internal static StarlarkTuple FromOwned(IStarlarkValue[] elems) =>
        elems.Length == 0 ? Empty : new StarlarkTuple(elems, adopt: true);

    bool IFreezableContainer.IsFrozen => Volatile.Read(ref _frozen) != 0;
    int IFreezableContainer.ChildCount => Elems.Length;
    public int Len => Elems.Length;
    public IStarlarkValue Index(int i) => Elems[i];

    public IStarlarkValue Slice(int start, int end, int step)
    {
        if (step == 1)
            return FromOwned(Elems[start..end]);

        var sign = Math.Sign(step);
        var list = new List<IStarlarkValue>();
        for (var i = start; Math.Sign(end - i) == sign; i += step)
            list.Add(Elems[i]);
        return FromOwned([.. list]);
    }

    public IStarlarkIterator Iterate() => new TupleIterator(Elems);

    private sealed class TupleIterator(IStarlarkValue[] elems) : IStarlarkIterator
    {
        private int _i;
        public bool Next(out IStarlarkValue value)
        {
            if (_i < elems.Length)
            {
                value = elems[_i++];
                return true;
            }
            value = StarlarkNone.Instance;
            return false;
        }
        public void Done() { }
    }

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);

    bool IFreezableContainer.TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    void IFreezableContainer.RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist)
    {
        for (var i = 0; i < Elems.Length; i++)
            worklist.Push(Elems[i]);
    }

    public override string ToString() => StarlarkValueOps.ToString(this);
    public string TypeName => "tuple";
    public bool Truth => Elems.Length > 0;

    public bool CompareSameType(Token op, IStarlarkValue other, int depth) =>
        StarlarkValueOps.SliceCompare(op, Elems, ((StarlarkTuple)other).Elems, depth, thread: null);

    bool IComparableValueWithThread.CompareSameType(
        Token op, IStarlarkValue other, int depth, StarlarkThread? thread) =>
        StarlarkValueOps.SliceCompare(op, Elems, ((StarlarkTuple)other).Elems, depth, thread);

    public bool Has(IStarlarkValue y)
    {
        foreach (var x in Elems)
        {
            if (StarlarkValueOps.Equal(x, y))
                return true;
        }
        return false;
    }

    public uint Hash() => HashDepth(StarlarkThread.DefaultMaxTraversalDepth, thread: null);

    uint IHasHashDepth.HashDepth(int remainingDepth, StarlarkThread? thread) => HashDepth(remainingDepth, thread);

    internal uint HashDepth(int remainingDepth, StarlarkThread? thread)
    {
        if (remainingDepth < 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new StarlarkEvalException("hashing exceeded maximum nesting depth", StarlarkErrorKind.TraversalLimitExceeded);

        thread?.Step();

        uint x = 0x345678u;
        uint mult = 1000003u;
        var len = (uint)Elems.Length;
        foreach (var elem in Elems)
        {
            var y = StarlarkValueOps.HashDepth(elem, remainingDepth - 1, thread);
            x = unchecked((x ^ y) * mult);
            mult = unchecked(mult + 82520u + len + len);
        }
        return x;
    }
}

public sealed class StarlarkDict : IStarlarkValue, IComparableValueWithThread, ISequence, IIterableMapping, IHasSetKey, IHasAttrs, IFreezableContainer
{
    internal readonly StarlarkHashTable Ht = new();

    public StarlarkDict(int initialSize = 0)
    {
        if (initialSize > 0)
            Ht.Init(initialSize);
    }

    public void Clear() => Ht.Clear();
    public bool TryDelete(IStarlarkValue k, out IStarlarkValue v) => Ht.TryDelete(k, out v);
    public bool TryGet(IStarlarkValue k, out IStarlarkValue v) => Ht.TryLookup(k, out v);
    public IReadOnlyList<StarlarkTuple> Items() => Ht.Items();
    public List<IStarlarkValue> Keys() => Ht.Keys();
    public int Len => Ht.Count;
    public IStarlarkIterator Iterate() => Ht.Iterate();
    public void SetKey(IStarlarkValue k, IStarlarkValue v) => Ht.Insert(k, v);
    internal bool SetKey(IStarlarkValue k, IStarlarkValue v, StarlarkThread? thread, string context = "dict") =>
        Ht.Insert(k, v, thread, context);
    public override string ToString() => StarlarkValueOps.ToString(this);
    public string TypeName => "dict";
    public bool Truth => Len > 0;
    public uint Hash() => throw new StarlarkEvalException("unhashable type: dict");

    public StarlarkDict Union(StarlarkDict other) => Union(other, thread: null);

    internal StarlarkDict Union(StarlarkDict other, StarlarkThread? thread)
    {
        StarlarkEval.ChargeAllocLimit(thread, AllocCost.HashTableBaseBytes, "dict union");
        var maxCap = thread is not null
            ? (int)Math.Min(4096, Math.Max(0, (thread.MaxAllocBytes - thread.AllocatedBytes) / AllocCost.HashEntryBytes))
            : 4096;
        var initialCap = Math.Min(Len, maxCap);
        var z = new StarlarkDict(initialCap);

        for (var e = Ht.Head; e is not null; e = e.Next)
        {
            thread?.Step();
            z.Ht.Insert(e.Key, e.Value, thread, "dict union");
        }

        for (var e = other.Ht.Head; e is not null; e = e.Next)
        {
            thread?.Step();
            z.Ht.Insert(e.Key, e.Value, thread, "dict union");
        }

        return z;
    }

    public IStarlarkValue? Attr(string name) => StarlarkValueOps.BuiltinAttr(this, name, StarlarkValueOps.DictMethods);
    public IReadOnlyList<string> AttrNames() => StarlarkValueOps.DictAttrNames;

    public bool CompareSameType(Token op, IStarlarkValue other, int depth) =>
        CompareSameType(op, other, depth, thread: null);

    bool IComparableValueWithThread.CompareSameType(
        Token op, IStarlarkValue other, int depth, StarlarkThread? thread) =>
        CompareSameType(op, other, depth, thread);

    private bool CompareSameType(Token op, IStarlarkValue other, int depth, StarlarkThread? thread)
    {
        var y = (StarlarkDict)other;
        return op switch
        {
            Token.EQL => DictsEqual(this, y, depth, thread),
            Token.NEQ => !DictsEqual(this, y, depth, thread),
            _ => throw new StarlarkEvalException($"{TypeName} {op.ToTokenString()} {y.TypeName} not implemented"),
        };
    }

    private static bool DictsEqual(StarlarkDict x, StarlarkDict y, int depth, StarlarkThread? thread)
    {
        if (x.Len != y.Len)
            return false;

        for (var e = x.Ht.Head; e is not null; e = e.Next)
        {
            thread?.Step();
            if (!y.Ht.TryLookupByHash(e.Hash, e.Key, out var yVal, depth - 1, thread))
                return false;
            if (!StarlarkValueOps.EqualDepth(e.Value, yVal, depth - 1, thread))
                return false;
        }
        return true;
    }

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);
    bool IFreezableContainer.IsFrozen => Ht.IsFrozen;
    int IFreezableContainer.ChildCount => Ht.Count > int.MaxValue / 2 ? int.MaxValue : Ht.Count * 2;
    bool IFreezableContainer.TryBeginFreeze() => Ht.TryBeginFreeze();
    void IFreezableContainer.RollbackFreeze() => Ht.RollbackFreeze();
    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist) => Ht.PushChildren(worklist);
}

public sealed class StarlarkSet : IStarlarkValue, IComparableValueWithThread, ISequence, IContainer, IHasAttrs, IFreezableContainer
{
    internal readonly StarlarkHashTable Ht = new();

    public StarlarkSet(int initialSize = 0)
    {
        if (initialSize > 0)
            Ht.Init(initialSize);
    }

    public bool TryDelete(IStarlarkValue k) => Ht.TryDelete(k, out _);
    public void Clear() => Ht.Clear();
    public bool Has(IStarlarkValue k) => Ht.TryLookup(k, out _);
    public void Insert(IStarlarkValue k) => Ht.Insert(k, StarlarkNone.Instance);
    internal bool Insert(IStarlarkValue k, StarlarkThread? thread, string context = "set") =>
        Ht.Insert(k, StarlarkNone.Instance, thread, context);
    public int Len => Ht.Count;
    public IStarlarkIterator Iterate() => Ht.Iterate();
    public override string ToString() => StarlarkValueOps.ToString(this);
    public string TypeName => "set";
    public uint Hash() => throw new StarlarkEvalException("unhashable type: set");
    public bool Truth => Len > 0;

    public IStarlarkValue? Attr(string name) => StarlarkValueOps.BuiltinAttr(this, name, StarlarkValueOps.SetMethods);
    public IReadOnlyList<string> AttrNames() => StarlarkValueOps.SetAttrNames;

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);
    bool IFreezableContainer.IsFrozen => Ht.IsFrozen;
    int IFreezableContainer.ChildCount => Ht.Count;
    bool IFreezableContainer.TryBeginFreeze() => Ht.TryBeginFreeze();
    void IFreezableContainer.RollbackFreeze() => Ht.RollbackFreeze();
    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist) => Ht.PushKeys(worklist);

    public bool CompareSameType(Token op, IStarlarkValue other, int depth) =>
        CompareSameType(op, other, depth, thread: null);

    bool IComparableValueWithThread.CompareSameType(
        Token op, IStarlarkValue other, int depth, StarlarkThread? thread) =>
        CompareSameType(op, other, depth, thread);

    private bool CompareSameType(Token op, IStarlarkValue other, int depth, StarlarkThread? thread)
    {
        var y = (StarlarkSet)other;
        switch (op)
        {
            case Token.EQL:
                return SetsEqual(this, y, depth, thread);
            case Token.NEQ:
                return !SetsEqual(this, y, depth, thread);
            case Token.GE:
                if (Len < y.Len) return false;
                return IsSupersetSet(y, depth - 1, thread);
            case Token.LE:
                if (Len > y.Len) return false;
                return y.IsSupersetSet(this, depth - 1, thread);
            case Token.GT:
                if (Len <= y.Len) return false;
                return IsSupersetSet(y, depth - 1, thread);
            case Token.LT:
                if (Len >= y.Len) return false;
                return y.IsSupersetSet(this, depth - 1, thread);
            default:
                throw new StarlarkEvalException($"{TypeName} {op.ToTokenString()} {y.TypeName} not implemented");
        }
    }

    private static bool SetsEqual(StarlarkSet x, StarlarkSet y, int depth, StarlarkThread? thread)
    {
        if (x.Len != y.Len)
            return false;

        for (var e = x.Ht.Head; e is not null; e = e.Next)
        {
            thread?.Step();
            if (!y.Ht.ContainsByHash(e.Hash, e.Key, depth - 1, thread))
                return false;
        }
        return true;
    }

    private bool IsSupersetSet(StarlarkSet other, int depth, StarlarkThread? thread)
    {
        for (var e = other.Ht.Head; e is not null; e = e.Next)
        {
            thread?.Step();
            if (!Ht.ContainsByHash(e.Hash, e.Key, depth, thread))
                return false;
        }
        return true;
    }

    private StarlarkSet CloneSet(StarlarkThread? thread = null, string context = "set")
    {
        StarlarkEval.ChargeAllocLimit(thread, AllocCost.HashTableBaseBytes, context);
        var set = new StarlarkSet();
        for (var e = Ht.Head; e is not null; e = e.Next)
        {
            thread?.Step();
            set.Insert(e.Key, thread, context);
        }
        return set;
    }

    public StarlarkSet Union(IStarlarkIterator iter) => Union(iter, thread: null);

    internal StarlarkSet Union(IStarlarkIterator iter, StarlarkThread? thread, string context = "set union")
    {
        var set = CloneSet(thread, context);
        while (iter.Next(out var x))
        {
            thread?.Step();
            set.Insert(x, thread, context);
        }
        return set;
    }

    public void InsertAll(IStarlarkIterator iter)
    {
        while (iter.Next(out var x))
            Insert(x);
    }

    public StarlarkSet Difference(IStarlarkIterator other) => Difference(other, thread: null);

    internal StarlarkSet Difference(IStarlarkIterator other, StarlarkThread? thread, string context = "set difference")
    {
        var diff = CloneSet(thread, context);
        while (other.Next(out var x))
        {
            thread?.Step();
            diff.Ht.TryDelete(x, out _, thread);
        }
        return diff;
    }

    public bool IsSuperset(IStarlarkIterator other) => IsSuperset(other, thread: null);

    internal bool IsSuperset(IStarlarkIterator other, StarlarkThread? thread)
    {
        while (other.Next(out var x))
        {
            if (!Ht.TryLookup(x, out _, thread))
                return false;
        }
        return true;
    }

    public bool IsSubset(IStarlarkIterator other) => Ht.CountDistinct(other) == Len;

    internal bool IsSubset(IStarlarkIterator other, StarlarkThread? thread) => Ht.CountDistinct(other, thread) == Len;

    public StarlarkSet Intersection(IStarlarkIterator other) => Intersection(other, thread: null);

    internal StarlarkSet Intersection(IStarlarkIterator other, StarlarkThread? thread, string context = "set intersection")
    {
        StarlarkEval.ChargeAllocLimit(thread, AllocCost.HashTableBaseBytes, context);
        var intersect = new StarlarkSet();
        while (other.Next(out var x))
        {
            thread?.Step();
            if (Ht.TryLookup(x, out _, thread))
                intersect.Insert(x, thread, context);
        }
        return intersect;
    }

    public StarlarkSet SymmetricDifference(IStarlarkIterator other) => SymmetricDifference(other, thread: null);

    internal StarlarkSet SymmetricDifference(IStarlarkIterator other, StarlarkThread? thread, string context = "set symmetric difference")
    {
        var diff = CloneSet(thread, context);
        while (other.Next(out var x))
        {
            thread?.Step();
            if (!diff.Ht.TryDelete(x, out _, thread))
                diff.Insert(x, thread, context);
        }
        return diff;
    }
}

// ---------------------------------------------------------------------------
// Callables & Modules: Function, Module, Builtin
// ---------------------------------------------------------------------------

internal sealed class StarlarkCell(IStarlarkValue? value) : IStarlarkValue, IFreezableContainer
{
    private int _frozen;

    public IStarlarkValue? Value { get; set; } = value;

    public override string ToString() => "cell";
    public string TypeName => "cell";

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);
    bool IFreezableContainer.IsFrozen => Volatile.Read(ref _frozen) != 0;
    int IFreezableContainer.ChildCount => Value is not null ? 1 : 0;

    bool IFreezableContainer.TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    void IFreezableContainer.RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist)
    {
        if (Value is not null)
            worklist.Push(Value);
    }

    public bool Truth => throw new InvalidOperationException("unreachable");
    public uint Hash() => throw new InvalidOperationException("unreachable");
}

internal sealed class StarlarkMandatory : IStarlarkValue
{
    public static readonly StarlarkMandatory Instance = new();
    private StarlarkMandatory() { }

    public override string ToString() => "<mandatory>";
    public string TypeName => "mandatory";
    public void Freeze() { }
    public bool Truth => true;
    public uint Hash() => 0;
}

internal sealed class StarlarkModule
{
    private IReadOnlyDictionary<string, IStarlarkValue>? _predeclared;
    private readonly IReadOnlyDictionary<string, IStarlarkValue>? _basePredeclared;

    public IReadOnlyDictionary<string, IStarlarkValue> Predeclared =>
        Volatile.Read(ref _predeclared) ?? EnsurePredeclaredDictionary();

    internal readonly ModuleInfo Info;
    internal readonly IStarlarkValue?[] Globals;
    internal readonly IStarlarkValue?[] PredeclaredSlots;
    internal readonly StringDict? ReplGlobals;

    internal StarlarkModule(ModuleInfo info, IReadOnlyDictionary<string, IStarlarkValue> predeclared, StringDict? replGlobals = null)
    {
        Info = info;
        _predeclared = predeclared;
        ReplGlobals = replGlobals;
        Globals = replGlobals is null && info.Globals.Count > 0 ? new IStarlarkValue?[info.Globals.Count] : [];

        var preNames = info.Predeclared;
        if (preNames.Count == 0)
        {
            PredeclaredSlots = [];
        }
        else
        {
            var slots = new IStarlarkValue?[preNames.Count];
            for (var i = 0; i < preNames.Count; i++)
            {
                if (predeclared.TryGetValue(preNames[i], out var v))
                    slots[i] = v;
            }
            PredeclaredSlots = slots;
        }
    }

    internal StarlarkModule(ModuleInfo info, IStarlarkValue?[] predeclaredSlots, IReadOnlyDictionary<string, IStarlarkValue> basePredeclared)
    {
        Info = info;
        _basePredeclared = basePredeclared;
        PredeclaredSlots = predeclaredSlots;
        Globals = info.Globals.Count > 0 ? new IStarlarkValue?[info.Globals.Count] : [];
    }

    private IReadOnlyDictionary<string, IStarlarkValue> EnsurePredeclaredDictionary()
    {
        var baseDict = _basePredeclared!;
        var dict = new Dictionary<string, IStarlarkValue>(baseDict.Count + PredeclaredSlots.Length, StringComparer.Ordinal);
        foreach (var (k, v) in baseDict)
            dict[k] = v;

        var preNames = Info.Predeclared;
        for (var i = 0; i < preNames.Count; i++)
        {
            if (PredeclaredSlots[i] is { } v)
                dict[preNames[i]] = v;
        }

        return Interlocked.CompareExchange(ref _predeclared, dict, null) ?? dict;
    }

    public Dictionary<string, IStarlarkValue> GetGlobals()
    {
        if (ReplGlobals is not null)
            return new Dictionary<string, IStarlarkValue>(ReplGlobals, StringComparer.Ordinal);

        var result = new Dictionary<string, IStarlarkValue>(Info.Globals.Count, StringComparer.Ordinal);
        for (var i = 0; i < Info.Globals.Count; i++)
        {
            var v = Globals[i];
            if (v is not null)
                result[Info.Globals[i].First!.Name] = v;
        }
        return result;
    }
}

public sealed partial class StarlarkFunction : ICallableWithPosition, IFreezableContainer
{
    internal readonly FunctionInfo Info;
    internal readonly StarlarkModule Module;
    internal readonly StarlarkTuple Defaults;
    internal readonly StarlarkCell[] FreeVars;
    public string Doc { get; }

    internal StarlarkFunction(
        FunctionInfo info,
        StarlarkModule module,
        StarlarkTuple defaults,
        StarlarkCell[] freeVars,
        string doc = "")
    {
        Info = info;
        Module = module;
        Defaults = defaults;
        FreeVars = freeVars;
        Doc = doc;
    }

    public string Name => Info.Name;
    public Position Pos => Info.Pos;
    public int NumParams => Info.NumParams;
    public int NumKwonlyParams => Info.NumKwonlyParams;
    public bool HasVarargs => Info.HasVarargs;
    public bool HasKwargs => Info.HasKwargs;
    public int NumFreeVars => Info.FreeVars.Count;

    public (string Name, Position Pos) Param(int i)
    {
        if ((uint)i >= (uint)NumParams)
            throw new ArgumentOutOfRangeException(nameof(i));
        var first = Info.Locals[i].First!;
        return (first.Name, first.NamePos);
    }

    public IStarlarkValue? ParamDefault(int i)
    {
        if ((uint)i >= (uint)NumParams)
            throw new ArgumentOutOfRangeException(nameof(i));

        var firstOptIdx = NumParams - Defaults.Len;
        if (HasVarargs) firstOptIdx--;
        if (HasKwargs) firstOptIdx--;
        if (i < firstOptIdx || i >= firstOptIdx + Defaults.Len)
            return null;

        var dflt = Defaults.Index(i - firstOptIdx);
        return dflt is StarlarkMandatory ? null : dflt;
    }

    public uint Hash() => StarlarkHashTable.HashString(Name);
    public override string ToString() => StarlarkValueOps.ToString(this);
    public string TypeName => "function";
    public bool Truth => true;

    private int _frozen;

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);
    bool IFreezableContainer.IsFrozen => Volatile.Read(ref _frozen) != 0;
    int IFreezableContainer.ChildCount => 1 + FreeVars.Length;

    bool IFreezableContainer.TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    void IFreezableContainer.RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist)
    {
        worklist.Push(Defaults);
        for (var i = 0; i < FreeVars.Length; i++)
            worklist.Push(FreeVars[i]);
    }
}

public delegate IStarlarkValue StarlarkBuiltinFunc(
    StarlarkThread thread,
    StarlarkBuiltin fn,
    StarlarkTuple args,
    IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs);

internal delegate IStarlarkValue StarlarkBuiltinSpanFunc(
    StarlarkThread thread,
    string fnName,
    IStarlarkValue? receiver,
    scoped ReadOnlySpan<IStarlarkValue> args,
    scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs);

/// <summary>
/// Pre-allocated, receiver-free <see cref="ICallable"/> frame descriptor used when fused
/// <c>obj.method(...)</c> calls push a call-stack frame without allocating a bound <see cref="StarlarkBuiltin"/>.
/// </summary>
internal sealed class LightweightBuiltinCallable(string name) : ICallable
{
    public string Name { get; } = name;
    public string TypeName => "builtin_function_or_method";
    public bool Truth => true;
    public void Freeze() { }
    public uint Hash() => StarlarkHashTable.HashString(Name);
    public override string ToString() => $"<built-in function {Name}>";

    public IStarlarkValue CallInternal(
        StarlarkThread thread,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs) =>
        throw new InvalidOperationException("LightweightBuiltinCallable is a stack-frame descriptor only.");
}

public sealed class StarlarkBuiltin : ICallable, IFreezableContainer
{
    private readonly StarlarkBuiltinFunc _fn;
    private readonly StarlarkBuiltinSpanFunc? _spanFn;
    private int _frozen;

    public StarlarkBuiltin(string name, StarlarkBuiltinFunc fn, IStarlarkValue? receiver = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(fn);
        Name = name;
        _fn = fn;
        Receiver = receiver;
    }

    internal StarlarkBuiltin(
        string name,
        StarlarkBuiltinFunc fn,
        StarlarkBuiltinSpanFunc? spanFn,
        IStarlarkValue? receiver = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(fn);
        Name = name;
        _fn = fn;
        _spanFn = spanFn;
        Receiver = receiver;
    }

    public string Name { get; }
    public IStarlarkValue? Receiver { get; }
    internal bool HasSpanFastPath => _spanFn is not null;

    public void Freeze() => StarlarkValueOps.FreezeIterative(this);
    bool IFreezableContainer.IsFrozen => Volatile.Read(ref _frozen) != 0;
    int IFreezableContainer.ChildCount => Receiver is not null ? 1 : 0;

    bool IFreezableContainer.TryBeginFreeze() =>
        Volatile.Read(ref _frozen) == 0 && Interlocked.CompareExchange(ref _frozen, 1, 0) == 0;

    void IFreezableContainer.RollbackFreeze() => Volatile.Write(ref _frozen, 0);

    void IFreezableContainer.PushChildren(Stack<IStarlarkValue> worklist)
    {
        if (Receiver is not null)
            worklist.Push(Receiver);
    }

    public uint Hash()
    {
        var h = StarlarkHashTable.HashString(Name);
        if (Receiver is not null)
            h ^= 5521u;
        return h;
    }

    public override string ToString() => StarlarkValueOps.ToString(this);
    public string TypeName => "builtin_function_or_method";
    public bool Truth => true;

    public IStarlarkValue CallInternal(
        StarlarkThread thread,
        StarlarkTuple args,
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwargs) =>
        _fn(thread, this, args, kwargs);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal IStarlarkValue CallSpan(
        StarlarkThread thread,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        if (_spanFn is not null)
            return _spanFn(thread, Name, Receiver, args, kwargs);

        if (!args.IsEmpty)
            thread.ChargeAlloc(AllocCost.TupleBytes(args.Length), "call arguments");
        if (!kwargs.IsEmpty)
        {
            thread.ChargeAlloc(
                AllocCost.SaturatingAdd(
                    AllocCost.ObjectHeaderBytes,
                    AllocCost.SaturatingMul(kwargs.Length, AllocCost.StructFieldBytes)),
                "call keyword arguments");
        }

        var posTuple = args.IsEmpty ? StarlarkTuple.Empty : StarlarkTuple.Of(args);
        IReadOnlyList<(string Key, IStarlarkValue Value)> kwList =
            kwargs.IsEmpty ? [] : kwargs.ToArray();
        return _fn(thread, this, posTuple, kwList);
    }

    public StarlarkBuiltin BindReceiver(IStarlarkValue recv) =>
        new(Name, _fn, _spanFn, recv);
}

// ---------------------------------------------------------------------------
// Standalone Operations: Formatting, Comparison, Length, Iteration, Methods
// ---------------------------------------------------------------------------

public static class StarlarkValueOps
{
    public const int DefaultCompareLimit = StarlarkThread.DefaultMaxCompareDepth;

    internal static FrozenDictionary<string, StarlarkBuiltinFunc> StringMethods => StarlarkLibrary.StringMethods;
    internal static FrozenDictionary<string, StarlarkBuiltinFunc> BytesMethods => StarlarkLibrary.BytesMethods;
    internal static FrozenDictionary<string, StarlarkBuiltinFunc> ListMethods => StarlarkLibrary.ListMethods;
    internal static FrozenDictionary<string, StarlarkBuiltinFunc> DictMethods => StarlarkLibrary.DictMethods;
    internal static FrozenDictionary<string, StarlarkBuiltinFunc> SetMethods => StarlarkLibrary.SetMethods;

    internal static IReadOnlyList<string> StringAttrNames { get; } = BuildSortedAttrNames(StarlarkLibrary.StringMethods);
    internal static IReadOnlyList<string> BytesAttrNames { get; } = BuildSortedAttrNames(StarlarkLibrary.BytesMethods);
    internal static IReadOnlyList<string> ListAttrNames { get; } = BuildSortedAttrNames(StarlarkLibrary.ListMethods);
    internal static IReadOnlyList<string> DictAttrNames { get; } = BuildSortedAttrNames(StarlarkLibrary.DictMethods);
    internal static IReadOnlyList<string> SetAttrNames { get; } = BuildSortedAttrNames(StarlarkLibrary.SetMethods);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAlreadyFrozenValue(IStarlarkValue v) =>
        v is StarlarkNone or StarlarkBool or StarlarkInt or StarlarkFloat or StarlarkString or StarlarkBytes ||
        (v is IFreezableContainer fc && fc.IsFrozen && v is not StarlarkFunction { Module.ReplGlobals: not null }) ||
        (v is Hosting.StarlarkHostObject host && host.IsFrozen);

    private static bool HasUnfrozenModuleEntries(StarlarkModule module)
    {
        foreach (var g in module.Globals)
        {
            if (g is not null && !IsAlreadyFrozenValue(g))
                return true;
        }

        foreach (var pv in module.PredeclaredSlots)
        {
            if (pv is not null && !IsAlreadyFrozenValue(pv))
                return true;
        }

        if (module.ReplGlobals is { Count: > 0 } replGlobals)
        {
            foreach (var rv in replGlobals.Values)
            {
                if (!IsAlreadyFrozenValue(rv))
                    return true;
            }
        }

        return false;
    }

    private static bool HasUnfrozenChildren(IFreezableContainer root)
    {
        switch (root)
        {
            case StarlarkList list:
                for (var i = 0; i < list.Elems.Count; i++)
                {
                    if (!IsAlreadyFrozenValue(list.Elems[i]))
                        return true;
                }
                return false;

            case StarlarkTuple tuple:
                for (var i = 0; i < tuple.Elems.Length; i++)
                {
                    if (!IsAlreadyFrozenValue(tuple.Elems[i]))
                        return true;
                }
                return false;

            case StarlarkDict dict:
                return HasUnfrozenHashTableChildren(dict.Ht, includeValues: true);

            case StarlarkSet set:
                return HasUnfrozenHashTableChildren(set.Ht, includeValues: false);

            case Lib.StarlarkStruct st:
                if (!IsAlreadyFrozenValue(st.Constructor))
                    return true;
                foreach (var (_, fieldVal) in st.Entries)
                {
                    if (!IsAlreadyFrozenValue(fieldVal))
                        return true;
                }
                return false;

            case StarlarkCell cell:
                return cell.Value is { } cv && !IsAlreadyFrozenValue(cv);

            case StarlarkBuiltin builtin:
                return builtin.Receiver is { } recv && !IsAlreadyFrozenValue(recv);

            default:
                return true;
        }
    }

    private static bool HasUnfrozenHashTableChildren(StarlarkHashTable ht, bool includeValues)
    {
        for (var e = ht.Head; e is not null; e = e.Next)
        {
            if (!IsAlreadyFrozenValue(e.Key))
                return true;
            if (includeValues && !IsAlreadyFrozenValue(e.Value))
                return true;
        }
        return false;
    }

    internal static void FreezeIterative(IFreezableContainer root)
    {
        var fnRoot = root as StarlarkFunction;
        var beganRoot = !root.IsFrozen && root.TryBeginFreeze();
        if (!beganRoot)
        {
            if (fnRoot is null || !HasUnfrozenModuleEntries(fnRoot.Module))
                return;
        }

        if (fnRoot is null && (root.ChildCount == 0 || !HasUnfrozenChildren(root)))
            return;

        var newlyMarked = new List<IFreezableContainer>();
        if (beganRoot)
            newlyMarked.Add(root);

        var worklist = new Stack<IStarlarkValue>();
        HashSet<StarlarkModule>? visitedModules = null;

        try
        {
            if (beganRoot && root.ChildCount > 0)
                root.PushChildren(worklist);
            if (fnRoot is not null)
                PushFunctionModuleForFreeze(fnRoot.Module, ref visitedModules, worklist);

            DrainFreezeWorklist(worklist, newlyMarked, ref visitedModules);
        }
        catch
        {
            for (var i = newlyMarked.Count - 1; i >= 0; i--)
                newlyMarked[i].RollbackFreeze();
            throw;
        }
    }

    internal static void FreezeHashTable(StarlarkHashTable ht)
    {
        if (ht.IsFrozen || !ht.TryBeginFreeze())
            return;

        if (ht.Count == 0 || !HasUnfrozenHashTableChildren(ht, includeValues: true))
            return;

        var newlyMarked = new List<IFreezableContainer>();
        var worklist = new Stack<IStarlarkValue>();
        HashSet<StarlarkModule>? visitedModules = null;

        try
        {
            ht.PushChildren(worklist);
            DrainFreezeWorklist(worklist, newlyMarked, ref visitedModules);
        }
        catch
        {
            for (var i = newlyMarked.Count - 1; i >= 0; i--)
                newlyMarked[i].RollbackFreeze();
            ht.RollbackFreeze();
            throw;
        }
    }

    private static void DrainFreezeWorklist(
        Stack<IStarlarkValue> worklist,
        List<IFreezableContainer> newlyMarked,
        ref HashSet<StarlarkModule>? visitedModules)
    {
        while (worklist.Count > 0)
        {
            var cur = worklist.Pop();
            if (cur is StarlarkNone or StarlarkBool or StarlarkInt or StarlarkFloat or StarlarkString or StarlarkBytes)
                continue;

            if (cur is IFreezableContainer container)
            {
                if (!container.IsFrozen && container.TryBeginFreeze())
                {
                    newlyMarked.Add(container);
                    if (container is StarlarkFunction fn)
                    {
                        if (container.ChildCount > 0)
                            container.PushChildren(worklist);
                        PushFunctionModuleForFreeze(fn.Module, ref visitedModules, worklist);
                    }
                    else if (container.ChildCount > 0 && HasUnfrozenChildren(container))
                    {
                        container.PushChildren(worklist);
                    }
                }
                else if (container is StarlarkFunction alreadyFrozenFn &&
                         HasUnfrozenModuleEntries(alreadyFrozenFn.Module))
                {
                    PushFunctionModuleForFreeze(alreadyFrozenFn.Module, ref visitedModules, worklist);
                }
            }
            else
            {
                cur.Freeze();
            }
        }
    }

    private static void PushFunctionModuleForFreeze(
        StarlarkModule module,
        ref HashSet<StarlarkModule>? visitedModules,
        Stack<IStarlarkValue> worklist)
    {
        visitedModules ??= new HashSet<StarlarkModule>(ReferenceEqualityComparer.Instance);
        if (!visitedModules.Add(module))
            return;

        foreach (var g in module.Globals)
        {
            if (g is not null)
                worklist.Push(g);
        }

        foreach (var pv in module.PredeclaredSlots)
        {
            if (pv is not null)
                worklist.Push(pv);
        }

        if (module.ReplGlobals is { } replGlobals)
        {
            foreach (var rv in replGlobals.Values)
                worklist.Push(rv);
        }
    }

    internal static void WalkValueGraph(
        IEnumerable<IStarlarkValue> roots,
        Action<IStarlarkValue> visitor,
        StarlarkThread? thread = null,
        string context = "value graph validation")
    {
        HashSet<object>? visited = null;
        var worklist = new Stack<IStarlarkValue>();
        var edges = 0;

        foreach (var root in roots)
        {
            thread?.Step();
            worklist.Push(root);
        }

        while (worklist.Count > 0)
        {
            if (thread is not null && (++edges & 63) == 0)
                thread.Step();

            var cur = worklist.Pop();
            if (cur is StarlarkNone or StarlarkBool or StarlarkInt or StarlarkFloat or StarlarkString or StarlarkBytes)
            {
                visitor(cur);
                continue;
            }

            visited ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
            if (!visited.Add(cur))
                continue;

            thread?.Step();
            visitor(cur);

            if (cur is IFreezableContainer container)
            {
                var childCount = container.ChildCount;
                if (childCount > 0)
                {
                    if (thread is not null)
                    {
                        if (childCount >= 64)
                            thread.Step(StarlarkThread.BulkStepCost(childCount));

                        var scratchBytes = AllocCost.SaturatingAdd(
                            AllocCost.SaturatingMul(visited.Count, AllocCost.HashEntryBytes),
                            AllocCost.SaturatingMul((long)worklist.Count + childCount, AllocCost.RefSlotBytes));
                        thread.CheckAlloc(scratchBytes, context);
                    }

                    container.PushChildren(worklist);
                }
            }
            else if (cur is not Hosting.StarlarkHostObject and not ISyntheticIntIterable)
            {
                if (cur is IIterableMapping extMap)
                {
                    var items = extMap.Items();
                    if (items.Count > 0)
                    {
                        if (thread is not null)
                        {
                            if (items.Count >= 32)
                                thread.Step(StarlarkThread.BulkStepCost((long)items.Count * 2));

                            var scratchBytes = AllocCost.SaturatingAdd(
                                AllocCost.SaturatingMul(visited.Count, AllocCost.HashEntryBytes),
                                AllocCost.SaturatingMul((long)worklist.Count + (long)items.Count * 2, AllocCost.RefSlotBytes));
                            thread.CheckAlloc(scratchBytes, context);
                        }

                        for (var i = 0; i < items.Count; i++)
                        {
                            worklist.Push(items[i].Index(0));
                            worklist.Push(items[i].Index(1));
                        }
                    }
                }
                else if (cur is IIndexable extIndexable)
                {
                    var len = extIndexable.Len;
                    if (len > 0)
                    {
                        if (thread is not null)
                        {
                            if (len >= 64)
                                thread.Step(StarlarkThread.BulkStepCost(len));

                            var scratchBytes = AllocCost.SaturatingAdd(
                                AllocCost.SaturatingMul(visited.Count, AllocCost.HashEntryBytes),
                                AllocCost.SaturatingMul((long)worklist.Count + len, AllocCost.RefSlotBytes));
                            thread.CheckAlloc(scratchBytes, context);
                        }

                        for (var i = 0; i < len; i++)
                            worklist.Push(extIndexable.Index(i));
                    }
                }

                if (cur is IHasAttrs extAttrs and not Lib.TimeModule.StarlarkDuration and not Lib.TimeModule.StarlarkTime)
                {
                    var attrNames = extAttrs.AttrNames();
                    for (var i = 0; i < attrNames.Count; i++)
                    {
                        if (thread is not null)
                        {
                            thread.Step();
                            var scratchBytes = AllocCost.SaturatingAdd(
                                AllocCost.SaturatingMul(visited.Count, AllocCost.HashEntryBytes),
                                AllocCost.SaturatingMul((long)worklist.Count + 1, AllocCost.RefSlotBytes));
                            thread.CheckAlloc(scratchBytes, context);
                        }

                        IStarlarkValue? attrVal;
                        try
                        {
                            attrVal = extAttrs is IHasAttrsWithThread withThread
                                ? withThread.Attr(attrNames[i], thread)
                                : extAttrs.Attr(attrNames[i]);
                        }
                        catch (StarlarkEvalException ex) when (
                            thread is null ||
                            (thread.CancelReason is null &&
                             ex.Kind is StarlarkErrorKind.Evaluation or StarlarkErrorKind.TypeError))
                        {
                            // At configuration time (thread is null) or for non-budget Evaluation/TypeError getters,
                            // skip throwing synthetic attributes; active thread limits, host errors, and cancellations propagate.
                            continue;
                        }

                        if (attrVal is not null)
                            worklist.Push(attrVal);
                    }
                }
            }

            if (cur is StarlarkFunction fn && visited.Add(fn.Module))
            {
                var mod = fn.Module;
                var modCount = (long)mod.Globals.Length + mod.PredeclaredSlots.Length + (mod.ReplGlobals?.Count ?? 0);
                if (modCount > 0)
                {
                    if (thread is not null)
                    {
                        if (modCount >= 64)
                            thread.Step(StarlarkThread.BulkStepCost(modCount));

                        var scratchBytes = AllocCost.SaturatingAdd(
                            AllocCost.SaturatingMul(visited.Count, AllocCost.HashEntryBytes),
                            AllocCost.SaturatingMul(worklist.Count + modCount, AllocCost.RefSlotBytes));
                        thread.CheckAlloc(scratchBytes, context);
                    }

                    foreach (var g in mod.Globals)
                    {
                        if (g is not null)
                            worklist.Push(g);
                    }

                    foreach (var pv in mod.PredeclaredSlots)
                    {
                        if (pv is not null)
                            worklist.Push(pv);
                    }

                    if (mod.ReplGlobals is { Count: > 0 } replGlobals)
                    {
                        foreach (var rv in replGlobals.Values)
                            worklist.Push(rv);
                    }
                }
            }
        }
    }

    internal static uint Hash(IStarlarkValue v, StarlarkThread? thread = null) =>
        HashDepth(v, thread?.MaxTraversalDepth ?? StarlarkThread.DefaultMaxTraversalDepth, thread);

    internal static uint HashDepth(IStarlarkValue v, int remainingDepth, StarlarkThread? thread = null)
    {
        if (remainingDepth < 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new StarlarkEvalException("hashing exceeded maximum nesting depth", StarlarkErrorKind.TraversalLimitExceeded);

        if (v is IHasHashDepth depthAware)
            return depthAware.HashDepth(remainingDepth, thread);

        if (thread is not null)
        {
            if (v is StarlarkString s)
                thread.Step(StarlarkThread.BulkStepCost(s.ApproxLen));
            else if (v is StarlarkBytes b)
                thread.Step(StarlarkThread.BulkStepCost(b.Len));
            else
                thread.Step();
        }

        return v.Hash();
    }

    public static string ToString(IStarlarkValue v, StarlarkThread? thread = null)
    {
        var sb = new StringBuilder();
        WriteValue(sb, v, path: null, thread, thread?.MaxTraversalDepth ?? StarlarkThread.DefaultMaxTraversalDepth);
        if (sb.Length > 0)
            thread?.ChargeAlloc(AllocCost.StringBaseBytes, "str");
        return sb.ToString();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AppendChecked(StringBuilder outBuf, string text, StarlarkThread? thread)
    {
        thread?.ChargeAlloc((long)text.Length * 2, "str");
        outBuf.Append(text);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AppendChecked(StringBuilder outBuf, char ch, StarlarkThread? thread)
    {
        thread?.ChargeAlloc(2, "str");
        outBuf.Append(ch);
    }

    internal static void WriteValue(
        StringBuilder outBuf, IStarlarkValue? x, List<IStarlarkValue>? path, StarlarkThread? thread = null) =>
        WriteValue(outBuf, x, path, thread, thread?.MaxTraversalDepth ?? StarlarkThread.DefaultMaxTraversalDepth);

    internal static void WriteValue(
        StringBuilder outBuf, IStarlarkValue? x, List<IStarlarkValue>? path, StarlarkThread? thread, int remainingDepth)
    {
        if (remainingDepth < 0 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new StarlarkEvalException("formatting exceeded maximum nesting depth", StarlarkErrorKind.TraversalLimitExceeded);

        thread?.Step();

        switch (x)
        {
            case null:
                AppendChecked(outBuf, "<nil>", thread);
                break;

            case StarlarkNone:
                AppendChecked(outBuf, "None", thread);
                break;

            case StarlarkInt i:
                if (thread is not null && !i.TryToInt64(out _))
                {
                    var bitLen = BigInteger.Abs(i.ToBigInteger()).GetBitLength();
                    var estChars = (long)Math.Floor(Math.Max(0, bitLen - 1) * 0.3010299956639812) + (i.Sign < 0 ? 2 : 1);
                    thread.CheckAlloc(AllocCost.SaturatingMul(estChars, 2), "str");
                    var words = (bitLen + 63) >> 6;
                    thread.Step(StarlarkThread.BulkStepCost(AllocCost.SaturatingMul(words, words), divisor: 16));
                }
                AppendChecked(outBuf, i.ToString(), thread);
                break;

            case StarlarkBool b:
                AppendChecked(outBuf, b.Value ? "True" : "False", thread);
                break;

            case StarlarkString s:
                if (thread is not null)
                {
                    if (s.Len >= 64)
                        thread.Step(StarlarkThread.BulkStepCost(s.Len));
                    thread.CheckAlloc(AllocCost.SaturatingMul((long)s.Len + 2, 2), "str");
                }
                AppendChecked(outBuf, s.ToString(), thread);
                break;

            case StarlarkBytes bytes:
                if (thread is not null)
                {
                    if (bytes.Len >= 64)
                        thread.Step(StarlarkThread.BulkStepCost(bytes.Len));
                    thread.CheckAlloc(AllocCost.SaturatingMul((long)bytes.Len + 3, 2), "str");
                }
                AppendChecked(outBuf, bytes.ToString(), thread);
                break;

            case StarlarkList list:
                AppendChecked(outBuf, '[', thread);
                if (PathContains(path, list))
                {
                    AppendChecked(outBuf, "...", thread);
                }
                else
                {
                    path ??= [];
                    path.Add(list);
                    try
                    {
                        for (var i = 0; i < list.Elems.Count; i++)
                        {
                            if (i > 0) AppendChecked(outBuf, ", ", thread);
                            WriteValue(outBuf, list.Elems[i], path, thread, remainingDepth - 1);
                        }
                    }
                    finally
                    {
                        path.RemoveAt(path.Count - 1);
                    }
                }
                AppendChecked(outBuf, ']', thread);
                break;

            case StarlarkTuple tuple:
                AppendChecked(outBuf, '(', thread);
                for (var i = 0; i < tuple.Elems.Length; i++)
                {
                    if (i > 0) AppendChecked(outBuf, ", ", thread);
                    WriteValue(outBuf, tuple.Elems[i], path, thread, remainingDepth - 1);
                }
                if (tuple.Elems.Length == 1)
                    AppendChecked(outBuf, ',', thread);
                AppendChecked(outBuf, ')', thread);
                break;

            case StarlarkFunction fn:
                AppendChecked(outBuf, $"<function {fn.Name}>", thread);
                break;

            case StarlarkBuiltin b:
                if (b.Receiver is not null)
                    AppendChecked(outBuf, $"<built-in method {b.Name} of {b.Receiver.TypeName} value>", thread);
                else
                    AppendChecked(outBuf, $"<built-in function {b.Name}>", thread);
                break;

            case StarlarkDict dict:
                AppendChecked(outBuf, '{', thread);
                if (PathContains(path, dict))
                {
                    AppendChecked(outBuf, "...", thread);
                }
                else
                {
                    path ??= [];
                    path.Add(dict);
                    try
                    {
                        var first = true;
                        for (var e = dict.Ht.Head; e is not null; e = e.Next)
                        {
                            if (!first) AppendChecked(outBuf, ", ", thread);
                            first = false;
                            WriteValue(outBuf, e.Key, path, thread, remainingDepth - 1);
                            AppendChecked(outBuf, ": ", thread);
                            WriteValue(outBuf, e.Value, path, thread, remainingDepth - 1);
                        }
                    }
                    finally
                    {
                        path.RemoveAt(path.Count - 1);
                    }
                }
                AppendChecked(outBuf, '}', thread);
                break;

            case StarlarkSet set:
                AppendChecked(outBuf, "set([", thread);
                for (var e = set.Ht.Head; e is not null; e = e.Next)
                {
                    if (e != set.Ht.Head) AppendChecked(outBuf, ", ", thread);
                    WriteValue(outBuf, e.Key, path, thread, remainingDepth - 1);
                }
                AppendChecked(outBuf, "])", thread);
                break;

            case IWriteValue custom:
                custom.WriteValue(outBuf, path, thread, remainingDepth);
                break;

            default:
                AppendChecked(outBuf, x.ToString() ?? "", thread);
                break;
        }
    }

    private static IReadOnlyList<string> BuildSortedAttrNames(FrozenDictionary<string, StarlarkBuiltinFunc> methods)
    {
        var names = new string[methods.Count];
        var i = 0;
        foreach (var key in methods.Keys)
            names[i++] = key;
        Array.Sort(names, StringComparer.Ordinal);
        return Array.AsReadOnly(names);
    }

    internal static IStarlarkValue? BuiltinAttr(IStarlarkValue recv, string name, FrozenDictionary<string, StarlarkBuiltinFunc> methods) =>
        methods.TryGetValue(name, out var fn) ? new StarlarkBuiltin(name, fn, recv) : null;

    internal static IReadOnlyList<string> BuiltinAttrNames(FrozenDictionary<string, StarlarkBuiltinFunc> methods) =>
        BuildSortedAttrNames(methods);

    internal static bool PathContains(List<IStarlarkValue>? path, IStarlarkValue x)
    {
        if (path is null)
            return false;
        foreach (var item in path)
        {
            if (ReferenceEquals(item, x))
                return true;
        }
        return false;
    }

    public static bool Equal(IStarlarkValue x, IStarlarkValue y) =>
        Equal(x, y, thread: null);

    public static bool Equal(IStarlarkValue x, IStarlarkValue y, StarlarkThread? thread)
    {
        if (x is StarlarkString sx)
        {
            if (y is not StarlarkString sy)
            {
                thread?.Step();
                return false;
            }
            if (ReferenceEquals(sx, sy))
            {
                thread?.Step();
                return true;
            }
            thread?.Step(StarlarkThread.BulkStepCost(Math.Min(sx.ApproxLen, sy.ApproxLen)));
            return sx.EqualsString(sy);
        }
        return EqualDepth(x, y, thread?.MaxCompareDepth ?? DefaultCompareLimit, thread);
    }

    public static bool EqualDepth(IStarlarkValue x, IStarlarkValue y, int depth) =>
        CompareDepth(Token.EQL, x, y, depth, thread: null);

    internal static bool EqualDepth(IStarlarkValue x, IStarlarkValue y, int depth, StarlarkThread? thread) =>
        CompareDepth(Token.EQL, x, y, depth, thread);

    public static bool Compare(Token op, IStarlarkValue x, IStarlarkValue y) =>
        Compare(op, x, y, thread: null);

    public static bool Compare(Token op, IStarlarkValue x, IStarlarkValue y, StarlarkThread? thread) =>
        CompareDepth(op, x, y, thread?.MaxCompareDepth ?? DefaultCompareLimit, thread);

    public static bool CompareDepth(Token op, IStarlarkValue x, IStarlarkValue y, int depth) =>
        CompareDepth(op, x, y, depth, thread: null);

    internal static bool CompareDepth(Token op, IStarlarkValue x, IStarlarkValue y, int depth, StarlarkThread? thread)
    {
        if (depth < 1)
            throw new StarlarkEvalException("comparison exceeded maximum recursion depth", StarlarkErrorKind.TraversalLimitExceeded);

        thread?.Step();

        if (SameType(x, y))
        {
            if (x is IComparableValueWithThread xCompThread)
                return xCompThread.CompareSameType(op, y, depth, thread);

            if (x is IComparableValue xComp)
                return xComp.CompareSameType(op, y, depth);

            if (x is ITotallyOrdered xOrd)
                return ThreeWay(op, xOrd.Cmp(y, depth));

            return op switch
            {
                Token.EQL => ReferenceEquals(x, y),
                Token.NEQ => !ReferenceEquals(x, y),
                _ => throw new StarlarkEvalException($"{x.TypeName} {op.ToTokenString()} {y.TypeName} not implemented"),
            };
        }

        // Cross-type int / float comparisons
        if (x is StarlarkInt xi && y is StarlarkFloat yf)
        {
            int cmp;
            if (double.IsNaN(yf.Value)) cmp = -1;
            else if (StarlarkFloat.IsFinite(yf.Value)) cmp = xi.CompareToFiniteDouble(yf.Value);
            else cmp = yf.Value > 0 ? -1 : +1;
            return ThreeWay(op, cmp);
        }

        if (x is StarlarkFloat xf && y is StarlarkInt yi)
        {
            int cmp;
            if (double.IsNaN(xf.Value)) cmp = +1;
            else if (StarlarkFloat.IsFinite(xf.Value)) cmp = -yi.CompareToFiniteDouble(xf.Value);
            else cmp = xf.Value > 0 ? +1 : -1;
            return ThreeWay(op, cmp);
        }

        return op switch
        {
            Token.EQL => false,
            Token.NEQ => true,
            _ => throw new StarlarkEvalException($"{x.TypeName} {op.ToTokenString()} {y.TypeName} not implemented"),
        };
    }

    internal static bool SliceCompare(
        Token op,
        IReadOnlyList<IStarlarkValue> x,
        IReadOnlyList<IStarlarkValue> y,
        int depth,
        StarlarkThread? thread = null)
    {
        if (x.Count != y.Count && op is Token.EQL or Token.NEQ)
            return op == Token.NEQ;

        var n = Math.Min(x.Count, y.Count);
        for (var i = 0; i < n; i++)
        {
            if (!EqualDepth(x[i], y[i], depth - 1, thread))
            {
                return op switch
                {
                    Token.EQL => false,
                    Token.NEQ => true,
                    _ => CompareDepth(op, x[i], y[i], depth - 1, thread),
                };
            }
        }

        return ThreeWay(op, x.Count - y.Count);
    }

    private static bool SameType(IStarlarkValue x, IStarlarkValue y) => x.GetType() == y.GetType();

    public static bool ThreeWay(Token op, int cmp) => op switch
    {
        Token.EQL => cmp == 0,
        Token.NEQ => cmp != 0,
        Token.LE => cmp <= 0,
        Token.LT => cmp < 0,
        Token.GE => cmp >= 0,
        Token.GT => cmp > 0,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    public static int Len(IStarlarkValue x) => x switch
    {
        StarlarkString s => s.Len,
        IIndexable idx => idx.Len,
        ISequence seq => seq.Len,
        _ => -1,
    };

    public static IStarlarkIterator? Iterate(IStarlarkValue x) =>
        x is IIterable iter ? iter.Iterate() : null;
}

/// <summary>
/// Reflection-free, NativeAOT- and trimming-safe scalar conversion extensions for <see cref="IStarlarkValue"/>.
/// </summary>
public static class StarlarkValueExtensions
{
    public static bool TryGetString(this IStarlarkValue value, [NotNullWhen(true)] out string? result)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is StarlarkString s)
        {
            result = s.Value;
            return true;
        }
        result = null;
        return false;
    }

    public static string AsString(this IStarlarkValue value) =>
        value.TryGetString(out var s)
            ? s
            : throw new StarlarkEvalException($"got {value.TypeName}, want string", StarlarkErrorKind.TypeError);

    public static bool TryGetBoolean(this IStarlarkValue value, out bool result)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is StarlarkBool b)
        {
            result = b.Value;
            return true;
        }
        result = false;
        return false;
    }

    public static bool AsBoolean(this IStarlarkValue value) =>
        value.TryGetBoolean(out var b)
            ? b
            : throw new StarlarkEvalException($"got {value.TypeName}, want bool", StarlarkErrorKind.TypeError);

    public static bool TryGetInt64(this IStarlarkValue value, out long result)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is StarlarkInt i && i.TryToInt64(out result))
            return true;
        result = 0;
        return false;
    }

    public static long AsInt64(this IStarlarkValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is not StarlarkInt i)
            throw new StarlarkEvalException($"got {value.TypeName}, want int", StarlarkErrorKind.TypeError);
        return StarlarkInt.AsInt64(i);
    }

    public static bool TryGetInt32(this IStarlarkValue value, out int result)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is StarlarkInt i && i.TryToInt64(out var i64) && i64 is >= int.MinValue and <= int.MaxValue)
        {
            result = (int)i64;
            return true;
        }
        result = 0;
        return false;
    }

    public static int AsInt32(this IStarlarkValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is not StarlarkInt i)
            throw new StarlarkEvalException($"got {value.TypeName}, want int", StarlarkErrorKind.TypeError);
        return StarlarkInt.AsInt32(i);
    }

    public static bool TryGetBigInteger(this IStarlarkValue value, out BigInteger result)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is StarlarkInt i)
        {
            result = i.ToBigInteger();
            return true;
        }
        result = BigInteger.Zero;
        return false;
    }

    public static BigInteger AsBigInteger(this IStarlarkValue value) =>
        value.TryGetBigInteger(out var bi)
            ? bi
            : throw new StarlarkEvalException($"got {value.TypeName}, want int", StarlarkErrorKind.TypeError);

    public static bool TryGetDouble(this IStarlarkValue value, out double result)
    {
        ArgumentNullException.ThrowIfNull(value);
        return StarlarkFloat.TryAsDouble(value, out result);
    }

    public static double AsDouble(this IStarlarkValue value) =>
        value.TryGetDouble(out var d)
            ? d
            : throw new StarlarkEvalException($"got {value.TypeName}, want float or int", StarlarkErrorKind.TypeError);

    public static bool TryGetDecimal(this IStarlarkValue value, out decimal result)
    {
        ArgumentNullException.ThrowIfNull(value);
        switch (value)
        {
            case StarlarkInt iv:
                if (iv.TryToInt64(out var i64))
                {
                    result = new decimal(i64);
                    return true;
                }
                var bi = iv.ToBigInteger();
                if (BigInteger.Abs(bi).GetBitLength() > 96)
                {
                    result = default;
                    return false;
                }
                result = (decimal)bi;
                return true;

            case StarlarkFloat fv:
                if (!double.IsFinite(fv.Value))
                {
                    result = default;
                    return false;
                }
                try
                {
                    result = (decimal)fv.Value;
                    return true;
                }
                catch (OverflowException)
                {
                    result = default;
                    return false;
                }

            case StarlarkString sv:
                {
                    var span = sv.Value.AsSpan().Trim();
                    if (!IsValidAsciiDecimal(span))
                    {
                        result = default;
                        return false;
                    }
                    const NumberStyles styles =
                        NumberStyles.AllowLeadingSign |
                        NumberStyles.AllowDecimalPoint |
                        NumberStyles.AllowExponent;
                    return decimal.TryParse(span, styles, CultureInfo.InvariantCulture, out result);
                }

            default:
                result = default;
                return false;
        }
    }

    public static decimal AsDecimal(this IStarlarkValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is not (StarlarkInt or StarlarkFloat or StarlarkString))
            throw new StarlarkEvalException($"got {value.TypeName}, want float, int, or decimal string", StarlarkErrorKind.TypeError);
        if (value.TryGetDecimal(out var dec))
            return dec;
        if (value is StarlarkInt)
            throw new StarlarkEvalException("int value out of range for decimal");
        throw new StarlarkEvalException($"cannot convert {value} to decimal");
    }

    public static bool TryGetBytes(this IStarlarkValue value, [NotNullWhen(true)] out byte[]? result)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is StarlarkBytes b)
        {
            result = b.ToByteArray();
            return true;
        }
        result = null;
        return false;
    }

    public static byte[] AsByteArray(this IStarlarkValue value) =>
        value.TryGetBytes(out var bytes)
            ? bytes
            : throw new StarlarkEvalException($"got {value.TypeName}, want bytes", StarlarkErrorKind.TypeError);

    public static ReadOnlySpan<byte> AsBytes(this IStarlarkValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is StarlarkBytes b)
            return b.Bytes;
        throw new StarlarkEvalException($"got {value.TypeName}, want bytes", StarlarkErrorKind.TypeError);
    }

    private static bool IsValidAsciiDecimal(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
            return false;

        var i = 0;
        if (span[i] is '+' or '-')
            i++;

        var hasDigits = false;
        while (i < span.Length && span[i] is >= '0' and <= '9')
        {
            hasDigits = true;
            i++;
        }

        if (i < span.Length && span[i] == '.')
        {
            i++;
            while (i < span.Length && span[i] is >= '0' and <= '9')
            {
                hasDigits = true;
                i++;
            }
        }

        if (!hasDigits)
            return false;

        if (i < span.Length && span[i] is 'e' or 'E')
        {
            i++;
            if (i < span.Length && span[i] is '+' or '-')
                i++;
            var hasExp = false;
            while (i < span.Length && span[i] is >= '0' and <= '9')
            {
                hasExp = true;
                i++;
            }
            if (!hasExp)
                return false;
        }

        return i == span.Length;
    }
}