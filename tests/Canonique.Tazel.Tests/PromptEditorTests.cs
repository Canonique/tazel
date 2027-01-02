// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Prompt;
using Spectre.Console;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The line editor of <c>tazel prompt</c>: its keys, its history, its completion and what it draws.</summary>
public sealed class PromptEditorTests : IDisposable
{
    private readonly TemporaryModule _module = new();
    private readonly StringWriter _screen = new();
    private readonly List<bool> _editing = [];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string HistoryFile => Path.Combine(_module.Root, "User", "prompt_history");

    public void Dispose()
    {
        _module.Dispose();
        _screen.Dispose();
    }

    private PromptEditor Editor(IAnsiConsoleInput keys, int width = 80, int height = 24) =>
        new(keys, _screen, () => (width, height), new PromptHistory(HistoryFile), _editing.Add);

    private async Task<string?> TypeAsync(string keys) =>
        await Editor(new Keyboard(keys)).NextAsync("> ", _module.Root, Cancel);

    [Theory]
    [InlineData("build\r", "build")]
    [InlineData("  \r", "  ")]
    [InlineData("biuld\e[D\e[D\e[D\u007f\e[Ci\e[3~\r", "buid")]
    [InlineData("uild\u0001b\u0005 x\r", "build x")]
    [InlineData("a\e[13;2ub\nc\e[27;2;13~d\r", "a\nb\nc\nd")]
    [InlineData("a && \rb\r", "a && b")]
    [InlineData("a | b\r\u007f\u007f\u007f\u007f\r", "a")]
    [InlineData("abc\u0003d\r", "d")]
    [InlineData("abc\e[99;5ud\r", "d")]
    [InlineData("ab\e[D\u0004\r", "a")]
    [InlineData("a\e[13;3u", "a")]
    [InlineData("a\e\r", "a")]
    [InlineData("\e[200~a\r b\u0007\e[201~c\r", "a\n bc")]
    [InlineData("a😀e\u0301\u007f\u007fb\r", "ab")]
    [InlineData("😀b\e[D\e[D\e[3~\r", "b")]
    [InlineData("a\eb\e[27u\e[<0;1;1M\e[1;129Dc\r", "ca")]
    [InlineData("a\e[1;129H1\e[1;129F2\e[1;129D\e[1;129C\e[9;2u\e[127;2u\e[3;129~\r", "1a")]
    [InlineData("ab\e[106;5uc\e[100;5u\r", "ab\nc")]
    [InlineData("abc\nd\e[Ax\e[By\r", "axbc\ndy")]
    [InlineData("a\nbcd\e[A\e[B\e[H1\r", "a\n1bcd")]
    [InlineData("@\\\u0002\r", "@\\")]
    [InlineData("b\e[1;129Da\e[1;129B\e[1;129A\e[1;1Zc\r", "acb")]
    [InlineData("a\nb\e[1;129Ac\e[1;129Bd\r", "ac\nbd")]
    [InlineData("a\e[106ub\e[99uc\e[100ud\e[13;5u", "abcd")]
    [InlineData("a\e[97;5u\e[;u\e[13u", "a")]
    [InlineData("a\u001fb\r", "a\nb")]
    public async Task TakesTheKeysOfATerminal(string keys, string expected)
    {
        Assert.Equal(expected, await TypeAsync(keys));
        Assert.Equal([true, false], _editing);
        Assert.StartsWith(PromptKeys.On, _screen.ToString(), StringComparison.Ordinal);
        Assert.EndsWith(PromptKeys.Off + "\r\n", _screen.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\u0004")]
    [InlineData("\e[100;5u")]
    [InlineData("abc")]
    [InlineData("a\e")]
    [InlineData("a\e[")]
    [InlineData("a\e[13;2")]
    [InlineData("a\e[200~pasted without an end")]
    public async Task EndsWithCtrlDOrTheInput(string keys)
    {
        Assert.Null(await TypeAsync(keys));
    }

    [Fact]
    public async Task SaysWhatIsMissingAndHowToLeave()
    {
        Assert.Null(await TypeAsync("\u0003build 'a\r"));
        Assert.Contains(":quit or Ctrl+D leaves", _screen.ToString(), StringComparison.Ordinal);
        Assert.Contains("a closing ' is missing", _screen.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GoesThroughTheHistoryAndKeepsWhatWasBegun()
    {
        var editor = Editor(new Keyboard("one\rtwo\nlines\rtwo\nlines\r\e[A\r dr\e[A\e[A\e[A\e[A\e[B\e[B\e[B\e[Baft\r\e[A\e[A\u0003\e[A\r"));
        string?[] expected = ["one", "two\nlines", "two\nlines", "two\nlines", " draft", " draft"];
        foreach (var entry in expected)
        {
            Assert.Equal(entry, await editor.NextAsync("> ", _module.Root, Cancel));
        }

        // The same entry twice is one; a new line is written as \n.
        Assert.Equal(["one", @"two\nlines", " draft"], await File.ReadAllLinesAsync(HistoryFile, Cancel));
        Assert.Equal("two\nlines", await Editor(new Keyboard("\e[A\e[A\r")).NextAsync("> ", _module.Root, Cancel));
    }

    [Fact]
    public async Task TheHistoryIsPrivateAndHasAnEnd()
    {
        var history = new PromptHistory(HistoryFile);
        string[] secret = ["build --remote-header 'x: y'", "build --remote-cache-header=a:b", "exec 'curl -H \"Authorization: z\"'", "exec 'TOKEN=1 x'", "exec 'x \"password\": \"y\"'"];
        foreach (var entry in (string[])[@"build C:\new", .. secret, "ferme worker --token-file x", " "])
        {
            history.Add(entry);
        }

        Assert.Equal([@"build C:\\new", "ferme worker --token-file x"], await File.ReadAllLinesAsync(HistoryFile, Cancel));
        Assert.Equal(secret[^1], Older(3));
        Assert.Equal(@"build C:\new", new PromptHistory(HistoryFile) is var again ? Back(again, 2) : null);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(HistoryFile));
        }

        await File.WriteAllLinesAsync(HistoryFile, Enumerable.Range(0, PromptHistory.Limit + 5).Select(number => $"build {number}"), Cancel);
        Assert.Equal("build 5", Back(new PromptHistory(HistoryFile), PromptHistory.Limit + 3));
        Assert.Equal(PromptHistory.Limit, (await File.ReadAllLinesAsync(HistoryFile, Cancel)).Length);

        // Another program can have the file for itself.
        await using (new FileStream(HistoryFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(new PromptHistory(HistoryFile).Older(""));
        }

        // A directory in the place of the file, or a file in the place of its directory, costs the history and nothing else.
        new PromptHistory(_module.Root).Add("build");
        new PromptHistory(Path.Combine(HistoryFile, "x")).Add("build");
        Assert.EndsWith(Path.Combine("User", "prompt_history"), PromptHistory.UserFilePath(), StringComparison.Ordinal);

        string? Older(int times) => Back(history, times - 1);

        static string? Back(PromptHistory some, int times)
        {
            some.Begin();
            string? entry = null;
            for (var i = 0; i < times && some.Older("") is { } older; i++)
            {
                entry = older;
            }

            return entry;
        }
    }

    [Theory]
    [InlineData("bui", "build ")]
    [InlineData("build && tes", "build && test ")]
    [InlineData(":q", ":quit ")]
    [InlineData("build --mod", "build --mode ")]
    [InlineData("build --mode r", "build --mode release ")]
    [InlineData("build --mode=r", "build --mode=release ")]
    [InlineData("--color nev", "--color never ")]
    [InlineData("--color never bui", "--color never build ")]
    [InlineData("log what-r", "log what-ran ")]
    [InlineData("help bui", "help build ")]
    [InlineData("shell-completion z", "shell-completion zsh ")]
    [InlineData("doc cl", "doc cli ")]
    [InlineData("cache keygen --algorithm=ec", "cache keygen --algorithm=ecdsa-p384 ")]
    [InlineData("build > lo", "build > log.txt ")]
    [InlineData("build --output-base=lo", "build --output-base=log.txt ")]
    [InlineData("ide script-options lo", "ide script-options log.txt ")]
    [InlineData(":cd ap", ":cd app/")]
    [InlineData(":cd app/i", ":cd app/inner/")]
    [InlineData(":cd my", ":cd \"my files/")]
    [InlineData("exec 'my files/a", "exec 'my files/a b.txt' ")]
    [InlineData("build > my\" fi", "build > \"my files/")]
    [InlineData(":cd .h", ":cd .hidden/")]
    [InlineData(":cd lo", ":cd lo")]
    [InlineData(":cd no/where", ":cd no/where")]
    [InlineData(":pwd a", ":pwd a")]
    [InlineData("build # com", "build # com")]
    [InlineData("build | l", "build | l")]
    [InlineData("zzz", "zzz")]
    public void TabCompletesFromTheModelOfTheCommandLineAndPaths(string text, string expected)
    {
        foreach (var directory in new[] { "app/inner", "my files", ".hidden" })
        {
            Directory.CreateDirectory(Path.Combine(_module.Root, directory));
        }

        _module.Write("log.txt", "").Write("my files/a b.txt", "");
        var completion = PromptCompletion.Of(text, text.Length, _module.Root);
        Assert.Equal(expected, completion.Text);
        Assert.Equal(expected.Length, completion.At);
        Assert.Empty(completion.Choices);
    }

    [Fact]
    public void TabKnowsTheHomeAndTheChoicesOfAnEmptyWord()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = Directory.Exists(home) ? Directory.GetDirectories(home).Select(Path.GetFileName).Where(name => name![0] != '.').ToList() : [];
        var completion = PromptCompletion.Of(":cd ~/", 6, _module.Root);
        Assert.Equal(folders.Count == 1 ? 0 : folders.Count, completion.Choices.Count);

        _module.Write("one.txt", "").Write(".two", "");
        Assert.Equal("fetch one.txt ", PromptCompletion.Of("fetch ", 6, _module.Root).Text);
        Assert.Equal(":cd app/ more", PromptCompletion.Of(":cd app/ more", 13, _module.Root).Text);
    }

    [Fact]
    public async Task TabShowsTheChoicesAndCompletesInTheMiddle()
    {
        var middle = PromptCompletion.Of("bui //app", 3, _module.Root);
        Assert.Equal(("build //app", 5), (middle.Text, middle.At));
        var some = PromptCompletion.Of("log w", 5, _module.Root);
        Assert.Equal(("log w", 5), (some.Text, some.At));
        Assert.Equal(["what-failed", "what-ran", "what-up", "why", "workspace"], some.Choices);
        Assert.Equal("log wh", PromptCompletion.Of("log wh", 6, _module.Root).Text);
        Assert.DoesNotContain("prompt", PromptCompletion.Of("", 0, _module.Root).Choices);
        Assert.Equal("", PromptCompletion.Of("", 0, _module.Root).Text);

        Assert.Equal("version", await TypeAsync("log w\t\u0003\t\u0003ver\t\u007f\r"));
        Assert.Contains("what-failed  what-ran", _screen.ToString(), StringComparison.Ordinal);
        Assert.Contains("rows more", _screen.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheScriptsOfferTheSameSubcommands()
    {
        var bash = ShellCompletion.Generate(ShellKind.Bash);
        foreach (var (command, words) in ShellCompletion.Subcommands)
        {
            Assert.Contains(command, CommandLine.Commands);
            Assert.Contains(string.Join(' ', words), bash, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LaysTheEntryOutInRowsThatFit()
    {
        // No row is wider than asked, and the cursor is where the next letter goes.
        var (rows, row, column) = PromptEditor.Layout("dir> ", "build one\n\ttwo", 9, 10);
        Assert.Equal(["dir> build", " one", "...  two"], rows);
        Assert.Equal((1, 4), (row, column));
        (rows, row, column) = PromptEditor.Layout("> ", "漢字漢字", 2, 7);
        Assert.Equal(["> 漢字", "漢字"], rows);
        Assert.Equal((0, 6), (row, column));
        (_, row, column) = PromptEditor.Layout("> ", "", 0, 7);
        Assert.Equal((0, 2), (row, column));
    }

    [Fact]
    public async Task ATerminalCanBeNarrowAndTheSignEmpty()
    {
        var editor = Editor(new Keyboard("漢\e[H\r"), width: 1);
        // Ctrl+C is a key here, so the signal changes nothing.
        editor.Interrupt();
        Assert.Equal("漢", await editor.NextAsync("", _module.Root, Cancel));
        Assert.Contains("\r\e[J漢\r", _screen.ToString(), StringComparison.Ordinal);
        Assert.Equal(["漢", "字"], PromptEditor.Layout("", "漢字", 0, 1).Rows);
    }

    [Fact]
    public async Task ALongEntryShowsThePartAroundTheCursor()
    {
        var editor = Editor(new Keyboard("a\nb\nc\nd\ne\e[A\r"), width: 20, height: 4);
        Assert.Equal("a\nb\nc\nd\ne", await editor.NextAsync("> ", _module.Root, Cancel));
        // Three rows fit, and the last key before Enter has gone one row up.
        Assert.Contains("\r\e[J... c\r\n... d\r\n... e", _screen.ToString(), StringComparison.Ordinal);
        Assert.Contains("\r\e[J... b\r\n... c\r\n... d", _screen.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Gives the letters of a text as .NET gives those of a terminal: the sequences it knows are keys, the others letters.</summary>
    private sealed class Keyboard(string text) : IAnsiConsoleInput
    {
        private static readonly (string Written, ConsoleKeyInfo Key)[] Known =
        [
            ("\e[A", new('\0', ConsoleKey.UpArrow, false, false, false)),
            ("\e[B", new('\0', ConsoleKey.DownArrow, false, false, false)),
            ("\e[C", new('\0', ConsoleKey.RightArrow, false, false, false)),
            ("\e[D", new('\0', ConsoleKey.LeftArrow, false, false, false)),
            ("\e[H", new('\0', ConsoleKey.Home, false, false, false)),
            ("\e[F", new('\0', ConsoleKey.End, false, false, false)),
            ("\e[3~", new('\0', ConsoleKey.Delete, false, false, false)),
            ("\e\r", new('\r', ConsoleKey.Enter, false, true, false)),
            ("\eb", new('b', ConsoleKey.B, false, true, false)),
            ("\r", new('\r', ConsoleKey.Enter, false, false, false)),
            ("\n", new('\n', ConsoleKey.Enter, false, false, true)),
            ("\t", new('\t', ConsoleKey.Tab, false, false, false)),
            ("\u007f", new('\u007f', ConsoleKey.Backspace, false, false, false)),
            ("\u0001", new('\0', ConsoleKey.Home, false, false, false)),
            ("\u0005", new('\0', ConsoleKey.End, false, false, false)),
            ("\u001f", new('\n', ConsoleKey.J, false, false, true)),
            ("\u0002", new('\u0002', ConsoleKey.B, false, false, true)),
            ("\u0003", new('\u0003', ConsoleKey.C, false, false, true)),
            ("\u0004", new('\u0004', ConsoleKey.D, false, false, true)),
            ("@", new('@', ConsoleKey.Q, false, true, true)),
        ];

        private int _at;

        public bool IsKeyAvailable() => _at < text.Length;

        public ConsoleKeyInfo? ReadKey(bool intercept)
        {
            if (!IsKeyAvailable())
            {
                return null;
            }

            foreach (var (written, key) in Known)
            {
                if (string.CompareOrdinal(text, _at, written, 0, written.Length) == 0)
                {
                    _at += written.Length;
                    return key;
                }
            }

            return new ConsoleKeyInfo(text[_at++], ConsoleKey.None, false, false, false);
        }

        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) => Task.FromResult(ReadKey(intercept));
    }
}
