// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The daemon builds ahead of the next command when a file is saved.</summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class CompileOnSaveTests : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tzs").FullName;
    private readonly string _workingDirectory = Directory.GetCurrentDirectory();
    private readonly System.Collections.IDictionary _environment = Environment.GetEnvironmentVariables();
    private readonly TemporaryModule _module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile).Write("a.txt", "one\n");
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _log = new();
    private DaemonServer? _server;
    private Task<int>? _running;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private DaemonConfig Config { get; set; }

    public CompileOnSaveTests() => Config = new(_directory, Path.Combine(_directory, "d.sock"), Path.Combine(_directory, "d.json"),
        Environment.ProcessPath!, "this-build", DaemonMode.Auto, 0, DaemonConfig.DefaultMaxHeapBytes);

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "home", "User"));
        File.WriteAllText(Path.Combine(_directory, "home", "User", "tazel_settings.txt"), "[Daemon]\nCompileOnSave=True\n");
        Environment.SetEnvironmentVariable(TazelHome.Variable, Path.Combine(_directory, "home"));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await EndAsync();
        _server?.Dispose();
        Directory.SetCurrentDirectory(_workingDirectory);
        Environment.SetEnvironmentVariable(TazelHome.Variable, null);
        Environment.SetEnvironmentVariable("TAZEL_DAEMON_DIR", null);
        foreach (System.Collections.DictionaryEntry entry in _environment)
        {
            Environment.SetEnvironmentVariable((string)entry.Key, (string?)entry.Value);
        }

        _stop.Dispose();
        _module.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private async Task EndAsync()
    {
        await _stop.CancelAsync();
        if (_running is not null)
        {
            await _running;
        }
    }

    private async Task StartAsync(DaemonCommandRunner command, bool isOnBattery = false)
    {
        _server = new DaemonServer(Config, new Version(1, 2, 3), command)
        {
            QuietAfterSave = TimeSpan.FromMilliseconds(50),
            IsOnBattery = () => isOnBattery,
        };
        _running = _server.RunAsync(_stop.Token);
        await UntilAsync(async () => await DaemonClient.TryStatusAsync(Config, Cancel) is not null, "the daemon answers");
    }

    private static Task UntilAsync(Func<bool> isSo, string what) => UntilAsync(() => Task.FromResult(isSo()), what);

    private static async Task UntilAsync(Func<Task<bool>> isSo, string what)
    {
        var waited = Stopwatch.StartNew();
        while (!await isSo())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(60), $"not after a minute: {what}");
            await Task.Delay(10, Cancel);
        }
    }

    private async Task<(int? Status, string Output)> TazelAsync(params string[] arguments)
    {
        using var output = new MemoryStream();
        using var errors = new MemoryStream();
        var status = await DaemonRunner.TryRunAsync(arguments, _module.Root, Config, output, errors, Cancel);
        return (status, System.Text.Encoding.UTF8.GetString(output.ToArray()));
    }

    // A command that writes down what it was called with. Ahead it goes on until somebody asks, for the argument "slow".
    private async Task<int> NoteAsync(string[] arguments, string directory, TextWriter output, DaemonTerminal terminal, CancellationToken cancel)
    {
        var head = HeadStart.Current!;
        var line = string.Join(' ', arguments);
        _log.Enqueue($"{(head.IsAhead ? "ahead" : "asked")} {line}");
        if (head.IsAhead && arguments.Contains("broken"))
        {
            throw new InvalidOperationException("nobody hears of it");
        }

        if (!head.IsAhead)
        {
            head.Watched = arguments[0] == "query" ? null : arguments.Contains("--nocache") ? "" : _module.Root;
        }
        else if (arguments.Contains("slow"))
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(head.Asked, cancel);
            await Task.WhenAny(Task.Delay(Timeout.Infinite, either.Token));
            _log.Enqueue(head.Asked.IsCancellationRequested ? "makes way" : "ends");
        }

        return 0;
    }

    [Fact]
    public async Task ASavedFileRepeatsTheLastBuild()
    {
        await StartAsync(NoteAsync);
        await TazelAsync("build", "//one");
        // The client has the status before the daemon watches.
        await UntilAsync(() => _server!.OnSave is not null, "the daemon watches");
        Assert.Contains(_module.Root, (await DaemonClient.TryStatusAsync(Config, Cancel))!.OnSave, StringComparison.Ordinal);
        _module.Write("a.txt", "two\n");
        await UntilAsync(() => _log.Count == 2, "a build ahead");

        // A query builds nothing, and the last build stays the one to repeat.
        await TazelAsync("query", "//...");
        _module.Write("dir/b.txt", "new\n");
        await UntilAsync(() => _log.Count >= 4, "another one");
        Assert.Equal(["asked build //one", "ahead build //one", "asked query //...", "ahead build //one"], _log.Take(4));
    }

    [Fact]
    public async Task ACommandDoesNotWaitForABuildAhead()
    {
        await StartAsync(NoteAsync);
        await TazelAsync("build", "slow");
        await UntilAsync(() => _server!.OnSave is not null, "the daemon watches");
        _module.Write("a.txt", "two\n");
        await UntilAsync(() => _log.Count == 2, "a build ahead");
        Assert.StartsWith("compile on save: tazel build", (await DaemonClient.TryStatusAsync(Config, Cancel))!.ActiveCommand, StringComparison.Ordinal);
        await TazelAsync("test", "//...");
        Assert.Equal(["asked build slow", "ahead build slow", "makes way", "asked test //..."], _log);

        // Another file that is saved makes it begin again.
        _log.Clear();
        await TazelAsync("build", "slow");
        await UntilAsync(() => _server!.OnSave is not null, "the daemon watches");
        _module.Write("a.txt", "three\n");
        await UntilAsync(() => _log.Count == 2, "a build ahead");
        _module.Write("a.txt", "four\n");
        await UntilAsync(() => _log.Count == 4, "the next one");
        Assert.Equal(["asked build slow", "ahead build slow", "makes way", "ahead build slow"], _log);

        // The end of the daemon ends it too.
        await EndAsync();
        Assert.Equal("ends", _log.Last());
    }

    [Fact]
    public async Task AFaultInABuildAheadEndsOnlyThat()
    {
        await StartAsync(NoteAsync);
        await TazelAsync("build", "broken");
        await UntilAsync(() => _server!.OnSave is not null, "the daemon watches");
        _module.Write("a.txt", "two\n");
        await UntilAsync(() => _log.Count == 2, "a build ahead");
        await UntilAsync(() => _server!.ActiveCommand is null, "its end");
        Assert.Equal(0, (await TazelAsync("build", "//one")).Status);
    }

    [Fact]
    public async Task TheStatusSaysWhatIsWatched()
    {
        Environment.SetEnvironmentVariable("TAZEL_DAEMON_DIR", _directory);
        Config = DaemonConfig.FromEnvironment() with { Mode = DaemonMode.Auto };
        await StartAsync(NoteAsync);
        await TazelAsync("build", "//one");
        await UntilAsync(() => _server!.OnSave is not null, "the daemon watches");
        var (status, output) = await _module.TazelAsync(".", "--color", "never", "log", "daemon");
        Assert.Equal(0, status);
        Assert.Contains($"on save: builds again in {_module.Root}", output.ReplaceLineEndings(""), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APauseThatEndsAfterTheWatchIsNoBuild()
    {
        await StartAsync(NoteAsync);
        await _server!.BuildAheadAsync();
        Assert.Empty(_log);
        Assert.Equal(0, (await TazelAsync("build", "//one")).Status);
    }

    [Fact]
    public async Task AWatcherThatHasEndedSaysNothing()
    {
        var said = 0;
        var watcher = new SaveWatcher(_module.Root, TimeSpan.FromMilliseconds(1), () => said++);
        watcher.Dispose();
        watcher.Restart();
        await Task.Delay(100, Cancel);
        Assert.Equal(0, said);
    }

    [Fact]
    public async Task AFileThatIsSavedDuringACommandIsBuiltAfterIt()
    {
        await StartAsync(async (arguments, directory, output, terminal, cancel) =>
        {
            if (arguments.Contains("second"))
            {
                _module.Write("a.txt", "during\n");
                await Task.Delay(500, cancel);
            }

            return await NoteAsync(arguments, directory, output, terminal, cancel);
        });
        await TazelAsync("build", "first");
        await TazelAsync("build", "second");
        await UntilAsync(() => _log.Count >= 3, "a build ahead");
        Assert.Equal("ahead build second", _log.ElementAt(2));
    }

    [Fact]
    public async Task NothingIsBuiltOnBatteryOrWhenTheLastBuildWasAnotherKind()
    {
        await StartAsync(NoteAsync, isOnBattery: true);
        await TazelAsync("build", "//one");
        await UntilAsync(() => _server!.OnSave is not null, "the daemon watches");
        _module.Write("a.txt", "two\n");
        await Task.Delay(500, Cancel);
        Assert.Single(_log);

        await TazelAsync("build", "--nocache");
        await UntilAsync(() => _server!.OnSave is null, "the daemon stops to watch");
    }

    [Fact]
    public async Task ADirectoryThatCannotBeWatchedIsSaid()
    {
        await StartAsync((_, _, _, _, _) =>
        {
            HeadStart.Current!.Watched = Path.Combine(_directory, "gone");
            return Task.FromResult(0);
        });
        Assert.Equal(0, (await TazelAsync("build")).Status);
        await UntilAsync(() => _server!.OnSave is not null, "the daemon says it");
        Assert.StartsWith("cannot watch", _server!.OnSave, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a.cpp", true)]
    [InlineData("src/.tazel/a", true)]
    [InlineData(".tazelignore", true)]
    [InlineData(".tazel/out/a.o", false)]
    [InlineData(".git/index", false)]
    public void KnowsWhoseFileItIs(string path, bool isOfTheUser) => Assert.Equal(isOfTheUser, SaveWatcher.IsOfTheUser(path));

    [Theory]
    [InlineData("Battery", null, "Discharging", true)]
    [InlineData("Battery", null, "Charging", false)]
    [InlineData("Battery", "Device", "Discharging", false)]
    [InlineData("Mains", null, null, false)]
    public void KnowsWhetherTheMachineHasACable(string type, string? scope, string? status, bool isOnBattery)
    {
        var supply = Directory.CreateDirectory(Path.Combine(_directory, "supplies", "one")).FullName;
        foreach (var (name, text) in new[] { ("type", type), ("scope", scope), ("status", status) })
        {
            if (text is not null)
            {
                File.WriteAllText(Path.Combine(supply, name), text + "\n");
            }
        }

        Assert.Equal(isOnBattery, PowerSource.IsLinuxOnBattery(Path.GetDirectoryName(supply)!));
        Assert.False(PowerSource.IsLinuxOnBattery(Path.Combine(_directory, "none")));
        Assert.True(PowerSource.SaysBattery("Now drawing from 'Battery Power'\n"));
        Assert.False(PowerSource.SaysBattery("Now drawing from 'AC Power'\n"));
        // Whatever it says of this machine, it says something. One that does not answer has a cable.
        _ = PowerSource.IsBattery();
        Assert.False(PowerSource.Or(false, () => throw new IOException("no answer")));
    }

    [Fact]
    public async Task TheLockStaysWithTheProgramsUntilTheNextCommand()
    {
        var programs = new BegunPrograms();
        using var idle = StateLock.Acquire(_module.Root, StateLock.Ahead, _ => { }, Cancel);
        Assert.False(programs.Keep(_module.Root, idle));

        var action = new BuildAction { Description = "x", Command = ["x"], Directory = _module.Root, Inputs = [], Outputs = ["x"] };
        programs.Begin(action, DateTime.UtcNow, async stop =>
        {
            await Task.WhenAny(Task.Delay(Timeout.Infinite, stop));
            return new ProcessResult(-1, "", Canceled: true);
        });
        Assert.True(programs.Keep(_module.Root, idle));
        Assert.Same(idle, await programs.TakeLockAsync(_module.Root));
        Assert.Equal(1, programs.Count);

        // A command of another module needs neither.
        Assert.True(programs.Keep(_module.Root, idle));
        Assert.Null(await programs.TakeLockAsync("/other"));
        Assert.Equal(0, programs.Count);
        using var free = StateLock.Acquire(_module.Root, "build", message => Assert.Fail(message), Cancel);
        Assert.False(free.IsWanted);
    }

    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.Test("app", new() { Sources = ["main.cpp"] });
        """;

    private const string Main = "#include <regex>\n#include \"h.h\"\nint main() { return std::regex_match(\"a\", std::regex(TEXT)) ? 0 : 1; }\n";

    [Fact]
    public async Task TheNextCommandFindsItBuilt()
    {
        Assert.SkipWhen(Host.Which("c++") is null && Host.Which("g++") is null && Host.Which("clang++") is null, "no C++ compiler");
        _module.Write("BUILD.csx", Build).Write("main.cpp", Main).Write("h.h", "#define TEXT \"a\"\n");
        await StartAsync(Program.RunForClientAsync);
        var (status, output) = await TazelAsync("--color", "never", "test", "//:app");
        Assert.True(status == 0, output);
        await UntilAsync(() => _server!.OnSave is not null, "the daemon watches");

        _module.Write("h.h", "#define TEXT \"b\"\n");
        await UntilAsync(() => _server!.ActiveCommand is not null, "a build ahead");
        await UntilAsync(() => _server!.ActiveCommand is null, "its end");
        (status, output) = await TazelAsync("--color", "never", "test", "//:app");
        Assert.True(status == 3, output);
        Assert.DoesNotContain("Compiling", output, StringComparison.Ordinal);
        // The test itself ran only now.
        Assert.Contains("FAILED", output, StringComparison.OrdinalIgnoreCase);

        // A Tazel of another process gets the lock at once, and not after the compilation.
        _module.Write("h.h", "#define TEXT \"c\"\n");
        await UntilAsync(() => _server!.ActiveCommand is not null, "a build ahead");
        await UntilAsync(() => Directory.EnumerateFiles(Path.Combine(_directory, "home", "Locks"), "*.info").Any(), "its lock");
        StateLock.Acquire(_module.Root, "clean", message => Assert.Fail(message), Cancel).Dispose();

        await UntilAsync(() => _server!.ActiveCommand is null, "its end");
        (status, output) = await TazelAsync("--color", "never", "build", "//:app");
        Assert.True(status == 0, output);
    }
}
