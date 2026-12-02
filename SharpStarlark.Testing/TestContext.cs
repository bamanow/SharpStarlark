using System;
using System.Collections.Generic;
using System.Text;

namespace SharpStarlark.Tests;

public sealed class TestContext
{
    private readonly List<string> _failures = [];

    public int Passed { get; private set; }
    public int Failed => _failures.Count;
    public IReadOnlyList<string> Failures => _failures;

    public void Error(string message) => _failures.Add(message);

    public void Pass() => Passed++;

    public void AssertTrue(bool condition, string message)
    {
        if (!condition)
            _failures.Add(message);
        else
            Passed++;
    }

    public void AssertEqual<T>(T expected, T actual, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            _failures.Add($"{label}: expected '{expected}', got '{actual}'");
        else
            Passed++;
    }

    public TException? AssertThrows<TException>(Action action, string label)
        where TException : Exception
    {
        try
        {
            action();
            _failures.Add($"{label}: expected {typeof(TException).Name}, but no exception was thrown");
            return null;
        }
        catch (TException ex)
        {
            Passed++;
            return ex;
        }
        catch (Exception ex)
        {
            _failures.Add($"{label}: expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    public string FormatSummary(string suiteName)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[{suiteName}] Passed: {Passed}, Failed: {Failed}");
        sb.AppendLine($"Status: {(Failed == 0 ? "OK" : "FAILED")}");
        foreach (var f in _failures)
            sb.AppendLine($"  FAIL: {f}");
        return sb.ToString();
    }

    public void WriteSummaryToFile(string suiteName, string outputPath)
    {
        var dir = System.IO.Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            System.IO.Directory.CreateDirectory(dir);

        System.IO.File.WriteAllText(outputPath, FormatSummary(suiteName), Encoding.UTF8);
    }
}