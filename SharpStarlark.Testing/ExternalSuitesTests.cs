using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using SharpStarlark.Lib;
using SharpStarlark.Resolve;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;

namespace SharpStarlark.Tests;

public static class ExternalSuitesTests
{
    // Known non-starlark-go buildtools formatter fixtures (Python set literals, `else if`,
    // chained comparisons, static type annotations, legacy octals/escapes, float overflow).
    private static readonly HashSet<string> BuildtoolsNonGoFixtures = new(StringComparer.OrdinalIgnoreCase)
    {
        "003.in", "003.golden",
        "006.in", "006.build.golden", "006.bzl.golden",
        "048.in", "048.build.golden", "048.bzl.golden",
        "051.in",
        "052.in", "052.golden",
        "053.in", "053.build.golden", "053.bzl.golden",
        "054.in",
        "060.in", "060.golden",
        "065.in",
        "067.in",
        "079.in", "079.build.golden", "079.bzl.golden",
        "081.in", "081.golden",
    };

    // Production Bazel builtins_bzl files using Bazel's static type-annotation dialect (`x: T`, `-> T`).
    private static readonly string[] BazelTypedBuiltinsSuffixes =
    [
        "/builtins_bzl/bazel/exports.bzl",
        "/builtins_bzl/common/builtin_exec_platforms.bzl",
        "/builtins_bzl/common/cc/cc_common.bzl",
        "/builtins_bzl/common/cc/cc_common_bazel.bzl",
        "/builtins_bzl/common/cc/cc_helper_internal.bzl",
        "/builtins_bzl/common/exports.bzl",
        "/builtins_bzl/common/java/java_common.bzl",
        "/builtins_bzl/common/objc/apple_common.bzl",
        "/builtins_bzl/common/objc/apple_env.bzl",
        "/builtins_bzl/common/objc/apple_platform.bzl",
        "/builtins_bzl/common/objc/apple_toolchain.bzl",
        "/builtins_bzl/common/objc/objc_info.bzl",
        "/builtins_bzl/common/paths.bzl",
        "/builtins_bzl/common/python/py_internal.bzl",
        "/builtins_bzl/common/util.bzl",
        "/builtins_bzl/common/xcode/providers.bzl",
        "/builtins_bzl/exports.bzl",
    ];

    // starlark-java eval test files that assert Java-specific dialect behavior or Bazel-only test helpers.
    private static readonly HashSet<string> BazelJavaDialectEvalFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "cycles.star",
        "dict.star",
        "fields.star",
        "float.star",
        "function.star",
        "int.star",
        "json.star",
        "set.star",
        "string_split.star",
    };

    public static string ExternalZipsDir =>
        System.IO.Path.Combine(Shared.BaseFolder, "external_zips_other_implementations");

    public static string PathFor_TestResult_External =>
        System.IO.Path.Combine(Shared.BaseFolder, "result_test_external.txt");

    internal static string? FindUpstreamStarlarkGoZip()
    {
        if (!System.IO.Directory.Exists(ExternalZipsDir))
            return null;

        return System.IO.Directory.EnumerateFiles(ExternalZipsDir, "starlark-go*-upstream.zip")
                   .Order(StringComparer.Ordinal)
                   .FirstOrDefault()
               ?? FindZip("starlark-go");
    }

    internal static string? ReadUpstreamCommitMetadata()
    {
        var path = System.IO.Path.Combine(ExternalZipsDir, "UPSTREAM_COMMIT.txt");
        if (!System.IO.File.Exists(path))
            return null;

        var lines = System.IO.File.ReadAllLines(path)
            .Select(static l => l.Trim())
            .Where(static l => l.Length > 0);
        var joined = string.Join(" | ", lines);
        return joined.Length > 0 ? joined : null;
    }

    /// <summary>
    /// Runs the authoritative upstream <c>google/starlark-go</c> test suite directly from the pinned
    /// upstream zip archive in <see cref="ExternalZipsDir"/> and writes <c>result_test_golden.txt</c>.
    /// </summary>
    public static TestContext RunUpstreamGolden(string? filter = null)
    {
        var ctx = new TestContext();
        var zipPath = FindUpstreamStarlarkGoZip();
        var commitInfo = ReadUpstreamCommitMetadata();
        var report = new StringBuilder();

        try
        {
            if (zipPath is null)
            {
                ctx.Error($"[Golden] Upstream google/starlark-go zip not found in {ExternalZipsDir}");
                report.AppendLine($"  google/starlark-go: FAILED (missing zip in {ExternalZipsDir})");
            }
            else
            {
                var fileName = System.IO.Path.GetFileName(zipPath);
                var passBefore = ctx.Passed;
                var failBefore = ctx.Failed;
                RunStarlarkGoZip(ctx, zipPath, filter);
                report.AppendLine($"  google/starlark-go ({fileName}): +{ctx.Passed - passBefore} passed, +{ctx.Failed - failBefore} failed");
                if (commitInfo is not null)
                    report.AppendLine($"  upstream_commit: {commitInfo}");
                if (filter is null && ctx.Passed == 0 && ctx.Failed == 0)
                    ctx.Error($"[Golden] Zero checks executed from {fileName}");
            }
        }
        finally
        {
            var dir = System.IO.Path.GetDirectoryName(Shared.PathFor_TestResult_Golden);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);

            var fullText = new StringBuilder()
                .AppendLine("Source:")
                .Append(report)
                .AppendLine()
                .Append(ctx.FormatSummary("Golden"))
                .ToString();

            System.IO.File.WriteAllText(Shared.PathFor_TestResult_Golden, fullText, Encoding.UTF8);
        }

        return ctx;
    }

    public static TestContext RunAll(string? filter = null, bool strictGoOnly = false, bool requireAllZips = false)
    {
        var ctx = new TestContext();
        var report = new StringBuilder();
        var skippedArchives = 0;

        void Track(string label, string? zipPath, Action<string> run)
        {
            if (zipPath is null)
            {
                skippedArchives++;
                if (requireAllZips)
                {
                    ctx.Error($"[External] Required corpus zip missing for '{label}' in {ExternalZipsDir}");
                    report.AppendLine($"  {label}: FAILED (missing required zip in {ExternalZipsDir})");
                }
                else
                {
                    report.AppendLine($"  {label}: SKIPPED (zip not found in {ExternalZipsDir})");
                }
                return;
            }

            var passBefore = ctx.Passed;
            var failBefore = ctx.Failed;
            run(zipPath);
            var fileName = System.IO.Path.GetFileName(zipPath);
            report.AppendLine($"  {label} ({fileName}): +{ctx.Passed - passBefore} passed, +{ctx.Failed - failBefore} failed");
        }

        try
        {
            // google/starlark-go runs under the Golden suite (RunUpstreamGolden) to avoid double-counting.
            Track("bazelbuild/starlark", FindZip("bazelbuild-starlark"), z => RunStarlarkSpecZip(ctx, z, filter));
            Track("bazelbuild/buildtools", FindZip("bazelbuild-buildtools"), z => RunBuildtoolsParserCorpus(ctx, z, filter, strictGoOnly));
            Track("tilt-dev/tilt", FindZip("tilt-master"), z => RunTiltParserCorpus(ctx, z, filter));
            Track("bazelbuild/bazel", FindZip("bazelbuild-bazel"), z => RunBazelStarlarkZip(ctx, z, filter, strictGoOnly));
            Track("facebook/starlark-rust", FindZip("facebook-starlark-rust"), z => RunStarlarkRustZip(ctx, z, filter, strictGoOnly));

            if (requireAllZips && filter is null && ctx.Passed == 0)
                ctx.Error("[External] Zero corpus checks executed under --strict-corpus");
        }
        finally
        {
            var dir = System.IO.Path.GetDirectoryName(PathFor_TestResult_External);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);

            var header = $"Suites (strictGoOnly={strictGoOnly}, requireAllZips={requireAllZips}, missingArchives={skippedArchives}):";
            var fullText = new StringBuilder()
                .AppendLine(header)
                .Append(report)
                .AppendLine()
                .Append(ctx.FormatSummary("External"))
                .ToString();

            System.IO.File.WriteAllText(PathFor_TestResult_External, fullText, Encoding.UTF8);
        }

        return ctx;
    }

    private static string? FindZip(string prefix)
    {
        if (!System.IO.Directory.Exists(ExternalZipsDir))
            return null;

        return System.IO.Directory.EnumerateFiles(ExternalZipsDir, $"{prefix}*.zip")
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
    }

    // 0. google/starlark-go: upstream syntax, resolve, core eval, lib/{time,math,json}, and starlarkstruct suites
    private static void RunStarlarkGoZip(TestContext ctx, string? zipPath, string? filter)
    {
        if (zipPath is null) return;

        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);

        var entryLookup = new Dictionary<string, System.IO.Compression.ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var e in zip.Entries)
            entryLookup[e.FullName] = e;

        var assertModule = StarlarkTestHarness.LoadAssertModule();

        foreach (var entry in zip.Entries.OrderBy(static e => e.FullName, StringComparer.Ordinal))
        {
            if (!entry.FullName.Contains("/testdata/", StringComparison.OrdinalIgnoreCase) ||
                !entry.FullName.EndsWith(".star", StringComparison.OrdinalIgnoreCase))
                continue;
            if (entry.FullName.Contains("/starlarktest/", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.Contains("/lib/proto/", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.Equals("benchmark.star", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.Equals("proto.star", StringComparison.OrdinalIgnoreCase))
                continue;
            if (filter is not null && !entry.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            var text = ReadEntryText(entry);

            // Tier 1: Parser / Scanner (syntax/testdata/*.star)
            if (entry.FullName.Contains("/syntax/testdata/", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var chunk in ChunkedFile.ReadFromText(entry.FullName, text, ctx, allowUnquotedErrors: false))
                {
                    var opts = TestChunk.ParseOptions(chunk.Source);
                    try
                    {
                        _ = opts.Parse(chunk.FilePath, chunk.Source);
                    }
                    catch (SyntaxException ex)
                    {
                        chunk.GotError(ex.Pos.Line, ex.Msg);
                    }
                    chunk.Done();
                }
                continue;
            }

            // Tier 2: Resolver (resolve/testdata/*.star)
            if (entry.FullName.Contains("/resolve/testdata/", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var chunk in ChunkedFile.ReadFromText(entry.FullName, text, ctx, allowUnquotedErrors: false))
                {
                    var opts = TestChunk.ParseOptions(chunk.Source);
                    try
                    {
                        var file = opts.Parse(chunk.FilePath, chunk.Source);
                        Resolver.ResolveFile(
                            file,
                            isPredeclared: static name => name == "M",
                            isUniversal: static name => name is "U" or "float");
                    }
                    catch (SyntaxException ex)
                    {
                        chunk.GotError(ex.Pos.Line, ex.Msg);
                    }
                    catch (ResolveException ex)
                    {
                        foreach (var err in ex.Errors)
                            chunk.GotError(err.Pos.Line, err.Msg);
                    }
                    chunk.Done();
                }
                continue;
            }

            // Tier 3: Evaluator (starlark/testdata, lib/{time,math,json}/testdata, starlarkstruct/testdata)
            var lastSlash = entry.FullName.LastIndexOf('/');
            var entryDir = lastSlash >= 0 ? entry.FullName[..lastSlash] : "";

            foreach (var chunk in ChunkedFile.ReadFromText(entry.FullName, text, ctx, allowUnquotedErrors: false))
            {
                var opts = TestChunk.ParseOptions(chunk.Source);
                var loadedCache = new Dictionary<string, StringDict>(StringComparer.Ordinal)
                {
                    ["assert.star"] = assertModule,
                    ["time.star"] = new StringDict { ["time"] = TimeModule.Module },
                    ["math.star"] = new StringDict { ["math"] = MathModule.Module },
                    ["json.star"] = new StringDict { ["json"] = JsonModule.Module },
                    ["csv.star"] = new StringDict { ["csv"] = CsvBuiltins.Module },
                    ["checksum.star"] = new StringDict { ["checksum"] = ChecksumBuiltins.Module },
                    ["base64.star"] = new StringDict { ["base64"] = Base64Builtins.Module },
                };
                var inProgress = new HashSet<string>(StringComparer.Ordinal) { entry.FullName };

                var thread = new StarlarkThread { Name = chunk.FilePath, MaxSteps = 5_000_000 };
                StarlarkTestHarness.SetReporter(thread, ctx);
                thread.Load = (t, moduleName) =>
                {
                    if (loadedCache.TryGetValue(moduleName, out var cached))
                        return cached;

                    var siblingKey = entryDir.Length > 0 ? $"{entryDir}/{moduleName}" : moduleName;
                    if (entryLookup.TryGetValue(siblingKey, out var siblingEntry))
                    {
                        if (!inProgress.Add(siblingKey))
                            throw new StarlarkEvalException($"cycle in load graph involving {moduleName}");
                        try
                        {
                            var siblingSrc = ReadEntryText(siblingEntry);
                            var loaded = StarlarkEval.ExecFile(t, siblingKey, siblingSrc, new StringDict(assertModule), opts);
                            loadedCache[moduleName] = loaded;
                            return loaded;
                        }
                        finally
                        {
                            inProgress.Remove(siblingKey);
                        }
                    }

                    throw new StarlarkEvalException($"cannot load {moduleName}");
                };

                var predeclared = new StringDict(assertModule);
                foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
                    predeclared[k] = v;

                try
                {
                    _ = StarlarkEval.ExecFile(thread, chunk.FilePath, chunk.Source, predeclared, opts);
                }
                catch (SyntaxException ex)
                {
                    chunk.GotError(ex.Pos.Line, ex.Msg);
                }
                catch (ResolveException ex)
                {
                    foreach (var err in ex.Errors)
                        chunk.GotError(err.Pos.Line, err.Msg);
                }
                catch (StarlarkRuntimeException ex)
                {
                    var line = 0;
                    for (var i = ex.CallStack.Count - 1; i >= 0; i--)
                    {
                        if (ex.CallStack[i].Pos.Filename() == chunk.FilePath)
                        {
                            line = ex.CallStack[i].Pos.Line;
                            break;
                        }
                    }
                    chunk.GotError(line, ex.Message);
                }
                catch (StarlarkEvalException ex)
                {
                    chunk.GotError(0, ex.Message);
                }

                chunk.Done();
            }
        }
    }

    // 1. bazelbuild/starlark: official cross-implementation test_suite/testdata/**/*.star
    private static void RunStarlarkSpecZip(TestContext ctx, string? zipPath, string? filter)
    {
        if (zipPath is null) return;

        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries.OrderBy(static e => e.FullName, StringComparer.Ordinal))
        {
            if (!entry.FullName.Contains("/test_suite/testdata/", StringComparison.OrdinalIgnoreCase) ||
                !entry.FullName.EndsWith(".star", StringComparison.OrdinalIgnoreCase))
                continue;
            if (filter is not null && !entry.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            RunSpecChunkedEval(ctx, entry.FullName, ReadEntryText(entry), defaultOpts: new FileOptions
            {
                Set = true,
                TopLevelControl = true,
                GlobalReassign = true,
                While = true,
                Recursion = true,
            });
        }
    }

    // 2. bazelbuild/buildtools: .bzl/.sky/.star/.build/.bazel + build/testdata/*.{in,golden}
    private static void RunBuildtoolsParserCorpus(TestContext ctx, string? zipPath, string? filter, bool strictGoOnly)
    {
        if (zipPath is null) return;

        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries.OrderBy(static e => e.FullName, StringComparer.Ordinal))
        {
            if (entry.Length == 0 || entry.FullName.EndsWith('/'))
                continue;

            var name = entry.Name;
            var isStarlarkFile =
                name.EndsWith(".bzl", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".sky", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".star", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".build", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".bazel", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("BUILD", StringComparison.Ordinal) ||
                name.Equals("WORKSPACE", StringComparison.Ordinal);

            var isBuildTestdataFixture =
                entry.FullName.Contains("/build/testdata/", StringComparison.OrdinalIgnoreCase) &&
                (name.EndsWith(".in", StringComparison.OrdinalIgnoreCase) ||
                 name.EndsWith(".golden", StringComparison.OrdinalIgnoreCase));

            if (!isStarlarkFile && !isBuildTestdataFixture)
                continue;
            if (entry.FullName.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.Contains("invalid", StringComparison.OrdinalIgnoreCase))
                continue;
            if (strictGoOnly && isBuildTestdataFixture && BuildtoolsNonGoFixtures.Contains(name))
                continue;
            if (filter is not null && !entry.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            // build/testdata fixtures intentionally include formatter edge cases (e.g. duplicate kwargs
            // before buildifier cleans them), so run Resolver on real files and Parse+Walk on .in/.golden.
            ParseAndWalkAssert(ctx, entry.FullName, ReadEntryText(entry), runResolver: !isBuildTestdataFixture);
        }
    }

    // 3. tilt-dev/tilt: real-world starlark-go corpus (parse + walk + resolve)
    private static void RunTiltParserCorpus(TestContext ctx, string? zipPath, string? filter)
    {
        if (zipPath is null) return;

        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries.OrderBy(static e => e.FullName, StringComparer.Ordinal))
        {
            if (entry.Length == 0 || entry.FullName.EndsWith('/'))
                continue;

            var name = entry.Name;
            var isTiltStarlark =
                name.EndsWith(".star", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".tiltfile", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Tiltfile", StringComparison.Ordinal) ||
                (name.StartsWith("Tiltfile.", StringComparison.Ordinal) &&
                 !name.EndsWith(".gob", StringComparison.OrdinalIgnoreCase));

            if (!isTiltStarlark)
                continue;
            if (entry.FullName.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.Contains("syntax", StringComparison.OrdinalIgnoreCase))
                continue;
            if (filter is not null && !entry.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            ParseAndWalkAssert(ctx, entry.FullName, ReadEntryText(entry));
        }
    }

    // 4. bazelbuild/bazel:
    //   - net/starlark/java/eval/testdata/*.star -> eval (relaxed Java wording)
    //   - all production BUILD & *.bzl files     -> parse + RetainComments + walk + resolve
    private static void RunBazelStarlarkZip(TestContext ctx, string? zipPath, string? filter, bool strictGoOnly)
    {
        if (zipPath is null) return;

        var extraGlobals = new StringDict
        {
            ["json"] = JsonModule.Module,
            ["_utf8_byte_strings"] = StarlarkBool.True,
        };

        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries.OrderBy(static e => e.FullName, StringComparer.Ordinal))
        {
            if (entry.Length == 0 || entry.FullName.EndsWith('/'))
                continue;
            if (filter is not null && !entry.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (entry.FullName.Contains("/net/starlark/java/eval/testdata/", StringComparison.OrdinalIgnoreCase) &&
                entry.FullName.EndsWith(".star", StringComparison.OrdinalIgnoreCase))
            {
                if (strictGoOnly && BazelJavaDialectEvalFiles.Contains(entry.Name))
                    continue;

                RunSpecChunkedEval(
                    ctx,
                    entry.FullName,
                    ReadEntryText(entry),
                    defaultOpts: new FileOptions
                    {
                        Set = true,
                        TopLevelControl = true,
                        GlobalReassign = true,
                    },
                    extraPredeclared: extraGlobals,
                    relaxErrorWording: true);
                continue;
            }

            var isProductionStarlark =
                entry.Name.Equals("BUILD", StringComparison.Ordinal) ||
                entry.Name.EndsWith(".bzl", StringComparison.OrdinalIgnoreCase);

            if (isProductionStarlark &&
                !entry.FullName.Contains("/testdata/", StringComparison.OrdinalIgnoreCase) &&
                !entry.FullName.Contains("error", StringComparison.OrdinalIgnoreCase))
            {
                if (strictGoOnly &&
                    BazelTypedBuiltinsSuffixes.Any(s => entry.FullName.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                ParseAndWalkAssert(ctx, entry.FullName, ReadEntryText(entry), runResolver: true);
            }
        }
    }

    // 5. facebook/starlark-rust:
    //   - starlark_syntax/testcases/parse/*.star -> parser + walker stress corpus
    //   - starlark/testcases/eval/go/*.star      -> full chunked eval
    private static void RunStarlarkRustZip(TestContext ctx, string? zipPath, string? filter, bool strictGoOnly)
    {
        if (zipPath is null) return;

        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries.OrderBy(static e => e.FullName, StringComparer.Ordinal))
        {
            if (!entry.FullName.EndsWith(".star", StringComparison.OrdinalIgnoreCase))
                continue;
            if (filter is not null && !entry.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            // Parse-only Bazel .bzl corpus in starlark_syntax/testcases/parse/
            if (entry.FullName.Contains("/testcases/parse/", StringComparison.OrdinalIgnoreCase))
            {
                // Skip legacy Bazel file containing non-standard "\." escape sequence rejected by starlark-go.
                if (entry.Name.Equals("java_rules_skylark.star", StringComparison.OrdinalIgnoreCase))
                    continue;

                ParseAndWalkAssert(ctx, entry.FullName, ReadEntryText(entry));
                continue;
            }

            // Go-compatible evaluation testcases
            if (entry.FullName.Contains("/testcases/eval/go/", StringComparison.OrdinalIgnoreCase))
            {
                // Facebook's vendored set.star predates starlark-go's frozen set.add tightening;
                // current google/starlark-go set.star is verified in full above.
                if (strictGoOnly && entry.Name.Equals("set.star", StringComparison.OrdinalIgnoreCase))
                    continue;

                var text = ReadEntryText(entry);
                if (text.Contains("-> ", StringComparison.Ordinal) ||
                    text.Contains("f\"", StringComparison.Ordinal) ||
                    text.Contains("f'", StringComparison.Ordinal))
                    continue;

                // In strictGoOnly mode, skip Facebook's 2 vendored `asserts` typos in assign.star (lines 342 & 347).
                Func<SpecChunk, bool>? skipChunk =
                    strictGoOnly && entry.Name.Equals("assign.star", StringComparison.OrdinalIgnoreCase)
                        ? static chunk => chunk.StartLine is 342 or 347
                        : null;

                RunSpecChunkedEval(ctx, entry.FullName, text, defaultOpts: new FileOptions(), skipChunk: skipChunk);
            }
        }
    }

    private static void ParseAndWalkAssert(TestContext ctx, string virtualPath, string src, bool runResolver = true)
    {
        try
        {
            var file = Shared.PermissiveResolveOptions.Parse(virtualPath, src, ParseMode.RetainComments);
            var depth = 0;
            SyntaxWalker.Walk(file, n =>
            {
                if (n is null) { depth--; return true; }
                _ = n.Span(); // verify every node span computes cleanly
                depth++;
                return true;
            });
            ctx.AssertEqual(0, depth, $"SyntaxWalker balanced depth: {virtualPath}");

            if (runResolver)
            {
                Resolver.ResolveFile(
                    file,
                    isPredeclared: static _ => true,
                    isUniversal: StarlarkEval.Universe.ContainsKey);
                ctx.Pass();
            }
        }
        catch (Exception ex)
        {
            ctx.Error($"[ParseCorpus] {virtualPath}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // -----------------------------------------------------------------------
    // Cross-Implementation Chunk Runner (bazelbuild/starlark & bazel format)
    // -----------------------------------------------------------------------

    private sealed record SpecChunk(int StartLine, string Source, List<Regex> ExpectedErrors);

    private static IEnumerable<SpecChunk> ReadSpecChunks(string virtualPath, string content, TestContext ctx)
    {
        var lines = new List<string>();
        using (var reader = new System.IO.StringReader(content))
        {
            while (reader.ReadLine() is { } line)
                lines.Add(line);
        }

        var chunkLines = new List<string>();
        var wantErrs = new List<Regex>();
        var chunkStartLine = 1;

        for (var i = 0; i < lines.Count; i++)
        {
            var lineNo = i + 1;
            var line = lines[i];

            if (line == "---")
            {
                yield return BuildSpecChunk(chunkStartLine, chunkLines, wantErrs);
                chunkLines.Clear();
                wantErrs = [];
                chunkStartLine = lineNo + 1;
                continue;
            }

            if (TryExtractGoOrCommonError(line, out var pattern))
            {
                try
                {
                    wantErrs.Add(new Regex(pattern, RegexOptions.IgnoreCase));
                }
                catch (ArgumentException ex)
                {
                    ctx.Error($"{virtualPath}:{lineNo}: invalid regex /{pattern}/: {ex.Message}");
                }
            }

            chunkLines.Add(line);
        }

        if (chunkLines.Count > 0)
            yield return BuildSpecChunk(chunkStartLine, chunkLines, wantErrs);
    }

    private static SpecChunk BuildSpecChunk(int startLine, List<string> chunkLines, List<Regex> wantErrs) =>
        new(startLine, new string('\n', startLine - 1) + string.Join('\n', chunkLines), wantErrs);

    private static bool TryExtractGoOrCommonError(string line, out string pattern)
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

        var rest = line.AsSpan(marker + 3).Trim();
        if (rest.IsEmpty)
            return false;

        // Handle implementation-specific expectations: "go: ...", "java: ...", "rust: ..."
        var colon = rest.IndexOf(':');
        if (colon is > 0 and <= 8)
        {
            var tag = rest[..colon].Trim();
            if (tag.Equals("java", StringComparison.OrdinalIgnoreCase) ||
                tag.Equals("rust", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (tag.Equals("go", StringComparison.OrdinalIgnoreCase))
            {
                rest = rest[(colon + 1)..].Trim();
                if (rest.IsEmpty)
                    return false;
            }
        }

        // Strip wrapping backticks or double quotes if present
        if (rest.Length >= 2 && rest[0] == '`' && rest[^1] == '`')
            rest = rest[1..^1];
        else if (rest.Length >= 2 && rest[0] == '"' && rest[^1] == '"')
            rest = rest[1..^1];

        pattern = rest.ToString();
        return pattern.Length > 0;
    }

    private static void RunSpecChunkedEval(
        TestContext ctx,
        string virtualPath,
        string src,
        FileOptions defaultOpts,
        StringDict? extraPredeclared = null,
        bool relaxErrorWording = false,
        Func<SpecChunk, bool>? skipChunk = null)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var assertsModule = new StringDict(assertModule)
        {
            ["asserts"] = assertModule["assert"],
        };

        var loadedCache = new Dictionary<string, StringDict>(StringComparer.Ordinal)
        {
            ["assert.star"] = assertModule,
            ["asserts.star"] = assertsModule,
            ["time.star"] = new StringDict { ["time"] = TimeModule.Module },
            ["math.star"] = new StringDict { ["math"] = MathModule.Module },
            ["json.star"] = new StringDict { ["json"] = JsonModule.Module },
            ["csv.star"] = new StringDict { ["csv"] = CsvBuiltins.Module },
            ["checksum.star"] = new StringDict { ["checksum"] = ChecksumBuiltins.Module },
            ["base64.star"] = new StringDict { ["base64"] = Base64Builtins.Module },
        };

        var predeclared = StarlarkTestHarness.GetCrossImplPredeclared();

        if (extraPredeclared is not null)
        {
            foreach (var (k, v) in extraPredeclared)
                predeclared[k] = v;
        }

        if (relaxErrorWording)
        {
            // For Java-wording suites (bazelbuild/bazel), verify assert_fails() actually throws
            // without failing on Java-vs-Go phrasing differences.
            predeclared["assert_fails"] = new StarlarkBuiltin("assert_fails", (t, b, args, kwargs) =>
            {
                var fn = new ArgBox<ICallable>();
                var pattern = new ArgBox<string>();
                Unpack.Args(b.Name, args, kwargs, ("fn", fn), ("pattern", pattern));

                try
                {
                    StarlarkEval.Call(t, fn.Value);
                }
                catch (StarlarkEvalException)
                {
                    return StarlarkNone.Instance;
                }

                var pos = t.CallStackDepth > 1 ? t.GetCallFrame(1).Pos.ToString() : virtualPath;
                ctx.Error($"{pos}: evaluation succeeded unexpectedly (want error matching \"{pattern.Value}\")");
                return StarlarkNone.Instance;
            });
        }

        foreach (var chunk in ReadSpecChunks(virtualPath, src, ctx))
        {
            if (skipChunk is not null && skipChunk(chunk))
                continue;

            var opts = new FileOptions
            {
                Set = defaultOpts.Set || chunk.Source.Contains("option:set", StringComparison.Ordinal),
                While = defaultOpts.While || chunk.Source.Contains("option:while", StringComparison.Ordinal),
                TopLevelControl = defaultOpts.TopLevelControl || chunk.Source.Contains("option:toplevelcontrol", StringComparison.Ordinal),
                GlobalReassign = defaultOpts.GlobalReassign || chunk.Source.Contains("option:globalreassign", StringComparison.Ordinal),
                LoadBindsGlobally = defaultOpts.LoadBindsGlobally || chunk.Source.Contains("option:loadbindsglobally", StringComparison.Ordinal),
                Recursion = defaultOpts.Recursion || chunk.Source.Contains("option:recursion", StringComparison.Ordinal),
            };

            var thread = new StarlarkThread { Name = virtualPath, MaxSteps = 500_000 };
            StarlarkTestHarness.SetReporter(thread, ctx);
            thread.Load = (_, moduleName) =>
                loadedCache.TryGetValue(moduleName, out var cached)
                    ? cached
                    : throw new StarlarkEvalException($"cannot load {moduleName}");

            var errors = new List<string>();
            var failsBefore = ctx.Failed;

            try
            {
                _ = StarlarkEval.ExecFile(thread, virtualPath, chunk.Source, new StringDict(predeclared), opts);
            }
            catch (SyntaxException ex)
            {
                errors.Add(ex.Msg);
            }
            catch (ResolveException ex)
            {
                foreach (var err in ex.Errors)
                    errors.Add(err.Msg);
            }
            catch (StarlarkRuntimeException ex)
            {
                errors.Add(ex.Backtrace());
            }
            catch (StarlarkEvalException ex)
            {
                errors.Add(ex.Message);
            }

            if (chunk.ExpectedErrors.Count == 0)
            {
                if (errors.Count > 0)
                {
                    foreach (var err in errors)
                        ctx.Error($"{virtualPath}:{chunk.StartLine}: unexpected error: {err}");
                }
                else if (ctx.Failed == failsBefore)
                {
                    ctx.Pass();
                }
            }
            else if (errors.Count == 0)
            {
                foreach (var rx in chunk.ExpectedErrors)
                    ctx.Error($"{virtualPath}:{chunk.StartLine}: missing expected error matching /{rx}/");
            }
            else if (relaxErrorWording)
            {
                if (ctx.Failed == failsBefore)
                    ctx.Pass();
            }
            else
            {
                var combined = string.Join('\n', errors);
                var allMatched = true;
                foreach (var rx in chunk.ExpectedErrors)
                {
                    if (!rx.IsMatch(combined))
                    {
                        allMatched = false;
                        ctx.Error($"{virtualPath}:{chunk.StartLine}: error '{combined.Replace("\r", "").Replace("\n", " | ")}' did not match /{rx}/");
                    }
                }
                if (allMatched && ctx.Failed == failsBefore)
                    ctx.Pass();
            }
        }
    }

    private static string ReadEntryText(System.IO.Compression.ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new System.IO.StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string InspectZipInventories()
    {
        var sb = new StringBuilder();
        foreach (var zipPath in System.IO.Directory.EnumerateFiles(ExternalZipsDir, "*.zip").Order())
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
            var byExt = zip.Entries
                .Where(static e => !e.FullName.EndsWith('/') && e.Length > 0)
                .GroupBy(static e =>
                {
                    var ext = System.IO.Path.GetExtension(e.Name).ToLowerInvariant();
                    return string.IsNullOrEmpty(ext) ? e.Name : ext;
                })
                .OrderByDescending(static g => g.Count())
                .Take(12);

            sb.AppendLine($"=== {System.IO.Path.GetFileName(zipPath)} ({zip.Entries.Count} entries) ===");
            foreach (var g in byExt)
                sb.AppendLine($"  {g.Key,-16} {g.Count()}");
        }
        return sb.ToString();
    }

    public static string InspectBuildtoolsFailures()
    {
        var zipPath = FindZip("bazelbuild-buildtools");
        if (zipPath is null) return "zip not found";

        (string Suffix, int Line)[] targets =
        [
            ("build/testdata/003.in", 20),
            ("build/testdata/051.in", 64),
            ("build/testdata/054.in", 12),
        ];

        var sb = new StringBuilder();
        using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var (suffix, line) in targets)
        {
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (entry is null) continue;
            var lines = ReadEntryText(entry).Split('\n');
            sb.AppendLine($"=== {suffix} (line {line}) ===");
            for (var i = Math.Max(0, line - 3); i < Math.Min(lines.Length, line + 2); i++)
                sb.AppendLine($"  {i + 1,3}: {lines[i].TrimEnd('\r')}");
        }
        return sb.ToString();
    }
}