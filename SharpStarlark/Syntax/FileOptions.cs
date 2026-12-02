using System;

namespace SharpStarlark.Syntax;

/// <summary>
/// Immutable per-file options that affect static aspects of parsing, name resolution, and execution.
/// </summary>
public sealed partial class FileOptions
{
    /// <summary>
    /// Default maximum significant decimal digits permitted in an integer literal
    /// (matching Python's <c>int_max_str_digits</c> default of 4300; hex/octal/binary
    /// literals are bounded to the equivalent bit length). Set to <c>0</c> to disable.
    /// </summary>
    public const int DefaultMaxIntLiteralDigits = 4300;

    public static FileOptions Default { get; } = new();

    private int _maxIntLiteralDigits = DefaultMaxIntLiteralDigits;

    // Lexer / parser limits
    public int MaxIntLiteralDigits
    {
        get => _maxIntLiteralDigits;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxIntLiteralDigits = value;
        }
    }

    // Resolver options
    public bool Set { get; init; } = false;          // allow references to the 'set' built-in function
    public bool While { get; init; }                 // allow 'while' statements
    public bool TopLevelControl { get; init; }       // allow if/for/while statements at top-level
    public bool GlobalReassign { get; init; }        // allow reassignment to top-level names
    public bool LoadBindsGlobally { get; init; }     // load creates global not file-local bindings (deprecated)
    public bool ModuleLoading { get; init; } = true; // allow 'load' statements

    // Execution options
    public bool Recursion { get; init; }             // disable recursion check for functions in this file
}