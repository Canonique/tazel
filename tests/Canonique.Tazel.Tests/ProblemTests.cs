// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The places of problems, read from what tools print. The lines are those of the tools themselves.</summary>
public sealed class ProblemTests
{
    [Theory]
    // GCC, Clang and Zig
    [InlineData("a.cpp:2:33: error: 'y' was not declared in this scope", "error", "a.cpp", 2, 33, null, "'y' was not declared in this scope")]
    [InlineData("e.cpp:1:13: warning: unused variable 'u' [-Wunused-variable]", "warning", "e.cpp", 1, 13, "-Wunused-variable", "unused variable 'u'")]
    [InlineData("./b.h:3:18: note: in instantiation of 'f<int>' requested here", "note", "b.h", 3, 18, null, "in instantiation of 'f<int>' requested here")]
    [InlineData("d.c:1:10: fatal error: no.h: No such file or directory", "error", "d.c", 1, 10, null, "no.h: No such file or directory")]
    [InlineData("a.cpp:1:5: sorry, unimplemented: that", "error", "a.cpp", 1, 5, null, "that")]
    [InlineData(@"C:\src\a b.c:7:1: error: expected ';'", "error", @"C:\src\a b.c", 7, 1, null, "expected ';'")]
    [InlineData("z.zig:1:28: error: unused local constant", "error", "z.zig", 1, 28, null, "unused local constant")]
    // GNU as
    [InlineData("c.s:1: Error: no such instruction: `foo %eax'", "error", "c.s", 1, null, null, "no such instruction: `foo %eax'")]
    // MSVC, clang-cl and the linker of MSVC
    [InlineData("a.cpp(3): error C2065: 'y': undeclared identifier", "error", "a.cpp", 3, null, "C2065", "'y': undeclared identifier")]
    [InlineData(@"C:\src\a.cpp(3,9): warning C4101: 'u': unreferenced", "warning", @"C:\src\a.cpp", 3, 9, "C4101", "'u': unreferenced")]
    [InlineData("a.cpp(3,9): warning: unused variable 'u' [-Wunused-variable]", "warning", "a.cpp", 3, 9, "-Wunused-variable", "unused variable 'u'")]
    [InlineData("a.obj : error LNK2019: unresolved external symbol h", "error", null, null, null, "LNK2019", "unresolved external symbol h")]
    [InlineData("LINK : fatal error LNK1104: cannot open file 'x.lib'", "error", null, null, null, "LNK1104", "cannot open file 'x.lib'")]
    // GNU ld
    [InlineData("a.cpp:(.text+0x10): undefined reference to `h()'", "error", "a.cpp", null, null, null, "undefined reference to `h()'")]
    [InlineData("/src/a.cpp:3:(.text+0x10): undefined reference to `h()'", "error", "/src/a.cpp", 3, null, null, "undefined reference to `h()'")]
    [InlineData("/usr/bin/ld: b.o:b.cpp:1: multiple definition of `x()'; a.o:a.cpp:2: first defined here", "error", "b.cpp", 1, null, null,
        "multiple definition of `x()'; a.o:a.cpp:2: first defined here")]
    [InlineData("/usr/bin/ld: cannot find -lnope: No such file or directory", "error", null, null, null, null, "cannot find -lnope: No such file or directory")]
    // LLD, mold and the drivers of the compilers
    [InlineData("mold: error: duplicate symbol: b.o: a.o: x()", "error", null, null, null, null, "duplicate symbol: b.o: a.o: x()")]
    [InlineData("g++: error: unrecognized command-line option '--nope'", "error", null, null, null, null, "unrecognized command-line option '--nope'")]
    public void ReadsALineOfATool(string line, string severity, string? file, int? number, int? column, string? code, string message) =>
        Assert.Equal(new Problem(severity, message, file, number, column, code), Assert.Single(Problem.OfTool(line + "\r\n")));

    [Fact]
    public void ReadsTheProblemsAmongOtherLines()
    {
        var problems = Problem.OfTool("""
            In file included from a.cpp:1:
            b.h: In instantiation of 'void f(T) [with T = int]':
            b.h:3:19:   required from here
                3 | inline void g(){ f(1); }
                  |                  ~^~~
            b.h:2:34: error: request for member 'foo' in 't'
                2 | template<class T> void f(T t){ t.foo(); }
            compilation terminated.
            2 warnings generated.
            c.s: Assembler messages:
            /usr/bin/ld: a.o: in function `main':
            ld.lld: error: undefined symbol: h()
            >>> referenced by a.cpp:3 (src/a.cpp:3)
            >>>               a.o:(main)
            ld.lld: error: duplicate symbol: x()
            >>> defined at a.cpp
            >>>            a.o:(x())
            >>> defined at b.cpp
            collect2: error: ld returned 1 exit status
            clang++: error: linker command failed with exit code 1 (use -v to see invocation)
            """);
        Assert.Equal(
            [new("error", "request for member 'foo' in 't'", "b.h", 2, 34), new("error", "undefined symbol: h()", "src/a.cpp", 3),
                new("error", "duplicate symbol: x()", "a.cpp")], problems);
        Assert.Empty(Problem.OfTool(">>> defined at a.cpp\n"));
    }

    [Fact]
    public void ReadsThroughColoursAndLinks() =>
        Assert.Equal(new Problem("warning", "unused variable 'u'", "e.cpp", 1, 13, "-Wunused-variable"), Assert.Single(Problem.OfTool(
            "\u001b[01m\u001b[Ke.cpp:1:13:\u001b[m\u001b[K \u001b[01;35m\u001b[Kwarning: \u001b[m\u001b[Kunused variable 'u' " +
            "[\u001b]8;;https://gcc.gnu.org/x\u0007-Wunused-variable\u001b]8;;\u0007]\n")));

    [Fact]
    public void ReadsEachPlaceOfAProjectFile()
    {
        Assert.Equal(
            [new("error", "; expected", "BUILD.csx", 3, 9, "CS1002"), new("error", "no such name\nDepends takes labels", "lib/BUILD.csx", 4, 1, "CS0103")],
            Problem.OfProject("BUILD.csx:3:9: CS1002: ; expected\nlib/BUILD.csx:4:1: CS0103: no such name\n\nDepends takes labels"));
        Assert.Equal(new Problem("error", "InvalidOperationException: x", "lib/BUILD.csx", 2),
            Assert.Single(Problem.OfProject("lib/BUILD.csx: 2: InvalidOperationException: x")));
        Assert.Equal(new Problem("error", "//:a is not declared", "BUILD.csx", 2), Assert.Single(Problem.OfProject("BUILD.csx:2: //:a is not declared")));
        Assert.Equal(new Problem("error", "sets no name", "MODULE.csx"), Assert.Single(Problem.OfProject("MODULE.csx: sets no name")));
        Assert.Empty(Problem.OfProject("no package //nope\nsee MODULE.csx: there"));
    }

    [Theory]
    [InlineData(nameof(MessageFormat.Jsonl))]
    [InlineData(nameof(MessageFormat.Xml))]
    public void AProblemWithoutAPlaceOrACodeLeavesThemOut(string format)
    {
        var written = new System.IO.StringWriter();
        using (var reporter = new Reporter(Enum.Parse<MessageFormat>(format), written, When.Never, quiet: false, When.Never))
        {
            reporter.ActionFailed("Linking app", ["cc"], "/usr/bin/ld: cannot find -lnope: No such file or directory\n", "//:app");
            reporter.ProjectError("E0500", "BUILD.csx:2: //:a is not declared");
        }

        var output = written.ToString();
        if (format == nameof(MessageFormat.Xml))
        {
            var found = System.Xml.Linq.XDocument.Parse(output).Root!.Elements("diagnostic").ToList();
            Assert.Equal(["severity", "message", "target"], found[0].Elements().Select(field => field.Name.LocalName));
            Assert.Equal(["severity", "code", "message", "file", "line"], found[1].Elements().Select(field => field.Name.LocalName));
            return;
        }

        var problems = Of(output, "diagnostic");
        Assert.Equal(["kind", "severity", "message", "target"], problems[0].EnumerateObject().Select(field => field.Name));
        Assert.Equal(["kind", "severity", "code", "message", "file", "line"], problems[1].EnumerateObject().Select(field => field.Name));
        Assert.Equal("E0500", problems[1].GetProperty("code").GetString());
    }

    private static JsonElement[] Of(string output, string kind) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement)
            .Where(message => message.GetProperty("kind").GetString() == kind)];

    [Fact]
    public async Task ProgramsGetEachProblemWithItsTarget()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("cc") is null, "no C compiler on PATH");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("lib/BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("wrong", new() { Sources = ["wrong.c"] });
                """)
            .Write("lib/wrong.c", "int f(void)\n{\n    return nothing;\n}\n");

        var (status, output) = await module.TazelAsync(".", "--message-format=jsonl", "build", "//lib:wrong");
        Assert.Equal(1, status);
        var problem = Of(output, "diagnostic").First();
        Assert.Equal(("error", "//lib:wrong", 3), (problem.GetProperty("severity").GetString(), problem.GetProperty("target").GetString(),
            problem.GetProperty("line").GetInt32()));
        Assert.Equal("lib/wrong.c", problem.GetProperty("file").GetString()!.Replace('\\', '/'));
        var failed = Of(output, "action-failed").Single();
        Assert.Equal("//lib:wrong", failed.GetProperty("target").GetString());
        Assert.Contains("nothing", failed.GetProperty("output").GetString(), StringComparison.Ordinal);

        // A plain log has the text of the compiler, and not the same again.
        (_, output) = await module.TazelAsync(".", "--message-format=script-friendly-stdio", "build", "//lib:wrong");
        Assert.DoesNotContain("error[]", output, StringComparison.Ordinal);
        Assert.DoesNotContain("error[-", output, StringComparison.Ordinal);

        module.Write("lib/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nint a = nope;\nint b = neither;\n");
        (status, output) = await module.TazelAsync(".", "--message-format=jsonl", "build", "//lib:wrong");
        Assert.Equal(1, status);
        Assert.Equal([("CS0103", 2, 9), ("CS0103", 3, 9)], Of(output, "diagnostic").Select(found =>
            (found.GetProperty("code").GetString()!, found.GetProperty("line").GetInt32(), found.GetProperty("column").GetInt32())));
        Assert.Equal("E0500", Of(output, "error").Single().GetProperty("code").GetString());
    }
}
