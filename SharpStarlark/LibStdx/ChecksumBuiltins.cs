using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using SharpStarlark.Runtime;

namespace SharpStarlark.Lib;

/// <summary>
/// Pure managed, deterministic, AOT/WASM-ready checksum and digest helpers:
/// <c>crc32</c>, <c>crc64</c>, <c>md5</c>, <c>sha1</c>, <c>sha256</c>, and <c>sha512</c>.
/// </summary>
public static class ChecksumBuiltins
{
    private static readonly string[] DataParams = ["data"];
    private static readonly string[] Crc64Params = ["data", "variant"];

    private static ReadOnlySpan<byte> Md5RoundShifts => new byte[]
    {
        7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
        5,  9, 14, 20, 5,  9, 14, 20, 5,  9, 14, 20, 5,  9, 14, 20,
        4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
        6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
    };

    /// <summary>
    /// Loadable <c>checksum</c> module exposing all helpers as attributes (e.g. <c>checksum.sha256(...)</c>).
    /// </summary>
    public static IHasAttrs Module { get; } = CreateModule();

    private static StarlarkLibModule CreateModule()
    {
        var module = new StarlarkLibModule("checksum", CreateDictionary());
        module.Freeze();
        return module;
    }

    /// <summary>
    /// Registers all checksum helpers directly into a predeclared <see cref="StringDict"/>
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
        ["crc32"] = new StarlarkBuiltin("crc32", Crc32, Crc32Span),
        ["crc64"] = new StarlarkBuiltin("crc64", Crc64, Crc64Span),
        ["md5"] = new StarlarkBuiltin("md5", Md5, Md5Span),
        ["sha1"] = new StarlarkBuiltin("sha1", Sha1, Sha1Span),
        ["sha256"] = new StarlarkBuiltin("sha256", Sha256, Sha256Span),
        ["sha512"] = new StarlarkBuiltin("sha512", Sha512, Sha512Span),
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

    // -----------------------------------------------------------------------
    // crc32(data) — CRC-32 (IEEE 802.3), 8-character lowercase hex
    // -----------------------------------------------------------------------
    public static IStarlarkValue Crc32(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        Crc32Span(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue Crc32Span(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var dataVal = Unpack.UnpackOneRequiredSpan(fnName, args, kwargs, "data", DataParams);
        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(fnName, dataVal, scratch);
        var bytes = lease.Span;

        thread.Step(StarlarkThread.BulkStepCost(bytes.Length));
        thread.ChargeAlloc(AllocCost.StringBytes(8), fnName);

        Span<byte> digest = stackalloc byte[4];
        ComputeCrc32Ieee(bytes, digest);
        return StarlarkString.FromValidUtf16Concat(Convert.ToHexStringLower(digest), 8);
    }

    // -----------------------------------------------------------------------
    // crc64(data, variant="ecma") — CRC-64, 16-character lowercase hex
    // -----------------------------------------------------------------------
    public static IStarlarkValue Crc64(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        Crc64Span(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue Crc64Span(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var (dataVal, variantVal) = Unpack.UnpackOneRequiredOneOptionalSpan(fnName, args, kwargs, "data", "variant", Crc64Params);
        var variantStr = variantVal is not null ? Unpack.ExpectString(fnName, "variant", variantVal) : "ecma";

        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(fnName, dataVal, scratch);
        var bytes = lease.Span;

        var mode = variantStr switch
        {
            "ecma" => 0,
            "xz" => 1,
            "iso" => 2,
            "go_iso" => 3,
            _ => throw new StarlarkEvalException(
                $"{fnName}: unknown CRC-64 variant \"{variantStr}\" (want ecma, xz, iso, or go_iso)"),
        };

        thread.Step(StarlarkThread.BulkStepCost(bytes.Length));
        thread.ChargeAlloc(AllocCost.StringBytes(16), fnName);

        ulong crc = mode switch
        {
            0 => ComputeCrc64Msb(bytes, Crc64Tables.Ecma, init: 0UL, xorOut: 0UL),
            1 => ComputeCrc64Reflected(bytes, Crc64Tables.EcmaReflected, init: ulong.MaxValue, xorOut: ulong.MaxValue),
            2 => ComputeCrc64Reflected(bytes, Crc64Tables.IsoReflected, init: 0UL, xorOut: 0UL),
            _ => ComputeCrc64Reflected(bytes, Crc64Tables.IsoReflected, init: ulong.MaxValue, xorOut: ulong.MaxValue),
        };

        Span<byte> digest = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(digest, crc);
        return StarlarkString.FromValidUtf16Concat(Convert.ToHexStringLower(digest), 16);
    }

    /// <summary>
    /// Computes an RFC 1321 MD5 digest (32-character lowercase hex).
    /// Provided for legacy checksums and compatibility only — do not use for cryptographic authentication or signatures.
    /// </summary>
    public static IStarlarkValue Md5(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        Md5Span(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue Md5Span(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var dataVal = Unpack.UnpackOneRequiredSpan(fnName, args, kwargs, "data", DataParams);
        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(fnName, dataVal, scratch);
        var bytes = lease.Span;

        thread.Step(StarlarkThread.BulkStepCost(bytes.Length));
        thread.ChargeAlloc(AllocCost.StringBytes(32), fnName);

        Span<byte> digest = stackalloc byte[16];
        ComputeMd5(bytes, digest);
        return StarlarkString.FromValidUtf16Concat(Convert.ToHexStringLower(digest), 32);
    }

    /// <summary>
    /// Computes a FIPS 180-4 SHA-1 digest (40-character lowercase hex).
    /// Provided for legacy checksums and compatibility only — do not use for cryptographic authentication or signatures.
    /// </summary>
    public static IStarlarkValue Sha1(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        Sha1Span(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue Sha1Span(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var dataVal = Unpack.UnpackOneRequiredSpan(fnName, args, kwargs, "data", DataParams);
        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(fnName, dataVal, scratch);
        var bytes = lease.Span;

        thread.Step(StarlarkThread.BulkStepCost(bytes.Length));
        thread.ChargeAlloc(AllocCost.StringBytes(40), fnName);

        Span<byte> digest = stackalloc byte[20];
        ComputeSha1(bytes, digest);
        return StarlarkString.FromValidUtf16Concat(Convert.ToHexStringLower(digest), 40);
    }

    // -----------------------------------------------------------------------
    // sha256(data) — FIPS 180-4 SHA-256, 64-character lowercase hex
    // -----------------------------------------------------------------------
    public static IStarlarkValue Sha256(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        Sha256Span(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue Sha256Span(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var dataVal = Unpack.UnpackOneRequiredSpan(fnName, args, kwargs, "data", DataParams);
        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(fnName, dataVal, scratch);
        var bytes = lease.Span;

        thread.Step(StarlarkThread.BulkStepCost(bytes.Length));
        thread.ChargeAlloc(AllocCost.StringBytes(64), fnName);

        Span<byte> digest = stackalloc byte[32];
        ComputeSha256(bytes, digest);
        return StarlarkString.FromValidUtf16Concat(Convert.ToHexStringLower(digest), 64);
    }

    // -----------------------------------------------------------------------
    // sha512(data) — FIPS 180-4 SHA-512, 128-character lowercase hex
    // -----------------------------------------------------------------------
    public static IStarlarkValue Sha512(
        StarlarkThread thread, StarlarkBuiltin b, StarlarkTuple args, IReadOnlyList<(string, IStarlarkValue)> kwargs) =>
        Sha512Span(thread, b.Name, b.Receiver, args.Elems, KwargsAsSpan(kwargs));

    private static IStarlarkValue Sha512Span(
        StarlarkThread thread,
        string fnName,
        IStarlarkValue? receiver,
        scoped ReadOnlySpan<IStarlarkValue> args,
        scoped ReadOnlySpan<(string Key, IStarlarkValue Value)> kwargs)
    {
        _ = receiver;
        var dataVal = Unpack.UnpackOneRequiredSpan(fnName, args, kwargs, "data", DataParams);
        Span<byte> scratch = stackalloc byte[512];
        using var lease = BorrowBytes(fnName, dataVal, scratch);
        var bytes = lease.Span;

        thread.Step(StarlarkThread.BulkStepCost(bytes.Length));
        thread.ChargeAlloc(AllocCost.StringBytes(128), fnName);

        Span<byte> digest = stackalloc byte[64];
        ComputeSha512(bytes, digest);
        return StarlarkString.FromValidUtf16Concat(Convert.ToHexStringLower(digest), 128);
    }

    // -----------------------------------------------------------------------
    // Argument Helpers
    // -----------------------------------------------------------------------

    private static Utf8Lease BorrowBytes(string fnName, IStarlarkValue value, Span<byte> scratch) => value switch
    {
        StarlarkString s => s.BorrowUtf8(scratch),
        StarlarkBytes raw => new Utf8Lease(raw.Bytes, null),
        _ => throw new StarlarkEvalException(
            $"{fnName}: for parameter data: got {value.TypeName}, want string or bytes"),
    };

    // -----------------------------------------------------------------------
    // CRC-32 & CRC-64 Implementations
    // -----------------------------------------------------------------------

    private static void ComputeCrc32Ieee(ReadOnlySpan<byte> data, Span<byte> dest)
    {
        var crc = 0xFFFFFFFFu;
        var table = Crc32Tables.Ieee;
        for (var i = 0; i < data.Length; i++)
            crc = table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        crc ^= 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(dest, crc);
    }

    private static ulong ComputeCrc64Msb(ReadOnlySpan<byte> data, ulong[] table, ulong init, ulong xorOut)
    {
        var crc = init;
        for (var i = 0; i < data.Length; i++)
            crc = table[((crc >> 56) ^ data[i]) & 0xFFUL] ^ (crc << 8);
        return crc ^ xorOut;
    }

    private static ulong ComputeCrc64Reflected(ReadOnlySpan<byte> data, ulong[] table, ulong init, ulong xorOut)
    {
        var crc = init;
        for (var i = 0; i < data.Length; i++)
            crc = table[(crc ^ data[i]) & 0xFFUL] ^ (crc >> 8);
        return crc ^ xorOut;
    }

    // -----------------------------------------------------------------------
    // Pure Managed MD5 (RFC 1321)
    // -----------------------------------------------------------------------

    private static void ComputeMd5(ReadOnlySpan<byte> data, Span<byte> dest)
    {
        unchecked
        {
            uint a0 = 0x67452301u;
            uint b0 = 0xEFCDAB89u;
            uint c0 = 0x98BADCFEu;
            uint d0 = 0x10325476u;

            Span<uint> words = stackalloc uint[16];
            var offset = 0;
            while (data.Length - offset >= 64)
            {
                CompressMd5Block(data.Slice(offset, 64), words, ref a0, ref b0, ref c0, ref d0);
                offset += 64;
            }

            Span<byte> tail = stackalloc byte[64];
            var rem = data.Length - offset;
            data.Slice(offset, rem).CopyTo(tail);
            tail[rem] = 0x80;

            if (rem >= 56)
            {
                CompressMd5Block(tail, words, ref a0, ref b0, ref c0, ref d0);
                tail.Clear();
            }

            BinaryPrimitives.WriteUInt64LittleEndian(tail[56..], (ulong)data.Length << 3);
            CompressMd5Block(tail, words, ref a0, ref b0, ref c0, ref d0);

            BinaryPrimitives.WriteUInt32LittleEndian(dest[0..], a0);
            BinaryPrimitives.WriteUInt32LittleEndian(dest[4..], b0);
            BinaryPrimitives.WriteUInt32LittleEndian(dest[8..], c0);
            BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], d0);
        }
    }

    private static void CompressMd5Block(
        ReadOnlySpan<byte> block,
        Span<uint> m,
        ref uint a0,
        ref uint b0,
        ref uint c0,
        ref uint d0)
    {
        unchecked
        {
            for (var i = 0; i < 16; i++)
                m[i] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i * 4, 4));

            var a = a0;
            var b = b0;
            var c = c0;
            var d = d0;
            var k = Md5Tables.K;
            var s = Md5RoundShifts;

            for (var i = 0; i < 64; i++)
            {
                uint f;
                int g;
                if (i < 16)
                {
                    f = (b & c) | (~b & d);
                    g = i;
                }
                else if (i < 32)
                {
                    f = (d & b) | (~d & c);
                    g = (5 * i + 1) & 15;
                }
                else if (i < 48)
                {
                    f = b ^ c ^ d;
                    g = (3 * i + 5) & 15;
                }
                else
                {
                    f = c ^ (b | ~d);
                    g = (7 * i) & 15;
                }

                var temp = d;
                d = c;
                c = b;
                b += BitOperations.RotateLeft(a + f + k[i] + m[g], s[i]);
                a = temp;
            }

            a0 += a;
            b0 += b;
            c0 += c;
            d0 += d;
        }
    }

    // -----------------------------------------------------------------------
    // Pure Managed SHA-1 (FIPS 180-4)
    // -----------------------------------------------------------------------

    private static void ComputeSha1(ReadOnlySpan<byte> data, Span<byte> dest)
    {
        unchecked
        {
            uint h0 = 0x67452301u;
            uint h1 = 0xEFCDAB89u;
            uint h2 = 0x98BADCFEu;
            uint h3 = 0x10325476u;
            uint h4 = 0xC3D2E1F0u;

            Span<uint> w = stackalloc uint[80];
            var offset = 0;
            while (data.Length - offset >= 64)
            {
                CompressSha1Block(data.Slice(offset, 64), w, ref h0, ref h1, ref h2, ref h3, ref h4);
                offset += 64;
            }

            Span<byte> tail = stackalloc byte[64];
            var rem = data.Length - offset;
            data.Slice(offset, rem).CopyTo(tail);
            tail[rem] = 0x80;

            if (rem >= 56)
            {
                CompressSha1Block(tail, w, ref h0, ref h1, ref h2, ref h3, ref h4);
                tail.Clear();
            }

            BinaryPrimitives.WriteUInt64BigEndian(tail[56..], (ulong)data.Length << 3);
            CompressSha1Block(tail, w, ref h0, ref h1, ref h2, ref h3, ref h4);

            BinaryPrimitives.WriteUInt32BigEndian(dest[0..], h0);
            BinaryPrimitives.WriteUInt32BigEndian(dest[4..], h1);
            BinaryPrimitives.WriteUInt32BigEndian(dest[8..], h2);
            BinaryPrimitives.WriteUInt32BigEndian(dest[12..], h3);
            BinaryPrimitives.WriteUInt32BigEndian(dest[16..], h4);
        }
    }

    private static void CompressSha1Block(
        ReadOnlySpan<byte> block,
        Span<uint> w,
        ref uint h0,
        ref uint h1,
        ref uint h2,
        ref uint h3,
        ref uint h4)
    {
        unchecked
        {
            for (var i = 0; i < 16; i++)
                w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4, 4));
            for (var i = 16; i < 80; i++)
                w[i] = BitOperations.RotateLeft(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);

            var a = h0;
            var b = h1;
            var c = h2;
            var d = h3;
            var e = h4;

            for (var i = 0; i < 80; i++)
            {
                uint f;
                uint k;
                if (i < 20)
                {
                    f = (b & c) | (~b & d);
                    k = 0x5A827999u;
                }
                else if (i < 40)
                {
                    f = b ^ c ^ d;
                    k = 0x6ED9EBA1u;
                }
                else if (i < 60)
                {
                    f = (b & c) | (b & d) | (c & d);
                    k = 0x8F1BBCDCu;
                }
                else
                {
                    f = b ^ c ^ d;
                    k = 0xCA62C1D6u;
                }

                var temp = BitOperations.RotateLeft(a, 5) + f + e + k + w[i];
                e = d;
                d = c;
                c = BitOperations.RotateLeft(b, 30);
                b = a;
                a = temp;
            }

            h0 += a;
            h1 += b;
            h2 += c;
            h3 += d;
            h4 += e;
        }
    }

    // -----------------------------------------------------------------------
    // Pure Managed SHA-256 (FIPS 180-4)
    // -----------------------------------------------------------------------

    private static void ComputeSha256(ReadOnlySpan<byte> data, Span<byte> dest)
    {
        unchecked
        {
            Span<uint> state =
            [
                0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
                0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u,
            ];

            Span<uint> w = stackalloc uint[64];
            var offset = 0;
            while (data.Length - offset >= 64)
            {
                CompressSha256Block(data.Slice(offset, 64), w, state);
                offset += 64;
            }

            Span<byte> tail = stackalloc byte[64];
            var rem = data.Length - offset;
            data.Slice(offset, rem).CopyTo(tail);
            tail[rem] = 0x80;

            if (rem >= 56)
            {
                CompressSha256Block(tail, w, state);
                tail.Clear();
            }

            BinaryPrimitives.WriteUInt64BigEndian(tail[56..], (ulong)data.Length << 3);
            CompressSha256Block(tail, w, state);

            for (var i = 0; i < 8; i++)
                BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(i * 4, 4), state[i]);
        }
    }

    private static void CompressSha256Block(ReadOnlySpan<byte> block, Span<uint> w, Span<uint> state)
    {
        unchecked
        {
            for (var i = 0; i < 16; i++)
                w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4, 4));
            for (var i = 16; i < 64; i++)
            {
                var w15 = w[i - 15];
                var w2 = w[i - 2];
                var s0 = BitOperations.RotateRight(w15, 7) ^ BitOperations.RotateRight(w15, 18) ^ (w15 >> 3);
                var s1 = BitOperations.RotateRight(w2, 17) ^ BitOperations.RotateRight(w2, 19) ^ (w2 >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }

            var a = state[0];
            var b = state[1];
            var c = state[2];
            var d = state[3];
            var e = state[4];
            var f = state[5];
            var g = state[6];
            var h = state[7];
            var k = Sha256Tables.K;

            for (var i = 0; i < 64; i++)
            {
                var bigSigma1 = BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25);
                var ch = (e & f) ^ (~e & g);
                var temp1 = h + bigSigma1 + ch + k[i] + w[i];

                var bigSigma0 = BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22);
                var maj = (a & b) ^ (a & c) ^ (b & c);
                var temp2 = bigSigma0 + maj;

                h = g;
                g = f;
                f = e;
                e = d + temp1;
                d = c;
                c = b;
                b = a;
                a = temp1 + temp2;
            }

            state[0] += a;
            state[1] += b;
            state[2] += c;
            state[3] += d;
            state[4] += e;
            state[5] += f;
            state[6] += g;
            state[7] += h;
        }
    }

    // -----------------------------------------------------------------------
    // Pure Managed SHA-512 (FIPS 180-4)
    // -----------------------------------------------------------------------

    private static void ComputeSha512(ReadOnlySpan<byte> data, Span<byte> dest)
    {
        unchecked
        {
            Span<ulong> state =
            [
                0x6A09E667F3BCC908UL, 0xBB67AE8584CAA73BUL, 0x3C6EF372FE94F82BUL, 0xA54FF53A5F1D36F1UL,
                0x510E527FADE682D1UL, 0x9B05688C2B3E6C1FUL, 0x1F83D9ABFB41BD6BUL, 0x5BE0CD19137E2179UL,
            ];

            Span<ulong> w = stackalloc ulong[80];
            var offset = 0;
            while (data.Length - offset >= 128)
            {
                CompressSha512Block(data.Slice(offset, 128), w, state);
                offset += 128;
            }

            Span<byte> tail = stackalloc byte[128];
            var rem = data.Length - offset;
            data.Slice(offset, rem).CopyTo(tail);
            tail[rem] = 0x80;

            if (rem >= 112)
            {
                CompressSha512Block(tail, w, state);
                tail.Clear();
            }

            BinaryPrimitives.WriteUInt64BigEndian(tail[112..], 0UL);
            BinaryPrimitives.WriteUInt64BigEndian(tail[120..], (ulong)data.Length << 3);
            CompressSha512Block(tail, w, state);

            for (var i = 0; i < 8; i++)
                BinaryPrimitives.WriteUInt64BigEndian(dest.Slice(i * 8, 8), state[i]);
        }
    }

    private static void CompressSha512Block(ReadOnlySpan<byte> block, Span<ulong> w, Span<ulong> state)
    {
        unchecked
        {
            for (var i = 0; i < 16; i++)
                w[i] = BinaryPrimitives.ReadUInt64BigEndian(block.Slice(i * 8, 8));
            for (var i = 16; i < 80; i++)
            {
                var w15 = w[i - 15];
                var w2 = w[i - 2];
                var s0 = BitOperations.RotateRight(w15, 1) ^ BitOperations.RotateRight(w15, 8) ^ (w15 >> 7);
                var s1 = BitOperations.RotateRight(w2, 19) ^ BitOperations.RotateRight(w2, 61) ^ (w2 >> 6);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }

            var a = state[0];
            var b = state[1];
            var c = state[2];
            var d = state[3];
            var e = state[4];
            var f = state[5];
            var g = state[6];
            var h = state[7];
            var k = Sha512Tables.K;

            for (var i = 0; i < 80; i++)
            {
                var bigSigma1 = BitOperations.RotateRight(e, 14) ^ BitOperations.RotateRight(e, 18) ^ BitOperations.RotateRight(e, 41);
                var ch = (e & f) ^ (~e & g);
                var temp1 = h + bigSigma1 + ch + k[i] + w[i];

                var bigSigma0 = BitOperations.RotateRight(a, 28) ^ BitOperations.RotateRight(a, 34) ^ BitOperations.RotateRight(a, 39);
                var maj = (a & b) ^ (a & c) ^ (b & c);
                var temp2 = bigSigma0 + maj;

                h = g;
                g = f;
                f = e;
                e = d + temp1;
                d = c;
                c = b;
                b = a;
                a = temp1 + temp2;
            }

            state[0] += a;
            state[1] += b;
            state[2] += c;
            state[3] += d;
            state[4] += e;
            state[5] += f;
            state[6] += g;
            state[7] += h;
        }
    }

    // -----------------------------------------------------------------------
    // Per-Algorithm Lazy CRC Tables & Standardized Digest Constant Tables
    // -----------------------------------------------------------------------

    private static class Crc32Tables
    {
        private const uint IeeeReflectedPoly = 0xEDB88320u;
        public static readonly uint[] Ieee = BuildReflectedTable(IeeeReflectedPoly);

        private static uint[] BuildReflectedTable(uint reflectedPoly)
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = i;
                for (var bit = 0; bit < 8; bit++)
                    c = (c & 1u) != 0 ? (reflectedPoly ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            return table;
        }
    }

    private static class Crc64Tables
    {
        private const ulong EcmaPoly = 0x42F0E1EBA9EA3693UL;
        private const ulong EcmaReflectedPoly = 0xC96C5795D7870F42UL;
        private const ulong IsoReflectedPoly = 0xD800000000000000UL;

        public static readonly ulong[] Ecma = BuildMsbTable(EcmaPoly);
        public static readonly ulong[] EcmaReflected = BuildReflectedTable(EcmaReflectedPoly);
        public static readonly ulong[] IsoReflected = BuildReflectedTable(IsoReflectedPoly);

        private static ulong[] BuildMsbTable(ulong poly)
        {
            var table = new ulong[256];
            for (var i = 0; i < 256; i++)
            {
                var c = (ulong)i << 56;
                for (var bit = 0; bit < 8; bit++)
                    c = (c & 0x8000000000000000UL) != 0 ? ((c << 1) ^ poly) : (c << 1);
                table[i] = c;
            }
            return table;
        }

        private static ulong[] BuildReflectedTable(ulong reflectedPoly)
        {
            var table = new ulong[256];
            for (ulong i = 0; i < 256; i++)
            {
                var c = i;
                for (var bit = 0; bit < 8; bit++)
                    c = (c & 1UL) != 0 ? (reflectedPoly ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            return table;
        }
    }

    private static class Md5Tables
    {
        public static ReadOnlySpan<uint> K => new uint[]
        {
            0xD76AA478u, 0xE8C7B756u, 0x242070DBu, 0xC1BDCEEEu,
            0xF57C0FAFu, 0x4787C62Au, 0xA8304613u, 0xFD469501u,
            0x698098D8u, 0x8B44F7AFu, 0xFFFF5BB1u, 0x895CD7BEu,
            0x6B901122u, 0xFD987193u, 0xA679438Eu, 0x49B40821u,
            0xF61E2562u, 0xC040B340u, 0x265E5A51u, 0xE9B6C7AAu,
            0xD62F105Du, 0x02441453u, 0xD8A1E681u, 0xE7D3FBC8u,
            0x21E1CDE6u, 0xC33707D6u, 0xF4D50D87u, 0x455A14EDu,
            0xA9E3E905u, 0xFCEFA3F8u, 0x676F02D9u, 0x8D2A4C8Au,
            0xFFFA3942u, 0x8771F681u, 0x6D9D6122u, 0xFDE5380Cu,
            0xA4BEEA44u, 0x4BDECFA9u, 0xF6BB4B60u, 0xBEBFBC70u,
            0x289B7EC6u, 0xEAA127FAu, 0xD4EF3085u, 0x04881D05u,
            0xD9D4D039u, 0xE6DB99E5u, 0x1FA27CF8u, 0xC4AC5665u,
            0xF4292244u, 0x432AFF97u, 0xAB9423A7u, 0xFC93A039u,
            0x655B59C3u, 0x8F0CCC92u, 0xFFEFF47Du, 0x85845DD1u,
            0x6FA87E4Fu, 0xFE2CE6E0u, 0xA3014314u, 0x4E0811A1u,
            0xF7537E82u, 0xBD3AF235u, 0x2AD7D2BBu, 0xEB86D391u,
        };
    }

    private static class Sha256Tables
    {
        public static ReadOnlySpan<uint> K => new uint[]
        {
            0x428A2F98u, 0x71374491u, 0xB5C0FBCFu, 0xE9B5DBA5u,
            0x3956C25Bu, 0x59F111F1u, 0x923F82A4u, 0xAB1C5ED5u,
            0xD807AA98u, 0x12835B01u, 0x243185BEu, 0x550C7DC3u,
            0x72BE5D74u, 0x80DEB1FEu, 0x9BDC06A7u, 0xC19BF174u,
            0xE49B69C1u, 0xEFBE4786u, 0x0FC19DC6u, 0x240CA1CCu,
            0x2DE92C6Fu, 0x4A7484AAu, 0x5CB0A9DCu, 0x76F988DAu,
            0x983E5152u, 0xA831C66Du, 0xB00327C8u, 0xBF597FC7u,
            0xC6E00BF3u, 0xD5A79147u, 0x06CA6351u, 0x14292967u,
            0x27B70A85u, 0x2E1B2138u, 0x4D2C6DFCu, 0x53380D13u,
            0x650A7354u, 0x766A0ABBu, 0x81C2C92Eu, 0x92722C85u,
            0xA2BFE8A1u, 0xA81A664Bu, 0xC24B8B70u, 0xC76C51A3u,
            0xD192E819u, 0xD6990624u, 0xF40E3585u, 0x106AA070u,
            0x19A4C116u, 0x1E376C08u, 0x2748774Cu, 0x34B0BCB5u,
            0x391C0CB3u, 0x4ED8AA4Au, 0x5B9CCA4Fu, 0x682E6FF3u,
            0x748F82EEu, 0x78A5636Fu, 0x84C87814u, 0x8CC70208u,
            0x90BEFFFAu, 0xA4506CEBu, 0xBEF9A3F7u, 0xC67178F2u,
        };
    }

    private static class Sha512Tables
    {
        public static ReadOnlySpan<ulong> K => new ulong[]
        {
            0x428A2F98D728AE22UL, 0x7137449123EF65CDUL,
            0xB5C0FBCFEC4D3B2FUL, 0xE9B5DBA58189DBBCUL,
            0x3956C25BF348B538UL, 0x59F111F1B605D019UL,
            0x923F82A4AF194F9BUL, 0xAB1C5ED5DA6D8118UL,
            0xD807AA98A3030242UL, 0x12835B0145706FBEUL,
            0x243185BE4EE4B28CUL, 0x550C7DC3D5FFB4E2UL,
            0x72BE5D74F27B896FUL, 0x80DEB1FE3B1696B1UL,
            0x9BDC06A725C71235UL, 0xC19BF174CF692694UL,
            0xE49B69C19EF14AD2UL, 0xEFBE4786384F25E3UL,
            0x0FC19DC68B8CD5B5UL, 0x240CA1CC77AC9C65UL,
            0x2DE92C6F592B0275UL, 0x4A7484AA6EA6E483UL,
            0x5CB0A9DCBD41FBD4UL, 0x76F988DA831153B5UL,
            0x983E5152EE66DFABUL, 0xA831C66D2DB43210UL,
            0xB00327C898FB213FUL, 0xBF597FC7BEEF0EE4UL,
            0xC6E00BF33DA88FC2UL, 0xD5A79147930AA725UL,
            0x06CA6351E003826FUL, 0x142929670A0E6E70UL,
            0x27B70A8546D22FFCUL, 0x2E1B21385C26C926UL,
            0x4D2C6DFC5AC42AEDUL, 0x53380D139D95B3DFUL,
            0x650A73548BAF63DEUL, 0x766A0ABB3C77B2A8UL,
            0x81C2C92E47EDAEE6UL, 0x92722C851482353BUL,
            0xA2BFE8A14CF10364UL, 0xA81A664BBC423001UL,
            0xC24B8B70D0F89791UL, 0xC76C51A30654BE30UL,
            0xD192E819D6EF5218UL, 0xD69906245565A910UL,
            0xF40E35855771202AUL, 0x106AA07032BBD1B8UL,
            0x19A4C116B8D2D0C8UL, 0x1E376C085141AB53UL,
            0x2748774CDF8EEB99UL, 0x34B0BCB5E19B48A8UL,
            0x391C0CB3C5C95A63UL, 0x4ED8AA4AE3418ACBUL,
            0x5B9CCA4F7763E373UL, 0x682E6FF3D6B2B8A3UL,
            0x748F82EE5DEFB2FCUL, 0x78A5636F43172F60UL,
            0x84C87814A1F0AB72UL, 0x8CC702081A6439ECUL,
            0x90BEFFFA23631E28UL, 0xA4506CEBDE82BDE9UL,
            0xBEF9A3F7B2C67915UL, 0xC67178F2E372532BUL,
            0xCA273ECEEA26619CUL, 0xD186B8C721C0C207UL,
            0xEADA7DD6CDE0EB1EUL, 0xF57D4F7FEE6ED178UL,
            0x06F067AA72176FBAUL, 0x0A637DC5A2C898A6UL,
            0x113F9804BEF90DAEUL, 0x1B710B35131C471BUL,
            0x28DB77F523047D84UL, 0x32CAAB7B40C72493UL,
            0x3C9EBE0A15C9BEBCUL, 0x431D67C49C100D4CUL,
            0x4CC5D4BECB3E42B6UL, 0x597F299CFC657E2AUL,
            0x5FCB6FAB3AD6FAECUL, 0x6C44198C4A475817UL,
        };
    }
}