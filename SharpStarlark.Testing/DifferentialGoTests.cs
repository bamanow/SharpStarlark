using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Resolve;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace SharpStarlark.Tests;

/// <summary>
/// Live differential test &amp; fuzz harness comparing SharpStarlark against a real Go binary built
/// offline from the pinned <c>google/starlark-go</c> archive in <c>external_zips_other_implementations</c>.
/// </summary>
public static class DifferentialGoTests
{
    public static string PathFor_TestResult_DiffGo =>
        System.IO.Path.Combine(Shared.BaseFolder, "result_test_diff_go.txt");

    private const string DefaultGoDirective = "go 1.23";
    private const int BuildTimeoutMs = 90_000;
    private const int QueryTimeoutMs = 10_000;

    private const string OracleMainGo = """
        package main

        import (
        	"bufio"
        	"encoding/base64"
        	"encoding/hex"
        	"fmt"
        	"math"
        	"os"
        	"strings"

        	"go.starlark.net/lib/json"
        	starmath "go.starlark.net/lib/math"
        	"go.starlark.net/starlark"
        	"go.starlark.net/starlarkstruct"
        	"go.starlark.net/syntax"
        )

        func classifyError(err error) string {
        	t := fmt.Sprintf("%T", err)
        	if strings.Contains(t, "syntax.") {
        		return "SYNTAX"
        	}
        	if strings.Contains(t, "resolve.") {
        		return "RESOLVE"
        	}
        	return "EVAL"
        }

        func encodeCanonical(v starlark.Value, depth int) (string, error) {
        	if depth > 64 {
        		return "", fmt.Errorf("max depth")
        	}
        	switch x := v.(type) {
        	case starlark.NoneType:
        		return "N", nil
        	case starlark.Bool:
        		if bool(x) {
        			return "B:1", nil
        		}
        		return "B:0", nil
        	case starlark.Int:
        		return "I:" + x.String(), nil
        	case starlark.Float:
        		f := float64(x)
        		if math.IsNaN(f) {
        			return "F:nan", nil
        		}
        		return fmt.Sprintf("F:%016x:%s", math.Float64bits(f), x.String()), nil
        	case starlark.String:
        		return "S:" + hex.EncodeToString([]byte(string(x))), nil
        	case starlark.Bytes:
        		return "Y:" + hex.EncodeToString([]byte(string(x))), nil
        	case *starlark.List:
        		parts := make([]string, x.Len())
        		for i := 0; i < x.Len(); i++ {
        			s, err := encodeCanonical(x.Index(i), depth+1)
        			if err != nil {
        				return "", err
        			}
        			parts[i] = s
        		}
        		return "L:[" + strings.Join(parts, ",") + "]", nil
        	case starlark.Tuple:
        		parts := make([]string, len(x))
        		for i := range x {
        			s, err := encodeCanonical(x[i], depth+1)
        			if err != nil {
        				return "", err
        			}
        			parts[i] = s
        		}
        		return "T:(" + strings.Join(parts, ",") + ")", nil
        	case *starlark.Dict:
        		items := x.Items()
        		parts := make([]string, len(items))
        		for i, kv := range items {
        			ks, err := encodeCanonical(kv[0], depth+1)
        			if err != nil {
        				return "", err
        			}
        			vs, err := encodeCanonical(kv[1], depth+1)
        			if err != nil {
        				return "", err
        			}
        			parts[i] = ks + "=" + vs
        		}
        		return "D:{" + strings.Join(parts, ",") + "}", nil
        	case *starlark.Set:
        		iter := x.Iterate()
        		defer iter.Done()
        		var parts []string
        		var elem starlark.Value
        		for iter.Next(&elem) {
        			es, err := encodeCanonical(elem, depth+1)
        			if err != nil {
        				return "", err
        			}
        			parts = append(parts, es)
        		}
        		return "E:{" + strings.Join(parts, ",") + "}", nil
        	case *starlarkstruct.Struct:
        		cs, err := encodeCanonical(x.Constructor(), depth+1)
        		if err != nil {
        			return "", err
        		}
        		names := x.AttrNames()
        		parts := make([]string, len(names))
        		for i, name := range names {
        			av, err := x.Attr(name)
        			if err != nil {
        				return "", err
        			}
        			as, err := encodeCanonical(av, depth+1)
        			if err != nil {
        				return "", err
        			}
        			parts[i] = name + "=" + as
        		}
        		return "U:" + cs + "{" + strings.Join(parts, ",") + "}", nil
        	default:
        		return "R:" + x.Type() + ":" + hex.EncodeToString([]byte(x.String())), nil
        	}
        }

        func main() {
        	opts := &syntax.FileOptions{
        		Set:             true,
        		While:           true,
        		TopLevelControl: true,
        		GlobalReassign:  true,
        		Recursion:       true,
        	}
        	predeclared := starlark.StringDict{
        		"json":   json.Module,
        		"math":   starmath.Module,
        		"struct": starlark.NewBuiltin("struct", starlarkstruct.Make),
        		"module": starlark.NewBuiltin("module", starlarkstruct.MakeModule),
        	}

        	sc := bufio.NewScanner(os.Stdin)
        	sc.Buffer(make([]byte, 64*1024), 4*1024*1024)
        	out := bufio.NewWriter(os.Stdout)

        	for sc.Scan() {
        		line := sc.Text()
        		if line == "QUIT" {
        			break
        		}
        		tab := strings.IndexByte(line, '\t')
        		if tab < 0 {
        			fmt.Fprintln(out, "ERR:EVAL\tbad protocol")
        			out.Flush()
        			continue
        		}
        		mode := line[:tab]
        		srcBytes, err := base64.StdEncoding.DecodeString(line[tab+1:])
        		if err != nil {
        			fmt.Fprintln(out, "ERR:EVAL\tbad base64")
        			out.Flush()
        			continue
        		}

        		thread := &starlark.Thread{
        			Name:  "diff.star",
        			Print: func(_ *starlark.Thread, _ string) {},
        		}
        		thread.SetMaxExecutionSteps(250000)

        		var val starlark.Value
        		if mode == "EVAL" {
        			val, err = starlark.EvalOptions(opts, thread, "diff.star", srcBytes, predeclared)
        		} else {
        			var globals starlark.StringDict
        			globals, err = starlark.ExecFileOptions(opts, thread, "diff.star", srcBytes, predeclared)
        			if err == nil {
        				var ok bool
        				val, ok = globals["out"]
        				if !ok {
        					val = starlark.None
        				}
        			}
        		}

        		if err != nil {
        			stage := classifyError(err)
        			msg := strings.ReplaceAll(strings.ReplaceAll(err.Error(), "\n", " | "), "\r", "")
        			fmt.Fprintf(out, "ERR:%s\t%s\n", stage, msg)
        			out.Flush()
        			continue
        		}

        		enc, encErr := encodeCanonical(val, 0)
        		if encErr != nil {
        			fmt.Fprintf(out, "ERR:EVAL\t%s\n", encErr.Error())
        		} else {
        			fmt.Fprintf(out, "OK\t%s\n", enc)
        		}
        		out.Flush()
        	}
        }
        """;

    public static TestContext RunAll(string? filter = null, int fuzzIterations = 500, string? goOraclePath = null)
    {
        var ctx = new TestContext();
        var report = new StringBuilder();

        try
        {
            var exePath = goOraclePath ?? BuildOrLocateCachedGoOracle(report);
            report.AppendLine($"  oracle_binary: {exePath}");

            var env = new StarlarkEnvironment()
                .WithStandardLibraries(predeclareModules: true)
                .WithPrint(static (_, _) => { })
                .WithMaxSteps(500_000)
                .WithFileOptions(new FileOptions
                {
                    Set = true,
                    While = true,
                    TopLevelControl = true,
                    GlobalReassign = true,
                    Recursion = true,
                });

            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start Go differential oracle process.");

            // Drain stderr continuously in the background so OS pipe buffers can never deadlock.
            var stderrDrainTask = proc.StandardError.ReadToEndAsync();

            try
            {
                var cases = BuildCuratedCases();
                AppendGeneratedFuzzCases(cases, fuzzIterations);

                var passBefore = ctx.Passed;
                var failBefore = ctx.Failed;
                var matchedValues = 0;
                var matchedSyntaxErrors = 0;
                var matchedResolveErrors = 0;
                var matchedEvalErrors = 0;
                var unexpectedMismatches = 0;

                for (var i = 0; i < cases.Count; i++)
                {
                    var (name, isExec, code) = cases[i];
                    if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var (goOk, goStage, goPayload) = QueryGoOracle(proc, isExec, code);
                    var (csOk, csStage, csPayload) = EvaluateSharpStarlark(env, isExec, code);

                    if (goOk != csOk)
                    {
                        unexpectedMismatches++;
                        ctx.Error($"[DiffGo:{name}] status mismatch: Go={(goOk ? "OK" : $"ERR:{goStage}")} ({goPayload}) vs C#={(csOk ? "OK" : $"ERR:{csStage}")} ({csPayload}) | code={code}");
                    }
                    else if (goOk)
                    {
                        if (!string.Equals(goPayload, csPayload, StringComparison.Ordinal))
                        {
                            unexpectedMismatches++;
                            ctx.Error($"[DiffGo:{name}] value mismatch:\n    Go: {goPayload}\n    C#: {csPayload}\n    code: {code}");
                        }
                        else
                        {
                            matchedValues++;
                            ctx.Pass();
                        }
                    }
                    else
                    {
                        if (!string.Equals(goStage, "ANY", StringComparison.Ordinal) &&
                            !string.Equals(goStage, csStage, StringComparison.Ordinal))
                        {
                            unexpectedMismatches++;
                            ctx.Error($"[DiffGo:{name}] error stage mismatch: Go={goStage} ({goPayload}) vs C#={csStage} ({csPayload}) | code={code}");
                        }
                        else
                        {
                            switch (csStage)
                            {
                                case "SYNTAX": matchedSyntaxErrors++; break;
                                case "RESOLVE": matchedResolveErrors++; break;
                                default: matchedEvalErrors++; break;
                            }
                            ctx.Pass();
                        }
                    }
                }

                var matchedErrorsTotal = matchedSyntaxErrors + matchedResolveErrors + matchedEvalErrors;
                report.AppendLine($"  differential_cases: +{ctx.Passed - passBefore} passed, +{ctx.Failed - failBefore} failed");
                report.AppendLine($"  matched_values: {matchedValues}");
                report.AppendLine($"  matched_errors: {matchedErrorsTotal} (syntax={matchedSyntaxErrors}, resolve={matchedResolveErrors}, eval={matchedEvalErrors})");

                var devFailuresBefore = ctx.Failed;
                VerifyDocumentedSpecFixes(ctx, proc, env, report);
                unexpectedMismatches += ctx.Failed - devFailuresBefore;
                report.AppendLine($"  unexpected_mismatches: {unexpectedMismatches}");

                proc.StandardInput.WriteLine("QUIT");
                proc.StandardInput.Flush();
                if (!proc.WaitForExit(5_000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
                _ = stderrDrainTask.Wait(2_000);
            }
            finally
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            ctx.Error($"[DiffGo] {ex.GetType().Name}: {ex.Message}");
            report.AppendLine($"  error: {ex.Message}");
        }
        finally
        {
            var dir = System.IO.Path.GetDirectoryName(PathFor_TestResult_DiffGo);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);

            var full = new StringBuilder()
                .AppendLine("Differential Oracle (google/starlark-go):")
                .Append(report)
                .AppendLine()
                .Append(ctx.FormatSummary("DiffGo"))
                .ToString();
            System.IO.File.WriteAllText(PathFor_TestResult_DiffGo, full, Encoding.UTF8);
        }

        return ctx;
    }

    private static (int ExitCode, string Stdout, string Stderr, bool TimedOut) RunProcessBounded(
        string fileName,
        IReadOnlyList<string> args,
        string? workingDirectory,
        int timeoutMs)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrEmpty(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        for (var i = 0; i < args.Count; i++)
            psi.ArgumentList.Add(args[i]);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{fileName}'.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            _ = stdoutTask.Wait(2_000);
            _ = stderrTask.Wait(2_000);
            var partialErr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result.Trim() : "";
            return (-1, "", partialErr, TimedOut: true);
        }

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        return (proc.ExitCode, stdout, stderr, TimedOut: false);
    }

    private static string BuildOrLocateCachedGoOracle(StringBuilder report)
    {
        var zipPath = ExternalSuitesTests.FindUpstreamStarlarkGoZip()
            ?? throw new System.IO.FileNotFoundException($"Pinned starlark-go upstream zip not found in {ExternalSuitesTests.ExternalZipsDir}");

        string zipSha256;
        using (var zipStream = System.IO.File.OpenRead(zipPath))
            zipSha256 = Convert.ToHexStringLower(SHA256.HashData(zipStream));

        var commitMeta = ExternalSuitesTests.ReadUpstreamCommitMetadata() ?? System.IO.Path.GetFileNameWithoutExtension(zipPath);
        report.AppendLine($"  upstream_source: {System.IO.Path.GetFileName(zipPath)} ({commitMeta})");
        report.AppendLine($"  upstream_sha256: {zipSha256}");

        var (verExit, verStdout, verStderr, verTimedOut) = RunProcessBounded("go", ["version"], workingDirectory: null, timeoutMs: 10_000);
        if (verTimedOut || verExit != 0)
        {
            throw new InvalidOperationException(
                verTimedOut
                    ? "`go version` timed out after 10s."
                    : $"`go` toolchain not found on PATH ({verStderr.Trim()}); install Go or pass --go-oracle <binary>.");
        }

        var goToolchain = verStdout.Trim();
        report.AppendLine($"  go_toolchain: {goToolchain}");

        var identityPayload = string.Join(
            '|',
            "v2",
            zipSha256,
            goToolchain,
            RuntimeInformation.RuntimeIdentifier,
            DefaultGoDirective,
            OracleMainGo);
        var cacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identityPayload)))[..16];

        var cacheDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sharpstarlark_go_oracle_{cacheKey}");
        var exeName = OperatingSystem.IsWindows() ? "starlark_go_oracle.exe" : "starlark_go_oracle";
        var exePath = System.IO.Path.Combine(cacheDir, exeName);

        if (System.IO.File.Exists(exePath))
            return exePath;

        var stageDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sharpstarlark_go_stage_{cacheKey}_{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(stageDir);

        try
        {
            var goDirective = DefaultGoDirective;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/'))
                        continue;

                    var slash = entry.FullName.IndexOf('/');
                    var rel = slash >= 0 ? entry.FullName[(slash + 1)..] : entry.FullName;
                    if (rel.Equals("go.mod", StringComparison.OrdinalIgnoreCase))
                    {
                        using var sr = new System.IO.StreamReader(entry.Open(), Encoding.UTF8);
                        while (sr.ReadLine() is { } modLine)
                        {
                            var trimmed = modLine.Trim();
                            if (trimmed.StartsWith("go ", StringComparison.Ordinal))
                            {
                                goDirective = trimmed;
                                break;
                            }
                        }
                        continue;
                    }

                    if (string.IsNullOrEmpty(rel) ||
                        rel.StartsWith("cmd/", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith("lib/proto/", StringComparison.OrdinalIgnoreCase) ||
                        rel.Equals("go.sum", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var destPath = System.IO.Path.Combine(stageDir, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destPath)!);
                    entry.ExtractToFile(destPath, overwrite: true);
                }
            }

            System.IO.File.WriteAllText(
                System.IO.Path.Combine(stageDir, "go.mod"),
                $"module go.starlark.net\n\n{goDirective}\n",
                new UTF8Encoding(false));

            var oraclePkgDir = System.IO.Path.Combine(stageDir, "diff_oracle");
            System.IO.Directory.CreateDirectory(oraclePkgDir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(oraclePkgDir, "main.go"), OracleMainGo, new UTF8Encoding(false));

            var stageExePath = System.IO.Path.Combine(stageDir, exeName);
            var (buildExit, _, buildStderr, buildTimedOut) = RunProcessBounded(
                "go",
                ["build", "-o", stageExePath, "./diff_oracle"],
                workingDirectory: stageDir,
                timeoutMs: BuildTimeoutMs);

            if (buildTimedOut)
                throw new TimeoutException($"Timed out building Go differential oracle after {BuildTimeoutMs / 1000}s.");
            if (buildExit != 0 || !System.IO.File.Exists(stageExePath))
                throw new InvalidOperationException($"Failed to build Go differential oracle (exit {buildExit}): {buildStderr.Trim()}");

            System.IO.Directory.CreateDirectory(cacheDir);
            var publishTmpPath = System.IO.Path.Combine(cacheDir, $"{exeName}.{Guid.NewGuid():N}.tmp");
            System.IO.File.Copy(stageExePath, publishTmpPath, overwrite: true);
            try
            {
                System.IO.File.Move(publishTmpPath, exePath, overwrite: true);
            }
            catch (System.IO.IOException) when (System.IO.File.Exists(exePath))
            {
                try { System.IO.File.Delete(publishTmpPath); } catch { }
            }

            return exePath;
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(stageDir))
                    System.IO.Directory.Delete(stageDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temporary build workspace.
            }
        }
    }

    private static (bool Ok, string Stage, string Payload) QueryGoOracle(Process proc, bool isExec, string code)
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(code));
        proc.StandardInput.WriteLine($"{(isExec ? "EXEC" : "EVAL")}\t{b64}");
        proc.StandardInput.Flush();

        using var cts = new CancellationTokenSource(QueryTimeoutMs);
        string? line;
        try
        {
            line = proc.StandardOutput.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException ex)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Go differential oracle timed out after {QueryTimeoutMs / 1000}s on input: {code}", ex);
        }

        if (line is null)
            throw new InvalidOperationException("Go differential oracle terminated unexpectedly.");

        var tab = line.IndexOf('\t');
        if (tab < 0)
            return (false, "EVAL", line);

        var status = line.AsSpan(0, tab);
        var payload = line[(tab + 1)..];
        if (status.SequenceEqual("OK"))
            return (true, "OK", payload);

        if (status.StartsWith("ERR:", StringComparison.Ordinal))
            return (false, status[4..].ToString(), payload);

        return (false, "ANY", payload);
    }

    private static (bool Ok, string Stage, string Payload) EvaluateSharpStarlark(
        StarlarkEnvironment env,
        bool isExec,
        string code)
    {
        try
        {
            IStarlarkValue val;
            if (isExec)
            {
                var res = env.Execute(code, "diff.star");
                val = res.GetRaw("out") ?? StarlarkNone.Instance;
            }
            else
            {
                val = env.EvalRaw(code, "diff.star");
            }

            return (true, "OK", EncodeCanonical(val, 0));
        }
        catch (SyntaxException ex)
        {
            return (false, "SYNTAX", ex.Message);
        }
        catch (ResolveException ex)
        {
            return (false, "RESOLVE", ex.Message);
        }
        catch (StarlarkEvalException ex)
        {
            return (false, "EVAL", ex.Message);
        }
    }

    private static string EncodeCanonical(IStarlarkValue val, int depth)
    {
        if (depth > 64)
            throw new StarlarkEvalException("max depth");

        switch (val)
        {
            case StarlarkNone:
                return "N";
            case StarlarkBool b:
                return b.Value ? "B:1" : "B:0";
            case StarlarkInt i:
                return "I:" + i;
            case StarlarkFloat f:
                if (double.IsNaN(f.Value))
                    return "F:nan";
                return $"F:{BitConverter.DoubleToUInt64Bits(f.Value):x16}:{f}";
            case StarlarkString s:
                return "S:" + Convert.ToHexStringLower(s.Utf8Bytes);
            case StarlarkBytes y:
                return "Y:" + Convert.ToHexStringLower(y.Bytes);
            case StarlarkList list:
                {
                    var parts = new string[list.Len];
                    for (var i = 0; i < list.Len; i++)
                        parts[i] = EncodeCanonical(list.Index(i), depth + 1);
                    return "L:[" + string.Join(',', parts) + "]";
                }
            case StarlarkTuple tup:
                {
                    var parts = new string[tup.Len];
                    for (var i = 0; i < tup.Len; i++)
                        parts[i] = EncodeCanonical(tup.Index(i), depth + 1);
                    return "T:(" + string.Join(',', parts) + ")";
                }
            case StarlarkDict dict:
                {
                    var items = dict.Items();
                    var parts = new string[items.Count];
                    for (var i = 0; i < items.Count; i++)
                    {
                        parts[i] = EncodeCanonical(items[i].Index(0), depth + 1) + "=" +
                                   EncodeCanonical(items[i].Index(1), depth + 1);
                    }
                    return "D:{" + string.Join(',', parts) + "}";
                }
            case StarlarkSet set:
                {
                    var parts = new List<string>(set.Len);
                    using var it = set.Iterate();
                    while (it.Next(out var elem))
                        parts.Add(EncodeCanonical(elem, depth + 1));
                    return "E:{" + string.Join(',', parts) + "}";
                }
            case StarlarkStruct st:
                {
                    var names = st.AttrNames();
                    var parts = new string[names.Count];
                    for (var i = 0; i < names.Count; i++)
                        parts[i] = names[i] + "=" + EncodeCanonical(st.Attr(names[i])!, depth + 1);
                    return "U:" + EncodeCanonical(st.Constructor, depth + 1) + "{" + string.Join(',', parts) + "}";
                }
            default:
                return "R:" + val.TypeName + ":" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(val.ToString() ?? ""));
        }
    }

    private static List<(string Name, bool IsExec, string Code)> BuildCuratedCases() =>
    [
        ("int_div_mod_signs", false, "(-7 // 3, -7 % 3, 7 // -3, 7 % -3, -7 // -3, -7 % -3)"),
        ("bigint_div_mod", false, "(-(1 << 100) // 7, -(1 << 100) % 7, (1 << 100) >> 37)"),
        ("int64_min_edges", false, "(-9223372036854775808 // -1, -9223372036854775808 % -1, ~(-9223372036854775808))"),
        ("int_float_2pow53", false, "((1 << 53) == float(1 << 53), (1 << 53) + 1 == float(1 << 53), (1 << 53) + 1 > float(1 << 53))"),
        ("nan_inf_cmp", false, "(float('nan') == float('nan'), float('nan') != float('nan'), float('inf') > (1 << 200))"),
        ("neg_zero_fmt", false, "(-0.0, '%g|%f|%e' % (-0.0, -0.0, -0.0), 1.005, '%f' % 1000000000000000.5)"),
        ("sci_fmt_ties_to_even", false, "('%e|%E' % (1.0078125, -1.0078125), '%e|%E' % (1.0234375, -1.0234375), '%e' % 1e100, '%e' % 5e-324)"),
        ("pct_format_all", false, "'%s|%r|%d|%x|%X|%o|%c' % ('a\"b', 'a\"b', -42, -255, 255, 64, 0x1F600)"),
        ("str_format_many_kwargs", false, "'{k0}|{k5}|{k11!r}|{{esc}}'.format(**{'k' + str(i): 'v' + str(i) for i in range(12)})"),
        ("raw_bytes_literal", false, "(rb'a\\nb', b'\\x00\\xff'[0], b'abc'[1:2])"),
        ("raw_invalid_utf8_str", false, "str(b'\\xff\\x80A')[0:2]"),
        ("raw_invalid_utf8_elems", false, "(list(str(b'\\xff\\xfeA').elem_ords()), list(str(b'\\xff\\xfeA').codepoint_ords()))"),
        ("str_methods_unicode", false, "('Abc Def'.istitle(), 'ǅbc'.istitle(), '😀abc def'.title(), 'a\\r\\nc\\n'.splitlines(True), 'abc'.replace('', '-'))"),
        ("dict_order_reinsert", true, "d = {'a': 1, 'b': 2, 'c': 3}\nd.pop('b')\nd['b'] = 4\nd[1] = 'i'\nd[1.0] = 'f'\nout = (d, list(d.items()))"),
        ("set_algebra_order", true, "a = set([3, 1, 2, 1])\nb = set([2, 4, 0])\nout = (a | b, a & b, a - b, a ^ b, a <= (a | b))"),
        ("json_roundtrip_html", false, "json.encode_indent({'b': [1, -0.0, True, None], 'a': '<>&€😀', 'bad': str(b'\\xff')}, indent='  ')"),
        ("json_nested_structs_dicts", false, "json.encode([struct(z = [1, (2, 3)], a = {'y': True, 'x': None}), {'solo': 42}, {}])"),
        ("json_decode_surrogates", false, "json.decode('[\"\\\\uD83D\\\\uDE00\", \"\\\\uD800\", -123456789012345678901234567890]')"),
        ("struct_ops", false, "struct(b = 2, a = 1) + struct(c = 3, a = 10)"),
        ("math_special", false, "(math.copysign(1.0, float('nan')), math.fabs(math.gamma(143.0) - 2.6953641378881617e245) < 1e233, math.gamma(10.0), math.ceil(1e20), math.floor(-1.5))"),
        ("closure_comp_scope", true, "def make(n):\n    return [lambda x, k=i: x + k + n for i in range(4)]\nfs = make(10)\nout = [f(100) for f in fs]"),
        ("hash_ascii_bytes", false, "(hash('hello'), hash(''), hash(b'hello'), hash(b''))"),

        // Explicit SYNTAX, RESOLVE, and EVAL error-stage parity checks
        ("err_syntax_unclosed_paren", false, "(1 + 2"),
        ("err_syntax_chained_cmp", false, "1 < 2 < 3"),
        ("err_syntax_surrogate_escape", false, "\"\\ud800\""),
        ("err_syntax_obsolete_octal", false, "0755"),
        ("err_resolve_undefined", false, "no_such_symbol + 1"),
        ("err_resolve_pos_after_kw", false, "dict(a = 1, [('b', 2)])"),
        ("err_resolve_dup_kw", false, "struct(a = 1, a = 2)"),
        ("err_resolve_break_outside", true, "break"),
        ("err_resolve_return_toplevel", true, "return 1"),
        ("err_eval_div_zero", false, "1 // 0"),
        ("err_eval_type_add", false, "'a' + 1"),
        ("err_eval_unhashable_key", false, "{[1]: 2}"),
    ];

    private static void AppendGeneratedFuzzCases(
        List<(string Name, bool IsExec, string Code)> dest,
        int iterations)
    {
        var rng = new Random(0x51A8_6001);

        string[] intAtoms = ["0", "1", "-1", "2", "7", "-42", "255", "(1 << 40)", "(1 << 70)", "(-9223372036854775808)"];
        string[] floatAtoms = ["0.0", "-0.0", "0.5", "1.0078125", "1.25", "-3.5", "1e12", "-2.75"];
        string[] strAtoms = ["''", "'abc'", "'Abc Def'", "'€10'", "'😀'", "'a,b,c'", "'  hi  '", "str(b'\\xffA')"];
        string[] bytesAtoms = ["b''", "b'abc'", "b'\\x00\\xffA'", "rb'a\\nb'", "rb'x\\ty'"];

        string[] untypedAtoms =
        [
            "None", "True", "False", "0", "1", "-1", "2", "7", "-42", "(1 << 70)",
            "0.0", "-0.0", "0.5", "1.0078125", "1.25", "-3.5", "1e20", "float('inf')", "float('-inf')", "float('nan')",
            "''", "'abc'", "'€10'", "'😀'", "'a,b,c'", "str(b'\\xffA')",
            "b''", "b'\\x00\\xffA'", "[]", "[1, 2, 3]", "()", "(1, 'a')", "{}", "{'k': 1}",
            "set([1, 2])", "range(0, 7, 2)", "struct(a = 1, b = 'x')",
        ];

        string[] untypedBinOps =
        [
            "+", "-", "*", "/", "//", "%", "==", "!=", "<", "<=", ">", ">=",
            "|", "&", "^", "<<", ">>", "in", "not in", "and", "or",
        ];

        string[] untypedUnOps = ["+", "-", "~", "not "];

        string[] untypedCalls1 =
        [
            "str", "repr", "len", "bool", "type", "dir", "abs", "int", "float",
            "list", "tuple", "set", "sorted", "reversed", "any", "all",
            "json.encode", "math.ceil", "math.floor", "math.fabs",
        ];

        string GenInt(int depth)
        {
            if (depth <= 0)
                return intAtoms[rng.Next(intAtoms.Length)];

            return rng.Next(10) switch
            {
                0 => intAtoms[rng.Next(intAtoms.Length)],
                1 => $"({GenInt(depth - 1)} + {GenInt(depth - 1)})",
                2 => $"({GenInt(depth - 1)} - {GenInt(depth - 1)})",
                3 => $"({GenInt(depth - 1)} * {GenInt(depth - 1)})",
                4 => $"({GenInt(depth - 1)} // (({GenInt(depth - 1)}) or 3))",
                5 => $"({GenInt(depth - 1)} % (({GenInt(depth - 1)}) or -7))",
                6 => $"({GenInt(depth - 1)} ^ ({GenInt(depth - 1)} & {GenInt(0)}))",
                7 => $"(({GenInt(depth - 1)}) << (({GenInt(0)}) & 15))",
                8 => $"len({GenStr(depth - 1)})",
                _ => $"({GenInt(depth - 1)} if {GenBool(depth - 1)} else {GenInt(depth - 1)})",
            };
        }

        string GenFloat(int depth)
        {
            if (depth <= 0)
                return floatAtoms[rng.Next(floatAtoms.Length)];

            return rng.Next(7) switch
            {
                0 => floatAtoms[rng.Next(floatAtoms.Length)],
                1 => $"({GenFloat(depth - 1)} + {GenFloat(depth - 1)})",
                2 => $"({GenFloat(depth - 1)} - {GenFloat(depth - 1)})",
                3 => $"({GenFloat(depth - 1)} * {GenFloat(depth - 1)})",
                4 => $"({GenFloat(depth - 1)} / (({GenFloat(depth - 1)}) or 2.5))",
                5 => $"math.fabs({GenFloat(depth - 1)})",
                _ => $"float({GenInt(depth - 1)})",
            };
        }

        string GenBool(int depth)
        {
            if (depth <= 0)
                return rng.Next(2) == 0 ? "True" : "False";

            return rng.Next(7) switch
            {
                0 => $"({GenInt(depth - 1)} == {GenInt(depth - 1)})",
                1 => $"({GenInt(depth - 1)} <= {GenFloat(depth - 1)})",
                2 => $"({GenStr(depth - 1)} < {GenStr(depth - 1)})",
                3 => $"({GenStr(0)} in {GenStr(depth - 1)})",
                4 => $"(not ({GenBool(depth - 1)}))",
                5 => $"({GenBool(depth - 1)} and {GenBool(depth - 1)})",
                _ => $"({GenBool(depth - 1)} or {GenBool(depth - 1)})",
            };
        }

        string GenStr(int depth)
        {
            if (depth <= 0)
                return strAtoms[rng.Next(strAtoms.Length)];

            return rng.Next(9) switch
            {
                0 => strAtoms[rng.Next(strAtoms.Length)],
                1 => $"({GenStr(depth - 1)} + {GenStr(depth - 1)})",
                2 => $"({GenStr(depth - 1)} * {rng.Next(0, 4)})",
                3 => $"({GenStr(depth - 1)})[{rng.Next(-4, 5)}:{rng.Next(-4, 6)}:{(rng.Next(2) == 0 ? 1 : -1)}]",
                4 => $"\"{{0}}|{{k}}\".format({GenInt(depth - 1)}, k = {GenStr(depth - 1)})",
                5 => $"('%s:%d:%g' % ({GenStr(depth - 1)}, {GenInt(depth - 1)}, {GenFloat(depth - 1)}))",
                6 => $"({GenStr(depth - 1)}).upper()",
                7 => $"','.join([{GenStr(depth - 1)}, {GenStr(0)}])",
                _ => $"json.encode({{ 'a': {GenInt(depth - 1)}, 'b': {GenStr(depth - 1)}, 'c': {GenBool(0)} }})",
            };
        }

        string GenBytes(int depth)
        {
            if (depth <= 0)
                return bytesAtoms[rng.Next(bytesAtoms.Length)];

            return rng.Next(4) switch
            {
                0 => bytesAtoms[rng.Next(bytesAtoms.Length)],
                1 => $"({GenBytes(depth - 1)} + {GenBytes(depth - 1)})",
                2 => $"({GenBytes(depth - 1)})[{rng.Next(-3, 4)}:{rng.Next(-3, 5)}:{(rng.Next(2) == 0 ? 1 : -1)}]",
                _ => $"bytes({GenStr(depth - 1)})",
            };
        }

        string GenTypedValue(int depth) => rng.Next(9) switch
        {
            0 => GenInt(depth),
            1 => GenFloat(depth),
            2 => GenBool(depth),
            3 => GenStr(depth),
            4 => GenBytes(depth),
            5 => $"[{GenInt(depth - 1)}, {GenStr(depth - 1)}, {GenBool(depth - 1)}]",
            6 => $"({{ {GenStr(depth - 1)}: {GenInt(depth - 1)} }} | {{ {GenInt(0)}: {GenStr(0)} }})",
            7 => $"(set([{GenInt(depth - 1)}, {GenStr(0)}, {GenBool(0)}]) ^ set([{GenInt(0)}, {GenFloat(0)}]))",
            _ => $"struct(a = {GenInt(depth - 1)}, b = {GenStr(depth - 1)}, c = ({GenBool(0)}, None))",
        };

        string GenUntypedExpr(int depth)
        {
            if (depth <= 0)
                return untypedAtoms[rng.Next(untypedAtoms.Length)];

            return rng.Next(8) switch
            {
                0 => untypedAtoms[rng.Next(untypedAtoms.Length)],
                1 => $"({untypedUnOps[rng.Next(untypedUnOps.Length)]}({GenUntypedExpr(depth - 1)}))",
                2 => $"({GenUntypedExpr(depth - 1)} {untypedBinOps[rng.Next(untypedBinOps.Length)]} {GenUntypedExpr(depth - 1)})",
                3 => $"{untypedCalls1[rng.Next(untypedCalls1.Length)]}({GenUntypedExpr(depth - 1)})",
                4 => $"({GenUntypedExpr(depth - 1)})[{GenUntypedExpr(0)}]",
                5 => $"({GenUntypedExpr(depth - 1)})[{rng.Next(-4, 4)}:{rng.Next(-4, 5)}:{(rng.Next(2) == 0 ? 1 : -1)}]",
                6 => $"[{GenUntypedExpr(depth - 1)} for _v in [0, 1, 2] if {GenUntypedExpr(0)}]",
                _ => $"({GenUntypedExpr(depth - 1)} if {GenUntypedExpr(0)} else {GenUntypedExpr(depth - 1)})",
            };
        }

        for (var i = 0; i < iterations; i++)
        {
            var isExec = (i & 1) == 1;
            var useTyped = (i % 5) != 4; // 80% rich value-producing cases, 20% untyped error-probing cases

            string code;
            if (useTyped)
            {
                code = isExec
                    ? $"a = {GenTypedValue(2)}\nb = {GenTypedValue(2)}\ndef _fn(x, y):\n    return (x, y, [{GenInt(1)} for _k in range(3) if {GenBool(1)}])\nout = _fn(a, b)"
                    : GenTypedValue(2);
            }
            else
            {
                code = isExec
                    ? $"a = {GenUntypedExpr(2)}\nb = {GenUntypedExpr(2)}\ndef _fn(x):\n    return ({GenUntypedExpr(1)}, x)\nout = _fn(a)"
                    : GenUntypedExpr(3);
            }

            dest.Add(($"fuzz_{i:D4}", isExec, code));
        }
    }

    /// <summary>
    /// Explicitly verifies intentional bazelbuild/starlark spec compliance fixes where SharpStarlark
    /// diverges from known upstream google/starlark-go bugs.
    /// </summary>
    private static void VerifyDocumentedSpecFixes(
        TestContext ctx,
        Process proc,
        StarlarkEnvironment env,
        StringBuilder report)
    {
        (string Name, string Expr, string ExpectedGo, string ExpectedCSharp)[] intentionalDeviations =
        [
            (
                "spec_fix_unicode_istitle",
                "'Éclair'.istitle()",
                "B:0", // upstream starlark-go bug: misses non-ASCII Lu leading letter
                "B:1"  // bazelbuild/starlark spec: True
            ),
            (
                "spec_fix_splitlines_cr_keepends",
                "'a\\r\\nb\\rc\\n'.splitlines(True)",
                "L:[S:610d0a,S:620d630a]",      // upstream starlark-go bug: ["a\r\n", "b\rc\n"]
                "L:[S:610d0a,S:620d,S:630a]"    // bazelbuild/starlark spec: ["a\r\n", "b\r", "c\n"]
            ),
        ];

        var verified = 0;
        foreach (var (name, expr, wantGo, wantCs) in intentionalDeviations)
        {
            var (goOk, _, goVal) = QueryGoOracle(proc, isExec: false, expr);
            var (csOk, _, csVal) = EvaluateSharpStarlark(env, isExec: false, expr);

            if (goOk && csOk &&
                string.Equals(goVal, wantGo, StringComparison.Ordinal) &&
                string.Equals(csVal, wantCs, StringComparison.Ordinal))
            {
                ctx.Pass();
                verified++;
            }
            else
            {
                ctx.Error($"[DiffGo:{name}] unexpected deviation state: Go=({goOk}, {goVal}, want {wantGo}), C#=({csOk}, {csVal}, want {wantCs})");
            }
        }

        // 3rd documented spec fix: Starlark spec permits both rb"..." and br"..." raw-bytes prefixes;
        // upstream starlark-go's scanner only checks rb"..." and lexes br"..." as IDENT("br") + STRING.
        {
            var (goOk, goStage, _) = QueryGoOracle(proc, isExec: false, "br'a\\nb'");
            var (csOk, _, csVal) = EvaluateSharpStarlark(env, isExec: false, "br'a\\nb'");
            if (!goOk && string.Equals(goStage, "SYNTAX", StringComparison.Ordinal) &&
                csOk && string.Equals(csVal, "Y:615c6e62", StringComparison.Ordinal))
            {
                ctx.Pass();
                verified++;
            }
            else
            {
                ctx.Error($"[DiffGo:spec_fix_br_raw_bytes_prefix] unexpected deviation state: Go=({goOk}, {goStage}, want ERR:SYNTAX), C#=({csOk}, {csVal}, want Y:615c6e62)");
            }
        }

        report.AppendLine($"  documented_spec_fixes_over_go: {verified}/{intentionalDeviations.Length + 1} verified");
    }
}