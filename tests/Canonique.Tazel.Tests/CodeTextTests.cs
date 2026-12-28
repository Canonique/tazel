// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Which edits of a file change what a compiler makes of it, and that a build compiles only for those.</summary>
[Collection("environment")]
public sealed class CodeTextTests : IDisposable
{
    private const string Header = """
        #pragma once
        #include <cassert>
        // one
        /* two
           lines */
        inline int f(int a) { assert(a); return a + __LINE__; } // three
        template <class T> struct S { T v; int g() { auto l = [this] { return int(v) + __LINE__; }; return l(); } };
        const char* const text = "// no comment"; /* four */ const char quote = '"'; // five

        """;

    private readonly TemporaryModule _module = new();

    public void Dispose() => _module.Dispose();

    [Theory]
    [InlineData("int a; // one\n", "int a; // another, longer\n")]
    [InlineData("int a; // one\n", "int a;\n")]
    [InlineData("int a;\n", "int a;\n\n// new at the end\n/* and\n more */\n")]
    [InlineData("/* one */ int a;\n", "/* two */ int a;\n")]
    [InlineData("/* a\n b */\nint a;\n", "// a\n\nint a;\n")]
    [InlineData("int a;   \nint b;\n", "int a;\nint b;\t\n")]
    [InlineData("int a;\r\nint b; // one\r\n", "int a;\nint b;\n")]
    [InlineData("#include <a/b.h> // one\n", "#include <a/b.h>\n")]
    [InlineData("int a = 1'000'000; // it's\n", "int a = 1'000'000; // \"\n")]
    [InlineData("auto s = R\"(// text)\"; // one\n", "auto s = R\"(// text)\"; // two\n")]
    [InlineData("auto s = \"a \\\" // b\"; // one\n", "auto s = \"a \\\" // b\";\n")]
    [InlineData("char c = '\\''; // one\n", "char c = '\\'';\n")]
    [InlineData("int a = b / c; // one\n", "int a = b / c; // “two” — ünlü\n")]
    [InlineData("int a; // one", "int a; // two")]
    [InlineData("// one\n", "\n\n\n")]
    [InlineData("#include \"a.h\" /* one */\n", "#include \"a.h\" // <two>\n")]
    [InlineData("#include HEADER // one\n", "#include HEADER\n")]
    [InlineData("auto s = R\"x(a)x\"; // one\n", "auto s = R\"x(a)x\";\n")]
    [InlineData("int VAR = 1; // one\n", "int VAR = 1;\n")]
    [InlineData("#define A 1 \\\n  + 2 // one\n", "#define A 1 \\\n  + 2\n")]
    [InlineData("auto s = \"a\\\n// b\"; // one\n", "auto s = \"a\\\n// b\";\n")]
    [InlineData("#define A 1 /* a\n b */\nint a;\n", "#define A 1\n\nint a;\n")]
    [InlineData("/* a\n b */ #define A 1\n", "/* c\n d */ #define A 1\n")]
    [InlineData("/*\n*/ int a;\n", "\n   int a;\n")]
    [InlineData("int b;\n/*\n*/ int a;", "int b;\n\n   int a;")]
    public void CommentsAndSpacesAtTheEndOfALineAreNoCode(string one, string other) => Assert.Equal(CodeOf(one), CodeOf(other));

    [Theory]
    [InlineData("int a; // one\n", "int b; // one\n")]
    [InlineData("int a;\n", "// new\nint a;\n")]
    [InlineData("/* one */ int a;\n", "/* longer */ int a;\n")]
    [InlineData("int a;\n", "int  a;\n")]
    [InlineData("auto s = \"// one\";\n", "auto s = \"// two\";\n")]
    [InlineData("auto s = R\"(/* one */)\";\n", "auto s = R\"(/* two */)\";\n")]
    [InlineData("int a;\n", "int a;")]
    [InlineData("case 1: f(); // fall through\n", "case 1: f(); // done\n")]
    [InlineData("int a; // one\n", "int a; // one /* two\n")]
    [InlineData("int a; // one\n", "int a; // \u202Eone\n")]
    [InlineData("int a; // one\n", "int a; // \u061Cone\n")]
    [InlineData("int a; // one\n", "int a; // \u200Eone\n")]
    [InlineData("int R", "int L")]
    [InlineData("#include", "#embed")]
    [InlineData("\\\nint a;\n", "int a;\n")]
    [InlineData("int \\\n+ a;\n", "int \\\n- a;\n")]
    [InlineData("int a\\", "int a")]
    [InlineData("int a; // one\n", "int a; // \u2066one\n")]
    [InlineData("#define A \\ \n1\n", "#define A \\\n1\n")]
    [InlineData("#define A 1 /*\n*/ + 1\n", "#define A 1\n   + 1\n")]
    [InlineData("#define A \\\n/*\n*/ + 1\n", "#define A \\\n\n   + 1\n")]
    [InlineData("#define A /* a\n*/ /*\n*/ + 1\n", "#define A /* a\n*/\n   + 1\n")]
    [InlineData("#define A 1 /*\r\n*/ + 1\r\n", "#define A 1\r\n   + 1\r\n")]
    [InlineData("int a; /*\n*/ #define A 1\n", "int a;\n   #define A 1\n")]
    [InlineData("#define A 1 /*\n*/ + 1", "#define A 1\n   + 1")]
    [InlineData("/* fall\n*/ int a;\n", "\n   int a;\n")]
    public void WhatACompilerMaySeeIsCode(string one, string other) => Assert.NotEqual(CodeOf(one), CodeOf(other));

    [Theory]
    [InlineData("int a; // one \\\nint b;\n")]
    [InlineData("int a; // one \\  \nint b;\n")]
    [InlineData("int a; /\\\n/ one\n")]
    [InlineData("int a; /* one *\\\n/ int b;\n")]
    [InlineData("int a; /* never closed\n")]
    [InlineData("#error don't\n")]
    [InlineData("auto s = \"never closed\n")]
    [InlineData("auto s = R\"(\n// text\n)\";\n")]
    [InlineData("auto s = R\"(a \" // b)\";\n")]
    [InlineData("auto s = R\"(a\\b)\";\n")]
    [InlineData("auto s = R\"ab\";\n")]
    [InlineData("auto s = u8R\"x(a)y\";\n")]
    [InlineData("auto s = R\"(never closed")]
    [InlineData("char c = 'a")]
    [InlineData("#include <a'b.h>\n")]
    [InlineData("int a; // one\r")]
    [InlineData("auto s = R\\\n\"(a)\";\n")]
    [InlineData("#include <a//b.h>\n")]
    [InlineData("#if __has_include(<a/*b.h>)\n#endif\n")]
    [InlineData("#include <never_closed // one\n")]
    [InlineData("#include /* one */ <a//b.h>\n")]
    [InlineData("#include /* one\n */ <a//b.h>\n")]
    [InlineData("#include \\\n<a//b.h>\n")]
    [InlineData("#em\\\nbed \"other.h\"\n")]
    [InlineData("#em\\ \r\n\\\nbed \"other.h\"\n")]
    [InlineData("int a; // ??/\nint b;\n")]
    [InlineData("auto s = __TIMESTAMP__;\n")]
    [InlineData("int a; // one\rint b;\n")]
    [InlineData("int a;\0\n")]
    public void ATextThatCompilersMayReadInTwoWaysIsComparedByItsBytes(string text) =>
        Assert.Null(CodeText.Of(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void SoIsAFileThatIsNotThere() => Assert.Null(new Digests().CodeOf(Path.Combine(_module.Root, "missing.h")));

    [Fact]
    public void SoIsATextOfAnotherEncoding() => Assert.Null(CodeText.Of([(byte)'/', (byte)'/', 0xE9, (byte)'\n']));

    [Theory]
    [InlineData("#embed \"other.h\"\n", true)]
    [InlineData("asm(\".incbin \\\"other.h\\\"\");\n", true)]
    [InlineData("__asm__(\".inc\" \"bin \\\"other.h\\\"\");\n", true)]
    [InlineData("const char* text = \".incbin\";\n", true)]
    [InlineData("#include \"other.h\"\n", false)]
    [InlineData("", false)]
    public void AFileThatTakesInBytesIsKnown(string text, bool readsBytes) =>
        Assert.Equal(readsBytes, CodeText.Of(Encoding.UTF8.GetBytes(text))!.Value.ReadsBytes);

    [Theory]
    [InlineData(false, true, "g++", "-O2")]
    [InlineData(false, true, "g++", "-g")]
    [InlineData(true, true, "clang++", "-O2")]
    [InlineData(true, false, "clang++", "-g")]
    [InlineData(true, false, "clang++", "-ggdb3")]
    [InlineData(true, true, "clang++", "-g", "-g0")]
    [InlineData(true, true, "clang++", "-g", "-gdwarf-4")]
    [InlineData(true, false, "clang++", "-gdwarf-4", "-gdwarf-5")]
    [InlineData(false, false, "g++", "--coverage")]
    [InlineData(true, false, "clang++", "-fprofile-instr-generate", "-fcoverage-mapping")]
    [InlineData(false, false, "g++", "-C")]
    [InlineData(false, false, "g++", "@options.txt")]
    public void OnlyACommandWhoseOutputDoesNotTellTheSourceLooksAtTheCode(bool isClang, bool enough, params string[] command) =>
        Assert.Equal(enough, CodeText.IsEnoughFor(command, isClang));

    [Fact]
    public void ACompilerIsGccByItsNameAndByTheFileBehindIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "links need no rights on Linux, and gcc is clang on macOS");
        _module.Write("clang-23", "");
        _module.Write("x86_64-linux-gnu-g++-15", "");
        Assert.False(IsGcc("g++", "clang-23"));
        Assert.True(IsGcc("gcc", "x86_64-linux-gnu-g++-15"));
        Assert.False(Planner.IsGcc(new Tool(Path.Combine(_module.Root, "clang-23"), [])));
        Assert.True(Planner.IsGcc(new Tool("/nowhere/riscv64-linux-gnu-gcc", [])));
        Assert.False(Planner.IsGcc(new Tool("/nowhere/cc", [])));

        bool IsGcc(string name, string target)
        {
            var link = Path.Combine(_module.Root, name);
            File.CreateSymbolicLink(link, Path.Combine(_module.Root, target));
            return Planner.IsGcc(new Tool(link, []));
        }
    }

    [Theory]
    [InlineData("g++", "-O2")]
    [InlineData("g++", "-g")]
    [InlineData("clang++", "-O2")]
    [InlineData("clang++", "-g -gdwarf-4")]
    public void RealCompilersWriteTheSameObjectForTheSameCode(string compiler, string flags)
    {
        Assert.SkipWhen(Host.Which(compiler) is null || !OperatingSystem.IsLinux(), $"no {compiler} here");
        Assert.True(CodeText.IsEnoughFor([compiler, .. flags.Split(' ')], compiler == "clang++"));
        _module.Write("a.cpp", "#include \"h.hpp\"\nint g() { S<int> s{3}; return s.g() + f(3); }\n");
        var (code, first) = Compiled(Header);

        string[] edits =
        [
            Header.Replace("// one", "// something else", StringComparison.Ordinal),
            Header.Replace("two\n   lines", "2\n", StringComparison.Ordinal),
            Header.Replace("// three", "", StringComparison.Ordinal).Replace("// five", "/* 5 */", StringComparison.Ordinal),
            Header + "\n\n// at the end\n",
        ];
        foreach (var edit in edits)
        {
            var (edited, second) = Compiled(edit);
            Assert.Equal(code, edited);
            Assert.True(first.AsSpan().SequenceEqual(second), edit);
        }

        // The assertion and __LINE__ see the line that is new.
        var (moved, third) = Compiled("// new\n" + Header);
        Assert.NotEqual(code, moved);
        Assert.False(first.AsSpan().SequenceEqual(third));

        (string Code, byte[] Object) Compiled(string header)
        {
            _module.Write("h.hpp", header);
            var start = new ProcessStartInfo(compiler, $"-std=c++17 {flags} -c a.cpp -o a.o") { WorkingDirectory = _module.Root };
            using var process = Process.Start(start)!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            return (CodeOf(header), File.ReadAllBytes(Path.Combine(_module.Root, "a.o")));
        }
    }

    [Fact]
    public async Task ABuildCompilesForCodeAndNotForComments()
    {
        Assert.SkipWhen((Host.Which("clang") ?? Host.Which("gcc")) is null || OperatingSystem.IsWindows(), "no C compiler on PATH");
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
        _module.Write("BUILD.csx", """
            using Canonique.Tazel.Dsl.Build.Prelude;
            CC.Executable("app", new() { Sources = ["main.c", "h.h"] });
            """);
        _module.Write("main.c", "#include \"h.h\"\nint main(void) { return VALUE; } // one\n");
        _module.Write("h.h", "#define VALUE 0 // one\n");
        await BuildAsync();
        var written = Written();

        _module.Write("h.h", "#define VALUE 0 // two, and longer\n// and more\n");
        _module.Write("main.c", "#include \"h.h\"\nint main(void) { return VALUE; }\n");
        await BuildAsync();
        Assert.Equal(written, Written());

        // What was left out must not hide the next real change.
        _module.Write("h.h", "#define VALUE 3 // two, and longer\n");
        await BuildAsync();
        Assert.NotEqual(written, Written());

        // Once a file takes another in as bytes, the comments of that one count.
        _module.Write("main.c", "#include \"h.h\"\nstatic const char* const embed = \"\";\nint main(void) { return VALUE + !embed; }\n");
        await ACommentCompilesAsync("three");

        // So it is when a file cannot be read for sure: it may do the same.
        _module.Write("main.c", "#include \"h.h\"\n#if 0\ndon't\n#endif\nint main(void) { return VALUE; }\n");
        await ACommentCompilesAsync("four");

        async Task ACommentCompilesAsync(string comment)
        {
            await BuildAsync();
            var before = Written();
            _module.Write("h.h", $"#define VALUE 3 // {comment}\n");
            await BuildAsync();
            Assert.NotEqual(before, Written());
        }

        async Task BuildAsync()
        {
            var (status, output) = await _module.TazelAsync(".", "build", "//:app", "--mode", "release");
            Assert.True(status == 0, output);
        }

        // Compiling writes the object anew, so its time moves.
        DateTime Written() => File.GetLastWriteTimeUtc(
            Directory.GetFiles(Path.Combine(_module.Root, ".tazel", "build"), "main.c.o", SearchOption.AllDirectories).Single());
    }

    private static string CodeOf(string text)
    {
        var code = CodeText.Of(Encoding.UTF8.GetBytes(text));
        Assert.NotNull(code);
        return code.Value.Digest;
    }
}
