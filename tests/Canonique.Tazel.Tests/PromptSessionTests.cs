// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Output;
using Canonique.Tazel.Prompt;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What <c>tazel prompt</c> does with its entries.</summary>
public sealed class PromptSessionTests : IDisposable
{
    private readonly TemporaryModule _module = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _errors = new();
    private readonly List<string> _ran = [];
    private PromptSession? _session;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _module.Dispose();
        _output.Dispose();
        _errors.Dispose();
    }

    private async Task<int> TypeAsync(string input, bool isShown = false, bool hidesPath = false)
    {
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, _errors, When.Never, quiet: false, When.Never);
        using var reader = new StringReader(input);
        _session = new PromptSession(reporter, new PromptLines(reader, isShown ? _output : null), _output, _module.Root, RunAsync) { HidesPath = hidesPath };
        return await (isShown ? _session.ConverseAsync(new Version(1, 2, 3, 4), Cancel) : _session.ReadAsync(Cancel));
    }

    // Commands are not run but noted, and fail as their names say.
    private Task<int> RunAsync(IReadOnlyList<string> words, PromptOutput output, string directory, CancellationToken cancel)
    {
        _ran.Add($"{Path.GetRelativePath(_module.Root, directory)}: {string.Join(' ', words)}");
        if (words[0] == "interrupted")
        {
            _session!.Interrupt();
        }

        return words[0] == "unstartable" ? throw new Win32Exception("no such program") : Task.FromResult(words[0] == "fail" ? 3 : 0);
    }

    [Theory]
    [InlineData("fail; build", 0, "fail", "build")]
    [InlineData("fail && build", 3, "fail")]
    [InlineData("fail && build || test", 0, "fail", "test")]
    [InlineData("build || test && clean", 0, "build", "clean")]
    [InlineData("build\nfail\nclean", 3, "build", "fail")]
    [InlineData("build &&\ntest", 0, "build", "test")]
    [InlineData("# nothing\n\nbuild", 0, "build")]
    [InlineData("build\n:quit\ntest", 0, "build")]
    [InlineData("build && :quit && test", 0, "build")]
    [InlineData("interrupted; build\ntest", 130, "interrupted")]
    [InlineData("unstartable || build", 0, "unstartable", "build")]
    public async Task EndsAtTheFirstEntryThatFails(string input, int status, params string[] ran)
    {
        Assert.Equal(status, await TypeAsync(input));
        Assert.Equal(Array.ConvertAll(ran, one => $".: {one}"), _ran);
        Assert.Empty(_output.ToString());
    }

    [Fact]
    public async Task APersonSeesTheDirectoryAndGoesOnAfterAFailure()
    {
        Directory.CreateDirectory(Path.Combine(_module.Root, "app"));
        Assert.Equal(0, await TypeAsync(":cd app\nfail\nbuild &&\ntest\nbuild > log\n:pwd", isShown: true));
        var root = _module.Root;
        var app = Path.Combine(root, "app");
        Assert.Equal(["app: fail", "app: build", "app: test", "app: build"], _ran);
        Assert.Equal($"""
            Tazel, version 1.2.3
            Copyright (c) 2026 Canonique

            {root}> {app}> 
            {app}> ... 

            {app}> 
            {app}> {app}

            {app}> 

            """.ReplaceLineEndings("\n"), _output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task ThePathCanBeHidden()
    {
        Assert.Equal(0, await TypeAsync(":quit\nbuild", isShown: true, hidesPath: true));
        Assert.EndsWith("\n> ", _output.ToString().ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task CtrlCBeginsANewLineAndForgetsAnUnfinishedEntry()
    {
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, _errors, When.Never, quiet: false, When.Never);
        using var reader = new InterruptingReader("build &&", "test", null);
        _session = new PromptSession(reporter, new PromptLines(reader, _output), _output, _module.Root, RunAsync) { HidesPath = true };
        reader.BeforeSecond = _session.Interrupt;
        Assert.Equal(0, await _session.ConverseAsync(new Version(1, 0, 0), Cancel));
        Assert.Equal([".: test"], _ran);
        Assert.Contains("> ... \n> ", _output.ToString().ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CtrlCEndsCommandsFromAPipe()
    {
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, _errors, When.Never, quiet: false, When.Never);
        using var reader = new InterruptingReader("build", null);
        _session = new PromptSession(reporter, new PromptLines(reader, null), _output, _module.Root, RunAsync);
        reader.BeforeSecond = _session.Interrupt;
        Assert.Equal(130, await _session.ReadAsync(Cancel));
        Assert.Equal([".: build"], _ran);
        Assert.Empty(_output.ToString());
    }

    [Theory]
    [InlineData(":cd", ":cd takes one directory")]
    [InlineData(":cd nowhere", "there is no directory nowhere")]
    [InlineData(":cd file.txt", "file.txt is no directory")]
    [InlineData(":cd ''", "there is no directory")]
    [InlineData(":pwd now", ":pwd takes nothing after it")]
    [InlineData(":ls", "the prompt has no :ls; its own commands are :cd, :pwd, :help and :quit")]
    [InlineData("tazel build", "without the word tazel")]
    [InlineData("--color never prompt", "this is the prompt already")]
    [InlineData("build | less", "the prompt has no |")]
    [InlineData("build &&", "&& needs a command after it")]
    [InlineData("build > no/such/file", "build did not run")]
    [InlineData("unstartable", "unstartable could not be started: no such program")]
    public async Task SaysWhyItDoesNotRun(string entry, string expected)
    {
        _module.Write("file.txt", "");
        Assert.NotEqual(0, await TypeAsync(entry));
        Assert.Contains(expected, _errors.ToString(), StringComparison.Ordinal);
        Assert.True(_ran.Count == 0 || entry == "unstartable");
    }

    [Fact]
    public async Task ItsOwnCommandsGoWhereTheyAreSentAndKnowTheHome()
    {
        var home = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Directory.CreateDirectory(Path.Combine(_module.Root, "~a"));
        Assert.Equal(0, await TypeAsync(":cd ~a && :pwd > ../here && :cd .. && :cd ~ && :pwd; :cd ~/. && :pwd; :help"));
        Assert.Equal(Path.Combine(_module.Root, "~a"), (await File.ReadAllTextAsync(Path.Combine(_module.Root, "here"), Cancel)).TrimEnd());
        var lines = _output.ToString().ReplaceLineEndings("\n");
        Assert.StartsWith($"{home}\n{home}\n", lines, StringComparison.Ordinal);
        Assert.Contains(":quit", lines, StringComparison.Ordinal);
    }

    [Fact]
    public void RedirectionsAreReadFromTheLeft()
    {
        var root = _module.Root;
        var file = new PromptSink(Path.Combine(root, "a"), IsErrors: false);
        var (output, errors) = PromptOutput.Plain;
        Assert.Equal(new PromptOutput(file, file), Open("x > a 2>&1"));
        Assert.Equal(new PromptOutput(file, output), Open("x 2>&1 > a"));
        Assert.Equal(new PromptOutput(errors, file), Open("x 1>&2 2> a"));
        Assert.Equal(new PromptOutput(file, file), Open("x &> a"));
        Assert.False(Open("x &> a").IsSeen);
        Assert.True(Open("x > a").IsSeen);
        Assert.EndsWith("\"$@\" 2>&1 >>\"$o\"", PromptProcess.Script(new PromptOutput(file, output)), StringComparison.Ordinal);
        Assert.EndsWith("\"$@\" 1>&2 2>>\"$e\"", PromptProcess.Script(new PromptOutput(errors, file)), StringComparison.Ordinal);
        Assert.EndsWith("\"$@\" >>\"$o\" 2>&1", PromptProcess.Script(new PromptOutput(file, file)), StringComparison.Ordinal);

        PromptOutput Open(string entry) => PromptOutput.Open(PromptLanguage.Parse(entry)[0].Redirections, root);
    }

    [Fact]
    public void ACommandIsRunByTheClientBesideIt()
    {
        var client = _module.Write(OperatingSystem.IsWindows() ? "tazel.exe" : "tazel", "");
        Assert.Equal([Path.Combine(client.Root, OperatingSystem.IsWindows() ? "tazel.exe" : "tazel")], PromptProcess.Itself("/x/tazel-net", _module.Root));
        Assert.Equal(["/x/tazel-net"], PromptProcess.Itself("/x/tazel-net", Path.Combine(_module.Root, "elsewhere")));
        Assert.Equal(["/x/dotnet", typeof(Program).Assembly.Location], PromptProcess.Itself("/x/dotnet", _module.Root));
    }

    [Fact]
    public async Task RefusesTheFormatsOfPrograms()
    {
        Assert.True(Assert.IsType<PromptCommand>(CommandLine.Parse(["prompt", "--nopath"])).HidesPath);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["prompt", "build"]));
        var (status, output) = await _module.TazelAsync(".", "--message-format=jsonl", "prompt");
        Assert.Equal(2, status);
        Assert.Contains("give --message-format to the commands in it", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunsTheCommandsOfARealTazel()
    {
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile).Write("app/old.txt", "kept\n");
        var order = OperatingSystem.IsWindows() ? "echo one& echo two>&2" : "echo one; echo two >&2; echo three; echo four >&2";
        var (output, errors, status) = await PipeAsync($"""
            version > version.txt && :cd app
            exec '{order}' &>> old.txt
            exec 'echo seen' 2>&1
            exec 'echo moved' 1>&2
            exec 'echo lost >&2' 2> errors.txt
            exec 'exit 7'
            version
            """);
        Assert.Equal(7, status);
        Assert.Equal("seen", output.Trim());
        Assert.Equal("moved", errors.Trim());
        Assert.StartsWith("tazel ", await File.ReadAllTextAsync(Path.Combine(_module.Root, "version.txt"), Cancel), StringComparison.Ordinal);
        Assert.Equal("lost", (await File.ReadAllTextAsync(Path.Combine(_module.Root, "app", "errors.txt"), Cancel)).Trim());
        var lines = (await File.ReadAllTextAsync(Path.Combine(_module.Root, "app", "old.txt"), Cancel)).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // Both streams are one file, so the order stays; on Windows each comes through a pipe of its own.
        string[] expected = OperatingSystem.IsWindows() ? ["kept", "one", "two"] : ["kept", "one", "two", "three", "four"];
        Assert.Equal(expected, OperatingSystem.IsWindows() ? [lines[0], .. Sorted(lines[1..])] : lines);

        static string[] Sorted(string[] some)
        {
            Array.Sort(some, StringComparer.Ordinal);
            return some;
        }
    }

    [Fact]
    public async Task ACommandWritesIntoItsFilesAndStopsWithThePrompt()
    {
        string[] tazel = ["dotnet", typeof(Program).Assembly.Location];
        var process = new PromptProcess(tazel, isInteractive: false);
        Assert.Equal(0, await process.RunAsync(["version"], PromptOutput.Open(PromptLanguage.Parse("x &> both")[0].Redirections, _module.Root), _module.Root, Cancel));
        Assert.StartsWith("tazel ", await File.ReadAllTextAsync(Path.Combine(_module.Root, "both"), Cancel), StringComparison.Ordinal);
        Assert.Equal(0, await process.RunAsync(["version"], PromptOutput.Open(PromptLanguage.Parse("x > one 2> two")[0].Redirections, _module.Root), _module.Root, Cancel));
        Assert.StartsWith("tazel ", await File.ReadAllTextAsync(Path.Combine(_module.Root, "one"), Cancel), StringComparison.Ordinal);
        Assert.Empty(await File.ReadAllTextAsync(Path.Combine(_module.Root, "two"), Cancel));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var wait = OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1 > nul" : "sleep 60";
        var running = process.RunAsync(["exec", wait], PromptOutput.Plain, _module.Root, stop.Token);
        stop.CancelAfter(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task WhatACommandWritesIsShownLineByLine()
    {
        var screen = new PromptScreen(_output);
        var process = new PromptProcess(["dotnet", typeof(Program).Assembly.Location], isInteractive: false)
        {
            Shown = new PromptShown(() => screen.For(2), new DaemonTerminal(true, 50, 20), IsBeside: true),
        };
        // The pipe ends at a terminal, so no line is longer than that is wide.
        Assert.Equal(2, await process.RunAsync(["biuld"], PromptOutput.Plain, _module.Root, Cancel));
        Assert.Contains("E0100", _output.ToString(), StringComparison.Ordinal);
        Assert.All(Plain(_output.ToString()), line => Assert.InRange(line.Length, 0, 50));

        // A program that is left behind does not hold the prompt, and does not see the variable of the prompt.
        _output.GetStringBuilder().Clear();
        if (!OperatingSystem.IsWindows())
        {
            var watch = Stopwatch.StartNew();
            Assert.Equal(0, await process.RunAsync(["exec", "sleep 30 & echo \"<$TAZEL_PROMPT_TERMINAL>\"; printf end"], PromptOutput.Plain, _module.Root, Cancel));
            Assert.Equal("<>\nend\n", _output.ToString());
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(25), watch.Elapsed.ToString());
        }

        // What goes into a file is not for a terminal.
        var both = PromptOutput.Open(PromptLanguage.Parse("x > said 2>&1")[0].Redirections, _module.Root);
        Assert.Equal(2, await process.RunAsync(["biuld"], both, _module.Root, Cancel));
        Assert.Contains(Plain(await File.ReadAllTextAsync(Path.Combine(_module.Root, "said"), Cancel)), line => line.Length > 50);

        static string[] Plain(string text) => System.Text.RegularExpressions.Regex.Replace(text, "\e\\[[0-9;]*m", "").ReplaceLineEndings("\n").Split('\n');
    }

    [Fact]
    public async Task CtrlCReachesACommandThatTheTerminalDoesNotReach()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "it reaches every program of the console there, this one included");
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, _errors, When.Never, quiet: false, When.Never);
        var screen = new PromptScreen(_output);
        var jobs = new PromptJobs(["dotnet", typeof(Program).Assembly.Location], screen, () => new DaemonTerminal(true, 80, 24),
            writer => new Reporter(MessageFormat.ScriptFriendlyStdio, writer, When.Never, quiet: false, When.Never));
        const string entry = "exec 'echo begun; sleep 60' && version";
        var job = new PromptJob(entry, PromptLanguage.Parse(entry), _module.Root);
        var running = jobs.StartAsync(job, 1, ownsTerminal: false, Cancel);
        while (!_output.ToString().Contains("begun", StringComparison.Ordinal))
        {
            await Task.Delay(50, Cancel);
        }

        job.Interrupt();
        jobs.Interrupt([job]);
        Assert.Equal(130, await running);
        Assert.DoesNotContain(".NET", _output.ToString(), StringComparison.Ordinal);

        // One that has ended gets nothing, and one that owns the terminal writes there itself.
        jobs.Interrupt([job]);
        const string owner = "version > version.txt; :pwd 1>&2";
        Assert.Equal(0, await jobs.StartAsync(new PromptJob(owner, PromptLanguage.Parse(owner), _module.Root), 1, ownsTerminal: true, Cancel));
        Assert.StartsWith("tazel ", await File.ReadAllTextAsync(Path.Combine(_module.Root, "version.txt"), Cancel), StringComparison.Ordinal);
    }

    private async Task<(string Output, string Errors, int Status)> PipeAsync(string input)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", [typeof(Program).Assembly.Location, "prompt"])
        {
            UseShellExecute = false,
            WorkingDirectory = _module.Root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(Cancel);
        var errors = process.StandardError.ReadToEndAsync(Cancel);
        await process.WaitForExitAsync(Cancel);
        return (await output, await errors, process.ExitCode);
    }

    /// <summary>Gives lines, and calls something before the second as Ctrl+C would.</summary>
    private sealed class InterruptingReader(params string?[] lines) : TextReader
    {
        private int _next;

        public Action? BeforeSecond { get; set; }

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (_next == 1)
            {
                BeforeSecond?.Invoke();
            }

            return ValueTask.FromResult(lines[_next++]);
        }
    }
}
