using SharpStarlark.Hosting;
using SharpStarlark.Lib;
using SharpStarlark.Resolve;
using SharpStarlark.Runtime;
using SharpStarlark.Syntax;
using SharpStarlark.VarLabel;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace SharpStarlark.Tests;

public static class Shared
{
    private static string _ProjectFolder { get; } = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
    public static string BaseFolder => System.IO.Path.Combine(_ProjectFolder, "tests");
    

    public static string PathFor_TestResult_Golden { get; } = System.IO.Path.Combine(BaseFolder, "result_test_golden.txt");
    public static string PathFor_TestResult_Synthetic { get; } = System.IO.Path.Combine(BaseFolder, "result_test_synthetic.txt");

    internal static readonly FileOptions PermissiveResolveOptions = new()
    {
        Set = true,
        While = true,
        TopLevelControl = true,
        GlobalReassign = true,
        LoadBindsGlobally = true,
        Recursion = true,
    };

    //VariableLabel document format
    internal static FileOptions VarLabelDefault { get; } = new FileOptions()
    {
        Set = false, //Starlark was created in Java for Google's Bazel build system. For most of Starlark's history, Bazel did not have a built-in set() type at all
        While = false, //Standard Starlark guarantees finite execution; while and recursion are non-standard extensions.
        TopLevelControl = false, //Bazel forbids top-level if and for statements; only starlark-rust and opt-in starlark-go allow them. Put loops inside def functions instead.
        GlobalReassign = false, //Strict Starlark treats globals as single-assignment constants.
        LoadBindsGlobally = false,
        Recursion = false, //Standard Starlark guarantees finite execution; while and recursion are non-standard extensions.
        ModuleLoading = false, //Disable module loading at all
    };
}

public static class SharpStarlarkTests
{
    public static int RunAll(string? filter = null)
    {
        var golden = Test_Golden(filter);
        var synthetic = Test_Synthetic(filter);

        return golden.Failed + synthetic.Failed;
    }

    public static TestContext Test_Golden(string? filter = null) =>
        ExternalSuitesTests.RunUpstreamGolden(filter);

    public static TestContext Test_Synthetic(string? filter = null)
    {
        var ctx = new TestContext();

        void RunSuite(string name, Action<TestContext> suite)
        {
            if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                suite(ctx);
            }
            catch (Exception ex)
            {
                ctx.Error($"[{name}] unhandled {ex.GetType().Name}: {ex.Message}");
            }
        }

        try
        {
            RunSuite("quote", TestQuoteAndUnquote);
            RunSuite("scanner", TestScannerLiteralsAndErrors);
            RunSuite("parser", TestParserFeaturesAndLimits);
            RunSuite("walk", TestSyntaxWalker);
            RunSuite("syntax", TestUpstreamSyntaxTables);
            RunSuite("resolve", TestResolverMetadata);
            RunSuite("compare_object", TestCompareObjects);
            RunSuite("compare_dates", TestDateTime);
            RunSuite("engine_fixes", TestSomeEngineFixes);
            RunSuite("json", TestJsonModule);
            RunSuite("csv", TestCsvBuiltins);
            RunSuite("checksum", TestChecksumBuiltins);
            RunSuite("base64", TestBase64Builtins);
            RunSuite("text", TestTextBuiltins);
            RunSuite("number", TestNumberBuiltins);
            RunSuite("date", TestDateBuiltins);
            RunSuite("barcode", TestBarcodeBuiltins);
            RunSuite("stdx", TestStdxBuiltins);
            RunSuite("extensibility", TestExtensibilityAndTrustedStarFiles);
            RunSuite("compile_program", TestCompileAndStarlarkProgram);
            RunSuite("literal_cache", TestLiteralCachingAndMaxIntBits);
            RunSuite("host_marshal", TestHostObjectAndMarshaling);
            RunSuite("host_isolation_and_budgets", TestHostIsolationFreezeAndBudgets);
            RunSuite("direct_unpack", TestDirectUnpackBuiltins);
            RunSuite("sandbox_limits", TestSandboxLimitsAndLoaders);
            RunSuite("treewalker_repl", TestTreeWalkerStructAndRepl);
            RunSuite("aot_and_wasm", TestAotAndWasmReadiness);
        }
        finally
        {
            ctx.WriteSummaryToFile("Synthetic", Shared.PathFor_TestResult_Synthetic);
        }

        return ctx;
    }

    // -----------------------------------------------------------------------
    // Syntax, Scanner, Parser, Walker & Resolver Tests
    // -----------------------------------------------------------------------

    private static void TestQuoteAndUnquote(TestContext ctx)
    {
        ctx.AssertEqual("\"\"", QuoteUtil.Quote(""), "Quote empty");
        ctx.AssertEqual("\"hello\"", QuoteUtil.Quote("hello"), "Quote hello");
        ctx.AssertEqual("\"a\\nb\\tc\\\"d\\\\e\"", QuoteUtil.Quote("a\nb\tc\"d\\e"), "Quote escapes");
        ctx.AssertEqual("b\"A\\xff\\x00\"", QuoteUtil.QuoteBytes([0x41, 0xFF, 0x00]), "QuoteBytes");

        ctx.AssertTrue(
            QuoteUtil.TryUnquote("\"\\u0400\\U0001F63F\"", out var sVal, out var triple, out var isByte, out var err) &&
            err is null && !triple && !isByte && (string?)sVal == "Ѐ😿",
            "TryUnquote unicode");

        ctx.AssertTrue(
            QuoteUtil.TryUnquote("b\"\\377\\x80A\"", out var bVal, out _, out var bIsByte, out var bErr) &&
            bErr is null && bIsByte && bVal is byte[] bytes && bytes.SequenceEqual([(byte)0xFF, (byte)0x80, (byte)'A']),
            "TryUnquote bytes");

        ctx.AssertTrue(
            !QuoteUtil.TryUnquote("\"\\udc00\"", out _, out _, out _, out var surrErr) &&
            surrErr is not null && surrErr.Contains("U+DC00"),
            "TryUnquote rejects UTF-16 surrogate");
    }

    private static void TestScannerLiteralsAndErrors(TestContext ctx)
    {
        // BigInteger literal > long.MaxValue
        var expr = (Literal)FileOptions.Default.ParseExpr("test.star", "999999999999999999999999999999");
        ctx.AssertTrue(
            expr.Value is BigInteger bi && bi == BigInteger.Parse("999999999999999999999999999999"),
            "Scanner parses BigInteger");

        // Hex BigInteger literal
        var hexExpr = (Literal)FileOptions.Default.ParseExpr("test.star", "0x12345678deadbeef12345678");
        ctx.AssertTrue(
            hexExpr.Value is BigInteger hbi && hbi == BigInteger.Parse("5634002672576678570168178296"),
            "Scanner parses hex BigInteger");

        // Obsolete octal error
        var ex = ctx.AssertThrows<SyntaxException>(
            () => FileOptions.Default.ParseExpr("test.star", "0123"),
            "Obsolete octal rejected");
        if (ex is not null)
            ctx.AssertEqual("obsolete form of octal literal; use 0o123", ex.Msg, "Obsolete octal message");

        // FilePortion offset tracking
        var fp = new FilePortion(Encoding.UTF8.GetBytes("print(x.f)"), FirstLine: 2, FirstCol: 4);
        var file = FileOptions.Default.Parse("foo.template", fp);
        var (start, end) = file.Stmts[0].Span();
        ctx.AssertEqual("foo.template:2:4", start.ToString(), "FilePortion start");
        ctx.AssertEqual("foo.template:2:14", end.ToString(), "FilePortion end");
    }

    private static void TestParserFeaturesAndLimits(TestContext ctx)
    {
        // Comment attachment
        var file = FileOptions.Default.Parse(
            "comments.star",
            "# leading\nx = 1  # suffix\n# trailing\n",
            ParseMode.RetainComments);
        ctx.AssertEqual(1, file.Stmts.Count, "Commented file stmt count");
        ctx.AssertEqual(1, file.Stmts[0].Comments?.Before.Count ?? 0, "Before comment attached");
        ctx.AssertEqual(1, file.Stmts[0].Comments?.Suffix.Count ?? 0, "Suffix comment attached");
        ctx.AssertEqual(1, file.Comments?.After.Count ?? 0, "Trailing file comment attached");

        // REPL ParseCompoundStmt
        var lines = new Queue<string>(["def f():\n", "  return 42\n", "\n"]);
        var compound = FileOptions.Default.ParseCompoundStmt(
            "repl.star",
            () => lines.Count > 0 ? Encoding.UTF8.GetBytes(lines.Dequeue()) : null);
        ctx.AssertTrue(compound.Stmts.Count == 1 && compound.Stmts[0] is DefStmt, "ParseCompoundStmt def");

        // Excessive nesting depth guard (1000 levels)
        var deepParens = new string('(', 2000);
        var depthEx = ctx.AssertThrows<SyntaxException>(
            () => FileOptions.Default.Parse("limit.star", deepParens),
            "Scanner bracket depth limit");
        if (depthEx is not null)
            ctx.AssertEqual("excessive nesting", depthEx.Msg, "Bracket depth message");

        var deepNot = string.Concat(Enumerable.Repeat("not ", 1500)) + "0";
        var parserDepthEx = ctx.AssertThrows<SyntaxException>(
            () => FileOptions.Default.Parse("limit.star", deepNot),
            "Parser recursion depth limit");
        if (parserDepthEx is not null)
            ctx.AssertEqual("excessive nesting", parserDepthEx.Msg, "Parser depth message");
    }

    private static void TestSyntaxWalker(TestContext ctx)
    {
        const string src = """
            load("library", "a")
            def b(c, *, d=e):
                return c + d
            """;
        var file = FileOptions.Default.Parse("walk.star", src);
        var idents = new List<string>();
        SyntaxWalker.Walk(file, n =>
        {
            if (n is Ident id)
                idents.Add(id.Name);
            return true;
        });

        ctx.AssertEqual("a a b c d e c d", string.Join(' ', idents), "SyntaxWalker visits all Idents");
    }

    private static void TestUpstreamSyntaxTables(TestContext ctx)
    {
        // 1. quote_test.go: round-trip table
        (string Quoted, string Unquoted, bool Std)[] quoteCases =
        [
            ("\"\"", "", true),
            ("''", "", false),
            ("\"hello\"", "hello", true),
            ("'hello'", "hello", false),
            ("\"quote\\\"here\"", "quote\"here", true),
            ("'quote\"here'", "quote\"here", false),
            ("\"quote'here\"", "quote'here", true),
            ("'quote\\'here'", "quote'here", false),
            ("\"\\a\\b\\f\\n\\r\\t\\v\\x00\\x7f\\\"'\\\\\\x03\"", "\a\b\f\n\r\t\v\x00\x7F\"'\\\x03", true),
            (
                "\"cat $(SRCS) | grep '\\\\s*ip_block:' | sed -e 's/\\\\s*ip_block: \\\"\\\\([^ ]*\\\\)\\\"/    \\x27\\\\1\\x27,/g' >> $@; \"",
                "cat $(SRCS) | grep '\\s*ip_block:' | sed -e 's/\\s*ip_block: \"\\([^ ]*\\)\"/    '\\1',/g' >> $@; ",
                false
            ),
            (
                "\"cat $(SRCS) | grep '\\\\s*ip_block:' | sed -e 's/\\\\s*ip_block: \\\"\\\\([^ ]*\\\\)\\\"/    '\\\\1',/g' >> $@; \"",
                "cat $(SRCS) | grep '\\s*ip_block:' | sed -e 's/\\s*ip_block: \"\\([^ ]*\\)\"/    '\\1',/g' >> $@; ",
                true
            ),
        ];

        foreach (var (q, s, std) in quoteCases)
        {
            if (std)
                ctx.AssertEqual(q, QuoteUtil.Quote(s), $"Quote({s})");

            var wantTriple = q.StartsWith("\"\"\"") || q.StartsWith("'''");
            ctx.AssertTrue(
                QuoteUtil.TryUnquote(q, out var val, out var triple, out var isByte, out var err) &&
                err is null && !isByte && triple == wantTriple && (string?)val == s,
                $"TryUnquote({q})");
        }

        // 2. scan_test.go: exact token stream & boundary edge cases
        (string Input, string Want)[] scanCases =
        [
            ("", "EOF"),
            ("chocolate.éclair", "chocolate . éclair EOF"),
            ("/ // /= //= ///=", "/ // /= //= // /= EOF"),
            ("def f():\n  if x:\n    pass\n  ", "def f ( ) : newline indent if x : newline indent pass newline outdent outdent EOF"),
            ("x = '''a\r\nb'''", "x = \"a\\nb\" EOF"),
            ("x = '''a\n\rb'''", "x = \"a\\n\\nb\" EOF"),
            ("0xAAG", "170 G EOF"),
            ("0b1010201", "10 201 EOF"),
            ("0o12834", "10 834 EOF"),
            ("~= ~= 5", "~ = ~ = 5 EOF"),
            ("0in", "0 in EOF"),
            ("6or", "6 or EOF"),
            ("b\"\\377\\378\\x80\\xff\\xFf\"", "b\"\\xff\\x1f8\\x80\\xff\\xff\" EOF"),
            ("0or", "foo.star:1:3: invalid octal literal"),
            ("x ! 0", "foo.star:1:3: unexpected input character '!'"),
            ("\"\\udc00\"", "foo.star:1:1: invalid Unicode code point U+DC00"),
        ];

        foreach (var (input, want) in scanCases)
            ctx.AssertEqual(want, ScanTokens(input), $"Scan({input})");

        // 3. parse_test.go: precedence, associativity, elif desugaring, and remaining depth guards
        var e1 = FileOptions.Default.ParseExpr("foo.star", "-x[i]");
        ctx.AssertTrue(e1 is UnaryExpr { Op: Token.MINUS, X: IndexExpr }, "Unary minus binds looser than index");

        var e2 = FileOptions.Default.ParseExpr("foo.star", "-1 * 2");
        ctx.AssertTrue(e2 is BinaryExpr { Op: Token.STAR, X: UnaryExpr { Op: Token.MINUS } }, "Unary minus binds tighter than multiply");

        var e3 = FileOptions.Default.ParseExpr("foo.star", "a or b and c or d");
        ctx.AssertTrue(
            e3 is BinaryExpr { Op: Token.OR, X: BinaryExpr { Op: Token.OR, Y: BinaryExpr { Op: Token.AND } } },
            "Boolean operator precedence and left-associativity");

        var elifFile = FileOptions.Default.Parse("foo.star", "if a: pass\nelif b: pass\nelse: pass\n");
        ctx.AssertTrue(
            elifFile.Stmts[0] is IfStmt { False: [IfStmt { False: [BranchStmt { Token: Token.PASS }] }] },
            "elif desugars into nested IfStmt");

        foreach (var deepSrc in new[]
        {
            new string('-', 1500) + "0",
            string.Concat(Enumerable.Repeat("0 if a else ", 1500)) + "0",
            string.Concat(Enumerable.Repeat("lambda: ", 1500)) + "0",
        })
        {
            ctx.AssertThrows<SyntaxException>(
                () => FileOptions.Default.Parse("limit.star", deepSrc),
                $"Depth limit on {deepSrc[..12]}...");
        }

        // 4. walk_test.go: balanced entry/exit callbacks
        var walkFile = FileOptions.Default.Parse("hello.star", "for x in y:\n  if x:\n    pass\n  else:\n    f([2*x for x in \"abc\"])\n");
        var sb = new StringBuilder();
        var depth = 0;
        SyntaxWalker.Walk(walkFile, n =>
        {
            if (n is null)
            {
                depth--;
                return true;
            }
            sb.Append(new string(' ', depth * 2)).Append(n.GetType().Name).Append('\n');
            depth++;
            return true;
        });
        ctx.AssertEqual(0, depth, "SyntaxWalker balanced entry/exit depth");
        ctx.AssertTrue(sb.ToString().Contains("          Comprehension\n            BinaryExpr"), "SyntaxWalker tree shape");
    }

    private static void TestResolverMetadata(TestContext ctx)
    {
        static bool IsPre(string name) => name == "M";
        static bool IsUni(string name) => name is "U" or "float";

        // DefStmt varargs, kwargs, and hoisted NumParams
        var defFile = FileOptions.Default.Parse("foo.star", "def f(*args, **kwargs): pass\n");
        Resolver.ResolveFile(defFile, IsPre, IsUni);
        var defFn = (FunctionInfo)((DefStmt)defFile.Stmts[0]).Function!;
        ctx.AssertTrue(defFn.HasVarargs, "DefStmt HasVarargs set");
        ctx.AssertTrue(defFn.HasKwargs, "DefStmt HasKwargs set");
        ctx.AssertEqual(2, defFn.NumParams, "DefStmt NumParams (*args, **kwargs)");

        // LambdaExpr varargs, kwargs, and hoisted NumParams
        var lamFile = FileOptions.Default.Parse("foo.star", "f = lambda *args, **kwargs: 0\n");
        Resolver.ResolveFile(lamFile, IsPre, IsUni);
        var lamFn = (FunctionInfo)((LambdaExpr)((AssignStmt)lamFile.Stmts[0]).RHS).Function!;
        ctx.AssertTrue(lamFn.HasVarargs, "LambdaExpr HasVarargs set");
        ctx.AssertTrue(lamFn.HasKwargs, "LambdaExpr HasKwargs set");
        ctx.AssertEqual(2, lamFn.NumParams, "LambdaExpr NumParams (*args, **kwargs)");

        // Bare '*' excluded from FunctionInfo.NumParams while body locals are excluded too
        var bareStarFile = FileOptions.Default.Parse(
            "bare.star",
            "def g(a, b=1, *, c, d=2, **kw):\n    local_only = a + c\n    return local_only\n");
        Resolver.ResolveFile(bareStarFile, IsPre, IsUni);
        var bareStarFn = (FunctionInfo)((DefStmt)bareStarFile.Stmts[0]).Function!;
        ctx.AssertEqual(5, bareStarFn.NumParams, "FunctionInfo.NumParams excludes bare * and body locals");
        ctx.AssertEqual(6, bareStarFn.Locals.Count, "FunctionInfo.Locals includes body local");
        ctx.AssertEqual(2, bareStarFn.NumKwonlyParams, "FunctionInfo.NumKwonlyParams count");
        ctx.AssertTrue(!bareStarFn.HasVarargs && bareStarFn.HasKwargs, "FunctionInfo bare * flags");

        // StarlarkFunction.NumParams directly mirrors FunctionInfo.NumParams
        var fnRes = new StarlarkEnvironment().Execute(
            "def g(a, b=1, *, c, d=2, **kw):\n    x = 1\n    return (a, b, c, d, kw, x)\n");
        var sf = (StarlarkFunction)fnRes.GetRaw("g")!;
        ctx.AssertEqual(5, sf.NumParams, "StarlarkFunction.NumParams matches FunctionInfo.NumParams");
        ctx.AssertEqual("c", sf.Param(2).Name, "StarlarkFunction.Param(2) is kw-only c");
        ctx.AssertTrue(sf.ParamDefault(2) is null, "Required kw-only param default is null");
        ctx.AssertEqual(2, StarlarkInt.AsInt32(sf.ParamDefault(3)!), "Optional kw-only param default");

        // Closure Cell -> FreeVar slot capture
        var closureFile = FileOptions.Default.Parse(
            "closure.star",
            "def outer(x):\n    def inner():\n        return x\n    return inner\n");
        Resolver.ResolveFile(closureFile, IsPre, IsUni);
        var outerFn = (FunctionInfo)((DefStmt)closureFile.Stmts[0]).Function!;
        var innerFn = (FunctionInfo)((DefStmt)outerFn.Body[0]).Function!;
        ctx.AssertEqual(Scope.Cell, outerFn.Locals[0].Scope, "Captured outer local promoted to Cell");
        ctx.AssertEqual(1, innerFn.FreeVars.Count, "Inner function captures 1 FreeVar");
        ctx.AssertEqual(Scope.Cell, innerFn.FreeVars[0].Scope, "Inner FreeVar points to outer Cell");
    }

    // -----------------------------------------------------------------------
    // Core Runtime & Standard / Extra Library Module Tests
    // -----------------------------------------------------------------------

    private sealed class ValueEqReferenceHost(int id)
    {
        public int Id { get; } = id;
        public override bool Equals(object? obj) => obj is ValueEqReferenceHost other && Id == other.Id;
        public override int GetHashCode() => Id;
    }

    private readonly struct SampleHostPoint(int x, int y)
    {
        public int X { get; } = x;
        public int Y { get; } = y;
    }

    private readonly struct ThrowingEqualsPoint
    {
        public override bool Equals(object? obj) => throw new InvalidOperationException("equals boom");
        public override int GetHashCode() => 0;
    }

    private static void TestCompareObjects(TestContext ctx)
    {
        var fakeInt = new StarlarkHostObject(new object(), typeName: "int");
        var realInt = StarlarkInt.Of(42);

        ctx.AssertTrue(!StarlarkValueOps.Compare(Token.EQL, fakeInt, realInt), "Different CLR types with same TypeName are not equal");
        ctx.AssertTrue(StarlarkValueOps.Compare(Token.NEQ, fakeInt, realInt), "Different CLR types with same TypeName are !=");
        ctx.AssertThrows<StarlarkEvalException>(
            () => StarlarkValueOps.Compare(Token.LT, fakeInt, realInt),
            "Ordering different CLR types with same TypeName throws StarlarkEvalException");

        // Two wrappers around the exact same reference instance compare equal
        var sharedRef = new ValueEqReferenceHost(1);
        var w1 = new StarlarkHostObject(sharedRef, typeName: "HostA", exportOnly: true);
        var w2 = new StarlarkHostObject(sharedRef, typeName: "HostB", exportOnly: false);
        ctx.AssertTrue(StarlarkValueOps.Compare(Token.EQL, w1, w2), "Host wrappers around same reference instance compare ==");
        ctx.AssertTrue(!StarlarkValueOps.Compare(Token.NEQ, w1, w2), "Host wrappers around same reference instance compare not !=");

        // Two distinct reference instances compare != even if CLR Equals returns true
        var distinctRef = new ValueEqReferenceHost(1);
        var w3 = new StarlarkHostObject(distinctRef);
        ctx.AssertTrue(!StarlarkValueOps.Compare(Token.EQL, w1, w3), "Host wrappers around distinct reference instances compare !=");
        ctx.AssertTrue(StarlarkValueOps.Compare(Token.NEQ, w1, w3), "Host wrappers around distinct reference instances != is True");

        // Boxed value types compare by value equality
        var p1 = new StarlarkHostObject(new SampleHostPoint(3, 4));
        var p2 = new StarlarkHostObject(new SampleHostPoint(3, 4));
        var p3 = new StarlarkHostObject(new SampleHostPoint(3, 5));
        ctx.AssertTrue(StarlarkValueOps.Compare(Token.EQL, p1, p2), "Host wrappers around equal structs compare ==");
        ctx.AssertTrue(!StarlarkValueOps.Compare(Token.EQL, p1, p3), "Host wrappers around unequal structs compare !=");
        ctx.AssertTrue(StarlarkValueOps.Compare(Token.NEQ, p1, p3), "Host wrappers around unequal structs != is True");

        // Throwing Equals on value type converts to StarlarkEvalException
        var bad1 = new StarlarkHostObject(new ThrowingEqualsPoint());
        var bad2 = new StarlarkHostObject(new ThrowingEqualsPoint());
        ctx.AssertThrows<StarlarkEvalException>(
            () => StarlarkValueOps.Compare(Token.EQL, bad1, bad2),
            "Throwing struct Equals wrapped as StarlarkEvalException");

        // Ordering operators remain rejected
        ctx.AssertThrows<StarlarkEvalException>(() => StarlarkValueOps.Compare(Token.LT, p1, p2), "Host < rejected");
        ctx.AssertThrows<StarlarkEvalException>(() => StarlarkValueOps.Compare(Token.LE, p1, p2), "Host <= rejected");
        ctx.AssertThrows<StarlarkEvalException>(() => StarlarkValueOps.Compare(Token.GT, p1, p2), "Host > rejected");
        ctx.AssertThrows<StarlarkEvalException>(() => StarlarkValueOps.Compare(Token.GE, p1, p2), "Host >= rejected");
    }

    private static void TestDateTime(TestContext ctx)
    {
        var fixedNow = new DateTimeOffset(2026, 11, 24, 13, 44, 5, TimeSpan.FromHours(5));
        (string Impl, Func<StarlarkEnvironment, StarlarkEnvironment> Configure)[] modes =
        [
            ("star", static e => e.WithVarLabel()),
            ("managed", static e => e.WithVarLabelManaged()),
        ];

        foreach (var (impl, configureVarLabel) in modes)
        {
            var env = configureVarLabel(
                new StarlarkEnvironment()
                    .WithStandardLibraries()
                    .WithStdx()
                    .WithClock(() => fixedNow));

            var res = env.Execute("""
                load("time.star", "time")
                load("stdx.star", loaded_stdx = "stdx")
                load("varlabel.star", loaded_vl = "varlabel")

                t = time.time(year = 2026, month = 11, day = 24)
                rows = stdx.csv_read_all("a,b\n1,2\n")
                row_str = loaded_stdx.csv_write_row(["a", "b,c"])
                b64 = stdx.base64_encode("hi")
                b64_dec = loaded_stdx.base64_decode(b64)
                h = stdx.crc32("hello")
                h64 = stdx.crc64("hello")
                now_iso = stdx.date_now(utc = True)
                chk = varlabel.check_digit_gs1("400638133393")
                chk_loaded = loaded_vl.check_digit_mod43("CODE39")
                """);

            ctx.AssertEqual("2026-11-24T08:44:05Z", res.Get<string>("now_iso"), $"[{impl}] WithClock applies to stdx.date_now");
            ctx.AssertEqual("1", res.Get<string>("chk"), $"[{impl}] varlabel.check_digit_gs1 works");
            ctx.AssertEqual("W", res.Get<string>("chk_loaded"), $"[{impl}] load('varlabel.star') check_digit_mod43 works");
            ctx.AssertEqual("a,\"b,c\"", res.Get<string>("row_str"), $"[{impl}] stdx.star load and csv_write_row work");
            ctx.AssertEqual("aGk=", res.Get<string>("b64"), $"[{impl}] stdx.base64_encode works");
            ctx.AssertEqual("hi", res.Get<string>("b64_dec"), $"[{impl}] stdx.base64_decode works");
            ctx.AssertEqual("3610a686", res.Get<string>("h"), $"[{impl}] stdx.crc32 works");
            ctx.AssertEqual("40544a306137b6ec", res.Get<string>("h64"), $"[{impl}] stdx.crc64 works");
        }
    }

    private static void TestJsonModule(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var loadedCache = new Dictionary<string, StringDict>(StringComparer.Ordinal)
        {
            ["assert.star"] = assertModule,
            ["json.star"] = new StringDict { ["json"] = JsonModule.Module },
        };

        var thread = new StarlarkThread { Name = "json.star" };
        StarlarkTestHarness.SetReporter(thread, ctx);
        thread.Load = (_, moduleName) =>
        {
            if (loadedCache.TryGetValue(moduleName, out var cached))
                return cached;
            throw new StarlarkEvalException($"cannot load {moduleName}");
        };

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;

        const string script = """
            load("json.star", "json")

            # 1. Cyclic closure freeze (runs cleanly through ExecFile's globals.Freeze())
            def make_cycle():
                f = None
                def g():
                    return f
                f = g
                return g
            c = make_cycle()

            # 2. Cyclic struct formatting
            l = []
            s = struct(a = l)
            l.append(s)
            assert.eq(str(s), "struct(a = [struct(...)])")

            # 3. Deep JSON decode & encode
            assert.fails(lambda: json.decode("[" * 600 + "]" * 600), "exceeded max depth")

            def deep_list():
                x = []
                for _ in range(600):
                    x = [x]
                return x
            assert.fails(lambda: json.encode(deep_list()), "exceeded max depth")

            # 4. Indentation and decode default
            assert.eq(json.decode("{bad", default = 42), 42)
            assert.eq(json.encode_indent({"b": 1, "a": [2]}, indent = "  "), '{\n  "a": [\n    2\n  ],\n  "b": 1\n}')
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "json.star", script, predeclared);
            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"json.star: unexpected exception: {ex.Message}");
        }
    }

    private static void TestCsvBuiltins(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var loadedCache = new Dictionary<string, StringDict>(StringComparer.Ordinal)
        {
            ["assert.star"] = assertModule,
            ["csv.star"] = new StringDict { ["csv"] = CsvBuiltins.Module },
        };

        var thread = new StarlarkThread { Name = "csv_builtins_test.star" };
        StarlarkTestHarness.SetReporter(thread, ctx);
        thread.Load = (_, moduleName) =>
        {
            if (loadedCache.TryGetValue(moduleName, out var cached))
                return cached;
            throw new StarlarkEvalException($"cannot load {moduleName}");
        };

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;
        CsvBuiltins.RegisterGlobals(predeclared);

        const string script = """
            load("csv.star", "csv")

            assert.eq(dir(csv), [
                "csv_read_all",
                "csv_read_dicts",
                "csv_read_row",
                "csv_write_all",
                "csv_write_dicts",
                "csv_write_row",
            ])

            # Basic CSV reading (via module and flat globals)
            assert.eq(csv.csv_read_all("a,b,c\n1,2,3\n"), [["a", "b", "c"], ["1", "2", "3"]])
            assert.eq(csv_read_all("a,b,c\r\n1,2,3\r\n"), [["a", "b", "c"], ["1", "2", "3"]])
            assert.eq(csv_read_all(""), [])

            # TSV reading (comma = "\t")
            assert.eq(
                csv_read_all("col1\tcol2\tcol3\nval1\tval2\tval3\n", comma = "\t"),
                [["col1", "col2", "col3"], ["val1", "val2", "val3"]],
            )

            # Quoted fields, escaped quotes, and multiline records
            assert.eq(
                csv_read_all('"a""b","c\nd","e,f"\n1,2,3'),
                [['a"b', "c\nd", "e,f"], ["1", "2", "3"]],
            )

            # Comments and blank lines
            assert.eq(
                csv_read_all("# leading comment\n\na,b\n# middle comment\n1,2\n", comment = "#"),
                [["a", "b"], ["1", "2"]],
            )

            # trim_leading_space
            assert.eq(
                csv_read_all("a, b,  c\n1, 2, 3", trim_leading_space = True),
                [["a", "b", "c"], ["1", "2", "3"]],
            )

            # fields_per_record: default (inferred from row 1), explicit, and variable (-1)
            assert.fails(lambda: csv_read_all("a,b\n1,2,3"), "wrong number of fields")
            assert.fails(lambda: csv_read_all("a,b\n1,2", fields_per_record = 3), "wrong number of fields")
            assert.eq(
                csv_read_all("a,b\n1,2,3\n4", fields_per_record = -1),
                [["a", "b"], ["1", "2", "3"], ["4"]],
            )

            # skip parameter
            assert.eq(csv_read_all("h1,h2\na,b\nc,d", skip = 1), [["a", "b"], ["c", "d"]])
            assert.eq(csv_read_all("h1,h2\na,b", skip = 5), [])
            assert.fails(lambda: csv_read_all("a,b", skip = -1), "skip cannot be negative")

            # lazy_quotes
            assert.fails(lambda: csv_read_all('a"b,c'), 'bare " in non-quoted-field')
            assert.eq(csv_read_all('a"b,c', lazy_quotes = True), [['a"b', "c"]])
            assert.fails(lambda: csv_read_all('"a"b",c'), 'extraneous or missing " in quoted-field')
            assert.eq(csv_read_all('"a"b",c', lazy_quotes = True), [['a"b', "c"]])
            assert.fails(lambda: csv_read_all('"unclosed'), 'extraneous or missing " in quoted-field')

            # csv_write_all (CSV, TSV, quoting rules, and non-string formatting)
            assert.eq(csv.csv_write_all([["a", "b"], [1, True, None]]), "a,b\n1,True,None\n")
            assert.eq(
                csv_write_all([["a,b", 'c"d', "e\nf", " lead", ""]]),
                '"a,b","c""d","e\nf"," lead",\n',
            )
            assert.eq(csv_write_all([[""]]), '""\n')
            assert.eq(csv_write_all([["a\tb", "c,d"]], comma = "\t"), '"a\tb"\tc,d\n')

            # csv_read_row & csv_write_row
            assert.eq(csv_read_row(""), [])
            assert.eq(csv_read_row("a,b,c"), ["a", "b", "c"])
            assert.eq(csv_read_row("a,b,c\r\n"), ["a", "b", "c"])
            assert.eq(csv_read_row('"a""b","c\nd","e,f"'), ['a"b', "c\nd", "e,f"])
            assert.eq(csv_read_row("a\tb\tc", comma = "\t"), ["a", "b", "c"])
            assert.eq(csv_read_row("a, b,  c", trim_leading_space = True), ["a", "b", "c"])
            assert.eq(csv_read_row('a"b,c', lazy_quotes = True), ['a"b', "c"])
            assert.fails(lambda: csv_read_row("a,b\nc,d"), "more than one CSV record")

            assert.eq(csv_write_row([]), "")
            assert.eq(csv_write_row([""]), '""')
            assert.eq(csv_write_row(["a", "b", "c"]), "a,b,c")
            assert.eq(csv_write_row(["a,b", 'c"d', "e\nf", " lead", ""]), '"a,b","c""d","e\nf"," lead",')
            assert.eq(csv_write_row([1, True, None]), "1,True,None")
            assert.eq(csv_write_row(["a\tb", "c,d"], comma = "\t"), '"a\tb"\tc,d')

            # csv_read_dicts
            assert.eq(csv_read_dicts(""), [])
            assert.eq(csv_read_dicts("name,qty\n"), [])
            assert.eq(
                csv_read_dicts("name,qty\nApple,3\nPear,5\n"),
                [{"name": "Apple", "qty": "3"}, {"name": "Pear", "qty": "5"}],
            )
            assert.eq(
                csv_read_dicts("Apple,3\nPear,5\n", headers = ["name", "qty"]),
                [{"name": "Apple", "qty": "3"}, {"name": "Pear", "qty": "5"}],
            )
            assert.eq(
                csv_read_dicts("name,qty\nApple,3\n", headers = None),
                [{"name": "Apple", "qty": "3"}],
            )
            assert.eq(
                csv_read_dicts("meta\nname,qty\nApple,3", skip = 1),
                [{"name": "Apple", "qty": "3"}],
            )
            assert.eq(
                csv_read_dicts("# comment\nname\tqty\n Apple\t 3", comma = "\t", comment = "#", trim_leading_space = True),
                [{"name": "Apple", "qty": "3"}],
            )
            assert.fails(lambda: csv_read_dicts("a,b\n1,2,3"), "wrong number of fields")
            assert.fails(lambda: csv_read_dicts("1,2,3", headers = ["a", "b"]), "wrong number of fields")
            assert.fails(lambda: csv_read_dicts("a,b\n1,2", headers = []), "headers must not be empty")
            assert.fails(lambda: csv_read_dicts("a,b\n1,2", headers = [1, 2]), "headers must contain strings")
            assert.fails(lambda: csv_read_dicts("a,b\n1,2", skip = -1), "skip cannot be negative")

            # csv_write_dicts
            assert.eq(
                csv_write_dicts([{"name": "Apple", "qty": 3}, {"name": "Pear"}], ["name", "qty"]),
                "name,qty\nApple,3\nPear,\n",
            )
            assert.eq(
                csv_write_dicts([{"name": "Apple"}], ["name", "qty"], missing = "0"),
                "name,qty\nApple,0\n",
            )
            assert.eq(
                csv_write_dicts([{"name": "Apple", "qty": 3}], ["name", "qty"], write_header = False),
                "Apple,3\n",
            )
            assert.eq(csv_write_dicts([], ["a", "b"]), "a,b\n")
            assert.eq(csv_write_dicts([], ["a", "b"], write_header = False), "")
            assert.eq(
                csv_write_dicts([{"a,b": "1,2", "c": 'x"y'}], ["a,b", "c"]),
                '"a,b",c\n"1,2","x""y"\n',
            )
            assert.eq(
                csv_write_dicts([{"a": "1\t2", "b": "3"}], ["a", "b"], comma = "\t"),
                'a\tb\n"1\t2"\t3\n',
            )
            assert.fails(lambda: csv_write_dicts([], []), "headers must not be empty")
            assert.fails(lambda: csv_write_dicts([], [1]), "headers must contain strings")
            assert.fails(lambda: csv_write_dicts([["not", "dict"]], ["a", "b"]), "is not a mapping")

            # Invalid delimiters
            assert.fails(lambda: csv_read_all("a,b", comma = ""), "invalid comma delimiter")
            assert.fails(lambda: csv_read_all("a,b", comma = ",,"), "invalid comma delimiter")
            assert.fails(lambda: csv_read_all("a,b", comma = "\n"), "invalid comma delimiter")
            assert.fails(lambda: csv_read_all("a,b", comma = ",", comment = ","), "invalid field or comment delimiter")
            assert.fails(lambda: csv_write_all([], comma = "\r"), "invalid comma delimiter")
            assert.fails(lambda: csv_read_row("a,b", comma = ""), "invalid comma delimiter")
            assert.fails(lambda: csv_write_row(["a"], comma = "\""), "invalid comma delimiter")
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "csv_builtins_test.star", script, predeclared);
            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"csv_builtins_test.star: unexpected exception: {ex.Message}");
        }
    }

    private static void TestChecksumBuiltins(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var loadedCache = new Dictionary<string, StringDict>(StringComparer.Ordinal)
        {
            ["assert.star"] = assertModule,
            ["checksum.star"] = new StringDict { ["checksum"] = ChecksumBuiltins.Module },
        };

        var thread = new StarlarkThread { Name = "checksum_builtins_test.star" };
        StarlarkTestHarness.SetReporter(thread, ctx);
        thread.Load = (_, moduleName) =>
        {
            if (loadedCache.TryGetValue(moduleName, out var cached))
                return cached;
            throw new StarlarkEvalException($"cannot load {moduleName}");
        };

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;
        ChecksumBuiltins.RegisterGlobals(predeclared);

        const string script = """
            load("checksum.star", "checksum")

            assert.eq(dir(checksum), ["crc32", "crc64", "md5", "sha1", "sha256", "sha512"])

            # Empty string vectors (via module and flat globals)
            assert.eq(checksum.crc32(""), "00000000")
            assert.eq(checksum.crc64(""), "0000000000000000")
            assert.eq(checksum.crc64("", variant = "xz"), "0000000000000000")
            assert.eq(checksum.crc64("", variant = "iso"), "0000000000000000")
            assert.eq(checksum.crc64("", variant = "go_iso"), "0000000000000000")
            assert.eq(md5(""), "d41d8cd98f00b204e9800998ecf8427e")
            assert.eq(sha1(""), "da39a3ee5e6b4b0d3255bfef95601890afd80709")
            assert.eq(sha256(""), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")
            assert.eq(sha512(""), "cf83e1357eefb8bdf1542850d66d8007d620e4050b5715dc83f4a921d36ce9ce47d0d13c5d85f2b0ff8318d2877eec2f63b931bd47417a81a538327af927da3e")

            # Standard ASCII vectors ("hello")
            assert.eq(crc32("hello"), "3610a686")
            assert.eq(crc64("hello"), "40544a306137b6ec")
            assert.eq(crc64("hello", "ecma"), "40544a306137b6ec")
            assert.eq(crc64("hello", "xz"), "9b1edae5dbb937b1")
            assert.eq(crc64("hello", "iso"), "53c1111d27800000")
            assert.eq(crc64("hello", "go_iso"), "3c3eeee2d8100000")
            assert.eq(checksum.md5("hello"), "5d41402abc4b2a76b9719d911017c592")
            assert.eq(checksum.sha1("hello"), "aaf4c61ddcc5e8a2dabede0f3b482cd9aea9434d")
            assert.eq(checksum.sha256("hello"), "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824")
            assert.eq(checksum.sha512("hello"), "9b71d224bd62f3785d96d46ad3ea3d73319bfbc2890caadae2dff72519673ca72323c3d99ba5c11d7c7acc6e14b8c5da0c4663475c2e5c3adef46f73bcdec043")

            # CRC check value vectors ("123456789")
            assert.eq(crc32("123456789"), "cbf43926")
            assert.eq(crc64("123456789"), "6c40df5f0b497347")
            assert.eq(crc64("123456789", variant = "ecma"), "6c40df5f0b497347")
            assert.eq(crc64("123456789", variant = "xz"), "995dc9bbdf1939fa")
            assert.eq(crc64("123456789", variant = "iso"), "46a5a9388a5beffe")
            assert.eq(crc64("123456789", variant = "go_iso"), "b90956c775a41001")

            # Multi-byte UTF-8, keyword arguments, and bytes inputs
            assert.eq(crc32("€10"), "e3808e08")
            assert.eq(md5(data = "€10"), "9c4a6843587282ac492300632cbb2f31")
            assert.eq(sha1(data = "€10"), "d425fa4bbfd2969e6683a8fa91db130c915d032e")
            assert.eq(sha256(data = "€10"), "35eb4a508df42f7e60d59cae1721511c954d436529801ff913ec5b829402d192")
            assert.eq(sha512(data = "€10"), "3abd7e5b7e1c794cfa7d97350ff51d6cdbce0bb693ecd1415def21f4903e00867b09da22f5aab06b365c121a3a69a03469de4b8816f6133a270c46cd833b7bcf")

            assert.eq(crc32(b"hello"), "3610a686")
            assert.eq(crc64(b"hello"), "40544a306137b6ec")
            assert.eq(crc64(data = b"123456789", variant = "xz"), "995dc9bbdf1939fa")
            assert.eq(sha256(b"hello"), "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824")
            assert.eq(sha512(b"hello"), "9b71d224bd62f3785d96d46ad3ea3d73319bfbc2890caadae2dff72519673ca72323c3d99ba5c11d7c7acc6e14b8c5da0c4663475c2e5c3adef46f73bcdec043")

            # Block-padding boundary vectors (55, 56, 64, 111, 112, 128 bytes)
            assert.eq(md5("a" * 55), "ef1772b6dff9a122358552954ad0df65")
            assert.eq(md5("a" * 56), "3b0c8ac703f828b04c6c197006d17218")
            assert.eq(md5("a" * 64), "014842d480b571495a4a0363793f7367")
            assert.eq(sha1("a" * 55), "c1c8bbdc22796e28c0e15163d20899b65621d65a")
            assert.eq(sha1("a" * 56), "c2db330f6083854c99d4b5bfb6e8f29f201be699")
            assert.eq(sha1("a" * 64), "0098ba824b5c16427bd7a1122a5a442a25ec644d")
            assert.eq(sha256("a" * 55), "9f4390f8d30c2dd92ec9f095b65e2b9ae9b0a925a5258e241c9f1e910f734318")
            assert.eq(sha256("a" * 56), "b35439a4ac6f0948b6d6f9e3c6af0f5f590ce20f1bde7090ef7970686ec6738a")
            assert.eq(sha256("a" * 64), "ffe054fe7ae0cb6dc65c3af9b61d5209f439851db43d0ba5997337df154668eb")
            assert.eq(sha512("a" * 111), "fa9121c7b32b9e01733d034cfc78cbf67f926c7ed83e82200ef86818196921760b4beff48404df811b953828274461673c68d04e297b0eb7b2b4d60fc6b566a2")
            assert.eq(sha512("a" * 112), "c01d080efd492776a1c43bd23dd99d0a2e626d481e16782e75d54c2503b5dc32bd05f0f1ba33e568b88fd2d970929b719ecbb152f58f130a407c8830604b70ca")
            assert.eq(sha512("a" * 128), "b73d1929aa615934e61a871596b3f3b33359f42b8175602e89f7e06e5f658a243667807ed300314b95cacdd579f3e33abdfbe351909519a846d465c59582f321")

            # Argument validation errors
            assert.fails(lambda: crc32(), "missing argument for data")
            assert.fails(lambda: crc32(123), "want string or bytes")
            assert.fails(lambda: crc64(), "missing argument for data")
            assert.fails(lambda: crc64(123), "want string or bytes")
            assert.fails(lambda: crc64("hello", variant = "bogus"), "unknown CRC-64 variant")
            assert.fails(lambda: crc64("hello", 123), "want string")
            assert.fails(lambda: crc64("a", "ecma", "extra"), "got 3 arguments, want at most 2")
            assert.fails(lambda: md5(), "missing argument for data")
            assert.fails(lambda: sha1(123), "want string or bytes")
            assert.fails(lambda: sha256("a", "b"), "got 2 arguments, want at most 1")
            assert.fails(lambda: sha512(123), "want string or bytes")
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "checksum_builtins_test.star", script, predeclared);

            // Cross-verify pure managed MD5/SHA-1/SHA-256/SHA-512 against .NET reference crypto
            // across all single-block, padding-boundary, and multi-block lengths.
            var checkEnv = new StarlarkEnvironment().WithStdx(StdxModules.Checksum);
            var prog = checkEnv.CompileExpr(
                "(stdx.md5(b), stdx.sha1(b), stdx.sha256(b), stdx.sha512(b))",
                dynamicGlobals: ["b"]);

            int[] boundaryLengths = [0, 1, 2, 3, 54, 55, 56, 57, 63, 64, 65, 110, 111, 112, 113, 127, 128, 129, 255, 256, 1000];
            foreach (var len in boundaryLengths)
            {
                var payload = new byte[len];
                for (var i = 0; i < len; i++)
                    payload[i] = (byte)((i * 31 + 17) & 0xFF);

                var res = (StarlarkTuple)prog.EvalRaw(
                    new Dictionary<string, IStarlarkValue> { ["b"] = StarlarkBytes.Of(payload) });

                ctx.AssertEqual(
                    Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(payload)),
                    ((StarlarkString)res.Index(0)).Value,
                    $"ChecksumBuiltins.md5 cross-check (len={len})");
                ctx.AssertEqual(
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(payload)),
                    ((StarlarkString)res.Index(1)).Value,
                    $"ChecksumBuiltins.sha1 cross-check (len={len})");
                ctx.AssertEqual(
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload)),
                    ((StarlarkString)res.Index(2)).Value,
                    $"ChecksumBuiltins.sha256 cross-check (len={len})");
                ctx.AssertEqual(
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA512.HashData(payload)),
                    ((StarlarkString)res.Index(3)).Value,
                    $"ChecksumBuiltins.sha512 cross-check (len={len})");
            }

            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"checksum_builtins_test.star: unexpected exception: {ex.Message}");
        }
    }

    private static void TestBase64Builtins(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var loadedCache = new Dictionary<string, StringDict>(StringComparer.Ordinal)
        {
            ["assert.star"] = assertModule,
            ["base64.star"] = new StringDict { ["base64"] = Base64Builtins.Module },
        };

        var thread = new StarlarkThread { Name = "base64_builtins_test.star" };
        StarlarkTestHarness.SetReporter(thread, ctx);
        thread.Load = (_, moduleName) =>
        {
            if (loadedCache.TryGetValue(moduleName, out var cached))
                return cached;
            throw new StarlarkEvalException($"cannot load {moduleName}");
        };

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;
        Base64Builtins.RegisterGlobals(predeclared);

        const string script = """
            load("base64.star", "base64")

            assert.eq(dir(base64), [
                "base64_decode",
                "base64_decode_bytes",
                "base64_encode",
                "base64_is_valid",
                "base64_try_decode",
                "base64_try_decode_bytes",
            ])

            # Standard RFC 4648 vectors (via module and flat globals)
            assert.eq(base64.base64_encode(""), "")
            assert.eq(base64_encode("f"), "Zg==")
            assert.eq(base64_encode("fo"), "Zm8=")
            assert.eq(base64_encode("foo"), "Zm9v")
            assert.eq(base64_encode("foobar"), "Zm9vYmFy")

            assert.eq(base64.base64_decode(""), "")
            assert.eq(base64_decode("Zg=="), "f")
            assert.eq(base64_decode("Zm8="), "fo")
            assert.eq(base64_decode("Zm9v"), "foo")
            assert.eq(base64_decode("Zm9vYmFy"), "foobar")

            # standard_raw (unpadded)
            assert.eq(base64_encode("f", encoding = "standard_raw"), "Zg")
            assert.eq(base64_encode("fo", encoding = "standard_raw"), "Zm8")
            assert.eq(base64_decode("Zg", encoding = "standard_raw"), "f")
            assert.eq(base64_decode("Zm8", encoding = "standard_raw"), "fo")
            assert.fails(lambda: base64_decode("Zg==", encoding = "standard_raw"), "illegal base64 data")
            assert.fails(lambda: base64_decode("Zg", encoding = "standard"), "illegal base64 data")

            # url and url_raw alphabets (- and _ instead of + and /)
            raw_bytes = b"\xfb\xff\xbf"
            assert.eq(base64_encode(raw_bytes, encoding = "standard"), "+/+/")
            assert.eq(base64_encode(raw_bytes, encoding = "url"), "-_-_")
            assert.eq(list(base64_decode("-_-_", encoding = "url").elem_ords()), [0xfb, 0xff, 0xbf])
            assert.fails(lambda: base64_decode("+/+/", encoding = "url"), "illegal base64 data")
            assert.fails(lambda: base64_decode("-_-_", encoding = "standard"), "illegal base64 data")

            url_sample = "subjects?_d=1"
            assert.eq(base64_encode(url_sample, encoding = "url"), "c3ViamVjdHM_X2Q9MQ==")
            assert.eq(base64_encode(url_sample, encoding = "url_raw"), "c3ViamVjdHM_X2Q9MQ")
            assert.eq(base64_decode("c3ViamVjdHM_X2Q9MQ==", encoding = "url"), url_sample)
            assert.eq(base64_decode("c3ViamVjdHM_X2Q9MQ", encoding = "url_raw"), url_sample)

            # Newlines ignored on decode, spaces rejected
            assert.eq(base64_decode("Zm9v\r\nYmFy\n"), "foobar")
            assert.eq(base64_decode("\r\n"), "")
            assert.fails(lambda: base64_decode("Zm9v YmFy"), "illegal base64 data")

            # base64_decode_bytes: returns lossless Starlark bytes
            assert.eq(type(base64_decode_bytes("")), "bytes")
            assert.eq(base64_decode_bytes(""), b"")
            assert.eq(base64_decode_bytes("\r\n"), b"")
            decoded_b = base64_decode_bytes("AP+A")
            assert.eq(type(decoded_b), "bytes")
            assert.eq(decoded_b, b"\x00\xff\x80")
            assert.eq(list(decoded_b.elems()), [0x00, 0xff, 0x80])
            assert.eq(base64_decode_bytes("-_-_", encoding = "url"), b"\xfb\xff\xbf")
            assert.eq(base64_decode_bytes("Zg", encoding = "standard_raw"), b"f")
            assert.eq(base64_decode_bytes(b"Zm9v"), b"foo")
            assert.fails(lambda: base64_decode_bytes("!!!"), "illegal base64 data")

            # base64_try_decode & base64_try_decode_bytes: safe defaults on malformed data
            assert.eq(base64_try_decode("Zm9v"), "foo")
            assert.eq(base64_try_decode("Zg", encoding = "standard_raw"), "f")
            assert.eq(base64_try_decode("!!!"), None)
            assert.eq(base64_try_decode("!!!", "fallback"), "fallback")
            assert.eq(base64_try_decode("Zg==", default = "", encoding = "standard_raw"), "")
            assert.eq(base64_try_decode("-_-_", default = "bad", encoding = "standard"), "bad")

            assert.eq(base64_try_decode_bytes("AP+A"), b"\x00\xff\x80")
            assert.eq(base64_try_decode_bytes("!!!"), None)
            assert.eq(base64_try_decode_bytes("!!!", b""), b"")
            assert.eq(base64_try_decode_bytes("Zg", default = b"no", encoding = "standard"), b"no")
            assert.eq(base64_try_decode_bytes("Zg", default = b"no", encoding = "standard_raw"), b"f")

            # base64_try_decode* still fail on invalid src type or unsupported encoding
            assert.fails(lambda: base64_try_decode(123), "want string or bytes")
            assert.fails(lambda: base64_try_decode_bytes(123), "want string or bytes")
            assert.fails(lambda: base64_try_decode("Zm9v", encoding = "hex"), "unsupported encoding: hex")
            assert.fails(lambda: base64_try_decode_bytes("Zm9v", encoding = "hex"), "unsupported encoding: hex")

            # base64_is_valid
            assert.eq(base64_is_valid(""), True)
            assert.eq(base64_is_valid("\r\n"), True)
            assert.eq(base64_is_valid("Zg=="), True)
            assert.eq(base64_is_valid("Zm9v\r\nYmFy\n"), True)
            assert.eq(base64_is_valid("Zg"), False)
            assert.eq(base64_is_valid("Zg", encoding = "standard_raw"), True)
            assert.eq(base64_is_valid("Zg==", encoding = "standard_raw"), False)
            assert.eq(base64_is_valid("+/+/"), True)
            assert.eq(base64_is_valid("+/+/", encoding = "url"), False)
            assert.eq(base64_is_valid("-_-_", encoding = "url"), True)
            assert.eq(base64_is_valid("-_-_", encoding = "standard"), False)
            assert.eq(base64_is_valid("Zm9v YmFy"), False)
            assert.eq(base64_is_valid("A"), False)
            assert.eq(base64_is_valid("A", encoding = "standard_raw"), False)
            assert.eq(base64_is_valid("AA=A"), False)
            assert.eq(base64_is_valid("Zg==Zg=="), False)
            assert.eq(base64_is_valid(b"Zm9v"), True)
            assert.fails(lambda: base64_is_valid(123), "want string or bytes")
            assert.fails(lambda: base64_is_valid("Zm9v", encoding = "hex"), "unsupported encoding: hex")

            # Invalid arguments and unsupported encodings
            assert.fails(lambda: base64_encode("abc", encoding = "hex"), "unsupported encoding: hex")
            assert.fails(lambda: base64_decode("abc", encoding = "hex"), "unsupported encoding: hex")
            assert.fails(lambda: base64_decode_bytes("abc", encoding = "hex"), "unsupported encoding: hex")
            assert.fails(lambda: base64_encode(123), "want string or bytes")
            assert.fails(lambda: base64_decode(123), "want string or bytes")
            assert.fails(lambda: base64_decode_bytes(123), "want string or bytes")
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "base64_builtins_test.star", script, predeclared);

            // Verify base64_is_valid agrees 100% with base64_try_decode_bytes across edge-case inputs and all 4 modes.
            var checkEnv = new StarlarkEnvironment().WithStdx(StdxModules.Base64);
            var prog = checkEnv.CompileExpr(
                "(stdx.base64_is_valid(s, enc), stdx.base64_try_decode_bytes(s, None, enc) != None)",
                dynamicGlobals: ["s", "enc"]);

            string[] modes = ["standard", "standard_raw", "url", "url_raw"];
            string[] edgeCases =
            [
                "", "\r\n", "=", "==", "===", "====", "A", "AA", "AAA", "AAAA",
                "Zg==", "Zg=", "Zg===", "Zg", "Zm8=", "Zm8", "Zm9v", "Zg==Zg==",
                "Zg==\r\n", "Zm9v\r\nYmFy\n", "Zm9v YmFy", "+/+/", "-_-_", "AP+A",
                "A===", "AA==", "AAA=", "AA=A", "A=AA",
            ];

            foreach (var mode in modes)
            {
                foreach (var sample in edgeCases)
                {
                    var tuple = (StarlarkTuple)prog.EvalRaw(new Dictionary<string, IStarlarkValue>
                    {
                        ["s"] = StarlarkString.Of(sample),
                        ["enc"] = StarlarkString.Of(mode),
                    });
                    var isValid = ((StarlarkBool)tuple.Index(0)).Value;
                    var decodedOk = ((StarlarkBool)tuple.Index(1)).Value;
                    ctx.AssertEqual(decodedOk, isValid, $"Base64Builtins is_valid vs decode ({mode}, '{sample.Replace("\r", "\\r").Replace("\n", "\\n")}')");
                }
            }

            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"base64_builtins_test.star: unexpected exception: {ex.Message}");
        }
    }

    private static void TestSomeEngineFixes(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var thread = new StarlarkThread { Name = "engine_fixes.star" };
        StarlarkTestHarness.SetReporter(thread, ctx);

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;
        predeclared["math"] = MathModule.Module;
        predeclared["time"] = TimeModule.Module;
        TextBuiltins.RegisterGlobals(predeclared);

        const string script = """
            # str.replace / strip / splitlines / istitle
            assert.eq("abc".replace("", "-"), "-a-b-c-")
            assert.eq(" a ".strip(None), "a")
            assert.eq(" a ".strip(""), "a")
            assert.eq("😎".lstrip("😀"), "😎")
            assert.eq("a\r\nb\rc\n".splitlines(), ["a", "b", "c"])
            assert.eq("a\r\nb\rc\n".splitlines(True), ["a\r\n", "b\r", "c\n"])
            assert.eq("Éclair".istitle(), True)
            assert.eq("ÉCLAIR".istitle(), False)

            # struct / module duplicate kwargs
            assert.fails(lambda: struct(a = 1, **{"a": 2}), "duplicate keyword")
            assert.fails(lambda: module("m", a = 1, **{"a": 2}), "duplicate keyword")

            # math.gamma overflow
            assert.eq(math.gamma(1000.0), float("inf"))
            assert.eq(math.gamma(-1000.5), 0.0)

            # time.parse_time invalid calendar date & unix_nano outside int64 range
            assert.fails(lambda: time.parse_time("2026-02-31T00:00:00Z"), "parsing time")
            assert.eq(time.time(year = 1, month = 1, day = 1).unix_nano, -62135596800000000000)
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "engine_fixes.star", script, predeclared);

            // Parser depth (150 nested parens succeeds instead of failing around ~80)
            var deepParensExpr = new string('(', 150) + "1" + new string(')', 150);
            var val = StarlarkEval.Eval(thread, "deep_parens.star", deepParensExpr, predeclared);
            ctx.AssertEqual(1, StarlarkInt.AsInt32(val), "150 nested parens");

            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"engine_fixes: unexpected exception: {ex.Message}");
        }
    }

    private static void TestTextBuiltins(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var thread = new StarlarkThread { Name = "text_builtins_test.star" };
        StarlarkTestHarness.SetReporter(thread, ctx);

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;
        TextBuiltins.RegisterGlobals(predeclared);

        const string script = """
            # len_chars: ASCII, multi-byte UTF-8, and non-BMP surrogate pairs
            assert.eq(len_chars(""), 0)
            assert.eq(len_chars("abc"), 3)
            assert.eq(len("€10"), 5)
            assert.eq(len_chars("€10"), 3)
            assert.eq(len_chars("😀a€"), 3)
            assert.eq(len_chars(s = "€10"), 3)

            # slice_chars: positive, negative, open-ended, clamped, keyword args, and surrogate-safe
            assert.eq(slice_chars("€10.50", 0, 3), "€10")
            assert.eq(slice_chars("€10.50", 1), "10.50")
            assert.eq(slice_chars("€10.50", -2), "50")
            assert.eq(slice_chars("€10.50", 0, -3), "€10")
            assert.eq(slice_chars("€10.50", None, 2), "€1")
            assert.eq(slice_chars("€10.50", start = 1, end = None), "10.50")
            assert.eq(slice_chars("😀a€b", 0, 1), "😀")
            assert.eq(slice_chars("😀a€b", 1, 3), "a€")
            assert.eq(slice_chars("😀a€b", 5, 10), "")
            assert.eq(slice_chars("😀a€b", 3, 1), "")

            # pad_left & pad_right: code-point width, BMP & non-BMP fill, validation
            assert.eq(pad_left("42", 5, "0"), "00042")
            assert.eq(pad_left("€10", 5), "  €10")
            assert.eq(pad_left("€10", 2, "0"), "€10")
            assert.eq(pad_left("a", 3, "😀"), "😀😀a")
            assert.eq(pad_left(s = "7", width = 3, fill = "0"), "007")
            assert.eq(pad_right("€10", 5, "."), "€10..")
            assert.eq(pad_right("hello", 3), "hello")
            assert.eq(pad_right("a", 3, "😀"), "a😀😀")

            assert.fails(lambda: pad_left("a", 5, ""), "single Unicode character")
            assert.fails(lambda: pad_left("a", 5, "ab"), "single Unicode character")
            assert.fails(lambda: pad_right("a", 5, "ab"), "single Unicode character")
            assert.fails(lambda: pad_left("a", 10001, "0"), "exceeds maximum allowed")
            assert.fails(lambda: pad_right("a", 10001, "0"), "exceeds maximum allowed")

            # truncate: no-op, suffix only on truncation, non-BMP safety, short max_chars
            assert.eq(truncate("Widget", 10, "..."), "Widget")
            assert.eq(truncate("Widget", 6, "..."), "Widget")
            assert.eq(truncate("Widget Pro Max", 10, "..."), "Widget ...")
            assert.eq(truncate("€10.50 EUR", 5, "…"), "€10.…")
            assert.eq(truncate("😀😀😀😀", 3, "…"), "😀😀…")
            assert.eq(truncate("abcdef", 2, "..."), "..")
            assert.eq(truncate("abcdef", 0, "..."), "")
            assert.eq(truncate(s = "abcdef", max_chars = 4, suffix = "!"), "abc!")
            assert.fails(lambda: truncate("abc", -1), "must be non-negative")

            # keep_chars & digits_only
            assert.eq(keep_chars("00-123 456", "0123456789"), "00123456")
            assert.eq(keep_chars(s = "SKU-AB_12/€!", allowed = "AB0123456789€"), "AB12€")
            assert.eq(keep_chars("😀-a-😀", "😀"), "😀😀")
            assert.eq(keep_chars("abc", ""), "")
            assert.eq(digits_only("00-123 456"), "00123456")
            assert.eq(digits_only("+998 (71) 200-12-34"), "998712001234")
            assert.eq(digits_only("12345"), "12345")
            assert.eq(digits_only("abc"), "")

            # strip_accents: ASCII fast-path, precomposed & combining diacritics, non-BMP & Hangul preservation
            assert.eq(strip_accents(""), "")
            assert.eq(strip_accents("Hello 123"), "Hello 123")
            assert.eq(strip_accents("München"), "Munchen")
            assert.eq(strip_accents("São Paulo"), "Sao Paulo")
            assert.eq(strip_accents("Café résumé naïve Ångström"), "Cafe resume naive Angstrom")
            assert.eq(strip_accents("e\u0301"), "e")
            assert.eq(strip_accents("😀 한글 €10"), "😀 한글 €10")

            # wrap_chars: word boundaries, Unicode code-point widths, overlong words, newlines
            assert.eq(wrap_chars("", 10), [])
            assert.eq(wrap_chars("   ", 10), [])
            assert.eq(wrap_chars("Hello world", 20), ["Hello world"])
            assert.eq(wrap_chars("The quick brown fox jumps", 10), ["The quick", "brown fox", "jumps"])
            assert.eq(wrap_chars("€10 €20 €30", 7), ["€10 €20", "€30"])
            assert.eq(wrap_chars("hi supercalifragilistic", 5), ["hi", "super", "calif", "ragil", "istic"])
            assert.eq(wrap_chars("😀😀😀😀", 2), ["😀😀", "😀😀"])
            assert.eq(wrap_chars("Line 1\nLine 2\r\nLine 3\n", 20), ["Line 1", "Line 2", "Line 3"])
            assert.eq(wrap_chars("Para 1\n\nPara 2", 20), ["Para 1", "", "Para 2"])
            assert.eq(wrap_chars(s = "a b c", max_chars = 3), ["a b", "c"])
            assert.fails(lambda: wrap_chars("abc", 0), "must be positive")
            assert.fails(lambda: wrap_chars("abc", -5), "must be positive")
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "text_builtins_test.star", script, predeclared);
            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"text_builtins_test.star: unexpected exception: {ex.Message}");
        }
    }

    private static void TestNumberBuiltins(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var thread = new StarlarkThread { Name = "number_builtins_test.star" };
        StarlarkTestHarness.SetReporter(thread, ctx);

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;
        NumberBuiltins.RegisterGlobals(predeclared);
        predeclared["number"] = NumberBuiltins.Module;

        const string script = """
            # format_int: sign handling, zero vs. space fill, bases, and 96-bit RFID EPCs
            assert.eq(format_int(42), "42")
            assert.eq(format_int(42, 5), "00042")
            assert.eq(format_int(-42, 5), "-0042")
            assert.eq(format_int(-42, 5, fill = "0"), "-0042")
            assert.eq(format_int(-42, 5, fill = " "), "  -42")
            assert.eq(format_int(-42, 2), "-42")
            assert.eq(format_int(0, 4), "0000")
            assert.eq(format_int(255, width = 4, base = 16), "00FF")
            assert.eq(format_int(255, width = 4, base = 16, upper = False), "00ff")
            assert.eq(format_int(-255, width = 4, base = 16), "-0FF")
            assert.eq(format_int(8, width = 4, base = 8), "0010")
            assert.eq(format_int(5, width = 8, base = 2), "00000101")
            assert.eq(format_int(0x003034257BF7194E400001A8, width = 24, base = 16), "003034257BF7194E400001A8")

            assert.fails(lambda: format_int(3.14), "want int")
            assert.fails(lambda: format_int(True), "want int")
            assert.fails(lambda: format_int(1, base = 1), "base must be between 2 and 36")
            assert.fails(lambda: format_int(1, base = 37), "base must be between 2 and 36")
            assert.fails(lambda: format_int(1, width = -1), "must be non-negative")
            assert.fails(lambda: format_int(1, width = 10001), "exceeds maximum allowed")
            assert.fails(lambda: format_int(1, width = 5, fill = "00"), "single Unicode character")

            # format_number: EU/US localization, float rounding drift, -0.0 normalization, and rounding modes
            assert.eq(format_number(1234.5), "1234.50")
            assert.eq(format_number(1234.5, 2, ".", ","), "1,234.50")
            assert.eq(format_number(1234.5, 2, ",", "."), "1.234,50")
            assert.eq(format_number(1234567.89, 2, ".", " "), "1 234 567.89")
            assert.eq(format_number(42, 0, thousands_sep = ","), "42")
            assert.eq(format_number(1000000, 0, thousands_sep = ","), "1,000,000")

            # Binary float rounding drift & negative zero normalization
            assert.eq(format_number(1.005, 2), "1.01")
            assert.eq(format_number(2.675, 2), "2.68")
            assert.eq(format_number(0.1 + 0.2, 2), "0.30")
            assert.eq(format_number(-0.0, 2), "0.00")
            assert.eq(format_number(-0.001, 2), "0.00")
            assert.eq(format_number(-0.004, 2), "0.00")
            assert.eq(format_number(-0.005, 2), "-0.01")

            # format_number with exact base-10 numeric strings (>15 significant digits & tiny exponents)
            assert.eq(format_number("1234567890123456.78", 2, ".", ","), "1,234,567,890,123,456.78")
            assert.eq(format_number("1234567890123456.785", 2, ".", ",", "half_up"), "1,234,567,890,123,456.79")
            assert.eq(format_number("1234567890123456.785", 2, ".", ",", "half_even"), "1,234,567,890,123,456.78")
            assert.eq(format_number("  -0.004  ", 2), "0.00")
            assert.eq(format_number("1.5e2", 2), "150.00")
            assert.eq(format_number("1e-50000", 2, rounding = "half_up"), "0.00")
            assert.eq(format_number("1e-50000", 2, rounding = "ceil"), "0.01")
            assert.eq(format_number("-1e-50000", 2, rounding = "floor"), "-0.01")
            assert.eq(format_number("-1e-50000", 2, rounding = "up"), "-0.01")
            assert.fails(lambda: format_number("1,234.50", 2), "invalid numeric string")
            assert.fails(lambda: format_number("nan", 2), "invalid numeric string")
            assert.fails(lambda: format_number("inf", 2), "invalid numeric string")
            assert.fails(lambda: format_number("", 2), "invalid numeric string")

            # Rounding modes
            assert.eq(format_number(2.5, 0, rounding = "half_up"), "3")
            assert.eq(format_number(-2.5, 0, rounding = "half_up"), "-3")
            assert.eq(format_number(2.5, 0, rounding = "half_even"), "2")
            assert.eq(format_number(3.5, 0, rounding = "half_even"), "4")
            assert.eq(format_number(2.5, 0, rounding = "half_down"), "2")
            assert.eq(format_number(2.1, 0, rounding = "up"), "3")
            assert.eq(format_number(-2.1, 0, rounding = "up"), "-3")
            assert.eq(format_number(2.9, 0, rounding = "down"), "2")
            assert.eq(format_number(-2.9, 0, rounding = "down"), "-2")
            assert.eq(format_number(-2.1, 0, rounding = "floor"), "-3")
            assert.eq(format_number(2.1, 0, rounding = "ceil"), "3")
            assert.eq(format_number(-2.9, 0, rounding = "ceil"), "-2")

            assert.fails(lambda: format_number(float("nan")), "non-finite")
            assert.fails(lambda: format_number(float("inf")), "non-finite")
            assert.fails(lambda: format_number(True), "want int, float, or numeric string")
            assert.fails(lambda: format_number(1.2, -1), "must be non-negative")
            assert.fails(lambda: format_number(1.2, 101), "exceeds maximum allowed")
            assert.fails(lambda: format_number(1.2, rounding = "bogus"), "unknown rounding mode")

            # try_int
            assert.eq(try_int(42), 42)
            assert.eq(try_int(3.9), 3)
            assert.eq(try_int(-3.9), -3)
            assert.eq(try_int("  0042  "), 42)
            assert.eq(try_int(" -99999999999999999999999 "), -99999999999999999999999)
            assert.eq(try_int("12.34"), None)
            assert.eq(try_int("12.34", 0), 0)
            assert.eq(try_int("", -1), -1)
            assert.eq(try_int("abc", 99), 99)
            assert.eq(try_int(float("nan"), -1), -1)
            assert.eq(try_int(float("inf"), -1), -1)
            assert.eq(try_int(True, -1), -1)
            assert.eq(try_int(None, 0), 0)

            # try_float
            assert.eq(try_float(3.25), 3.25)
            assert.eq(try_float(42), 42.0)
            assert.eq(try_float("  -12.50  "), -12.5)
            assert.eq(try_float("1.5e2"), 150.0)
            assert.eq(try_float("nan", 0.0), 0.0)
            assert.eq(try_float("inf", 0.0), 0.0)
            assert.eq(try_float("-Infinity", 0.0), 0.0)
            assert.eq(try_float(float("nan"), -1.0), -1.0)
            assert.eq(try_float(float("inf"), -1.0), -1.0)
            assert.eq(try_float("1,234.50", None), None)
            assert.eq(try_float("abc", 0.0), 0.0)
            assert.eq(try_float(True, -1.0), -1.0)
            assert.eq(try_float(None, 0.0), 0.0)

            # try_decimal: canonical base-10 string normalization (rejects float/bool/locale/NaN/Inf)
            assert.eq(try_decimal("  +001.500  "), "1.5")
            assert.eq(try_decimal("-0.00"), "0")
            assert.eq(try_decimal("5.00"), "5")
            assert.eq(try_decimal("1.25e-3"), "0.00125")
            assert.eq(try_decimal("1.25e3"), "1250")
            assert.eq(try_decimal(42), "42")
            assert.eq(try_decimal(-1000), "-1000")
            assert.eq(try_decimal(1.5), None)
            assert.eq(try_decimal(1.5, "0"), "0")
            assert.eq(try_decimal(True, "0"), "0")
            assert.eq(try_decimal("1,234.50", "0"), "0")
            assert.eq(try_decimal("nan", "0"), "0")
            assert.eq(try_decimal("inf", "0"), "0")
            assert.eq(try_decimal("1_000.5", "0"), "0")
            assert.eq(try_decimal("", "0"), "0")

            # dec_add, dec_sub, dec_mul, dec_div, dec_round, dec_abs, dec_cmp
            assert.eq(dec_add("0.1", "0.2"), "0.3")
            assert.eq(number.dec_add("1234567890123456.78", "0.01"), "1234567890123456.79")
            assert.eq(dec_add("10.50", -10), "0.5")
            assert.eq(dec_add("1.25", "-1.25"), "0")
            assert.eq(dec_sub("10.00", "9.99"), "0.01")
            assert.eq(dec_sub(5, "0.75"), "4.25")
            assert.eq(dec_mul("1234567890123456.78", "1.12"), "1382716036938271.5936")
            assert.eq(dec_mul("-2.5", "4"), "-10")
            assert.eq(dec_mul("0", "99999999999999999999.99"), "0")

            assert.eq(dec_div("1", "3", 4), "0.3333")
            assert.eq(dec_div("2", "3", 4), "0.6667")
            assert.eq(dec_div("1", "2", 0, "half_even"), "0")
            assert.eq(dec_div("3", "2", 0, "half_even"), "2")
            assert.eq(dec_div("10", "4"), "2.5")
            assert.eq(dec_div("0", "3", 2), "0")
            assert.eq(dec_div("1", "1000000", 2, "ceil"), "0.01")
            assert.eq(dec_div("-1", "1000000", 2, "floor"), "-0.01")
            assert.eq(dec_div("-1", "1000000", 2, "ceil"), "0")
            assert.fails(lambda: dec_div("1", "0"), "division by zero")
            assert.fails(lambda: dec_div("1", "2", -1), "must be non-negative")
            assert.fails(lambda: dec_div("1", "2", 101), "exceeds maximum allowed")

            assert.eq(dec_round("1.005", 2), "1.01")
            assert.eq(dec_round("2.500", 0, "half_even"), "2")
            assert.eq(dec_round("-0.004", 2), "0")
            assert.eq(dec_round("12.3", 5), "12.3")
            assert.eq(dec_abs("-12.30"), "12.3")
            assert.eq(dec_abs("-0.00"), "0")
            assert.eq(dec_abs(-42), "42")

            assert.eq(dec_cmp("1.0", "1.00"), 0)
            assert.eq(dec_cmp("-0.0", "0"), 0)
            assert.eq(dec_cmp("2", "10"), -1)
            assert.eq(dec_cmp("10", "2"), 1)
            assert.eq(dec_cmp("-2", "-10"), 1)
            assert.eq(dec_cmp("-10", "-2"), -1)
            assert.eq(dec_cmp("1234567890123456.78", "1234567890123456.79"), -1)

            # Strict float rejection in dec_* helpers
            assert.fails(lambda: dec_add(0.1, 0.2), "want string or int")
            assert.fails(lambda: dec_sub("1.0", 0.1), "want string or int")
            assert.fails(lambda: dec_mul("10", 1.1), "want string or int")
            assert.fails(lambda: dec_div("10", 2.0), "want string or int")
            assert.fails(lambda: dec_round(1.005, 2), "want string or int")
            assert.fails(lambda: dec_abs(-1.5), "want string or int")
            assert.fails(lambda: dec_cmp("1.0", 1.0), "want string or int")
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "number_builtins_test.star", script, predeclared);
            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"number_builtins_test.star: unexpected exception: {ex.Message}");
        }
    }

    private static void TestDateBuiltins(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        var thread = new StarlarkThread { Name = "date_builtins_test.star" };
        StarlarkTestHarness.SetReporter(thread, ctx);
        DateBuiltins.SetNow(
            thread,
            static () => new DateTimeOffset(2026, 11, 24, 13, 44, 5, 789, TimeSpan.FromHours(5)));

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;
        DateBuiltins.RegisterGlobals(predeclared);

        const string script = """
            # date_now: whole-second ISO-8601 in local numeric offset and UTC
            assert.eq(date_now(), "2026-11-24T13:44:05+05:00")
            assert.eq(date_now(utc = False), "2026-11-24T13:44:05+05:00")
            assert.eq(date_now(utc = True), "2026-11-24T08:44:05Z")

            # date_parse: ERP formats -> canonical ISO-8601
            assert.eq(date_parse("24/11/2026", "DD/MM/YYYY"), "2026-11-24")
            assert.eq(date_parse("11-24-26", "MM-DD-YY"), "2026-11-24")
            assert.eq(date_parse("261124", "YYMMDD"), "2026-11-24")
            assert.eq(date_parse("2026-328", "YYYY-DDD"), "2026-11-24")
            assert.eq(date_parse("24.11.2026 13:44:05", "DD.MM.YYYY HH:mm:ss"), "2026-11-24T13:44:05")
            assert.eq(date_parse("20261124-0930", "YYYYMMDD-HHmm"), "2026-11-24T09:30:00")
            assert.eq(date_parse("EXP 24/11/2026", "'EXP 'DD/MM/YYYY"), "2026-11-24")

            # Invalid calendar dates and forbidden locale tokens in date_parse
            assert.fails(lambda: date_parse("2026-02-30", "YYYY-MM-DD"), "invalid calendar date")
            assert.fails(lambda: date_parse("2025-02-29", "YYYY-MM-DD"), "invalid calendar date")
            assert.fails(lambda: date_parse("2026-366", "YYYY-DDD"), "invalid day-of-year")
            assert.fails(lambda: date_parse("Nov 24 2026", "MMM DD YYYY"), "locale-dependent token")
            assert.fails(lambda: date_parse("2026-W48", "YYYY-'W'WW"), "ISO week date requires GGGG or GG")

            # date_format: GS1, EU, Julian, ISO week, datetime, and quoted literals
            assert.eq(date_format("2026-11-24", "YYMMDD"), "261124")
            assert.eq(date_format("2026-11-24", "DD.MM.YYYY"), "24.11.2026")
            assert.eq(date_format("2026-11-24", "YYDDD"), "26328")
            assert.eq(date_format("2026-11-24", "YYYY-'W'WW"), "2026-W48")
            assert.eq(date_format("2026-11-24T13:44:05+05:00", "YYYYMMDD-HHmmss"), "20261124-134405")
            assert.eq(date_format("2026-11-24", "HH:mm:ss"), "00:00:00")
            assert.fails(lambda: date_format("2026-11-24", "DD MMM YYYY"), "locale-dependent token")
            assert.fails(lambda: date_format("2026-11-24", "dddd"), "locale-dependent token")
            assert.fails(lambda: date_format("2026-02-30", "YYYY-MM-DD"), "invalid ISO-8601")

            # date_add: end-of-month clamping, leap years, negative offsets, and shape preservation
            assert.eq(date_add("2026-01-31", months = 1), "2026-02-28")
            assert.eq(date_add("2024-01-31", months = 1), "2024-02-29")
            assert.eq(date_add("2024-02-29", years = 1), "2025-02-28")
            assert.eq(date_add("2026-11-24", days = 180), "2027-05-23")
            assert.eq(date_add("2026-03-01", days = -1), "2026-02-28")
            assert.eq(date_add("2026-11-24T13:44:05", hours = 2, minutes = 30), "2026-11-24T16:14:05")
            assert.eq(date_add("2026-11-24T13:44:05+05:00", days = 7), "2026-12-01T13:44:05+05:00")
            assert.eq(date_add("2026-11-24T08:44:05Z", seconds = 55), "2026-11-24T08:45:00Z")
            assert.eq(date_add("2026-11-24", hours = 5), "2026-11-24T05:00:00")

            # date_diff: signed whole units truncated toward zero, UTC offsets, and mixed shelf-life checks
            assert.eq(date_diff("2026-12-24", "2026-11-24"), 30)
            assert.eq(date_diff("2026-11-20", "2026-11-24"), -4)
            assert.eq(date_diff("2026-11-25T11:59:59", "2026-11-24T00:00:00", "days"), 1)
            assert.eq(date_diff("2026-11-23T12:00:01", "2026-11-24T00:00:00", "days"), 0)
            assert.eq(date_diff("2026-11-24T15:30:00", "2026-11-24T13:00:00", "hours"), 2)
            assert.eq(date_diff("2026-11-24T15:30:00", "2026-11-24T13:00:00", "minutes"), 150)
            assert.eq(date_diff("2026-11-24T13:01:30", "2026-11-24T13:00:00", "seconds"), 90)
            assert.eq(date_diff("2026-11-24T12:00:00+05:00", "2026-11-24T06:00:00Z", "hours"), 1)
            assert.eq(date_diff("2026-12-24", date_now(), "days"), 29)
            assert.fails(lambda: date_diff("2026-11-24", "2026-11-20", "weeks"), "unknown unit")

            # Unpadded M, D, H tokens (format & parse)
            assert.eq(date_format("2026-03-07T09:05:09", "M/D/YYYY H:mm:ss"), "3/7/2026 9:05:09")
            assert.eq(date_format("2026-11-24T13:44:05", "M/D/YYYY H:mm:ss"), "11/24/2026 13:44:05")
            assert.eq(date_parse("3/7/2026", "M/D/YYYY"), "2026-03-07")
            assert.eq(date_parse("11/24/2026 9:05:09", "M/D/YYYY H:mm:ss"), "2026-11-24T09:05:09")

            # ISO week-numbering year (GGGG/GG), ISO week (WW), and ISO day of week (E: 1=Mon..7=Sun)
            assert.eq(date_format("2026-11-24", "GGGG-'W'WW-E"), "2026-W48-2")
            assert.eq(date_format("2026-11-24", "GGWW-E"), "2648-2")

            # Classic Dec 29–31 / Jan 1–3 ISO week-year boundary tests
            assert.eq(date_format("2025-12-29", "YYYY-MM-DD / GGGG-'W'WW-E"), "2025-12-29 / 2026-W01-1")
            assert.eq(date_format("2027-01-01", "YYYY-MM-DD / GGGG-'W'WW-E"), "2027-01-01 / 2026-W53-5")
            assert.eq(date_format("2026-11-29", "E"), "7") # Sunday = 7

            # Parsing ISO week dates and cross-validation
            assert.eq(date_parse("2026-W48-2", "GGGG-'W'WW-E"), "2026-11-24")
            assert.eq(date_parse("26W011", "GG'W'WWE"), "2025-12-29")
            assert.eq(date_parse("2026-W53-5", "GGGG-'W'WW-E"), "2027-01-01")
            assert.eq(date_parse("2026-11-24 (2)", "YYYY-MM-DD (E)"), "2026-11-24")
            assert.fails(lambda: date_parse("2026-11-24 (3)", "YYYY-MM-DD (E)"), "ISO day of week 3 does not match")
            assert.fails(lambda: date_parse("2026-W48", "GGGG-'W'WW"), "requires E")
            assert.fails(lambda: date_parse("2025-W53-1", "GGGG-'W'WW-E"), "invalid ISO week 53")
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "date_builtins_test.star", script, predeclared);
            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"date_builtins_test.star: unexpected exception: {ex.Message}");
        }
    }

    private static void TestBarcodeBuiltins(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();

        const string script = """
            load("varlabel", vl1 = "varlabel")
            load("varlabel.star", vl2 = "varlabel")

            # Public exports only; leading-underscore tables remain private
            assert.eq(dir(varlabel), ["check_digit_gs1", "check_digit_luhn", "check_digit_mod43"])
            assert.eq(hasattr(varlabel, "_DIGITS_STR"), False)
            assert.eq(hasattr(varlabel, "_MOD43_TABLE"), False)
            assert.eq(vl1.check_digit_gs1("400638133393"), "1")
            assert.eq(vl2.check_digit_luhn("7992739871"), "3")

            # check_digit_gs1: GTIN-8, UPC-A (GTIN-12), EAN-13, GTIN-14, SSCC-18 (check digit 0)
            assert.eq(varlabel.check_digit_gs1("7351353"), "7")
            assert.eq(varlabel.check_digit_gs1("03600029145"), "2")
            assert.eq(varlabel.check_digit_gs1("400638133393"), "1")
            assert.eq(varlabel.check_digit_gs1("1001234567890"), "2")
            assert.eq(varlabel.check_digit_gs1("00614141123456789"), "0")
            assert.eq(varlabel.check_digit_gs1(digits = "400638133393"), "1")

            assert.fails(lambda: varlabel.check_digit_gs1(""), "must not be empty")
            assert.fails(lambda: varlabel.check_digit_gs1("400638-133393"), "invalid character")
            assert.fails(lambda: varlabel.check_digit_gs1(1234567), "want string")

            # check_digit_luhn: classic test vector, 14-digit IMEI, and check digit 0
            assert.eq(varlabel.check_digit_luhn("7992739871"), "3")
            assert.eq(varlabel.check_digit_luhn("49015420323751"), "8")
            assert.eq(varlabel.check_digit_luhn("95"), "0")
            assert.eq(varlabel.check_digit_luhn("0"), "0")
            assert.eq(varlabel.check_digit_luhn(digits = "7992739871"), "3")

            assert.fails(lambda: varlabel.check_digit_luhn(""), "must not be empty")
            assert.fails(lambda: varlabel.check_digit_luhn("7992 739871"), "invalid character")
            assert.fails(lambda: varlabel.check_digit_luhn(7992739871), "want string")

            # check_digit_mod43: Code 39 standard, HIBC healthcare example, and punctuation symbols
            assert.eq(varlabel.check_digit_mod43("CODE39"), "W")
            assert.eq(varlabel.check_digit_mod43("12345ABCDE"), "W")
            assert.eq(varlabel.check_digit_mod43("+A123BJC5D6E71"), "G")
            assert.eq(varlabel.check_digit_mod43("+%"), "/")
            assert.eq(varlabel.check_digit_mod43("+2"), "0")
            assert.eq(varlabel.check_digit_mod43("-"), "-")
            assert.eq(varlabel.check_digit_mod43(" "), " ")
            assert.eq(varlabel.check_digit_mod43(text = "CODE39"), "W")

            assert.fails(lambda: varlabel.check_digit_mod43(""), "must not be empty")
            assert.fails(lambda: varlabel.check_digit_mod43("code39"), "invalid Code 39 character")
            assert.fails(lambda: varlabel.check_digit_mod43("*CODE39*"), "invalid Code 39 character")
            assert.fails(lambda: varlabel.check_digit_mod43(12345), "want string")
            """;

        (string Impl, Func<StarlarkEnvironment, StarlarkEnvironment> Configure)[] modes =
        [
            ("star", static e => e.WithVarLabel()),
            ("managed", static e => e.WithVarLabelManaged()),
        ];

        foreach (var (impl, configure) in modes)
        {
            var varLabelEnv = configure(new StarlarkEnvironment());
            var varLabelModule = varLabelEnv.EvalRaw("varlabel");

            var loadedCache = new Dictionary<string, StringDict>(StringComparer.Ordinal)
            {
                ["assert.star"] = assertModule,
                ["varlabel"] = new StringDict { ["varlabel"] = varLabelModule },
                ["varlabel.star"] = new StringDict { ["varlabel"] = varLabelModule },
            };

            var thread = new StarlarkThread { Name = $"varlabel_builtins_{impl}.star" };
            StarlarkTestHarness.SetReporter(thread, ctx);
            thread.Load = (_, moduleName) =>
                loadedCache.TryGetValue(moduleName, out var cached)
                    ? cached
                    : throw new StarlarkEvalException($"cannot load {moduleName}");

            var predeclared = new StringDict(assertModule);
            foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
                predeclared[k] = v;
            predeclared["varlabel"] = varLabelModule;

            var failuresBefore = ctx.Failed;
            try
            {
                _ = StarlarkEval.ExecFile(thread, thread.Name, script, predeclared);
                if (ctx.Failed == failuresBefore)
                    ctx.Pass();
            }
            catch (Exception ex)
            {
                ctx.Error($"varlabel_builtins_{impl}.star: unexpected exception: {ex.Message}");
            }
        }

        // Also verify standalone WithBarcode() namespace + BarcodeBuiltins.RegisterGlobals flat helpers
        var barcodeEnv = new StarlarkEnvironment().WithBarcode();
        var barcodeRes = barcodeEnv.Execute("""
            load("barcode", b1 = "barcode")
            load("barcode.star", b2 = "barcode")
            out = barcode.check_digit_gs1("400638133393") + ":" + b1.check_digit_luhn("7992739871") + ":" + b2.check_digit_mod43("CODE39")
            """);
        ctx.AssertEqual("1:3:W", barcodeRes.GetString("out"), "WithBarcode() predeclared and loadable module aliases");

        var flatGlobals = new StringDict(assertModule);
        BarcodeBuiltins.RegisterGlobals(flatGlobals);
        var flatThread = new StarlarkThread { Name = "barcode_flat_globals.star" };
        StarlarkTestHarness.SetReporter(flatThread, ctx);
        var flatRes = StarlarkEval.Eval(
            flatThread,
            "barcode_flat_globals.star",
            "check_digit_gs1('400638133393') + check_digit_luhn('7992739871') + check_digit_mod43('CODE39')",
            flatGlobals);
        ctx.AssertEqual("13W", flatRes.AsString(), "BarcodeBuiltins.RegisterGlobals flat helpers");
    }

    private static void TestStdxBuiltins(TestContext ctx)
    {
        // 1. Default WithStdx() exposes all 6 groups (44 functions) under predeclared `stdx` and loadable `stdx` / `stdx.star`
        var fixedNow = new DateTimeOffset(2026, 11, 24, 13, 44, 5, TimeSpan.Zero);
        var fullEnv = new StarlarkEnvironment()
            .WithStdx()
            .WithClock(() => fixedNow);

        ctx.AssertEqual(44, fullEnv.Eval<int>("len(dir(stdx))"), "WithStdx(All) exposes all 44 functions");
        ctx.AssertTrue(!fullEnv.Eval<bool>("hasattr(stdx, 'check_digit_gs1')"), "Barcode helpers removed from stdx");

        var res = fullEnv.Execute("""
            load("stdx", m1 = "stdx")
            load("stdx.star", m2 = "stdx")

            t = stdx.pad_left("7", 3, "0")
            n = stdx.format_number(stdx.dec_add("1.1", "2.2"), 2)
            d = stdx.date_format(stdx.date_now(utc = True), "YYYYMMDD")
            h = m1.sha256("hello")
            b64 = m2.base64_encode("hi")
            c = stdx.csv_write_row(["a", "b,c"])
            """);

        ctx.AssertEqual("007", res.Get<string>("t"), "stdx text");
        ctx.AssertEqual("3.30", res.Get<string>("n"), "stdx number");
        ctx.AssertEqual("20261124", res.Get<string>("d"), "stdx date");
        ctx.AssertEqual("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", res.Get<string>("h"), "stdx checksum via load('stdx')");
        ctx.AssertEqual("aGk=", res.Get<string>("b64"), "stdx base64 via load('stdx.star')");
        ctx.AssertEqual("a,\"b,c\"", res.Get<string>("c"), "stdx csv");

        // Flat unprefixed globals are not registered by WithStdx()
        ctx.AssertThrows<ResolveException>(() => fullEnv.CompileExpr("pad_left('a', 3)"),
            "WithStdx does not pollute global namespace with unprefixed names");

        // 2. predeclare: false requires explicit load("stdx", "stdx")
        var loadOnlyEnv = new StarlarkEnvironment().WithStdx(StdxModules.All, predeclare: false);
        ctx.AssertThrows<ResolveException>(() => loadOnlyEnv.CompileExpr("stdx.crc32('a')"),
            "WithStdx(predeclare: false) does not predeclare stdx");
        ctx.AssertEqual("3610a686",
            loadOnlyEnv.Execute("load('stdx', 'stdx')\nout = stdx.crc32('hello')").Get<string>("out"),
            "WithStdx(predeclare: false) still allows load('stdx', 'stdx')");

        // Re-calling WithStdx(predeclare: false) removes an earlier predeclared stdx
        var clearedEnv = new StarlarkEnvironment().WithStdx().WithStdx(StdxModules.Text, predeclare: false);
        ctx.AssertThrows<ResolveException>(() => clearedEnv.CompileExpr("stdx.pad_left('a', 2)"),
            "WithStdx(predeclare: false) clears prior predeclared stdx");

        // 3. Selective StdxModules flags isolate only chosen groups
        var vdpSubsetEnv = new StarlarkEnvironment()
            .WithStdx(StdxModules.Text | StdxModules.Date);
        ctx.AssertTrue(vdpSubsetEnv.Eval<bool>("hasattr(stdx, 'pad_left')"), "Subset includes Text");
        ctx.AssertTrue(vdpSubsetEnv.Eval<bool>("hasattr(stdx, 'date_format')"), "Subset includes Date");
        ctx.AssertTrue(!vdpSubsetEnv.Eval<bool>("hasattr(stdx, 'csv_read_all')"), "Subset excludes Csv");
        ctx.AssertTrue(!vdpSubsetEnv.Eval<bool>("hasattr(stdx, 'sha256')"), "Subset excludes Checksum");
        ctx.AssertTrue(!vdpSubsetEnv.Eval<bool>("hasattr(stdx, 'base64_encode')"), "Subset excludes Base64");
        ctx.AssertEqual(14, vdpSubsetEnv.Eval<int>("len(dir(stdx))"), "Text (9) + Date (5) = 14 functions");

        // 4. StdxModules.None and invalid flags
        var emptyEnv = new StarlarkEnvironment().WithStdx(StdxModules.None);
        ctx.AssertEqual(0, emptyEnv.Eval<int>("len(dir(stdx))"), "WithStdx(None) exposes empty module");
        ctx.AssertThrows<ArgumentOutOfRangeException>(
            () => StdxBuiltins.CreateModule((StdxModules)(1 << 20)),
            "StdxBuiltins.CreateModule rejects unknown flags");
    }

    private sealed class CustomCSharpExtension : IStarlarkExtension
    {
        public void Register(StarlarkEnvironment environment)
        {
            environment.WithNamespaceModule("ext_cs", mod => mod
                .WithConstant("VERSION", "1.0")
                .WithConstant("MAX_ITEMS", 64L)
                .WithBuiltin("repeat_tag", static (thread, b, args, kwargs) =>
                {
                    var tag = new ArgBox<string>();
                    var count = new ArgBox<int>();
                    Unpack.Args(b.Name, args, kwargs, ("tag", tag), ("count", count));
                    if (count.Value < 0)
                        throw new StarlarkEvalException($"{b.Name}: count must be non-negative");

                    var totalChars = (long)tag.Value.Length * count.Value;
                    thread.Step(StarlarkThread.BulkStepCost(totalChars));
                    thread.ChargeAlloc(totalChars * 2, b.Name);
                    return StarlarkString.Of(string.Concat(Enumerable.Repeat(tag.Value, count.Value)));
                })
                .WithSubmodule("math2", sub => sub
                    .WithBuiltin("clamp", static (thread, b, args, kwargs) =>
                    {
                        var x = new ArgBox<long>();
                        var lo = new ArgBox<long>();
                        var hi = new ArgBox<long>();
                        Unpack.Args(b.Name, args, kwargs, ("x", x), ("lo", lo), ("hi", hi));
                        thread.Step();
                        return thread.CheckIntLimit(StarlarkInt.Of(Math.Clamp(x.Value, lo.Value, hi.Value)));
                    })));
        }
    }

    private static void TestExtensibilityAndTrustedStarFiles(TestContext ctx)
    {
        // 1. Chaining WithTrustedStarFile across multiple prefixes + merging onto same prefix + CreateStrictFormula()
        var env = StarlarkEnvironment.CreateStrictFormula()
            .WithStdx(StdxModules.Text)
            .WithExtension<CustomCSharpExtension>()
            .WithTrustedStarFile("str_util", """
                _SECRET_SEP = "-"
                PUBLIC_TAG = "V1"

                def slug(text):
                    return stdx.strip_accents(text).lower().replace(" ", _SECRET_SEP)
                """)
            .WithTrustedStarFile("sku_util", """
                load("str_util", "str_util")

                def make_sku(dept, name):
                    return dept.upper() + ":" + str_util.slug(name) + ":" + str_util.PUBLIC_TAG
                """)
            .WithTrustedStarFile("sku_util", """
                def wrap_brackets(s):
                    return "[" + s + "]"
                """, merge: true);

        // Private _SECRET_SEP is hidden; merged sku_util exposes both functions
        ctx.AssertTrue(!env.Eval<bool>("hasattr(str_util, '_SECRET_SEP')"),
            "WithTrustedStarFile hides leading-underscore globals");
        ctx.AssertEqual("[\"make_sku\", \"wrap_brackets\"]",
            env.EvalRaw("dir(sku_util)").ToString(),
            "Chained WithTrustedStarFile(merge: true) merges public symbols onto same prefix");
        ctx.AssertEqual("[FOOD:cafe-creme:V1]",
            env.Eval<string>("sku_util.wrap_brackets(sku_util.make_sku('food', 'Café Crème'))"),
            "Chained trusted .star files interoperate on CreateStrictFormula()");

        // 2. Hybrid C# + .star on the same namespace prefix & sandbox budget enforcement
        env.WithTrustedStarFile("ext_cs", """
            def banner(label):
                return ext_cs.repeat_tag(label, 2) + "@" + ext_cs.VERSION
            """, merge: true);

        ctx.AssertEqual("ABAB@1.0", env.Eval<string>("ext_cs.banner('AB')"),
            "Hybrid C# + WithTrustedStarFile module merges cleanly");
        ctx.AssertEqual(10L, env.Eval<long>("ext_cs.math2.clamp(99, 0, 10)"),
            "StarlarkModuleBuilder nested submodule executes cleanly");

        // C# extension built-in & varlabel (.star and managed C#) functions respect caller resource limits
        var tightProg = env.CompileExpr("ext_cs.repeat_tag('ABCD', 5000)");
        var allocEx = ctx.AssertThrows<StarlarkEvalException>(
            () => tightProg.EvalRaw(new StarlarkExecutionOptions { MaxAllocBytes = 1024 }),
            "C# extension using StarlarkThread.ChargeAlloc respects caller MaxAllocBytes");
        if (allocEx is not null)
            ctx.AssertEqual(StarlarkErrorKind.AllocationLimitExceeded, allocEx.Kind, "C# extension AllocationLimitExceeded kind");

        (string Impl, Func<StarlarkEnvironment, bool, StarlarkEnvironment> Configure)[] varLabelModes =
        [
            ("star", static (e, pre) => e.WithVarLabel(pre)),
            ("managed", static (e, pre) => e.WithVarLabelManaged(pre)),
        ];

        foreach (var (impl, configureVarLabel) in varLabelModes)
        {
            var varLabelEnv = configureVarLabel(StarlarkEnvironment.CreateStrictFormula(), true);
            var stepProg = varLabelEnv.CompileExpr("varlabel.check_digit_gs1(d)", dynamicGlobals: ["d"]);
            var stepEx = ctx.AssertThrows<StarlarkEvalException>(
                () => stepProg.EvalRaw(
                    new Dictionary<string, IStarlarkValue> { ["d"] = StarlarkString.Of(new string('1', 10_000)) },
                    new StarlarkExecutionOptions { MaxSteps = 100 }),
                $"[{impl}] varlabel function respects caller MaxSteps");
            if (stepEx is not null)
                ctx.AssertEqual(StarlarkErrorKind.StepLimitExceeded, stepEx.Kind, $"[{impl}] varlabel StepLimitExceeded kind");

            // 3. predeclare: false requires explicit load()
            var loadOnlyEnv = configureVarLabel(new StarlarkEnvironment(), false);
            ctx.AssertThrows<ResolveException>(
                () => loadOnlyEnv.CompileExpr("varlabel.check_digit_gs1('400638133393')"),
                $"[{impl}] predeclare: false omits global binding");
            ctx.AssertEqual("1",
                loadOnlyEnv.Execute("load('varlabel', 'varlabel')\nout = varlabel.check_digit_gs1('400638133393')").GetString("out"),
                $"[{impl}] predeclare: false supports load('varlabel', 'varlabel')");
        }

        // 4. Invalid prefix validation
        ctx.AssertThrows<ArgumentException>(() => new StarlarkEnvironment().WithTrustedStarFile("", "X = 1"), "Empty prefix rejected");
        ctx.AssertThrows<ArgumentException>(() => new StarlarkEnvironment().WithTrustedStarFile("bad-prefix", "X = 1"), "Hyphenated prefix rejected");
        ctx.AssertThrows<ArgumentException>(() => new StarlarkEnvironment().WithTrustedStarFile("def", "X = 1"), "Keyword prefix rejected");
    }

    // -----------------------------------------------------------------------
    // New Feature Suites (Compile / StarlarkProgram, Literal Cache, Host/Marshal,
    // Direct Unpacking, Sandbox/Loaders, TreeWalker Struct & REPL)
    // -----------------------------------------------------------------------

    private static void TestCompileAndStarlarkProgram(TestContext ctx)
    {
        var fixedNow = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

        (string Impl, Func<StarlarkEnvironment, StarlarkEnvironment> Configure)[] modes =
        [
            ("star", static e => e.WithVarLabel()),
            ("managed", static e => e.WithVarLabelManaged()),
        ];

        foreach (var (impl, configureVarLabel) in modes)
        {
            var env = configureVarLabel(
                new StarlarkEnvironment()
                    .WithFileOptions(Shared.VarLabelDefault)
                    .WithStdx(StdxModules.Text | StdxModules.Number | StdxModules.Date)
                    .WithClock(() => fixedNow)
                    .WithGlobal("prefix", "LOT"));

            // 1. Compile script with dynamic per-row globals
            var scriptProgram = env.Compile(
                """
                gtin_body = "4006381" + stdx.pad_left(str(row_id), 5, "0")
                gtin13 = gtin_body + varlabel.check_digit_gs1(gtin_body)
                label = prefix + "-" + stdx.format_int(row_id, 4) + " / " + stdx.format_number(price, 2) + " / " + stdx.date_format(stdx.date_now(utc = True), "YYMMDD")
                """,
                filename: "label.star",
                dynamicGlobals: ["row_id", "price"]);

            ctx.AssertTrue(!scriptProgram.IsExpression && scriptProgram.Filename == "label.star",
                $"[{impl}] Compiled script metadata");

            // Mutate environment AFTER Compile() -> must not affect already-compiled program
            env.WithGlobal("prefix", "MUTATED");

            var r1 = scriptProgram.Execute(new Dictionary<string, object?> { ["row_id"] = 42, ["price"] = 19.9 });
            ctx.AssertEqual("LOT-0042 / 19.90 / 261125", r1.Get<string>("label"), $"[{impl}] Compiled script uses snapshot globals");
            ctx.AssertEqual("4006381000420", r1.Get<string>("gtin13"), $"[{impl}] Compiled script computes GTIN-13");

            // Guard: Eval on script program throws InvalidOperationException
            ctx.AssertThrows<InvalidOperationException>(() => scriptProgram.Eval(), $"[{impl}] Eval on compiled script throws");

            // 2. CompileExpr + Eval / EvalRaw / EvalWithRaw
            var exprProgram = env.CompileExpr(
                "prefix + ':' + stdx.pad_left(str(seq), 4, '0')",
                filename: "expr.star",
                dynamicGlobals: ["seq"]);

            ctx.AssertTrue(exprProgram.IsExpression && exprProgram.Filename == "expr.star",
                $"[{impl}] Compiled expression metadata");
            ctx.AssertEqual("MUTATED:0007", exprProgram.Eval<string>(new Dictionary<string, object?> { ["seq"] = 7 }),
                $"[{impl}] CompileExpr Eval<string> with CLR overrides");
            ctx.AssertEqual("MUTATED:0099",
                exprProgram.EvalWithRaw<string>(new Dictionary<string, IStarlarkValue> { ["seq"] = StarlarkInt.Of(99) }),
                $"[{impl}] CompileExpr EvalWithRaw<string>");
            ctx.AssertEqual("MUTATED:0003",
                env.Eval<string>("'MUTATED:' + stdx.pad_left('3', 4, '0')"),
                $"[{impl}] StarlarkEnvironment.Eval<T> shortcut");

            // Guard: Execute on compiled expression throws InvalidOperationException
            ctx.AssertThrows<InvalidOperationException>(() => exprProgram.Execute(), $"[{impl}] Execute on compiled expr throws");

            // 3. Concurrent batch execution across threads (200 rows)
            var concurrentErrors = new ConcurrentQueue<string>();
            Parallel.For(0, 200, i =>
            {
                try
                {
                    var rowRes = scriptProgram.Execute(new Dictionary<string, object?>
                    {
                        ["row_id"] = i,
                        ["price"] = i + 0.5,
                    });
                    var expectedLabel = $"LOT-{i:D4} / {i}.50 / 261125";
                    var actualLabel = rowRes.Get<string>("label");
                    if (actualLabel != expectedLabel)
                        concurrentErrors.Enqueue($"[{impl}] row {i}: expected '{expectedLabel}', got '{actualLabel}'");

                    var exprVal = exprProgram.Eval<string>(new Dictionary<string, object?> { ["seq"] = i });
                    var expectedExpr = $"MUTATED:{i:D4}";
                    if (exprVal != expectedExpr)
                        concurrentErrors.Enqueue($"[{impl}] expr {i}: expected '{expectedExpr}', got '{exprVal}'");
                }
                catch (Exception ex)
                {
                    concurrentErrors.Enqueue($"[{impl}] row {i} threw {ex.GetType().Name}: {ex.Message}");
                }
            });
            ctx.AssertTrue(concurrentErrors.IsEmpty,
                concurrentErrors.IsEmpty ? $"[{impl}] Parallel StarlarkProgram execution" : string.Join("; ", concurrentErrors.Take(3)));
        }

        // Compiled types must not publicly expose mutable live AST nodes
        ctx.AssertTrue(typeof(StarlarkProgram).GetProperty("File") is null && typeof(StarlarkProgram).GetProperty("Expression") is null,
            "StarlarkProgram does not expose live AST properties");
        ctx.AssertTrue(typeof(CompiledFile).GetProperty("File") is null,
            "CompiledFile.File is not public");
        ctx.AssertTrue(typeof(CompiledExpr).GetProperty("Expression") is null,
            "CompiledExpr.Expression is not public");

        // Explicit AST inspection returns a fresh unshared tree
        var inspectEnv = new StarlarkEnvironment();
        var parsedFile = inspectEnv.Parse("x = 1\n", "inspect.star");
        var parsedExpr = inspectEnv.ParseExpr("1 + 2", "inspect_expr.star");
        ctx.AssertEqual(1, parsedFile.Stmts.Count, "StarlarkEnvironment.Parse returns fresh FileNode");
        ctx.AssertTrue(parsedExpr is BinaryExpr { Op: Token.PLUS }, "StarlarkEnvironment.ParseExpr returns fresh Expr");

        // 4. Shared.VarLabelDefault strictness checks
        var varLabelEnv = new StarlarkEnvironment().WithFileOptions(Shared.VarLabelDefault);
        ctx.AssertThrows<ResolveException>(() => varLabelEnv.Compile("load('math', 'math')"), "VarLabelDefault blocks load()");
        ctx.AssertThrows<ResolveException>(() => varLabelEnv.Compile("if True:\n    x = 1"), "VarLabelDefault blocks top-level if");
        ctx.AssertThrows<ResolveException>(() => varLabelEnv.Compile("for i in range(3):\n    x = i"), "VarLabelDefault blocks top-level for");
        ctx.AssertThrows<ResolveException>(() => varLabelEnv.Compile("def f():\n    while False:\n        pass"), "VarLabelDefault blocks while");
        ctx.AssertThrows<ResolveException>(() => varLabelEnv.Compile("s = set([1, 2])"), "VarLabelDefault blocks set()");
        ctx.AssertThrows<ResolveException>(() => varLabelEnv.Compile("x = 1\nx = 2"), "VarLabelDefault blocks global reassign");
        ctx.AssertThrows<StarlarkEvalException>(
            () => varLabelEnv.Execute("def f(n):\n    return 0 if n == 0 else f(n - 1)\nx = f(2)"),
            "VarLabelDefault blocks recursion");
    }

    private static void TestLiteralCachingAndMaxIntBits(TestContext ctx)
    {
        // 1. CachedValue reuse across repeated evaluations of the same CompiledExpr
        var compiledStr = StarlarkEval.CompileExpr("lit_str.star", "\"cached_text\"", static _ => false);
        var litNode = (Literal)compiledStr.Expression;
        ctx.AssertTrue(litNode.CachedValue is null, "Literal.CachedValue starts null before evaluation");

        var v1 = StarlarkEval.EvalCompiledExpr(new StarlarkThread(), compiledStr);
        var v2 = StarlarkEval.EvalCompiledExpr(new StarlarkThread(), compiledStr);
        ctx.AssertTrue(litNode.CachedValue is not null, "Literal.CachedValue populated after evaluation");
        ctx.AssertTrue(ReferenceEquals(v1, v2) && ReferenceEquals(v1, litNode.CachedValue),
            "Literal evaluation reuses exact cached IStarlarkValue instance");

        // Bytes & float literal caching
        var compiledBytes = StarlarkEval.CompileExpr("lit_bytes.star", "b\"xyz\"", static _ => false);
        var b1 = StarlarkEval.EvalCompiledExpr(new StarlarkThread(), compiledBytes);
        var b2 = StarlarkEval.EvalCompiledExpr(new StarlarkThread(), compiledBytes);
        ctx.AssertTrue(ReferenceEquals(b1, b2), "Bytes literal evaluation reuses cached instance");

        var compiledFloat = StarlarkEval.CompileExpr("lit_float.star", "3.14159", static _ => false);
        var f1 = StarlarkEval.EvalCompiledExpr(new StarlarkThread(), compiledFloat);
        var f2 = StarlarkEval.EvalCompiledExpr(new StarlarkThread(), compiledFloat);
        ctx.AssertTrue(ReferenceEquals(f1, f2), "Float literal evaluation reuses cached instance");

        // 2. BigInteger literal caching still enforces per-thread MaxIntBits dynamically
        const string bigLitSrc = "1000000000000000000000000000000000"; // ~110 bits
        var compiledBig = StarlarkEval.CompileExpr("lit_big.star", bigLitSrc, static _ => false);
        var bigNode = (Literal)compiledBig.Expression;

        var permissiveThread = new StarlarkThread { MaxIntBits = 256 };
        var big1 = StarlarkEval.EvalCompiledExpr(permissiveThread, compiledBig);
        var big2 = StarlarkEval.EvalCompiledExpr(permissiveThread, compiledBig);
        ctx.AssertTrue(ReferenceEquals(big1, big2), "BigInteger literal reuses cached StarlarkInt");
        ctx.AssertTrue(bigNode.CachedBigIntBitLength > 100, "CachedBigIntBitLength recorded");

        var strictThread = new StarlarkThread { MaxIntBits = 64 };
        var maxBitsEx = ctx.AssertThrows<StarlarkEvalException>(
            () => StarlarkEval.EvalCompiledExpr(strictThread, compiledBig),
            "Cached BigInteger literal still triggers per-thread MaxIntBits");
        if (maxBitsEx is not null)
            ctx.AssertTrue(maxBitsEx.Message.Contains("maximum bit length (64)"), "MaxIntBits message matches");

        // 3. MaxIntBits also enforced on runtime ops (mul, lsh, int(), stdx.try_int())
        var limitedEnv = new StarlarkEnvironment().WithStdx(StdxModules.Number).WithMaxIntBits(64);
        ctx.AssertThrows<StarlarkEvalException>(() => limitedEnv.EvalRaw("1 << 64"), "MaxIntBits on <<");
        ctx.AssertThrows<StarlarkEvalException>(() => limitedEnv.EvalRaw("(1 << 40) * (1 << 40)"), "MaxIntBits on *");
        ctx.AssertThrows<StarlarkEvalException>(() => limitedEnv.EvalRaw("int('99999999999999999999999')"), "MaxIntBits on int()");
        ctx.AssertThrows<StarlarkEvalException>(() => limitedEnv.EvalRaw("stdx.try_int('99999999999999999999999')"), "MaxIntBits on stdx.try_int()");
    }

    private sealed class ChildHostObject
    {
        [StarlarkExport]
        public string Allowed => "ok";

        public string Secret => "hidden";
    }

    private sealed class SampleHostService
    {
        public int Counter = 7;

        [StarlarkExport]
        public string UserName { get; set; } = "Ada";

        [StarlarkExport("custom_id")]
        public int InternalId => 404;

        [StarlarkIgnore]
        public string IgnoredProp => "nope";

        public string Boom => throw new InvalidOperationException("boom!");

        [StarlarkExport]
        public string Greet(string name, string prefix = "Hello") => $"{prefix}, {name}!";

        [StarlarkExport]
        public string Format(int x) => $"int:{x}";

        [StarlarkExport]
        public string Format(double x) =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"double:{x:0.0}");

        [StarlarkExport]
        public string Format(string x) => $"str:{x}";

        public string Ambiguous(int x) => $"i32:{x}";
        public string Ambiguous(long x) => $"i64:{x}";

        public string Ping() => "pong";

        public void ResetCounter() => Counter = 0;

        public string GetThreadName(StarlarkThread thread) => thread.Name ?? "<none>";

        public int DefaultStructParam(int a, TimeSpan ts = default) => a + (int)ts.TotalSeconds;

        public void ThrowCustom() => throw new ArgumentException("bad arg");

        [StarlarkExport]
        public ChildHostObject GetChild() => new();
    }

    private sealed class SamplePoco
    {
        public string FirstName { get; set; } = "";
        public int ItemCount { get; set; }
    }

    [StarlarkThreadSafe]
    private sealed class DecimalHostService
    {
        [StarlarkExport]
        public decimal UnitPrice => 1234567890123456.78m;

        [StarlarkExport]
        public decimal AddExact(decimal a, decimal b) => a + b;

        [StarlarkExport]
        public string PickOverload(string s) => $"str:{s}";

        [StarlarkExport]
        public string PickOverload(decimal d) =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"dec:{d}");
    }

    private static void TestHostObjectAndMarshaling(TestContext ctx)
    {
        var svc1 = new SampleHostService { UserName = "Ada", Counter = 12 };
        var svc2 = new SampleHostService { UserName = "Grace", Counter = 99 };

        var env = new StarlarkEnvironment()
            .WithStandardLibraries()
            .WithHostObject("svc", svc1, exportOnly: false)
            .WithHostObject("svc2", svc2, exportOnly: false)
            .WithHostObject("restricted", svc1) // defaults to exportOnly: true
            .WithFunction("add_with_default", (int a, int b = 5) => a + b)
            .WithFunction("thread_label", (StarlarkThread t, string tag) => $"{t.Name}:{tag}")
            .WithFunction("noop_action", new Action(() => { }));

        var res = env.Execute(
            """
            # Properties (snake_case & exact C# name), custom export name, ignore
            p_snake = svc.user_name
            p_exact = svc.UserName
            p_custom = svc.custom_id
            has_ignored = hasattr(svc, "ignored_prop") or hasattr(svc, "IgnoredProp")

            # Public field access across distinct instances of same type
            f1 = svc.counter
            f2 = svc2.counter

            # Compiled methods: 0-arg, default params, void, thread injection, value-type default
            ping = svc.ping()
            g_def = svc.greet("World")
            g_kw = svc.greet(prefix = "Hi", name = "Bob")
            t_name = svc.get_thread_name()
            v_def = svc.default_struct_param(10)
            v_none = svc.reset_counter()
            f1_after = svc.counter

            # Overload resolution by argument type score
            ov_int = svc.format(42)
            ov_dbl = svc.format(3.5)
            ov_str = svc.format("abc")

            # Default ExportOnly mode hides unexported members and propagates to returned child host objects
            r_name = restricted.user_name
            r_has_ping = hasattr(restricted, "ping")
            child = restricted.get_child()
            c_allowed = child.allowed
            c_has_secret = hasattr(child, "secret")

            # Wrapped C# delegates
            d_def = add_with_default(10)
            d_kw = add_with_default(a = 2, b = 8)
            d_thr = thread_label("ok")
            d_void = noop_action()

            # POCO marshaling targets
            poco_dict = {"first_name": "Ada", "item_count": 7}
            poco_struct = struct(first_name = "Grace", item_count = 9)
            """,
            filename: "host.star");

        ctx.AssertEqual("Ada", res.Get<string>("p_snake"), "Compiled property getter (snake_case)");
        ctx.AssertEqual("Ada", res.Get<string>("p_exact"), "Compiled property getter (exact name)");
        ctx.AssertEqual(404, res.Get<int>("p_custom"), "StarlarkExport custom name");
        ctx.AssertTrue(!res.Get<bool>("has_ignored"), "StarlarkIgnore hides property");
        ctx.AssertEqual(12, res.Get<int>("f1"), "Compiled field getter instance 1");
        ctx.AssertEqual(99, res.Get<int>("f2"), "Compiled field getter instance 2");
        ctx.AssertEqual("pong", res.Get<string>("ping"), "0-arg compiled method");
        ctx.AssertEqual("Hello, World!", res.Get<string>("g_def"), "Compiled method default param");
        ctx.AssertEqual("Hi, Bob!", res.Get<string>("g_kw"), "Compiled method kwargs");
        ctx.AssertEqual("host.star", res.Get<string>("t_name"), "Compiled method StarlarkThread injection");
        ctx.AssertEqual(10, res.Get<int>("v_def"), "Compiled method value-type default param");
        ctx.AssertTrue(res.Get("v_none") is null, "Void compiled method returns None");
        ctx.AssertEqual(0, res.Get<int>("f1_after"), "Void compiled method side effect");
        ctx.AssertEqual("int:42", res.Get<string>("ov_int"), "Overload resolution -> int");
        ctx.AssertEqual("double:3.5", res.Get<string>("ov_dbl"), "Overload resolution -> double");
        ctx.AssertEqual("str:abc", res.Get<string>("ov_str"), "Overload resolution -> string");
        ctx.AssertEqual("Ada", res.Get<string>("r_name"), "ExportOnly default exposes exported member");
        ctx.AssertTrue(!res.Get<bool>("r_has_ping"), "ExportOnly default hides unexported method");
        ctx.AssertEqual("ok", res.Get<string>("c_allowed"), "ExportOnly child exposes exported member");
        ctx.AssertTrue(!res.Get<bool>("c_has_secret"), "ExportOnly propagates transitively to child");
        ctx.AssertEqual(15, res.Get<int>("d_def"), "WrapDelegate default param");
        ctx.AssertEqual(10, res.Get<int>("d_kw"), "WrapDelegate kwargs");
        ctx.AssertEqual("host.star:ok", res.Get<string>("d_thr"), "WrapDelegate StarlarkThread injection");
        ctx.AssertTrue(res.Get("d_void") is null, "WrapDelegate Action returns None");

        // Safe-by-default exportOnly across direct constructors, marshaling, environment registrations,
        // permissive-wrapper tightening, policy inheritance, and compile-time snapshotting.
        {
            var directHost = new StarlarkHostObject(new ChildHostObject());
            ctx.AssertTrue(directHost.ExportOnly, "StarlarkHostObject defaults to exportOnly=true");
            ctx.AssertTrue(directHost.Attr("allowed") is StarlarkString { Value: "ok" }, "Direct host exposes exported member");
            ctx.AssertTrue(directHost.Attr("secret") is null, "Direct host hides unexported member");

            var marshaledHost = (StarlarkHostObject)StarlarkMarshal.ToStarlark(new ChildHostObject());
            ctx.AssertTrue(marshaledHost.ExportOnly, "StarlarkMarshal.ToStarlark defaults to exportOnly=true");

            // Tightening: pre-wrapped permissive host object is tightened in exportOnly=true contexts
            var permissiveWrapper = new StarlarkHostObject(new ChildHostObject(), typeName: "ChildAlias", exportOnly: false);
            var tightened = (StarlarkHostObject)StarlarkMarshal.ToStarlark(permissiveWrapper, exportOnly: true);
            ctx.AssertTrue(tightened.ExportOnly, "ToStarlark(exportOnly: true) tightens permissive StarlarkHostObject");
            ctx.AssertEqual("ChildAlias", tightened.TypeName, "Tightened StarlarkHostObject preserves TypeName");
            ctx.AssertTrue(tightened.Attr("secret") is null, "Tightened StarlarkHostObject hides unexported member");

            var strictEnv = new StarlarkEnvironment()
                .WithGlobal("g_obj", new ChildHostObject())
                .WithGlobal("g_list", new object[] { new ChildHostObject(), permissiveWrapper })
                .WithGlobal("g_tightened", permissiveWrapper)
                .WithStruct("g_struct", new Dictionary<string, object?> { ["c"] = new ChildHostObject(), ["p"] = permissiveWrapper })
                .WithFunction("make_child", () => new ChildHostObject());

            var strictRes = strictEnv.Execute("""
                a1 = g_obj.allowed
                h1 = hasattr(g_obj, "secret")
                a2 = g_list[0].allowed
                h2 = hasattr(g_list[0], "secret")
                h3 = hasattr(g_list[1], "secret")
                h4 = hasattr(g_tightened, "secret")
                a5 = g_struct.c.allowed
                h5 = hasattr(g_struct.c, "secret")
                h6 = hasattr(g_struct.p, "secret")
                fn_c = make_child()
                a7 = fn_c.allowed
                h7 = hasattr(fn_c, "secret")
                """);
            ctx.AssertEqual("ok", strictRes.Get<string>("a1"), "WithGlobal default exportOnly exposes exported member");
            ctx.AssertTrue(!strictRes.Get<bool>("h1"), "WithGlobal default exportOnly hides unexported member");
            ctx.AssertEqual("ok", strictRes.Get<string>("a2"), "WithGlobal nested collection exposes exported member");
            ctx.AssertTrue(!strictRes.Get<bool>("h2"), "WithGlobal nested collection hides unexported member");
            ctx.AssertTrue(!strictRes.Get<bool>("h3"), "WithGlobal nested collection tightens permissive wrapper");
            ctx.AssertTrue(!strictRes.Get<bool>("h4"), "WithGlobal tightens direct permissive wrapper");
            ctx.AssertEqual("ok", strictRes.Get<string>("a5"), "WithStruct default exportOnly exposes exported member");
            ctx.AssertTrue(!strictRes.Get<bool>("h5"), "WithStruct default exportOnly hides unexported member");
            ctx.AssertTrue(!strictRes.Get<bool>("h6"), "WithStruct tightens permissive wrapper");
            ctx.AssertEqual("ok", strictRes.Get<string>("a7"), "WithFunction default exportOnly exposes exported member");
            ctx.AssertTrue(!strictRes.Get<bool>("h7"), "WithFunction default exportOnly hides unexported member");

            // Compiling strictEnv with unverified host objects is rejected
            ctx.AssertThrows<InvalidOperationException>(
                () => strictEnv.CompileExpr("hasattr(item, 'secret')", dynamicGlobals: ["item"]),
                "CompileExpr rejects unverified StarlarkHostObject in predeclared globals");

            // StarlarkProgram inherits default exportOnly=true, tightens permissive wrappers, and supports per-call override
            var strictProg = new StarlarkEnvironment().CompileExpr("hasattr(item, 'secret')", dynamicGlobals: ["item"]);
            ctx.AssertTrue(strictProg.DefaultExportOnly, "StarlarkProgram snapshots DefaultExportOnly=true");
            ctx.AssertTrue(!strictProg.Eval<bool>(new Dictionary<string, object?> { ["item"] = new ChildHostObject() }),
                "StarlarkProgram.Eval inherits default exportOnly=true");
            ctx.AssertTrue(!strictProg.Eval<bool>(new Dictionary<string, object?> { ["item"] = permissiveWrapper }),
                "StarlarkProgram.Eval tightens permissive wrapper under exportOnly=true");
            ctx.AssertTrue(strictProg.Eval<bool>(new Dictionary<string, object?> { ["item"] = new ChildHostObject() }, exportOnly: false),
                "StarlarkProgram.Eval per-call exportOnly=false override");

            // Environment-level WithExportOnly(false) propagates to subsequent registrations and compiled programs,
            // and mutating it after Compile does not alter already-compiled programs.
            var permissiveEnv = new StarlarkEnvironment()
                .WithExportOnly(false)
                .WithHostObject("h", new ChildHostObject(), threadSafe: true);
            ctx.AssertEqual("hidden", permissiveEnv.Eval<string>("h.secret"),
                "WithExportOnly(false) propagates to subsequent WithHostObject");

            var permissiveProg = permissiveEnv.CompileExpr("hasattr(item, 'secret')", dynamicGlobals: ["item"]);
            permissiveEnv.WithExportOnly(true);
            ctx.AssertTrue(!permissiveProg.DefaultExportOnly, "StarlarkProgram snapshots DefaultExportOnly=false");
            ctx.AssertTrue(permissiveProg.Eval<bool>(new Dictionary<string, object?> { ["item"] = new ChildHostObject() }),
                "Post-compile WithExportOnly(true) does not mutate compiled StarlarkProgram");
            ctx.AssertTrue(!permissiveProg.Eval<bool>(new Dictionary<string, object?> { ["item"] = new ChildHostObject() }, exportOnly: true),
                "StarlarkProgram per-call exportOnly=true overrides snapshotted false policy");
        }

        // Lossless StarlarkDecimalMode.String vs. default StarlarkDecimalMode.Float
        {
            const decimal exactVal = 1234567890123456.78m;

            var asFloat = StarlarkMarshal.ToStarlark(exactVal);
            ctx.AssertEqual("float", asFloat.TypeName, "StarlarkMarshal.ToStarlark defaults decimal to float");

            var asStr = StarlarkMarshal.ToStarlark(exactVal, decimalMode: StarlarkDecimalMode.String);
            ctx.AssertEqual("string", asStr.TypeName, "StarlarkMarshal.ToStarlark(String) converts decimal to string");
            ctx.AssertEqual("1234567890123456.78", ((StarlarkString)asStr).Value, "ToStarlark(String) preserves exact base-10 digits");
            ctx.AssertEqual(exactVal, StarlarkMarshal.FromStarlark<decimal>(asStr), "FromStarlark<decimal> parses decimal string losslessly");

            var decEnv = new StarlarkEnvironment()
                .WithStdx(StdxModules.Number)
                .WithDecimalMode(StarlarkDecimalMode.String)
                .WithGlobal("g_dec", exactVal)
                .WithStruct("s_dec", new Dictionary<string, object?> { ["amt"] = exactVal })
                .WithHostObject("dsvc", new DecimalHostService())
                .WithFunction("double_dec", (decimal x) => x * 2m);

            var decProg = decEnv.Compile(
                """
                t_global = type(g_dec)
                t_struct = type(s_dec.amt)
                t_row = type(row_dec)
                t_prop = type(dsvc.unit_price)
                t_fn = type(double_dec(row_dec))
                summed = dsvc.add_exact(row_dec, "0.01")
                star_sum = stdx.dec_add(row_dec, "0.01")
                formatted = stdx.format_number(star_sum, 2, ".", ",")
                ov_str = dsvc.pick_overload("12.34")
                ov_dec = dsvc.pick_overload(12.34)
                """,
                filename: "decimal_mode.star",
                dynamicGlobals: ["row_dec"]);

            // Mutating environment after Compile does not affect already-compiled program
            decEnv.WithDecimalMode(StarlarkDecimalMode.Float);
            ctx.AssertEqual(StarlarkDecimalMode.String, decProg.DecimalMode, "StarlarkProgram snapshots DecimalMode");

            var decRes = decProg.Execute(new Dictionary<string, object?> { ["row_dec"] = exactVal });
            ctx.AssertEqual("string", decRes.Get<string>("t_global"), "DecimalMode.String on WithGlobal");
            ctx.AssertEqual("string", decRes.Get<string>("t_struct"), "DecimalMode.String on WithStruct");
            ctx.AssertEqual("string", decRes.Get<string>("t_row"), "DecimalMode.String on Execute overrides");
            ctx.AssertEqual("string", decRes.Get<string>("t_prop"), "DecimalMode.String on StarlarkHostObject property");
            ctx.AssertEqual("string", decRes.Get<string>("t_fn"), "DecimalMode.String on WithFunction return");
            ctx.AssertEqual("1234567890123456.79", decRes.Get<string>("summed"), "Host decimal method round-trips losslessly");
            ctx.AssertEqual(1234567890123456.79m, decRes.Get<decimal>("star_sum"), "ExecutionResult.Get<decimal> parses canonical string losslessly");
            ctx.AssertEqual("1,234,567,890,123,456.79", decRes.Get<string>("formatted"), "format_number formats exact decimal string losslessly");
            ctx.AssertEqual("str:12.34", decRes.Get<string>("ov_str"), "Overload resolution still prefers string over decimal for string arg");
            ctx.AssertEqual("dec:12.34", decRes.Get<string>("ov_dec"), "Overload resolution selects decimal for float arg");

            ctx.AssertThrows<StarlarkEvalException>(
                () => StarlarkMarshal.FromStarlark<decimal>(StarlarkString.Of("1,234.50")),
                "FromStarlark<decimal> rejects locale-formatted string");
            ctx.AssertThrows<StarlarkEvalException>(
                () => StarlarkMarshal.FromStarlark<decimal>(StarlarkString.Of("not-a-number")),
                "FromStarlark<decimal> rejects non-numeric string");
            ctx.AssertThrows<StarlarkEvalException>(
                () => StarlarkMarshal.FromStarlark<decimal>(StarlarkString.Of("1e50")),
                "FromStarlark<decimal> rejects overflow string");
        }

        // POCO conversion from dict & struct
        var poco1 = res.Get<SamplePoco>("poco_dict");
        ctx.AssertTrue(poco1.FirstName == "Ada" && poco1.ItemCount == 7, "FromStarlark<POCO> from dict");
        var poco2 = res.Get<SamplePoco>("poco_struct");
        ctx.AssertTrue(poco2.FirstName == "Grace" && poco2.ItemCount == 9, "FromStarlark<POCO> from struct");

        // Exception unwrapping & ambiguous overload errors
        var boomEx = ctx.AssertThrows<StarlarkEvalException>(() => env.EvalRaw("svc.boom"), "Property getter exception");
        if (boomEx is not null)
            ctx.AssertTrue(boomEx.Message.Contains("boom!"), "Property getter exception message");

        var argEx = ctx.AssertThrows<StarlarkEvalException>(() => env.EvalRaw("svc.throw_custom()"), "Method exception");
        if (argEx is not null)
            ctx.AssertTrue(argEx.Message.Contains("bad arg"), "Method exception message");

        var ambEx = ctx.AssertThrows<StarlarkEvalException>(() => env.EvalRaw("svc.ambiguous(1)"), "Ambiguous overload throws");
        if (ambEx is not null)
            ctx.AssertTrue(ambEx.Message.Contains("ambiguous overload"), "Ambiguous overload message");

        // Cycle detection in CLR -> Starlark and Starlark -> CLR marshaling
        var cyclicClrList = new List<object>();
        cyclicClrList.Add(cyclicClrList);
        ctx.AssertThrows<StarlarkEvalException>(() => StarlarkMarshal.ToStarlark(cyclicClrList), "CLR->Starlark cycle guard");

        var cyclicStarList = new StarlarkList();
        cyclicStarList.Append(cyclicStarList);
        ctx.AssertThrows<StarlarkEvalException>(() => StarlarkMarshal.FromStarlark(cyclicStarList), "Starlark->CLR cycle guard");

        // Exact CLR integer-type boxing across all integer target types
        var fortyTwo = StarlarkInt.Of(42);
        ctx.AssertEqual((byte)42, StarlarkMarshal.FromStarlark<byte>(fortyTwo), "FromStarlark<byte>");
        ctx.AssertEqual((sbyte)42, StarlarkMarshal.FromStarlark<sbyte>(fortyTwo), "FromStarlark<sbyte>");
        ctx.AssertEqual((short)42, StarlarkMarshal.FromStarlark<short>(fortyTwo), "FromStarlark<short>");
        ctx.AssertEqual((ushort)42, StarlarkMarshal.FromStarlark<ushort>(fortyTwo), "FromStarlark<ushort>");
        ctx.AssertEqual(42, StarlarkMarshal.FromStarlark<int>(fortyTwo), "FromStarlark<int>");
        ctx.AssertEqual(42u, StarlarkMarshal.FromStarlark<uint>(fortyTwo), "FromStarlark<uint>");
        ctx.AssertEqual(42L, StarlarkMarshal.FromStarlark<long>(fortyTwo), "FromStarlark<long>");
        ctx.AssertEqual(42UL, StarlarkMarshal.FromStarlark<ulong>(fortyTwo), "FromStarlark<ulong>");
        ctx.AssertEqual(new BigInteger(42), StarlarkMarshal.FromStarlark<BigInteger>(fortyTwo), "FromStarlark<BigInteger>");
    }

    [StarlarkThreadSafe]
    private class ThreadSafeBaseHost
    {
        [StarlarkExport]
        public string Tag => "safe";
    }

    private sealed class UnmarkedDerivedHost : ThreadSafeBaseHost;

    private sealed class FreezableChildHost : IStarlarkFreezable
    {
        private int _freezeCount;
        public int FreezeCount => _freezeCount;
        public bool IsFrozen => _freezeCount > 0;

        public void Freeze() => System.Threading.Interlocked.Increment(ref _freezeCount);

        [StarlarkExport]
        public string Mutate()
        {
            if (IsFrozen)
                throw new InvalidOperationException("cannot mutate frozen host");
            return "mutated";
        }
    }

    private sealed class FreezableParentHost : IStarlarkFreezable
    {
        private int _freezeCount;
        public int FreezeCount => _freezeCount;
        public FreezableChildHost ChildField = new();
        public FreezableChildHost ChildPropInstance { get; } = new();

        public void Freeze() => System.Threading.Interlocked.Increment(ref _freezeCount);

        [StarlarkExport]
        public FreezableChildHost ChildProp => ChildPropInstance;

        [StarlarkExport]
        public FreezableChildHost GetChild() => new();

        [StarlarkExport]
        public FreezableChildHost GetFieldChild() => ChildField;
    }

    private sealed class MutableCounterHost
    {
        private int _count;

        [StarlarkExport]
        public int Next() => ++_count;

        [StarlarkExport]
        public int Current => _count;
    }

    private sealed class CountingGetterHost
    {
        public int GetterCalls;

        [StarlarkExport]
        public string Tracked
        {
            get
            {
                GetterCalls++;
                return "ok";
            }
        }

        [StarlarkExport]
        public string Exploding
        {
            get
            {
                GetterCalls++;
                throw new InvalidOperationException("getter should not run during hasattr");
            }
        }
    }

    private static void TestHostIsolationFreezeAndBudgets(TestContext ctx)
    {
        // 1. Idempotent Freeze() + IStarlarkFreezable hook + frozen propagation to nested children
        var parent = new FreezableParentHost();
        var hostWrapper = new StarlarkHostObject(parent);
        ctx.AssertTrue(!hostWrapper.IsFrozen, "StarlarkHostObject starts unfrozen");
        ctx.AssertTrue(hostWrapper.IsThreadSafe, "IStarlarkFreezable host is eligible for shared programs");

        hostWrapper.Freeze();
        hostWrapper.Freeze();
        ctx.AssertTrue(hostWrapper.IsFrozen, "StarlarkHostObject.IsFrozen set after Freeze()");
        ctx.AssertEqual(1, parent.FreezeCount, "IStarlarkFreezable.Freeze() called idempotently once");

        var frozenEnv = new StarlarkEnvironment().WithHostObject("p", parent);
        var frozenProg = frozenEnv.Compile("""
            c1 = p.child_prop
            c2 = p.get_child()
            """);
        var frozenRes = frozenProg.Execute();
        var c1 = (StarlarkHostObject)frozenRes.GetRaw("c1")!;
        var c2 = (StarlarkHostObject)frozenRes.GetRaw("c2")!;
        ctx.AssertTrue(c1.IsFrozen && parent.ChildPropInstance.IsFrozen,
            "Frozen host property getter propagates frozen state to returned child host");
        ctx.AssertTrue(c2.IsFrozen && ((FreezableChildHost)c2.Target).IsFrozen,
            "Frozen host method return propagates frozen state to returned child host");
        ctx.AssertThrows<StarlarkEvalException>(
            () => frozenEnv.CompileExpr("p.child_prop.mutate()").EvalRaw(),
            "Frozen propagated child rejects mutation");

        // 2. Compile / CompileExpr reject unverified hosts (direct, WithGlobal nested, WithStruct, WithModule, unmarked subclass)
        ctx.AssertThrows<InvalidOperationException>(
            () => new StarlarkEnvironment().WithHostObject("m", new MutableCounterHost()).Compile("x = m.current"),
            "Compile rejects unverified WithHostObject");

        ctx.AssertThrows<InvalidOperationException>(
            () => new StarlarkEnvironment().WithGlobal("g", new object[] { new MutableCounterHost() }).CompileExpr("g[0]"),
            "CompileExpr rejects unverified host object nested in WithGlobal list");

        ctx.AssertThrows<InvalidOperationException>(
            () => new StarlarkEnvironment().WithStruct("s", new Dictionary<string, object?> { ["h"] = new MutableCounterHost() }).Compile("x = s.h"),
            "Compile rejects unverified host object nested in WithStruct");

        ctx.AssertThrows<InvalidOperationException>(
            () => new StarlarkEnvironment().WithModule("mod", new StringDict { ["h"] = new StarlarkHostObject(new MutableCounterHost()) }).Compile("load('mod', 'h')"),
            "Compile rejects unverified host object inside WithModule");

        ctx.AssertThrows<InvalidOperationException>(
            () => new StarlarkEnvironment().WithHostObject("d", new UnmarkedDerivedHost()).Compile("x = d.tag"),
            "Compile rejects subclass that does not re-declare [StarlarkThreadSafe]");

        // 3. Compile accepts [StarlarkThreadSafe], IStarlarkFreezable, and explicit threadSafe: true
        var safeProg = new StarlarkEnvironment()
            .WithHostObject("ts", new ThreadSafeBaseHost())
            .WithHostObject("fr", new FreezableParentHost())
            .WithHostObject("opt", new MutableCounterHost(), threadSafe: true)
            .CompileExpr("ts.tag + ':' + str(opt.current)");
        ctx.AssertEqual("safe:0", safeProg.Eval<string>(), "Compile accepts verified/opted-in host objects");

        // 4. WithHostObjectFactory provides isolated per-execution instances across concurrent threads
        var factoryProg = new StarlarkEnvironment()
            .WithHostObjectFactory("ctr", () => new MutableCounterHost())
            .Compile("""
                a = ctr.next()
                b = ctr.next()
                total = a + b + row
                """,
                dynamicGlobals: ["row"]);

        var factoryErrors = new ConcurrentQueue<string>();
        Parallel.For(0, 64, i =>
        {
            var r = factoryProg.Execute(new Dictionary<string, object?> { ["row"] = i });
            var actual = r.Get<int>("total");
            var expected = 1 + 2 + i;
            if (actual != expected)
                factoryErrors.Enqueue($"row {i}: expected {expected}, got {actual}");
        });
        ctx.AssertTrue(factoryErrors.IsEmpty,
            factoryErrors.IsEmpty
                ? "WithHostObjectFactory isolates mutable host state per execution"
                : string.Join("; ", factoryErrors.Take(3)));

        // Per-execution override takes precedence over factory binding
        var overrideRes = factoryProg.Execute(new Dictionary<string, object?>
        {
            ["row"] = 10,
            ["ctr"] = new MutableCounterHost(),
        });
        ctx.AssertEqual(13, overrideRes.Get<int>("total"), "Per-execution override supersedes factory binding");

        // 5. hasattr does not invoke CLR property getters
        var getterHost = new CountingGetterHost();
        var getterEnv = new StarlarkEnvironment().WithHostObject("h", getterHost);
        ctx.AssertTrue(getterEnv.Eval<bool>("hasattr(h, 'tracked')"), "hasattr returns True for exported property");
        ctx.AssertTrue(getterEnv.Eval<bool>("hasattr(h, 'exploding')"), "hasattr returns True without invoking throwing getter");
        ctx.AssertTrue(!getterEnv.Eval<bool>("hasattr(h, 'missing')"), "hasattr returns False for absent attribute");
        ctx.AssertEqual(0, getterHost.GetterCalls, "hasattr never invokes CLR property getters");
    }

    private static void TestDirectUnpackBuiltins(TestContext ctx)
    {
        var assertModule = StarlarkTestHarness.LoadAssertModule();
        var printed = new List<string>();

        var thread = new StarlarkThread
        {
            Name = "direct_unpack.star",
            Print = (_, msg) => printed.Add(msg),
        };
        StarlarkTestHarness.SetReporter(thread, ctx);

        var predeclared = new StringDict(assertModule);
        foreach (var (k, v) in StarlarkTestHarness.GetTestPredeclared())
            predeclared[k] = v;
        TextBuiltins.RegisterGlobals(predeclared);

        const string script = """
            # Universal built-in direct unpacking & error diagnostics
            assert.eq(len([1, 2, 3]), 3)
            assert.fails(lambda: len(1, 2), "len: got 2 arguments, want 1")
            assert.fails(lambda: len(x = [1]), "len: unexpected keyword arguments")
            assert.eq(abs(-7), 7)
            assert.eq(abs(-2.5), 2.5)
            assert.fails(lambda: abs("x"), "got string, want int or float")
            assert.eq(all([1, True, "a"]), True)
            assert.eq(any([0, False, "a"]), True)
            assert.eq(bool(), False)
            assert.eq(bool(1), True)
            assert.eq(enumerate(["a", "b"], 10), [(10, "a"), (11, "b")])
            assert.fails(lambda: enumerate(["a"], "bad"), "for parameter 2: got string, want int")

            # Named-argument built-ins: int, sorted, min/max, fail, print
            assert.eq(int(x = "ff", base = 16), 255)
            assert.fails(lambda: int("10", x = "20"), "got multiple values for keyword argument x")
            assert.fails(lambda: int("10", baze = 10), "did you mean base")
            assert.fails(lambda: int(base = 10), "missing argument for x")

            assert.eq(sorted([3, 1, 2], reverse = True), [3, 2, 1])
            assert.eq(sorted(iterable = ["bb", "a", "ccc"], key = len), ["a", "bb", "ccc"])
            assert.fails(lambda: sorted([1, 2], revers = True), "did you mean reverse")
            assert.fails(lambda: sorted([1, 2], reverse = "yes"), "for parameter reverse: got string, want bool")
            assert.fails(lambda: sorted(key = len), "missing argument for iterable")

            assert.eq(min([3, 1, 2], key = lambda x: -x), 3)
            assert.fails(lambda: min([1, 2], keyy = len), "did you mean key")
            assert.fails(lambda: fail("a", "b", sep = "-"), "fail: a-b")
            assert.fails(lambda: fail("a", sepp = "-"), "did you mean sep")
            print("hello", "world", sep = "-")

            # TextBuiltins direct unpacking: kwargs, duplicates, missing args, spelling hints
            assert.fails(lambda: len_chars(), "missing argument for s")
            assert.fails(lambda: len_chars("a", s = "b"), "got multiple values for keyword argument s")
            assert.fails(lambda: pad_left("7", widht = 3), "did you mean width")
            assert.fails(lambda: pad_left("7", 3, s = "x"), "got multiple values for keyword argument s")
            assert.fails(lambda: pad_right("7"), "missing argument for width")
            assert.fails(lambda: truncate("hello", max_char = 2), "did you mean max_chars")
            assert.fails(lambda: slice_chars("abc", 1, endd = 2), "did you mean end")
            assert.fails(lambda: keep_chars("abc", alowed = "a"), "did you mean allowed")
            assert.fails(lambda: wrap_chars("abc", max_char = 2), "did you mean max_chars")
            """;

        var failuresBefore = ctx.Failed;
        try
        {
            _ = StarlarkEval.ExecFile(thread, "direct_unpack.star", script, predeclared);
            ctx.AssertEqual(1, printed.Count, "print() invoked once");
            if (printed.Count == 1)
                ctx.AssertEqual("hello-world", printed[0], "print() sep kwarg");
            if (ctx.Failed == failuresBefore)
                ctx.Pass();
        }
        catch (Exception ex)
        {
            ctx.Error($"direct_unpack.star: unexpected exception: {ex.Message}");
        }
    }

    private static void TestSandboxLimitsAndLoaders(TestContext ctx)
    {
        // 1. Execution step budget & call stack depth & allocation cap
        var stepEnv = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { While = true, TopLevelControl = true })
            .WithMaxSteps(50);
        ctx.AssertThrows<StarlarkEvalException>(
            () => stepEnv.Execute("while True:\n    pass"),
            "WithMaxSteps cancels infinite loop");

        var stackEnv = new StarlarkEnvironment()
            .WithFileOptions(new FileOptions { Recursion = true })
            .WithMaxCallStackDepth(4);
        ctx.AssertThrows<StarlarkEvalException>(
            () => stackEnv.Execute("def f(n):\n    return 0 if n == 0 else f(n - 1)\nx = f(10)"),
            "WithMaxCallStackDepth enforces call stack cap");

        var allocEnv = new StarlarkEnvironment().WithMaxAllocBytes(32);
        ctx.AssertThrows<StarlarkEvalException>(
            () => allocEnv.EvalRaw("'a' * 100"),
            "WithMaxAllocBytes enforces string repeat cap");

        // 2. Per-thread Json, Text, and Number limits
        var jsonEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithJsonLimits(maxDepth: 2, maxOutputLength: 10);
        ctx.AssertThrows<StarlarkEvalException>(() => jsonEnv.EvalRaw("json.decode('[[[1]]]')"), "WithJsonLimits maxDepth");
        ctx.AssertThrows<StarlarkEvalException>(() => jsonEnv.EvalRaw("json.encode([1, 2, 3, 4, 5, 6])"), "WithJsonLimits maxOutputLength");

        var textEnv = new StarlarkEnvironment().WithStdx(StdxModules.Text).WithTextLimits(maxPadWidth: 5);
        ctx.AssertEqual("    a", textEnv.Eval<string>("stdx.pad_left('a', 5)"), "WithTextLimits allows up to cap");
        ctx.AssertThrows<StarlarkEvalException>(() => textEnv.EvalRaw("stdx.pad_left('a', 6)"), "WithTextLimits blocks above cap");

        var numEnv = new StarlarkEnvironment().WithStdx(StdxModules.Number).WithNumberLimits(maxWidth: 4, maxDecimals: 2, maxDigits: 10);
        ctx.AssertThrows<StarlarkEvalException>(() => numEnv.EvalRaw("stdx.format_int(1, width = 5)"), "WithNumberLimits maxWidth");
        ctx.AssertThrows<StarlarkEvalException>(() => numEnv.EvalRaw("stdx.format_number(1.2, decimals = 3)"), "WithNumberLimits maxDecimals");
        ctx.AssertEqual("1234567890", numEnv.Eval<string>("stdx.try_decimal('1234567890')"), "WithNumberLimits maxDigits allows exact cap");
        ctx.AssertThrows<StarlarkEvalException>(() => numEnv.EvalRaw("stdx.try_decimal('12345678901')"), "WithNumberLimits maxDigits blocks oversized literal");
        ctx.AssertThrows<StarlarkEvalException>(() => numEnv.EvalRaw("stdx.dec_add('1e8', '1e-5')"), "WithNumberLimits maxDigits blocks wide scale spread");
        ctx.AssertThrows<StarlarkEvalException>(() => numEnv.EvalRaw("stdx.dec_mul('100000', '1000000')"), "WithNumberLimits maxDigits blocks oversized product");
        ctx.AssertThrows<StarlarkEvalException>(() => numEnv.EvalRaw("stdx.format_number('1e20', 2)"), "WithNumberLimits maxDigits blocks huge string exponent");

        // 3. WithSourceLoader: virtual modules, caching, and load cycle detection
        var loadCount = 0;
        var srcEnv = new StarlarkEnvironment().WithSourceLoader(name =>
        {
            if (name == "util.star")
            {
                loadCount++;
                return "VAL = 42";
            }
            if (name == "a.star") return "load('b.star', 'B')\nA = B";
            if (name == "b.star") return "load('a.star', 'A')\nB = A";
            return null;
        });

        var loadRes = srcEnv.Execute("load('util.star', 'VAL')\nload('util.star', x = 'VAL')\nout = VAL + x");
        ctx.AssertEqual(84, loadRes.Get<int>("out"), "WithSourceLoader imports symbols");
        ctx.AssertEqual(1, loadCount, "WithSourceLoader caches module per execution");
        ctx.AssertThrows<StarlarkEvalException>(() => srcEnv.Execute("load('a.star', 'A')"), "WithSourceLoader detects load cycle");

        // 4. WithDirectoryLoader: valid load, path traversal blocked, subdirectory toggle
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sharpstarlark_test_" + Guid.NewGuid().ToString("N"));
        var subDir = System.IO.Path.Combine(tempDir, "sub");
        System.IO.Directory.CreateDirectory(subDir);
        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "m.star"), "M = 10");
            System.IO.File.WriteAllText(System.IO.Path.Combine(subDir, "n.star"), "N = 20");

            var dirEnv = new StarlarkEnvironment().WithDirectoryLoader(tempDir, allowSubdirectories: true);
            var dirRes = dirEnv.Execute("load('m.star', 'M')\nload('sub/n.star', 'N')\ntotal = M + N");
            ctx.AssertEqual(30, dirRes.Get<int>("total"), "WithDirectoryLoader loads root and subdirectory files");
            ctx.AssertThrows<StarlarkEvalException>(() => dirEnv.Execute("load('../escape.star', 'X')"), "WithDirectoryLoader blocks path traversal");

            var flatDirEnv = new StarlarkEnvironment().WithDirectoryLoader(tempDir, allowSubdirectories: false);
            ctx.AssertThrows<StarlarkEvalException>(() => flatDirEnv.Execute("load('sub/n.star', 'N')"), "WithDirectoryLoader respects allowSubdirectories=false");
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, recursive: true);
        }

        // 5. StarlarkExecutionResult Call<T>, TryGet<T>, and WithStruct
        var hostRes = new StarlarkEnvironment()
            .WithStruct("cfg", new Dictionary<string, object?> { ["rate"] = 3 })
            .Execute("def compute():\n    return cfg.rate * 10\nanswer = compute()");
        ctx.AssertEqual(30, hostRes.Call<int>("compute"), "StarlarkExecutionResult.Call<T>");
        ctx.AssertTrue(hostRes.TryGet<int>("answer", out var ans) && ans == 30, "StarlarkExecutionResult.TryGet<T> hit");
        ctx.AssertTrue(!hostRes.TryGet<int>("missing", out _), "StarlarkExecutionResult.TryGet<T> miss");
    }

    private static void TestTreeWalkerStructAndRepl(TestContext ctx)
    {
        // 1. Nested list & dict comprehensions (exercises readonly struct TreeWalkerContext.RunComprehensionClauses)
        var compEnv = new StarlarkEnvironment();
        var compRes = compEnv.Execute("""
            pairs = [(x, y) for x in range(4) if x % 2 == 0 for y in range(3) if y != x]
            lookup = {k: [i * i for i in range(k)] for k in range(1, 4)}
            def make_adder(base):
                return lambda delta: base + delta
            add10 = make_adder(10)
            summed = add10(7)
            """);

        ctx.AssertEqual("[(0, 1), (0, 2), (2, 0), (2, 1)]", compRes.GetRaw("pairs")!.ToString(),
            "Multi-clause list comprehension");
        ctx.AssertEqual("{1: [0], 2: [0, 1], 3: [0, 1, 4]}", compRes.GetRaw("lookup")!.ToString(),
            "Nested dict/list comprehension");
        ctx.AssertEqual(17, compRes.Get<int>("summed"), "Closure capture under readonly struct TreeWalkerContext");

        // 2. Backtrace formatting on StarlarkRuntimeException
        var btEx = ctx.AssertThrows<StarlarkRuntimeException>(
            () => compEnv.Execute("def inner():\n    fail('boom')\ndef outer():\n    inner()\nouter()", "trace.star"),
            "StarlarkRuntimeException thrown on nested fail()");
        if (btEx is not null)
        {
            var bt = btEx.Backtrace();
            ctx.AssertTrue(
                bt.Contains("Traceback (most recent call last):") &&
                bt.Contains("in <toplevel>") &&
                bt.Contains("in outer") &&
                bt.Contains("in inner") &&
                bt.Contains("Error in fail: fail: boom"),
                "StarlarkRuntimeException.Backtrace() format");
        }

        // 3. REPL ExecReplChunk persists globals across chunks
        var replGlobals = new StringDict();
        var replThread = new StarlarkThread { Name = "repl" };
        var chunk1 = FileOptions.Default.Parse("repl", "x = 10\ndef inc(n):\n    return n + x\n");
        StarlarkEval.ExecReplChunk(chunk1, replThread, replGlobals);

        var chunk2 = FileOptions.Default.Parse("repl", "y = inc(5)\n");
        StarlarkEval.ExecReplChunk(chunk2, replThread, replGlobals);

        ctx.AssertEqual(15, StarlarkInt.AsInt32(replGlobals["y"]), "ExecReplChunk carries globals across chunks");
    }

    private static void TestAotAndWasmReadiness(TestContext ctx)
    {
        // 1. Reflection-free / trim- & AOT-clean hosting APIs
        var aotEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithStdx()
            .WithGlobalRaw("prefix", StarlarkString.Of("AOT"))
            .WithBuiltin("double_it", static (thread, b, args, kwargs) =>
            {
                var n = new ArgBox<int>();
                Unpack.PositionalArgs(b.Name, args, kwargs, 1, n);
                return StarlarkInt.Of(n.Value * 2);
            });

        var aotProg = aotEnv.Compile(
            """
            def format_row(n):
                return prefix + "-" + stdx.format_int(double_it(n), 4)
            out = format_row(row_id)
            """,
            filename: "aot.star",
            dynamicGlobals: ["row_id"]);

        var aotRes = aotProg.ExecuteRaw(new Dictionary<string, IStarlarkValue>
        {
            ["row_id"] = StarlarkInt.Of(21),
        });
        ctx.AssertEqual("AOT-0042", ((StarlarkString)aotRes.GetRaw("out")!).Value, "AOT-clean ExecuteRaw + GetRaw");
        ctx.AssertEqual("AOT-0042", aotRes.Get("out"), "AOT-clean ExecutionResult.Get");
        ctx.AssertEqual(
            "AOT-0014",
            ((StarlarkString)aotRes.CallRaw("format_row", StarlarkTuple.Of(StarlarkInt.Of(7)))).Value,
            "AOT-clean CallRaw");

        var aotExpr = aotEnv.CompileExpr("prefix + ':' + str(double_it(x))", dynamicGlobals: ["x"]);
        ctx.AssertEqual("AOT:10", ((StarlarkString)aotExpr.EvalRaw(
            new Dictionary<string, IStarlarkValue> { ["x"] = StarlarkInt.Of(5) })).Value,
            "AOT-clean EvalRaw with raw overrides");

        // WithGlobalRaw rejects permissive StarlarkHostObject while exportOnly is enabled
        var permissiveHost = new StarlarkHostObject(new ChildHostObject(), exportOnly: false);
        ctx.AssertThrows<InvalidOperationException>(
            () => new StarlarkEnvironment().WithGlobalRaw("bad", permissiveHost),
            "WithGlobalRaw rejects permissive StarlarkHostObject under default exportOnly");

        // 2. AOT-safe collection & array marshaling fast paths (value types & nullables without MakeGenericType)
        var marshalEnv = new StarlarkEnvironment();
        var ints = marshalEnv.Eval<List<int>>("[1, 2, 3]");
        ctx.AssertTrue(ints.SequenceEqual([1, 2, 3]), "Marshal AOT fast path: List<int>");

        var decimals = marshalEnv.Eval<List<decimal>>("[1.5, 2, 3.25]");
        ctx.AssertTrue(decimals.SequenceEqual([1.5m, 2m, 3.25m]), "Marshal AOT fast path: List<decimal>");

        var nullableInts = marshalEnv.Eval<List<int?>>("[1, None, 3]");
        ctx.AssertTrue(nullableInts.SequenceEqual([1, null, 3]), "Marshal AOT fast path: List<int?>");

        var intArr = marshalEnv.Eval<int[]>("[10, 20, 30]");
        ctx.AssertTrue(intArr.SequenceEqual([10, 20, 30]), "Marshal AOT fast path: int[]");

        var decArr = marshalEnv.Eval<decimal[]>("[0.5, 2.5]");
        ctx.AssertTrue(decArr.SequenceEqual([0.5m, 2.5m]), "Marshal AOT fast path: decimal[]");

        var strIntDict = marshalEnv.Eval<Dictionary<string, int>>("{'a': 1, 'b': 2}");
        ctx.AssertTrue(strIntDict.Count == 2 && strIntDict["a"] == 1 && strIntDict["b"] == 2,
            "Marshal AOT fast path: Dictionary<string, int>");

        var intDecDict = marshalEnv.Eval<Dictionary<int, decimal>>("{1: 1.25, 2: 2.5}");
        ctx.AssertTrue(intDecDict.Count == 2 && intDecDict[1] == 1.25m && intDecDict[2] == 2.5m,
            "Marshal AOT fast path: Dictionary<int, decimal>");

        // 3. WASM-resilient custom TimeZoneInfo resolver (WithTimeZoneLoader)
        var marsTz = TimeZoneInfo.CreateCustomTimeZone("Mars/Olympus", TimeSpan.FromHours(3), "MOT", "MOT");
        var tzEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithTimeZoneLoader(id => id == "Mars/Olympus" ? marsTz : null);

        ctx.AssertTrue(tzEnv.Eval<bool>("time.is_valid_timezone('Mars/Olympus')"),
            "WithTimeZoneLoader recognizes custom timezone");
        ctx.AssertTrue(tzEnv.Eval<bool>("time.is_valid_timezone('UTC')"),
            "WithTimeZoneLoader still recognizes UTC");
        ctx.AssertTrue(!tzEnv.Eval<bool>("time.is_valid_timezone('America/New_York')"),
            "WithTimeZoneLoader blocks unprovided OS timezones");
        ctx.AssertEqual(12, tzEnv.Eval<int>("time.parse_time('2026-11-27T09:00:00Z').in_location('Mars/Olympus').hour"),
            "WithTimeZoneLoader applies custom offset in in_location()");
        ctx.AssertEqual(
            tzEnv.Eval<long>("time.parse_time('2026-11-27T09:00:00Z').unix"),
            tzEnv.Eval<long>("time.time(year = 2026, month = 11, day = 27, hour = 12, location = 'Mars/Olympus').unix"),
            "WithTimeZoneLoader applies custom offset in time.time()");
        ctx.AssertThrows<StarlarkEvalException>(
            () => tzEnv.EvalRaw("time.time(year = 2026, month = 1, day = 1, location = 'Unknown/Zone')"),
            "WithTimeZoneLoader rejects unknown timezone as StarlarkEvalException");

        var throwingTzEnv = new StarlarkEnvironment()
            .WithStandardLibraries(predeclareModules: true)
            .WithTimeZoneLoader(_ => throw new InvalidOperationException("tz boom"));
        ctx.AssertThrows<StarlarkEvalException>(
            () => throwingTzEnv.EvalRaw("time.is_valid_timezone('Any/Zone')"),
            "WithTimeZoneLoader wraps resolver exceptions as StarlarkEvalException");

        // 4. Explicit per-thread AST evaluation depth budget (WithMaxEvalDepth)
        var deepParens = new string('(', 40) + "1" + new string(')', 40);
        var tightEvalEnv = new StarlarkEnvironment().WithMaxEvalDepth(16);
        var okEvalEnv = new StarlarkEnvironment().WithMaxEvalDepth(64);

        var evalDepthEx = ctx.AssertThrows<StarlarkEvalException>(
            () => tightEvalEnv.EvalRaw(deepParens),
            "WithMaxEvalDepth(16) rejects 40-deep nested expression");
        if (evalDepthEx is not null)
        {
            ctx.AssertTrue(evalDepthEx.Message.Contains("Starlark stack overflow", StringComparison.Ordinal),
                $"WithMaxEvalDepth overflow message (got '{evalDepthEx.Message}')");
        }
        ctx.AssertEqual(1, okEvalEnv.Eval<int>(deepParens), "WithMaxEvalDepth(64) allows 40-deep nested expression");

        // Deep sequence unpacking trips MaxEvalDepth
        var unpackLhs = "a";
        IStarlarkValue nestedTuple = StarlarkInt.Of(42);
        for (var i = 0; i < 20; i++)
        {
            unpackLhs = $"({unpackLhs},)";
            nestedTuple = StarlarkTuple.Of(nestedTuple);
        }
        var unpackProg = tightEvalEnv.Compile($"{unpackLhs} = t", dynamicGlobals: ["t"]);
        ctx.AssertThrows<StarlarkEvalException>(
            () => unpackProg.ExecuteRaw(new Dictionary<string, IStarlarkValue> { ["t"] = nestedTuple }),
            "WithMaxEvalDepth(16) guards deep sequence unpacking");

        // Deep multi-clause comprehension trips MaxEvalDepth
        var manyClauses = "[x0 " + string.Join(' ', Enumerable.Range(0, 20).Select(i => $"for x{i} in [1]")) + "]";
        ctx.AssertThrows<StarlarkEvalException>(
            () => tightEvalEnv.EvalRaw(manyClauses),
            "WithMaxEvalDepth(16) guards deep multi-clause comprehensions");

        // Unwinding: after an eval-depth overflow, the same StarlarkThread remains reusable
        var reusableThread = new StarlarkThread { Name = "reuse", MaxEvalDepth = 16 };
        var compiledDeep = StarlarkEval.CompileExpr("deep.star", deepParens, static _ => false);
        var compiledShallow = StarlarkEval.CompileExpr("shallow.star", "1 + 2", static _ => false);
        ctx.AssertThrows<StarlarkEvalException>(
            () => StarlarkEval.EvalCompiledExpr(reusableThread, compiledDeep),
            "MaxEvalDepth trips on reusable thread");
        ctx.AssertEqual(3, StarlarkInt.AsInt32(StarlarkEval.EvalCompiledExpr(reusableThread, compiledShallow)),
            "StarlarkThread._evalDepth unwinds cleanly after overflow");
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static string ScanTokens(string src)
    {
        try
        {
            var sc = new Scanner("foo.star", src, keepComments: false);
            var parts = new List<string>();
            var val = default(TokenValue);
            while (true)
            {
                var tok = sc.NextToken(ref val);
                parts.Add(tok switch
                {
                    Token.EOF => "EOF",
                    Token.IDENT => val.Raw,
                    Token.INT => val.BigInt is not null ? val.BigInt.ToString() : val.Int.ToString(),
                    Token.FLOAT => val.Float.ToString("e6", System.Globalization.CultureInfo.InvariantCulture),
                    Token.STRING => QuoteUtil.Quote(val.String!),
                    Token.BYTES => QuoteUtil.QuoteBytes(val.Bytes!),
                    _ => tok.ToTokenString(),
                });
                if (tok == Token.EOF)
                    break;
            }
            return string.Join(' ', parts);
        }
        catch (SyntaxException ex)
        {
            return ex.Message;
        }
    }
}