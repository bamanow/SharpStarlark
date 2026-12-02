using System;
using System.Collections.Generic;
using System.Globalization;
using SharpStarlark.Tests;

namespace Sharpstarlark.Testing
{
    //dotnet run --project SharpStarlark.Testing -- --strict-corpus
    //dotnet run -c Release --project SharpStarlark.Testing -- --bench-vdp
    //dotnet run --project SharpStarlark.Testing -- --diff-go
    internal class Program
    {
        private const int MaxFailuresToPrintPerSuite = 25;

        static int Main(string[] args)
        {
            HashSet<string>? selectedSuites = null;
            string? filter = null;
            var concurrencyRounds = 25;
            var strictCorpus = false;
            var strictGoOnly = true;
            var runCrashProbes = true;
            var runVdpBenchmark = false;
            var runDiffGo = false;
            string? goOraclePath = null;
            var benchRows = 10_000;

            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                switch (arg)
                {
                    case "--crash-probe":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("--crash-probe requires a probe name.");
                            return 2;
                        }
                        return CrashProbes.RunSingleInProcess(args[++i]);

                    case "--list-probes":
                        foreach (var name in CrashProbes.ProbeNames)
                            Console.WriteLine(name);
                        return 0;

                    case "--diff-go":
                        runDiffGo = true;
                        break;

                    case "--go-oracle":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("--go-oracle requires an executable path.");
                            return 2;
                        }
                        goOraclePath = args[++i];
                        runDiffGo = true;
                        break;

                    case "--bench-vdp":
                        runVdpBenchmark = true;
                        break;

                    case "--bench-rows":
                        if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out benchRows) || benchRows <= 0)
                        {
                            Console.Error.WriteLine("--bench-rows requires a positive integer.");
                            return 2;
                        }
                        break;

                    case "--suite":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("--suite requires a suite name (golden, synthetic, external, adversarial, crashprobes, concurrency, diffgo).");
                            return 2;
                        }
                        selectedSuites ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var part in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            selectedSuites.Add(part);
                        break;

                    case "--filter":
                        if (i + 1 >= args.Length)
                        {
                            Console.Error.WriteLine("--filter requires a substring argument.");
                            return 2;
                        }
                        filter = args[++i];
                        break;

                    case "--concurrency":
                        if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out concurrencyRounds))
                        {
                            Console.Error.WriteLine("--concurrency requires a non-negative integer round count.");
                            return 2;
                        }
                        break;

                    case "--strict-corpus":
                        strictCorpus = true;
                        break;

                    case "--all-dialects":
                        strictGoOnly = false;
                        break;

                    case "--no-crash-probes":
                        runCrashProbes = false;
                        break;

                    case "--help":
                    case "-h":
                        PrintUsage();
                        return 0;

                    default:
                        Console.Error.WriteLine($"Unknown option: {arg}");
                        PrintUsage();
                        return 2;
                }
            }

            if (runVdpBenchmark)
                return VdpLabelBenchmark.Run(benchRows);

            bool ShouldRun(string suiteKey) =>
                selectedSuites is null || selectedSuites.Contains(suiteKey);

            var totalPassed = 0;
            var totalFailed = 0;

            void Record(string suiteName, TestContext result, string reportPath)
            {
                totalPassed += result.Passed;
                totalFailed += result.Failed;

                var line = $"[{suiteName}] Passed: {result.Passed}, Failed: {result.Failed}";
                if (result.Failed == 0)
                {
                    Console.WriteLine(line);
                    return;
                }

                Console.Error.WriteLine(line);
                var toShow = Math.Min(result.Failures.Count, MaxFailuresToPrintPerSuite);
                for (var i = 0; i < toShow; i++)
                    Console.Error.WriteLine($"  FAIL: {result.Failures[i]}");

                if (result.Failures.Count > toShow)
                {
                    Console.Error.WriteLine(
                        $"  ... and {result.Failures.Count - toShow} more failure(s) (see {reportPath})");
                }
            }

            void RunSuite(string suiteKey, string suiteName, string startMessage, Func<TestContext> execute, string reportPath)
            {
                if (!ShouldRun(suiteKey))
                    return;

                Console.WriteLine($"{Timestamp()}: {startMessage}");
                try
                {
                    Record(suiteName, execute(), reportPath);
                }
                catch (Exception ex)
                {
                    totalFailed++;
                    Console.Error.WriteLine($"[{suiteName}] UNHANDLED {ex.GetType().Name}: {ex.Message}");
                }
            }

            RunSuite(
                "golden",
                "Golden",
                "Started golden tests",
                () => SharpStarlarkTests.Test_Golden(filter),
                Shared.PathFor_TestResult_Golden);

            RunSuite(
                "synthetic",
                "Synthetic",
                "Started synthetic tests",
                () => SharpStarlarkTests.Test_Synthetic(filter),
                Shared.PathFor_TestResult_Synthetic);

            RunSuite(
                "external",
                "External",
                "Started external suites tests",
                () => ExternalSuitesTests.RunAll(filter, strictGoOnly: strictGoOnly, requireAllZips: strictCorpus),
                ExternalSuitesTests.PathFor_TestResult_External);

            RunSuite(
                "adversarial",
                "Adversarial",
                "Started adversarial and fuzz tests",
                () => AdversarialAndFuzzTests.RunAll(filter, includeProcessCrashProbes: true),
                AdversarialAndFuzzTests.PathFor_TestResult_Adversarial);

            if (runCrashProbes)
            {
                RunSuite(
                    "crashprobes",
                    "CrashProbes",
                    "Started subprocess-isolated crash probes",
                    () => CrashProbes.RunAllIsolated(filter),
                    CrashProbes.PathFor_TestResult_CrashProbes);
            }

            if (concurrencyRounds > 0)
            {
                RunSuite(
                    "concurrency",
                    "Concurrency",
                    $"Started concurrency tests ({concurrencyRounds} rounds)",
                    () => AdversarialAndFuzzTests.RunConcurrencyStress(concurrencyRounds),
                    AdversarialAndFuzzTests.PathFor_TestResult_Concurrency);
            }

            if (runDiffGo || (selectedSuites is not null && selectedSuites.Contains("diffgo")))
            {
                RunSuite(
                    "diffgo",
                    "DiffGo",
                    "Started live google/starlark-go differential suite",
                    () => DifferentialGoTests.RunAll(filter, fuzzIterations: 500, goOraclePath: goOraclePath),
                    DifferentialGoTests.PathFor_TestResult_DiffGo);
            }

            var summary = $"Total Passed: {totalPassed}, Total Failed: {totalFailed}";
            if (totalFailed == 0)
            {
                Console.WriteLine($"{Timestamp()}: All tests completed — {summary}");
                return 0;
            }

            Console.Error.WriteLine($"{Timestamp()}: Test run FAILED — {summary}");
            return 1;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("""
                SharpStarlark.Testing CLI options:
                  --suite <list>        Comma-separated suites: golden, synthetic, external, adversarial, crashprobes, concurrency, diffgo
                  --filter <text>       Substring filter applied within selected suites
                  --concurrency <n>     Concurrency stress rounds (default: 25, 0 to skip)
                  --strict-corpus       Fail if any external corpus archive is missing or produces 0 checks
                  --all-dialects        Include non-starlark-go dialect fixtures in external suites
                  --no-crash-probes     Skip subprocess-isolated crash probes
                  --crash-probe <name>  Run a single crash probe in-process (used by isolated runner)
                  --list-probes         Print available crash probe names and exit
                  --diff-go             Build/run live google/starlark-go differential oracle suite
                  --go-oracle <path>    Use a pre-built starlark_go_oracle binary (implies --diff-go)
                  --bench-vdp           Run the variable-data label batch benchmark (use -c Release)
                  --bench-rows <n>      Row count for --bench-vdp (default: 10000)
                  -h, --help            Show this help text
                """);
        }

        private static string Timestamp() =>
            DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }
}