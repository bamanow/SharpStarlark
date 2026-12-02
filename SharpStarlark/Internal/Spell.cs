using System;
using System.Collections.Generic;
using System.Text;

namespace SharpStarlark.Internal;

/// <summary>
/// Bounded, zero-allocation Levenshtein spelling checker for "did you mean ...?" error hints
/// (ported from internal/spell/spell.go).
/// </summary>
internal static class Spell
{
    internal const int MaxIdentifierChars = 128;
    internal const int MaxCandidates = 512;
    internal const int MaxTotalCells = 65_536;

    /// <summary>
    /// Returns the element of <paramref name="candidates"/> nearest to <paramref name="x"/>,
    /// or <c>""</c> if none are within the edit-distance threshold or resource bounds.
    /// </summary>
    public static string Nearest(string x, IEnumerable<string> candidates)
    {
        if (string.IsNullOrEmpty(x) || x.Length > MaxIdentifierChars || candidates is null)
            return "";

        Span<char> foldedXBuf = stackalloc char[MaxIdentifierChars * 2];
        var foldedXLen = Fold(x, foldedXBuf);
        var foldedX = foldedXBuf[..foldedXLen];

        var bestD = (foldedX.Length + 1) / 2; // allow up to 50% typos
        if (bestD <= 0)
            return "";

        Span<char> foldedYBuf = stackalloc char[MaxIdentifierChars * 2];
        Span<int> rowBuf = stackalloc int[MaxIdentifierChars * 2 + 1];

        var best = "";
        var remainingCells = MaxTotalCells;

        if (candidates is IReadOnlyList<string> list)
        {
            var limit = Math.Min(list.Count, MaxCandidates);
            for (var i = 0; i < limit; i++)
            {
                var candidate = list[i];
                if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxIdentifierChars)
                    continue;

                var foldedYLen = Fold(candidate, foldedYBuf);
                var d = Levenshtein(foldedX, foldedYBuf[..foldedYLen], bestD - 1, rowBuf, ref remainingCells);
                if (d < bestD)
                {
                    bestD = d;
                    best = candidate;
                    if (bestD == 0)
                        break;
                }

                if (remainingCells < 0)
                    break;
            }

            return best;
        }

        var inspected = 0;
        foreach (var candidate in candidates)
        {
            if (++inspected > MaxCandidates)
                break;

            if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxIdentifierChars)
                continue;

            var foldedYLen = Fold(candidate, foldedYBuf);
            var d = Levenshtein(foldedX, foldedYBuf[..foldedYLen], bestD - 1, rowBuf, ref remainingCells);
            if (d < bestD)
            {
                bestD = d;
                best = candidate;
                if (bestD == 0)
                    break;
            }

            if (remainingCells < 0)
                break;
        }

        return best;
    }

    // Ignore underscores and case when matching.
    private static int Fold(ReadOnlySpan<char> s, Span<char> dest)
    {
        var pos = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch >= 0x80)
                return FoldUnicode(s[i..], dest, pos);
            if (ch == '_')
                continue;
            dest[pos++] = (uint)(ch - 'A') <= ('Z' - 'A') ? (char)(ch | 0x20) : ch;
        }
        return pos;
    }

    private static int FoldUnicode(ReadOnlySpan<char> s, Span<char> dest, int pos)
    {
        Span<char> utf16 = stackalloc char[2];
        foreach (var rune in s.EnumerateRunes())
        {
            if (rune.Value == '_')
                continue;
            var lower = Rune.ToLowerInvariant(rune);
            var written = lower.EncodeToUtf16(utf16);
            utf16[..written].CopyTo(dest[pos..]);
            pos += written;
        }
        return pos;
    }

    // Single-row Levenshtein edit distance with prefix/suffix trimming, early row exit, and cell cap.
    private static int Levenshtein(
        ReadOnlySpan<char> x,
        ReadOnlySpan<char> y,
        int maxDistance,
        Span<int> rowBuf,
        ref int remainingCells)
    {
        // Let x be the shorter span.
        if (x.Length > y.Length)
        {
            var tmp = x;
            x = y;
            y = tmp;
        }

        // Remove common prefix.
        var prefix = x.CommonPrefixLength(y);
        if (prefix > 0)
        {
            x = x[prefix..];
            y = y[prefix..];
        }

        // Remove common suffix.
        var suffix = 0;
        while (suffix < x.Length && x[x.Length - 1 - suffix] == y[y.Length - 1 - suffix])
            suffix++;
        if (suffix > 0)
        {
            x = x[..^suffix];
            y = y[..^suffix];
        }

        if (x.IsEmpty)
            return y.Length;

        var lenDiff = y.Length - x.Length;
        if (lenDiff > maxDistance)
            return maxDistance + 1;

        var row = rowBuf[..(y.Length + 1)];
        for (var j = 0; j < row.Length; j++)
            row[j] = j;

        for (var i = 1; i <= x.Length; i++)
        {
            remainingCells -= y.Length;
            if (remainingCells < 0)
                return maxDistance + 1;

            row[0] = i;
            var best = i;
            var prev = i - 1;
            var xi = x[i - 1];

            for (var j = 1; j <= y.Length; j++)
            {
                var sub = prev + (xi != y[j - 1] ? 1 : 0);
                var del = 1 + row[j - 1];
                var ins = 1 + row[j];
                var k = Math.Min(sub, Math.Min(del, ins));
                prev = row[j];
                row[j] = k;
                if (k < best)
                    best = k;
            }

            if (best > maxDistance)
                return maxDistance + 1;
        }

        return row[y.Length];
    }
}