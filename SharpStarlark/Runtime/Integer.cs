using System;
using System.Globalization;
using System.Numerics;
using SharpStarlark.Syntax;

namespace SharpStarlark.Runtime;

/// <summary>
/// Arbitrary-precision Starlark integer (ported from starlark/int.go + int_generic.go).
/// Stores all signed 64-bit values inline in a 32-byte object layout without BigInteger heap arrays;
/// values outside [long.MinValue, long.MaxValue] allocate a BigPayload box.
/// </summary>
public sealed class StarlarkInt : IStarlarkValue, ITotallyOrdered, IHasUnary
{
    internal const int CacheMin = -128;
    internal const int CacheMax = 1024;

    private sealed class BigPayload(BigInteger value)
    {
        public readonly BigInteger Value = value;
    }

    private static readonly BigInteger MinInt64Big = new(long.MinValue);
    private static readonly BigInteger MaxInt64Big = new(long.MaxValue);
    private static readonly BigInteger MaxUInt64Big = new(ulong.MaxValue);
    private static readonly StarlarkInt[] SmallCache = BuildSmallCache();

    public static readonly StarlarkInt Zero = SmallCache[0 - CacheMin];
    public static readonly StarlarkInt One = SmallCache[1 - CacheMin];

    private readonly long _small;
    private readonly BigPayload? _big;

    private StarlarkInt(long small)
    {
        _small = small;
        _big = null;
    }

    private StarlarkInt(BigPayload big)
    {
        _small = 0;
        _big = big;
    }

    internal bool IsInline64 => _big is null;

    internal bool IsSmallCached => _big is null && _small is >= CacheMin and <= CacheMax;

    private static StarlarkInt[] BuildSmallCache()
    {
        var cache = new StarlarkInt[CacheMax - CacheMin + 1];
        for (var i = CacheMin; i <= CacheMax; i++)
            cache[i - CacheMin] = new StarlarkInt(i);
        return cache;
    }

    public static StarlarkInt Of(int x) =>
        x is >= CacheMin and <= CacheMax
            ? SmallCache[x - CacheMin]
            : new StarlarkInt(x);

    public static StarlarkInt Of(long x) =>
        x is >= CacheMin and <= CacheMax
            ? SmallCache[(int)x - CacheMin]
            : new StarlarkInt(x);

    public static StarlarkInt Of(uint x) =>
        x <= CacheMax
            ? SmallCache[(int)x - CacheMin]
            : new StarlarkInt(x);

    public static StarlarkInt Of(ulong x) =>
        x <= (ulong)long.MaxValue
            ? Of((long)x)
            : new StarlarkInt(new BigPayload(new BigInteger(x)));

    public static StarlarkInt Of(BigInteger x) =>
        x >= MinInt64Big && x <= MaxInt64Big
            ? Of((long)x)
            : new StarlarkInt(new BigPayload(x));

    public string TypeName => "int";

    public void Freeze() { } // immutable

    public bool Truth => _big is not null || _small != 0;

    public override string ToString() =>
        _big is not null
            ? _big.Value.ToString(CultureInfo.InvariantCulture)
            : _small.ToString(CultureInfo.InvariantCulture);

    public uint Hash() => _big is not null ? HashLow32((uint)(BigInteger.Abs(_big.Value) & uint.MaxValue)) : HashInt64(_small);

    internal static uint HashInt64(long small)
    {
        uint lo;
        if (small is >= int.MinValue and <= int.MaxValue)
            lo = unchecked((uint)small);
        else
            lo = (uint)unchecked(small < 0 ? (ulong)(-(small + 1)) + 1UL : (ulong)small);

        return HashLow32(lo);
    }

    internal static uint HashLow32(uint lo) => unchecked(12582917u * (lo + 3u));

    public int Sign => _big is not null ? _big.Value.Sign : Math.Sign(_small);

    public bool TryToInt64(out long value)
    {
        if (_big is null)
        {
            value = _small;
            return true;
        }
        value = 0;
        return false;
    }

    public bool TryToUInt64(out ulong value)
    {
        if (_big is null)
        {
            if (_small < 0)
            {
                value = 0;
                return false;
            }
            value = (ulong)_small;
            return true;
        }
        if (_big.Value.Sign > 0 && _big.Value <= MaxUInt64Big)
        {
            value = (ulong)_big.Value;
            return true;
        }
        value = 0;
        return false;
    }

    public BigInteger ToBigInteger() =>
        _big is not null ? _big.Value : new BigInteger(_small);

    internal double ToDouble()
    {
        if (_big is null)
            return (double)_small;

        var big = _big.Value;
        var neg = big.Sign < 0;
        var abs = BigInteger.Abs(big);
        var bitLen = (int)abs.GetBitLength();

        if (bitLen > 1024)
            return neg ? double.NegativeInfinity : double.PositiveInfinity;

        var shift = bitLen - 53;
        var sig = (ulong)(abs >> shift);
        var mask = (BigInteger.One << shift) - 1;
        var rem = abs & mask;
        var half = BigInteger.One << (shift - 1);

        if (rem > half || (rem == half && (sig & 1UL) != 0))
        {
            sig++;
            if (sig == (1UL << 53))
            {
                sig >>= 1;
                shift++;
                if (bitLen + 1 > 1024)
                    return neg ? double.NegativeInfinity : double.PositiveInfinity;
            }
        }

        var expBits = (ulong)(1023 + shift + 52) << 52;
        var mantBits = sig & ((1UL << 52) - 1);
        var bits = (neg ? (1UL << 63) : 0UL) | expBits | mantBits;
        return BitConverter.UInt64BitsToDouble(bits);
    }

    internal double ToFiniteDouble()
    {
        var d = ToDouble();
        if (double.IsInfinity(d))
            throw new StarlarkEvalException("int too large to convert to float");
        return d;
    }

    public IStarlarkValue? Unary(Token op) => op switch
    {
        Token.MINUS => Zero.Sub(this),
        Token.PLUS => this,
        Token.TILDE => Not(),
        _ => null,
    };

    public int Cmp(IStarlarkValue other, int depth)
    {
        var j = (StarlarkInt)other;
        if (_big is not null || j._big is not null)
            return ToBigInteger().CompareTo(j.ToBigInteger());
        return _small.CompareTo(j._small);
    }

    /// <summary>
    /// Exact comparison against a finite IEEE-754 double (matches Go's x.rational().Cmp(y.rational())).
    /// </summary>
    internal int CompareToFiniteDouble(double d)
    {
        DecomposeFiniteDouble(d, out var mantissa, out var exp2);
        var x = ToBigInteger();
        var m = new BigInteger(mantissa);

        if (exp2 >= 0)
            return x.CompareTo(m << exp2);

        return (x << -exp2).CompareTo(m);
    }

    private static StarlarkInt FromInt128(Int128 value) =>
        value >= long.MinValue && value <= long.MaxValue
            ? Of((long)value)
            : Of((BigInteger)value);

    public StarlarkInt Add(StarlarkInt y) =>
        _big is not null || y._big is not null
            ? Of(ToBigInteger() + y.ToBigInteger())
            : FromInt128((Int128)_small + y._small);

    public StarlarkInt Sub(StarlarkInt y) =>
        _big is not null || y._big is not null
            ? Of(ToBigInteger() - y.ToBigInteger())
            : FromInt128((Int128)_small - y._small);

    public StarlarkInt Mul(StarlarkInt y) =>
        _big is not null || y._big is not null
            ? Of(ToBigInteger() * y.ToBigInteger())
            : FromInt128((Int128)_small * y._small);

    public StarlarkInt Or(StarlarkInt y) =>
        _big is not null || y._big is not null
            ? Of(ToBigInteger() | y.ToBigInteger())
            : Of(_small | y._small);

    public StarlarkInt And(StarlarkInt y) =>
        _big is not null || y._big is not null
            ? Of(ToBigInteger() & y.ToBigInteger())
            : Of(_small & y._small);

    public StarlarkInt Xor(StarlarkInt y) =>
        _big is not null || y._big is not null
            ? Of(ToBigInteger() ^ y.ToBigInteger())
            : Of(_small ^ y._small);

    public StarlarkInt Not() =>
        _big is not null
            ? Of(~_big.Value)
            : Of(~_small);

    public StarlarkInt Lsh(int shift)
    {
        if (shift == 0 || Sign == 0)
            return this;
        if (_big is null && shift < 63)
        {
            var shifted = (Int128)_small << shift;
            if (shifted >= long.MinValue && shifted <= long.MaxValue)
                return Of((long)shifted);
        }
        return Of(ToBigInteger() << shift);
    }

    public StarlarkInt Rsh(int shift)
    {
        if (shift == 0 || Sign == 0)
            return this;
        if (_big is null)
            return shift >= 63 ? (_small < 0 ? Of(-1) : Zero) : Of(_small >> shift);
        return Of(ToBigInteger() >> shift);
    }

    /// <summary>Python/Starlark floor division (precondition: y != 0).</summary>
    public StarlarkInt Div(StarlarkInt y)
    {
        if (_big is not null || y._big is not null)
        {
            var xb = ToBigInteger();
            var yb = y.ToBigInteger();
            var quo = BigInteger.DivRem(xb, yb, out var rem);
            if ((xb.Sign < 0) != (yb.Sign < 0) && !rem.IsZero)
                quo -= BigInteger.One;
            return Of(quo);
        }

        if (_small == long.MinValue && y._small == -1)
            return FromInt128(-(Int128)long.MinValue);

        var q = _small / y._small;
        var r = _small % y._small;
        if ((_small < 0) != (y._small < 0) && r != 0)
            q -= 1;
        return Of(q);
    }

    /// <summary>Python/Starlark floor modulo (precondition: y != 0).</summary>
    public StarlarkInt Mod(StarlarkInt y)
    {
        if (_big is not null || y._big is not null)
        {
            var xb = ToBigInteger();
            var yb = y.ToBigInteger();
            BigInteger.DivRem(xb, yb, out var rem);
            if ((xb.Sign < 0) != (yb.Sign < 0) && !rem.IsZero)
                rem += yb;
            return Of(rem);
        }

        if (_small == long.MinValue && y._small == -1)
            return Zero;

        var r = _small % y._small;
        if ((_small < 0) != (y._small < 0) && r != 0)
            r += y._small;
        return Of(r);
    }

    public static int AsInt32(IStarlarkValue x)
    {
        if (x is not StarlarkInt i)
            throw new StarlarkEvalException($"got {x.TypeName}, want int");
        if (i._big is not null || i._small is < int.MinValue or > int.MaxValue)
            throw new StarlarkEvalException($"{i} out of range");
        return (int)i._small;
    }

    public static long AsInt64(IStarlarkValue x)
    {
        if (x is not StarlarkInt i)
            throw new StarlarkEvalException($"got {x.TypeName}, want int");
        if (i._big is not null)
            throw new StarlarkEvalException($"{i} out of range (want value in signed 64-bit range)");
        return i._small;
    }

    public static byte AsByte(IStarlarkValue x)
    {
        if (x is not StarlarkInt i)
            throw new StarlarkEvalException($"got {x.TypeName}, want int");
        if (i._big is not null || i._small is < 0 or > byte.MaxValue)
            throw new StarlarkEvalException($"{i} out of range (want value in unsigned 8-bit range)");
        return (byte)i._small;
    }

    public static StarlarkInt NumberToInt(IStarlarkValue x) => x switch
    {
        StarlarkInt i => i,
        StarlarkFloat f => FiniteDoubleToIntChecked(f.Value),
        _ => throw new StarlarkEvalException($"cannot convert {x.TypeName} to int"),
    };

    private static StarlarkInt FiniteDoubleToIntChecked(double d)
    {
        if (double.IsInfinity(d))
            throw new StarlarkEvalException("cannot convert float infinity to integer");
        if (double.IsNaN(d))
            throw new StarlarkEvalException("cannot convert float NaN to integer");
        return FiniteDoubleToInt(d);
    }

    internal static StarlarkInt FiniteDoubleToInt(double d)
    {
        if (d >= -9223372036854775808.0 && d < 9223372036854775808.0)
            return Of((long)d);

        DecomposeFiniteDouble(d, out var mantissa, out var exp2);
        var m = new BigInteger(mantissa);
        return exp2 >= 0 ? Of(m << exp2) : Of(m / (BigInteger.One << -exp2));
    }

    private static void DecomposeFiniteDouble(double d, out long mantissa, out int exp2)
    {
        var bits = BitConverter.DoubleToUInt64Bits(d);
        var negative = (bits >> 63) != 0;
        var biasedExp = (int)((bits >> 52) & 0x7FF);
        var frac = (long)(bits & 0x000F_FFFF_FFFF_FFFFUL);

        if (biasedExp == 0)
        {
            mantissa = frac;
            exp2 = -1074;
        }
        else
        {
            mantissa = (1L << 52) | frac;
            exp2 = biasedExp - 1075;
        }

        if (negative)
            mantissa = -mantissa;
    }
}