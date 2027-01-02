// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Compiles the client in C once, for <see cref="NativeClientTests"/>.</summary>
public sealed class NativeClient : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tzc").FullName;

    /// <summary>Portable C11 warning flags supported by GCC, Clang, Apple Clang, and zig cc (never -Weverything).</summary>
    internal static readonly string[] CommonWarnings =
    [
        "-std=c11", "-pedantic-errors", "-Wall", "-Wextra", "-Werror",
        "-Wshadow", "-Wconversion", "-Wsign-conversion", "-Wdouble-promotion",
        "-Wformat=2", "-Wformat-security", "-Wformat-nonliteral",
        "-Wstrict-prototypes", "-Wold-style-definition", "-Wmissing-prototypes", "-Wmissing-declarations",
        "-Wredundant-decls", "-Wnested-externs", "-Wcast-qual", "-Wcast-align", "-Wwrite-strings",
        "-Wpointer-arith", "-Wundef", "-Wbad-function-cast", "-Wstrict-overflow=5",
        "-Wswitch-default", "-Wswitch-enum", "-Wunreachable-code", "-Wnull-dereference",
        "-Wvla", "-Wfloat-equal", "-Wfloat-conversion", "-Winit-self", "-Wmissing-include-dirs",
        "-Warray-bounds", "-Wimplicit-fallthrough", "-Wuninitialized", "-Wdate-time",
        "-Wdisabled-optimization", "-Wpacked", "-Wunused", "-Wunused-macros",
        "-Wcast-function-type", "-Wdeprecated-declarations", "-Wenum-conversion", "-Wint-conversion",
        "-Wincompatible-pointer-types", "-Wimplicit-function-declaration", "-Wimplicit-int",
        "-Woverlength-strings", "-Wpointer-sign", "-Wunused-const-variable",
    ];

    /// <summary>Additional GCC-specific warning flags enabled when the active C compiler is GCC.</summary>
    internal static readonly string[] GccExtraWarnings =
    [
        "-Wduplicated-cond", "-Wduplicated-branches", "-Wlogical-op", "-Walloc-zero",
        "-Wtrampolines", "-Wjump-misses-init", "-Wformat-overflow=2", "-Wformat-truncation=2",
        "-Wformat-signedness", "-Wstringop-overflow=4", "-Wstringop-truncation", "-Wrestrict",
        "-Warith-conversion", "-Wshift-overflow=2", "-Wmaybe-uninitialized", "-Wstrict-aliasing=3",
        "-Wcast-align=strict", "-Wbidi-chars=any", "-Wnormalized=nfc", "-Wuse-after-free=3",
        "-Wdangling-pointer=2", "-Wfree-nonheap-object", "-Wunsuffixed-float-constants",
    ];

    /// <summary>Additional Clang-specific warning flags enabled when the active C compiler is Clang (never -Weverything).</summary>
    internal static readonly string[] ClangExtraWarnings =
    [
        "-Wassign-enum", "-Wcomma", "-Wconditional-uninitialized", "-Widiomatic-parentheses",
        "-Wimplicit-int-conversion", "-Wshorten-64-to-32", "-Wmissing-variable-declarations",
        "-Wunreachable-code-aggressive", "-Wunreachable-code-break", "-Wunreachable-code-loop-increment",
        "-Wunreachable-code-return", "-Wloop-analysis", "-Wfor-loop-analysis", "-Wshift-sign-overflow",
        "-Wtautological-compare", "-Wtautological-type-limit-compare", "-Wtautological-unsigned-zero-compare",
        "-Wshadow-all", "-Wdocumentation", "-Wdocumentation-pedantic", "-Wthread-safety",
        "-Wused-but-marked-unused", "-Warray-bounds-pointer-arithmetic", "-Wbool-conversion",
        "-Wconstant-conversion", "-Wliteral-conversion", "-Wnull-conversion", "-Wstring-conversion",
        "-Wformat-pedantic", "-Wformat-type-confusion", "-Wover-aligned", "-Wempty-translation-unit",
        "-Wfloat-overflow-conversion", "-Wfloat-zero-conversion", "-Winfinite-recursion",
        "-Wnewline-eof", "-Wsometimes-uninitialized", "-Wstatic-in-inline", "-Wstring-plus-int",
        "-Wunneeded-internal-declaration",
    ];

    /// <summary>Compiles it with the C compiler of the machine; there is none on Windows.</summary>
    public NativeClient()
    {
        if (OperatingSystem.IsWindows())
        {
            if (Msvc() is { } environment)
            {
                Program = Path.Combine(_directory, "client.exe");
                var sources = Directory.EnumerateFiles(Path.Combine(Repository(), "src", "Canonique.Tazel.Client"), "*.c");
                CompileWithMsvc(environment, Program, sources.Where(file => !file.EndsWith(".Posix.c", StringComparison.Ordinal)));
                // What stands in the place of tazel-net: it says its words as the script elsewhere does.
                var itself = Path.Combine(_directory, "itself.c");
                File.WriteAllText(itself, $$"""
                    #include <stdio.h>
                    #include <windows.h>
                    int wmain(int count, wchar_t** words)
                    {
                        char text[1024];
                        fputs("itself:", stdout);
                        for (int index = 1; index < count; index++)
                        {
                            if (WideCharToMultiByte(CP_UTF8, 0, words[index], -1, text, sizeof(text), NULL, NULL) > 0)
                                printf(" <%s>", text);
                        }
                        return {{NativeClientTests.LeftToTazel}};
                    }
                    """);
                Itself = Path.Combine(_directory, "itself.exe");
                CompileWithMsvc(environment, Itself, [itself]);
            }

            return;
        }

        Program = Path.Combine(_directory, "client");
        CompileWithStrictWarnings("cc", Program);
    }

    // The script that sets up the environment of MSVC, or null without MSVC. CI has to have it.
    private static string? Msvc()
    {
        var installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        var found = File.Exists(installer)
            ? RunTool(installer, ["-latest", "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath"]).Trim()
            : "";
        Assert.True(found.Length > 0 || Environment.GetEnvironmentVariable("CI") is not { Length: > 0 }, "CI has no MSVC");
        return found.Length == 0 ? null : Path.Combine(found, "VC", "Auxiliary", "Build", "vcvars64.bat");
    }

    private void CompileWithMsvc(string environment, string output, IEnumerable<string> sources)
    {
        var script = output + ".cmd";
        var objects = Directory.CreateDirectory(output + ".obj").FullName.Replace('\\', '/');
        File.WriteAllText(script, $"""
            @call "{environment}" >nul || exit /b 1
            @cl /nologo /std:c11 /utf-8 /W4 /WX /O2 /MT /Fo"{objects}/" /Fe"{output}" {string.Join(' ', sources.Order(StringComparer.Ordinal).Select(file => $"\"{file}\""))} ws2_32.lib
            """.ReplaceLineEndings("\r\n"));
        RunTool("cmd.exe", ["/d", "/c", script]);
        Assert.True(File.Exists(output), output);
    }

    private static string RunTool(string program, string[] arguments)
    {
        using var tool = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, UseShellExecute = false })!;
        var said = tool.StandardOutput.ReadToEnd();
        tool.WaitForExit();
        Assert.True(tool.ExitCode == 0, $"{program} failed:\n{said}");
        return said;
    }

    /// <summary>What stands in the place of <c>tazel-net.exe</c> on Windows.</summary>
    public string Itself { get; } = "";

    internal static void CompileWithStrictWarnings(string compilerPath, string outputPath)
    {
        var sources = Path.Combine(Repository(), "src", "Canonique.Tazel.Client");
        var args = new List<string>(CommonWarnings);
        var flavor = DetectCompilerFlavor(compilerPath);
        if (flavor == "clang")
        {
            args.AddRange(ClangExtraWarnings);
        }
        else if (flavor == "gcc")
        {
            args.AddRange(GccExtraWarnings);
        }

        args.AddRange(["-O2", "-o", outputPath, .. Directory.EnumerateFiles(sources, "*.c").Where(file => !file.EndsWith(".Windows.c", StringComparison.Ordinal)).Order(StringComparer.Ordinal)]);
        using var compiler = Process.Start(new ProcessStartInfo(compilerPath, args)
        { RedirectStandardError = true, UseShellExecute = false })!;
        var said = compiler.StandardError.ReadToEnd();
        compiler.WaitForExit();
        Assert.True(compiler.ExitCode == 0, $"{compilerPath} failed:\n{said}");
    }

    private static string DetectCompilerFlavor(string compilerPath)
    {
        using var probe = Process.Start(new ProcessStartInfo(compilerPath, ["--version"])
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
        var versionText = probe.StandardOutput.ReadToEnd() + "\n" + probe.StandardError.ReadToEnd();
        probe.WaitForExit();
        if (versionText.Contains("clang", StringComparison.OrdinalIgnoreCase))
        {
            return "clang";
        }

        if (versionText.Contains("gcc", StringComparison.OrdinalIgnoreCase) ||
            versionText.Contains("Free Software Foundation", StringComparison.OrdinalIgnoreCase))
        {
            return "gcc";
        }

        return "other";
    }

    /// <summary>The compiled client.</summary>
    public string Program { get; } = "";

    /// <inheritdoc/>
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string Repository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "Tazel.slnx")))
        {
            directory = directory.Parent ?? throw new InvalidOperationException("the tests do not run in the repository");
        }

        return directory.FullName;
    }
}

/// <summary>The client in C, with a daemon in this process and a script in the place of <c>tazel-net</c>.</summary>
[Collection("environment")]
public sealed class NativeClientTests : IClassFixture<NativeClient>, IAsyncLifetime
{
    // What the script answers when the client leaves a command to Tazel itself.
    internal const int LeftToTazel = 42;

    // Its real path, as the client sees it: the temporary directory of macOS is behind a symbolic link.
    private readonly string _directory = RealPath(Directory.CreateTempSubdirectory("tzn").FullName);
    private readonly string _workingDirectory = Directory.GetCurrentDirectory();
    private readonly System.Collections.IDictionary _environment = Environment.GetEnvironmentVariables();
    private readonly CancellationTokenSource _stop = new();
    private readonly string _tazel;
    private DaemonServer? _server;
    private Task<int>? _running;

    public NativeClientTests(NativeClient client)
    {
        Assert.SkipWhen(client.Program.Length == 0, "this machine has no MSVC");
        _tazel = Path.Combine(_directory, OperatingSystem.IsWindows() ? "tazel.exe" : "tazel");
        File.Copy(client.Program, _tazel);
        File.WriteAllText(Path.Combine(_directory, "tazel.dll"), "an assembly");
        if (OperatingSystem.IsWindows())
        {
            File.Copy(client.Itself, Path.Combine(_directory, "tazel-net.exe"));
            return;
        }

        var itself = Path.Combine(_directory, "tazel-net");
        File.WriteAllText(itself, $"#!/bin/sh\nprintf 'itself:'\nprintf ' <%s>' \"$@\"\nexit {LeftToTazel}\n");
        File.SetUnixFileMode(itself, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private DaemonConfig Config
    {
        get
        {
            var name = Path.Combine(_directory, DaemonConfig.HashInstallPath(_tazel));
            return new DaemonConfig(_directory, name + ".sock", name + ".json", _tazel, "mvid", DaemonMode.Auto, 0, DaemonConfig.DefaultMaxHeapBytes)
            {
                Build = DaemonConfig.StampOf(Path.Combine(_directory, "tazel.dll")),
            };
        }
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_running is not null)
        {
            await _running;
        }

        _server?.Dispose();
        _stop.Dispose();
        Directory.SetCurrentDirectory(_workingDirectory);
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name => !_environment.Contains(name)))
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        foreach (System.Collections.DictionaryEntry entry in _environment)
        {
            Environment.SetEnvironmentVariable((string)entry.Key, (string?)entry.Value);
        }

        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task TheDaemonRunsTheCommandAsTheClientWasAsked()
    {
        string[]? words = null;
        string? directory = null, value = null, empty = null;
        DaemonTerminal? terminal = null;
        await ServeAsync(async (arguments, current, output, size, _) =>
        {
            (words, directory, terminal) = (arguments, current, size);
            value = Environment.GetEnvironmentVariable("TAZEL_TEST_LINES");
            empty = Environment.GetEnvironmentVariable("TAZEL_TEST_EMPTY");
            await output.WriteAsync("ş\n");
            await output.WriteAsync(new string('x', DaemonFrames.MaxPayloadBytes + 10));
            return 7;
        });

        var (status, said, errors) = await RunAsync(
            ["build", "//ü:a b", "", "two\nlines"], new() { ["TAZEL_TEST_LINES"] = "a=1\nb", ["TAZEL_TEST_EMPTY"] = "" });
        Assert.Equal((7, ""), (status, errors));
        Assert.Equal("ş\n" + new string('x', DaemonFrames.MaxPayloadBytes + 10), said);
        Assert.Equal(["build", "//ü:a b", "", "two\nlines"], words!);
        Assert.Equal((_directory, new DaemonTerminal(false, 80, 24)), (directory, terminal));
        Assert.Equal(("a=1\nb", ""), (value, empty));
    }

    [Theory]
    [InlineData("120x40", true, 120, 40)]
    [InlineData("120", false, 80, 24)]
    [InlineData("0x40", false, 80, 24)]
    [InlineData("120x99999", false, 80, 24)]
    [InlineData("wide", false, 80, 24)]
    public async Task ThePromptTellsItWhatTerminalThePipeEndsAt(string told, bool isTerminal, int width, int height)
    {
        DaemonTerminal? terminal = null;
        string? left = "";
        await ServeAsync((_, _, _, size, _) =>
        {
            (terminal, left) = (size, Environment.GetEnvironmentVariable(DaemonTerminal.Variable));
            return Task.FromResult(0);
        });
        Assert.Equal(0, (await RunAsync(["build"], new() { [DaemonTerminal.Variable] = told })).Status);
        Assert.Equal(new DaemonTerminal(isTerminal, width, height), terminal);
        // What the command starts does not write to that terminal.
        Assert.Null(left);
    }

    [Fact]
    public async Task ItIsFoundThroughASymbolicLink()
    {
        await ServeAsync((_, _, _, _, _) => Task.FromResult(3));
        var link = Path.Combine(_directory, "bin");
        Directory.CreateDirectory(link);
        link = Path.Combine(link, "tz");
        File.CreateSymbolicLink(link, _tazel);
        Assert.Equal(3, (await RunAsync(["test"], program: link)).Status);
        Assert.Equal((LeftToTazel, "itself: <version>", ""), await RunAsync(["version"], program: link));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("version")]
    [InlineData("run", "build")] // Only the first word or one after an option is the command.
    [InlineData("--color", "never", "version")]
    [InlineData("--dotnet-settings=x", "build")]
    [InlineData("--", "build")]
    public async Task WhatIsNotForTheDaemonIsForTazelItself(params string[] words)
    {
        await ServeAsync((_, _, _, _, _) => Task.FromResult(0));
        var (status, said, _) = await RunAsync(words);
        Assert.Equal((LeftToTazel, "itself:" + string.Concat(words.Select(word => $" <{word}>"))), (status, said));
    }

    [Fact]
    public async Task ACommandWithAnotherPriorityKeepsIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "only a daemon of Unix has the priority of who started it");
        await ServeAsync((_, _, _, _, _) => Task.FromResult(0));
        Assert.Equal(0, (await RunAsync(["build"])).Status);
        Assert.Equal(LeftToTazel, (await RunAsync(["-n", "5", _tazel, "build"], program: "nice")).Status);
    }

    [Fact]
    public async Task SoIsWhatTheDaemonDoesNotTake()
    {
        Assert.Equal(LeftToTazel, (await RunAsync(["build"])).Status); // There is none.
        await ServeAsync((arguments, _, _, _, _) => arguments.Length > 1 ? throw new DaemonDeclinedException("no") : Task.FromResult(0));
        Assert.Equal(0, (await RunAsync(["build"])).Status);
        Assert.Equal((LeftToTazel, "itself: <build> <x>", ""), await RunAsync(["build", "x"]));
        Assert.Equal(LeftToTazel, (await RunAsync(["build"], new() { ["TAZEL_DAEMON"] = "off" })).Status);
        Assert.Equal(LeftToTazel, (await RunAsync(["build"], new() { ["TAZEL_DAEMON"] = " Off\t" })).Status);
        Assert.Equal(0, (await RunAsync(["build"], new() { ["TAZEL_DAEMON"] = "offline" })).Status);
        // Windows has no such variable; text goes to its console as UTF-16.
        Assert.Equal(OperatingSystem.IsWindows() ? 0 : LeftToTazel, (await RunAsync(["build"], new() { ["LC_ALL"] = "tr_TR.ISO-8859-9" })).Status);
        Assert.Equal(0, (await RunAsync(["build"], new() { ["LC_ALL"] = "tr_TR.utf8@x" })).Status);
        Assert.Equal(0, (await RunAsync(["build"], new() { ["LC_ALL"] = "C" })).Status);
        Assert.Equal(LeftToTazel, (await RunAsync(["build"], new() { ["TAZEL_DAEMON_DIR"] = "relative" })).Status);
        Assert.Equal(LeftToTazel, (await RunAsync(["build"], new() { ["TAZEL_DAEMON_DIR"] = "/" + new string('d', 200) })).Status);

        // Tazel was replaced while the daemon ran.
        File.AppendAllText(Path.Combine(_directory, "tazel.dll"), "!");
        Assert.Equal(LeftToTazel, (await RunAsync(["build"])).Status);
        File.Delete(Path.Combine(_directory, "tazel.dll"));
        Assert.Equal(LeftToTazel, (await RunAsync(["build"])).Status);
    }

    [Theory]
    [InlineData("TAZEL_HOME", "Daemon")]
    [InlineData("XDG_DATA_HOME", "Tazel/Daemon")]
    [InlineData("HOME", ".local/share/Tazel/Daemon")]
    [InlineData("LOCALAPPDATA", "Tazel/Daemon")]
    public async Task TheDaemonIsWhereTheDotnetClientLooksForIt(string variable, string below)
    {
        Assert.SkipUnless(variable == "TAZEL_HOME" || (variable == "LOCALAPPDATA" ? OperatingSystem.IsWindows() : OperatingSystem.IsLinux()),
            "another system has this one");
        var home = Path.Combine(_directory, "h");
        var daemon = Path.GetFullPath(Path.Combine(home, below));
        await ServeAsync((_, _, _, _, _) => Task.FromResult(5), Config with
        {
            DirectoryPath = daemon,
            SocketPath = Path.Combine(daemon, Path.GetFileName(Config.SocketPath)),
            MetadataPath = Path.Combine(daemon, "d.json"),
        });
        var unset = new Dictionary<string, string?> { ["TAZEL_DAEMON_DIR"] = null, ["TAZEL_HOME"] = null, ["XDG_DATA_HOME"] = null, ["LOCALAPPDATA"] = null, [variable] = home };
        Assert.Equal(5, (await RunAsync(["build"], unset)).Status);
    }

    [Fact]
    public async Task CtrlCCancelsTheCommandInTheDaemon()
    {
        var begun = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        await ServeAsync(async (_, _, _, _, cancel) =>
        {
            begun.SetResult();
            await using var registration = cancel.Register(cancelled.SetResult);
            await Task.Delay(Timeout.Infinite, cancel);
            return 0;
        });

        using var client = Start(["build"]);
        await begun.Task.WaitAsync(Cancel);
        await InterruptAsync(client);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
        await client.WaitForExitAsync(Cancel);
        Assert.Equal(130, client.ExitCode);
    }

    [Fact]
    public async Task WhatIsDeclinedAfterCtrlCDoesNotRunHere()
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Config.SocketPath));
        listener.Listen(1);
        using var client = Start(["build"]);
        using var peer = await listener.AcceptAsync(Cancel);
        await using var stream = new NetworkStream(peer);
        var (line, rest) = await DaemonProtocol.ReadLineAsync(stream, Cancel);
        await DaemonRunRequest.ReadAsync(stream, line, rest, Cancel);
        await InterruptAsync(client);
        var asked = new byte[1];
        await stream.ReadExactlyAsync(asked, Cancel);
        Assert.Equal(DaemonRunner.CancelByte, asked[0]);
        DaemonFrames.Write(stream, DaemonFrameKind.Declined, []);
        await client.WaitForExitAsync(Cancel);
        Assert.Equal((130, ""), (client.ExitCode, await client.StandardOutput.ReadToEndAsync(Cancel)));
    }

    [Fact]
    public async Task TheThirdCtrlCDoesNotWaitForADaemonThatHangs()
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Config.SocketPath));
        listener.Listen(1);
        using var client = Start(["build"]);
        using var peer = await listener.AcceptAsync(Cancel);
        await using var stream = new NetworkStream(peer);
        var (line, rest) = await DaemonProtocol.ReadLineAsync(stream, Cancel);
        await DaemonRunRequest.ReadAsync(stream, line, rest, Cancel);
        var asked = new byte[1];
        for (var press = 0; press < 2; press++)
        {
            await InterruptAsync(client);
            await stream.ReadExactlyAsync(asked, Cancel);
            Assert.False(client.HasExited);
        }

        await InterruptAsync(client);
        await client.WaitForExitAsync(Cancel);
        Assert.Equal(130, client.ExitCode);
        Assert.Contains("stopped waiting for the daemon", await client.StandardError.ReadToEndAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAssemblyOfTheSameSizeAndTimeIsStillAnotherBuild()
    {
        var assembly = Path.Combine(_directory, "tazel.dll");
        File.Copy(typeof(DaemonConfig).Assembly.Location, assembly, overwrite: true);
        var time = File.GetLastWriteTimeUtc(assembly);
        Assert.DoesNotMatch("-0$", Config.Build);
        await ServeAsync((_, _, _, _, _) => Task.FromResult(0));
        Assert.Equal(0, (await RunAsync(["build"])).Status);

        var bytes = File.ReadAllBytes(assembly);
        bytes[BitConverter.ToInt32(bytes, 0x3C) + 8] ^= 1;
        File.WriteAllBytes(assembly, bytes);
        File.SetLastWriteTimeUtc(assembly, time);
        Assert.Equal(LeftToTazel, (await RunAsync(["build"])).Status);
    }

    [Fact]
    public async Task AReaderThatHasStoppedDoesNotKeepACancelledCommand()
    {
        var begun = new TaskCompletionSource();
        await ServeAsync(async (_, _, output, _, _) =>
        {
            begun.SetResult();
            // More than the pipe holds, and nobody reads it, so in the end the daemon waits as well.
            await output.WriteAsync(new string('x', 4 * DaemonFrames.MaxPayloadBytes));
            return 0;
        });

        using var client = Start(["build"]);
        await begun.Task.WaitAsync(Cancel);
        await Task.Delay(500, Cancel);
        Assert.False(client.HasExited);
        await InterruptAsync(client);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        // Not WaitForExitAsync, which also waits for the end of an output that nobody reads.
        while (!client.HasExited)
        {
            await Task.Delay(50, limit.Token);
        }

        Assert.Equal(130, client.ExitCode);
    }

    [Fact]
    public async Task AReaderThatIsGoneDoesNotChangeTheStatus()
    {
        var go = new TaskCompletionSource();
        await ServeAsync(async (_, _, output, _, _) =>
        {
            await go.Task;
            await output.WriteAsync(new string('x', DaemonFrames.MaxPayloadBytes));
            return 9;
        });
        using var client = Start(["build"]);
        client.StandardOutput.Close();
        go.SetResult();
        await client.WaitForExitAsync(Cancel);
        Assert.Equal(9, client.ExitCode);
    }

    [Theory]
    [InlineData(new byte[0], LeftToTazel, "")] // It closed the connection without a word, as an older daemon does.
    [InlineData(new byte[] { 99, 0, 0, 0, 0 }, LeftToTazel, "")] // A kind nobody knows.
    [InlineData(new byte[] { 1, 255, 255, 255, 127 }, LeftToTazel, "")] // A length beyond the limit.
    [InlineData(new byte[] { 4, 0, 0, 0, 0, 5, 0, 0, 0, 0 }, LeftToTazel, "waiting for another command")]
    [InlineData(new byte[] { 6, 0, 0, 0, 0 }, 1, "the daemon ended")]
    [InlineData(new byte[] { 6, 0, 0, 0, 0, 1, 1, 0, 0, 0, 65, 1, 9 }, 1, "the daemon ended")] // In the middle of its output.
    [InlineData(new byte[] { 6, 0, 0, 0, 0, 2, 2, 0, 0, 0, 104, 105, 3, 4, 0, 0, 0, 4, 0, 0, 0 }, 4, "hi")]
    public async Task ABrokenDaemonIsNoticed(byte[] answer, int status, string errors)
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Config.SocketPath));
        listener.Listen(1);
        var run = RunAsync(["build"]);
        using (var peer = await listener.AcceptAsync(Cancel))
        {
            await using var stream = new NetworkStream(peer);
            var (line, rest) = await DaemonProtocol.ReadLineAsync(stream, Cancel);
            var (request, trailing) = await DaemonRunRequest.ReadAsync(stream, line, rest, Cancel);
            Assert.Equal(Config.Build, request?.Build);
            Assert.Empty(trailing);
            await stream.WriteAsync(answer, Cancel);
        }

        var result = await run;
        Assert.Equal(status, result.Status);
        Assert.Contains(errors, result.Errors, StringComparison.Ordinal);
    }

    private async Task ServeAsync(DaemonCommandRunner command, DaemonConfig? config = null)
    {
        config ??= Config;
        _server = new DaemonServer(config, new Version(1, 2, 3), command);
        _running = _server.RunAsync(_stop.Token);
        while (await DaemonClient.TryStatusAsync(config, Cancel) is null)
        {
            await Task.Delay(10, Cancel);
        }
    }

    private Process Start(string[] words, Dictionary<string, string?>? environment = null, string? program = null)
    {
        var start = new ProcessStartInfo(program ?? _tazel, words)
        {
            WorkingDirectory = _directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        // The daemon takes the environment of its client while a command runs, so what a test sets does not come from there.
        start.Environment["TAZEL_DAEMON_DIR"] = _directory;
        start.Environment["LC_ALL"] = "en_US.UTF-8";
        start.Environment.Remove("TAZEL_DAEMON");
        if (OperatingSystem.IsWindows())
        {
            // Ctrl+Break can be sent to one group of processes alone.
            start.CreateNewProcessGroup = true;
        }

        foreach (var (name, value) in environment ?? [])
        {
            start.Environment[name] = value;
        }

        return Process.Start(start)!;
    }

    private async Task<(int Status, string Output, string Errors)> RunAsync(
        string[] words, Dictionary<string, string?>? environment = null, string? program = null)
    {
        using var client = Start(words, environment, program);
        var output = client.StandardOutput.ReadToEndAsync(Cancel);
        var errors = client.StandardError.ReadToEndAsync(Cancel);
        await client.WaitForExitAsync(Cancel);
        return (client.ExitCode, await output, await errors);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern int GenerateConsoleCtrlEvent(uint kind, uint group);

    private static async Task InterruptAsync(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint CtrlBreak = 1;
            Assert.NotEqual(0, GenerateConsoleCtrlEvent(CtrlBreak, (uint)process.Id));
            return;
        }

        using var kill = Process.Start("kill", ["-INT", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        await kill.WaitForExitAsync(Cancel);
        Assert.Equal(0, kill.ExitCode);
    }

    [Fact]
    public void CompilesCleanlyWithStrictWarningsOnAvailableCompilers()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "MSVC compiles it there with /W4 /WX");
        foreach (var name in new[] { "gcc", "clang" })
        {
            if (Canonique.Tazel.Driver.Host.Which(name) is { } path)
            {
                NativeClient.CompileWithStrictWarnings(path, Path.Combine(_directory, $"client-{name}"));
            }
        }
    }

    // Without a symbolic link of macOS, and without a short name of Windows such as RUNNER~1: the client knows its real path.
    private static string RealPath(string path) =>
        OperatingSystem.IsMacOS() && path.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + path
        : OperatingSystem.IsWindows() && Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", Path.GetFileName(path))
            is var real && Directory.Exists(real) ? real
        : path;
}
