using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Running;
using SharpStarlark.Hosting;

namespace SharpStarlark.Benchmarks;

// Run all benchmarks (CoreCLR net10.0, default 6-iteration ShortRun):
//   dotnet run -c Release --project SharpStarlark.Benchmarks -- --filter "*"
//
// Run a single category (e.g. VDP or Interpreter):
//   dotnet run -c Release --project SharpStarlark.Benchmarks -- --filter "*Vdp*"
//
// Compare CoreCLR vs NativeAOT (raw AOT-compatible benchmarks):
//   dotnet run -c Release --project SharpStarlark.Benchmarks -- --filter "*VdpRawBatch*" --runtimes net10.0 nativeaot10.0
//
// Full BenchmarkDotNet default job:
//   dotnet run -c Release --project SharpStarlark.Benchmarks -- --job default --filter "*Vdp*"
public static class Program
{
    public static void Main(string[] args)
    {
        var hasExplicitJobOrRuntime = args.Any(static a =>
            a.Equals("-j", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--job", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-r", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--runtimes", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--monikers", StringComparison.OrdinalIgnoreCase));

        IConfig config = hasExplicitJobOrRuntime
            ? DefaultConfig.Instance
            //: DefaultConfig.Instance.AddJob(Job.ShortRun.WithIterationCount(6).AsDefault());
            : DefaultConfig.Instance.AddJob(Job.MediumRun.AsDefault());

        var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly)
            .Run(args, config)
            .ToList();

        if (summaries.Count == 0)
            return;

        var resultPath = Path.Combine(AppContext.BaseDirectory, "results_benchmark.txt");
        var sb = new StringBuilder();
        sb.AppendLine("SharpStarlark Benchmark Summary");
        sb.AppendLine($"  TimestampUtc: {DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"  Engine:       {StarlarkEngineInfo.EngineIdentifier} / {StarlarkEngineInfo.StdxIdentifier}");
        sb.AppendLine($"  Args:         {(args.Length == 0 ? "<none>" : string.Join(' ', args))}");
        sb.AppendLine($"  Suites:       {summaries.Count}");
        sb.AppendLine();

        foreach (var summary in summaries)
        {
            sb.AppendLine($"=== {summary.Title} ===");
            var logger = new AccumulationLogger();
            MarkdownExporter.GitHub.ExportToLog(summary, logger);
            sb.AppendLine(logger.GetLog().TrimEnd());

            if (summary.ValidationErrors.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Validation Errors:");
                foreach (var err in summary.ValidationErrors)
                    sb.AppendLine($"  - {(err.IsCritical ? "[CRITICAL] " : "")}{err.Message}");
            }

            sb.AppendLine();
        }

        File.WriteAllText(resultPath, sb.ToString(), Encoding.UTF8);
        Console.WriteLine($"Saved benchmark summary: {resultPath}");
    }
}