using System;
using System.Collections.Generic;
using SharpStarlark.Runtime;

namespace SharpStarlark.Lib;

/// <summary>
/// Starlark <c>math</c> standard library module (ported from go.starlark.net/lib/math/math.go).
/// </summary>
public static class MathModule
{
    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule(
            "math",
            new Dictionary<string, IStarlarkValue>(StringComparer.Ordinal)
            {
                ["ceil"] = new StarlarkBuiltin("ceil", Ceil),
                ["copysign"] = NewBinaryBuiltin("copysign", GoCopySign),
                ["fabs"] = NewUnaryBuiltin("fabs", Math.Abs),
                ["floor"] = new StarlarkBuiltin("floor", Floor),
                ["mod"] = NewBinaryBuiltin("mod", static (x, y) => x % y),
                ["pow"] = NewBinaryBuiltin("pow", Math.Pow),
                ["remainder"] = NewBinaryBuiltin("remainder", Math.IEEERemainder),
                ["round"] = NewUnaryBuiltin("round", static x => Math.Round(x, MidpointRounding.AwayFromZero)),

                ["exp"] = NewUnaryBuiltin("exp", Math.Exp),
                ["sqrt"] = NewUnaryBuiltin("sqrt", Math.Sqrt),

                ["acos"] = NewUnaryBuiltin("acos", Math.Acos),
                ["asin"] = NewUnaryBuiltin("asin", Math.Asin),
                ["atan"] = NewUnaryBuiltin("atan", Math.Atan),
                ["atan2"] = NewBinaryBuiltin("atan2", Math.Atan2),
                ["cos"] = NewUnaryBuiltin("cos", Math.Cos),
                ["hypot"] = NewBinaryBuiltin("hypot", double.Hypot),
                ["sin"] = NewUnaryBuiltin("sin", Math.Sin),
                ["tan"] = NewUnaryBuiltin("tan", Math.Tan),

                ["degrees"] = NewUnaryBuiltin("degrees", Degrees),
                ["radians"] = NewUnaryBuiltin("radians", Radians),

                ["acosh"] = NewUnaryBuiltin("acosh", Math.Acosh),
                ["asinh"] = NewUnaryBuiltin("asinh", Math.Asinh),
                ["atanh"] = NewUnaryBuiltin("atanh", Math.Atanh),
                ["cosh"] = NewUnaryBuiltin("cosh", Math.Cosh),
                ["sinh"] = NewUnaryBuiltin("sinh", Math.Sinh),
                ["tanh"] = NewUnaryBuiltin("tanh", Math.Tanh),

                ["log"] = new StarlarkBuiltin("log", Log),

                ["gamma"] = NewUnaryBuiltin("gamma", Gamma),

                ["e"] = new StarlarkFloat(Math.E),
                ["pi"] = new StarlarkFloat(Math.PI),
            });
        module.Freeze();
        return module;
    }

    private static double GoCopySign(double x, double y)
    {
        // Go's canonical NaN (0x7FF8000000000001) has a positive sign bit (0),
        // whereas .NET's double.NaN (0xFFF8000000000000) has a negative sign bit (1).
        var yNeg = !double.IsNaN(y) && double.IsNegative(y);
        var mag = Math.Abs(x);
        return yNeg ? -mag : mag;
    }

    private sealed class FloatOrIntUnpacker(double defaultValue = 0.0) : IUnpacker
    {
        public double Value { get; private set; } = defaultValue;

        public void Unpack(IStarlarkValue v)
        {
            switch (v)
            {
                case StarlarkInt i:
                    Value = i.ToDouble();
                    return;
                case StarlarkFloat f:
                    Value = f.Value;
                    return;
                default:
                    throw new StarlarkEvalException($"got {v.TypeName}, want float or int");
            }
        }
    }

    private static StarlarkBuiltin NewUnaryBuiltin(string name, Func<double, double> fn) =>
        new(name, (_, _, args, kwargs) =>
        {
            var x = new FloatOrIntUnpacker();
            Unpack.PositionalArgs(name, args, kwargs, 1, x);
            return new StarlarkFloat(fn(x.Value));
        });

    private static StarlarkBuiltin NewBinaryBuiltin(string name, Func<double, double, double> fn) =>
        new(name, (_, _, args, kwargs) =>
        {
            var x = new FloatOrIntUnpacker();
            var y = new FloatOrIntUnpacker();
            Unpack.PositionalArgs(name, args, kwargs, 2, x, y);
            return new StarlarkFloat(fn(x.Value, y.Value));
        });

    private static IStarlarkValue Log(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var x = new FloatOrIntUnpacker();
        var baseVal = new FloatOrIntUnpacker(Math.E);
        Unpack.PositionalArgs("log", args, kwargs, 1, x, baseVal);

        if (baseVal.Value == 1.0)
            throw new StarlarkEvalException("division by zero");

        return new StarlarkFloat(Math.Log(x.Value) / Math.Log(baseVal.Value));
    }

    private static IStarlarkValue Ceil(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var x = new ArgBox<IStarlarkValue>();
        Unpack.PositionalArgs("ceil", args, kwargs, 1, x);

        return x.Value switch
        {
            StarlarkInt i => StarlarkEval.CheckIntBits(thread, i),
            StarlarkFloat f => FloatToBoundedInt(thread, Math.Ceiling(f.Value)),
            _ => throw new StarlarkEvalException($"got {x.Value.TypeName}, want float or int"),
        };
    }

    private static IStarlarkValue Floor(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs)
    {
        var x = new ArgBox<IStarlarkValue>();
        Unpack.PositionalArgs("floor", args, kwargs, 1, x);

        return x.Value switch
        {
            StarlarkInt i => StarlarkEval.CheckIntBits(thread, i),
            StarlarkFloat f => FloatToBoundedInt(thread, Math.Floor(f.Value)),
            _ => throw new StarlarkEvalException($"got {x.Value.TypeName}, want float or int"),
        };
    }

    private static StarlarkInt FloatToBoundedInt(StarlarkThread thread, double value)
    {
        if (double.IsInfinity(value))
            throw new StarlarkEvalException("cannot convert float infinity to integer");
        if (double.IsNaN(value))
            throw new StarlarkEvalException("cannot convert float NaN to integer");

        if (thread.MaxIntBits > 0 && value != 0.0)
        {
            var bits = Math.ILogB(value) + 1;
            if (bits > thread.MaxIntBits)
            {
                throw new StarlarkEvalException(
                    $"integer exceeds maximum bit length ({thread.MaxIntBits})",
                    StarlarkErrorKind.IntegerLimitExceeded);
            }
        }

        return StarlarkEval.CheckIntLimit(thread, StarlarkInt.FiniteDoubleToInt(value));
    }

    private static double Degrees(double x) => 360.0 * x / (2.0 * Math.PI);

    private static double Radians(double x) => 2.0 * Math.PI * x / 360.0;

    // Lanczos approximation (g = 7, n = 9) matching IEEE-754 double precision and Go's math.Gamma special cases.
    private static readonly double[] LanczosCoeffs =
    [
        0.99999999999980993,
        676.5203681218851,
        -1259.1392167224028,
        771.32342877765313,
        -176.61502916214059,
        12.507343278686905,
        -0.13857109526572012,
        9.9843695780195716e-6,
        1.5056327351493116e-7,
    ];

    private static double Gamma(double x)
    {
        if (double.IsNaN(x))
            return double.NaN;
        if (double.IsPositiveInfinity(x))
            return double.PositiveInfinity;
        if (double.IsNegativeInfinity(x))
            return double.NaN;
        if (x == 0.0)
            return double.IsNegative(x) ? double.NegativeInfinity : double.PositiveInfinity;

        if (x < 0.0)
        {
            if (x == Math.Truncate(x))
                return double.NaN;

            // Reflection formula: Gamma(x) = pi / (sin(pi * x) * Gamma(1 - x))
            var rem = x % 2.0;
            return Math.PI / (Math.Sin(Math.PI * rem) * Gamma(1.0 - x));
        }

        // Exact factorials for small positive integers (1! .. 22!)
        if (x == Math.Truncate(x) && x <= 23.0)
        {
            var n = (int)x;
            var fact = 1.0;
            for (var i = 2; i < n; i++)
                fact *= i;
            return fact;
        }

        // Gamma(x) > double.MaxValue (~1.7976931348623157e+308); prevents Inf * 0 = NaN in Lanczos.
        if (x > 171.6243769563027)
            return double.PositiveInfinity;

        // Lanczos approximation for x > 0 (split power to avoid intermediate overflow for x in [143, 171.624]).
        var z = x - 1.0;
        var acc = LanczosCoeffs[0];
        for (var i = 1; i < LanczosCoeffs.Length; i++)
            acc += LanczosCoeffs[i] / (z + i);

        var t = z + (LanczosCoeffs.Length - 1.5);
        var halfPow = Math.Pow(t, 0.5 * z + 0.25);
        return Math.Sqrt(2.0 * Math.PI) * (halfPow * Math.Exp(-t)) * halfPow * acc;
    }
}