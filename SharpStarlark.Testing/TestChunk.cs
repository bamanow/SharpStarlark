using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SharpStarlark.Syntax;

namespace SharpStarlark.Tests;

public sealed class TestChunk
{
    public string FilePath { get; }
    public string Source { get; }
    private readonly Dictionary<int, Regex> _wantErrs; // 1-based line -> compiled regex (consumed on match)
    private readonly TestContext _ctx;

    internal TestChunk(
        string filePath,
        string source,
        Dictionary<int, Regex> wantErrs,
        TestContext ctx)
    {
        FilePath = filePath;
        Source = source;
        _wantErrs = wantErrs;
        _ctx = ctx;
    }

    public bool HasExpectedErrors => _wantErrs.Count > 0;

    // Matches upstream chunk.GotError(line, msg): consumes the expected error on first hit.
    public void GotError(int line, string message)
    {
        if (_wantErrs.Remove(line, out var rx))
        {
            if (!rx.IsMatch(message))
                _ctx.Error($"{FilePath}:{line}: error '{message}' did not match /{rx}/");
            return;
        }

        _ctx.Error($"{FilePath}:{line}: unexpected error: {message}");
    }

    // Call once per chunk after running parser/resolver/evaluator
    public void Done()
    {
        if (_wantErrs.Count == 0)
        {
            _ctx.Pass();
            return;
        }

        foreach (var (line, rx) in _wantErrs)
            _ctx.Error($"{FilePath}:{line}: missing expected error matching /{rx}/");
    }

    public static FileOptions ParseOptions(string source) => new()
    {
        Set = source.Contains("option:set", StringComparison.Ordinal),
        While = source.Contains("option:while", StringComparison.Ordinal),
        TopLevelControl = source.Contains("option:toplevelcontrol", StringComparison.Ordinal),
        GlobalReassign = source.Contains("option:globalreassign", StringComparison.Ordinal),
        LoadBindsGlobally = source.Contains("option:loadbindsglobally", StringComparison.Ordinal),
        Recursion = source.Contains("option:recursion", StringComparison.Ordinal),
    };
}

public static class ChunkedFile
{
    public static IEnumerable<TestChunk> Read(string filePath, TestContext ctx) =>
        ReadLines(filePath, System.IO.File.ReadAllLines(filePath), ctx, allowUnquotedErrors: false);

    public static IEnumerable<TestChunk> ReadFromText(
        string virtualPath,
        string content,
        TestContext ctx,
        bool allowUnquotedErrors = true)
    {
        var lines = new List<string>();
        using (var reader = new System.IO.StringReader(content))
        {
            while (reader.ReadLine() is { } line)
                lines.Add(line);
        }

        return ReadLines(virtualPath, lines, ctx, allowUnquotedErrors);
    }

    private static IEnumerable<TestChunk> ReadLines(
        string filePath,
        IReadOnlyList<string> lines,
        TestContext ctx,
        bool allowUnquotedErrors)
    {
        var chunkLines = new List<string>();
        var wantErrs = new Dictionary<int, Regex>();
        var chunkStartLine = 1;

        for (var i = 0; i < lines.Count; i++)
        {
            var lineNo = i + 1;
            var line = lines[i];

            if (line == "---")
            {
                yield return BuildChunk(filePath, chunkStartLine, chunkLines, wantErrs, ctx);
                chunkLines.Clear();
                wantErrs = new Dictionary<int, Regex>();
                chunkStartLine = lineNo + 1;
                continue;
            }

            if (TryExtractExpectedError(line, allowUnquotedErrors, out var pattern))
            {
                try
                {
                    wantErrs[lineNo] = new Regex(pattern);
                }
                catch (ArgumentException ex)
                {
                    ctx.Error($"{filePath}:{lineNo}: invalid regex /{pattern}/: {ex.Message}");
                }
            }

            chunkLines.Add(line);
        }

        if (chunkLines.Count > 0)
            yield return BuildChunk(filePath, chunkStartLine, chunkLines, wantErrs, ctx);
    }

    private static TestChunk BuildChunk(
        string filePath,
        int startLine,
        List<string> chunkLines,
        Dictionary<int, Regex> wantErrs,
        TestContext ctx)
    {
        var padded = new string('\n', startLine - 1) + string.Join('\n', chunkLines);
        return new TestChunk(filePath, padded, wantErrs, ctx);
    }

    private static bool TryExtractExpectedError(string line, bool allowUnquotedErrors, out string pattern)
    {
        pattern = "";
        var marker = line.IndexOf("###", StringComparison.Ordinal);
        if (marker < 0)
            return false;

        // Ignore comment banners like "########"
        if ((marker > 0 && line[marker - 1] == '#') ||
            (marker + 3 < line.Length && line[marker + 3] == '#'))
        {
            return false;
        }

        var rest = line.AsSpan(marker + 3).TrimStart();
        if (rest.IsEmpty)
            return false;

        // Raw Go backtick string literal: `...`
        if (rest[0] == '`')
        {
            var end = rest[1..].IndexOf('`');
            if (end < 0)
                return false;
            pattern = rest.Slice(1, end).ToString();
            return true;
        }

        // Double-quoted Go string literal: "..."
        if (rest[0] == '"')
        {
            var sb = new StringBuilder();
            for (var i = 1; i < rest.Length; i++)
            {
                var ch = rest[i];
                if (ch == '"')
                {
                    pattern = sb.ToString();
                    return true;
                }
                if (ch != '\\')
                {
                    sb.Append(ch);
                    continue;
                }

                if (++i >= rest.Length)
                    return false;

                switch (rest[i])
                {
                    case 'a': sb.Append('\a'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'v': sb.Append('\v'); break;
                    case '\\': sb.Append('\\'); break;
                    case '"': sb.Append('"'); break;
                    case >= '0' and <= '7':
                        var oct = rest[i] - '0';
                        for (var k = 1; k < 3 && i + 1 < rest.Length && rest[i + 1] is >= '0' and <= '7'; k++)
                            oct = oct * 8 + (rest[++i] - '0');
                        sb.Append((char)oct);
                        break;
                    case 'x':
                        if (i + 2 >= rest.Length) return false;
                        sb.Append((char)int.Parse(rest.Slice(i + 1, 2), NumberStyles.HexNumber));
                        i += 2;
                        break;
                    case 'u':
                        if (i + 4 >= rest.Length) return false;
                        sb.Append((char)int.Parse(rest.Slice(i + 1, 4), NumberStyles.HexNumber));
                        i += 4;
                        break;
                    case 'U':
                        if (i + 8 >= rest.Length) return false;
                        var cp = int.Parse(rest.Slice(i + 1, 8), NumberStyles.HexNumber);
                        sb.Append(char.ConvertFromUtf32(cp));
                        i += 8;
                        break;
                    default:
                        sb.Append(rest[i]);
                        break;
                }
            }
            return false;
        }

        if (allowUnquotedErrors)
        {
            pattern = rest.TrimEnd().ToString();
            return pattern.Length > 0;
        }

        return false;
    }
}