// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The commands of a worker in MicroVMs that boot; where that is possible is as for <see cref="MicroVMBootTests"/>.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class WorkerMicroVMTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tazel-worker-vm-").FullName;

    public void Dispose()
    {
        // Nothing ran elsewhere, and the removal is for Linux.
        if (OperatingSystem.IsLinux())
        {
            Assert.True(DirectoryRemoval.Remove(_root));
        }
        else
        {
            Directory.Delete(_root);
        }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<MicroVMFiles> FilesAsync()
    {
        var why = !OperatingSystem.IsLinux() || !File.Exists("/dev/kvm") ? "no KVM here"
            : Environment.GetEnvironmentVariable("TAZEL_MICROVM_IMAGE") is { Length: > 0 } ? null
            : "TAZEL_MICROVM_IMAGE is not set";
        if (why is not null)
        {
            Assert.False(Environment.GetEnvironmentVariable("TAZEL_REQUIRE_MICROVM") == "1", why);
            Assert.Skip(why);
        }

        return await MicroVMFiles.FindAsync(new Version(0, 0, 0), _ => { }, Cancel);
    }

    private static MicroVMRunner Runner(MicroVMFiles files) => new(files, new MicroVMSize(512, 1));

    private Task<(int Exit, string Output, string Errors)> RunAsync(MicroVMRunner runner, string script, string name = "action", CancellationToken? cancel = null) =>
        RunAsync(runner, ["/bin/sh", "-c", script], name, cancel);

    private async Task<(int Exit, string Output, string Errors)> RunAsync(MicroVMRunner runner, string[] arguments, string name, CancellationToken? cancel = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        Directory.CreateDirectory(Path.Combine(directory, "sub"));
        using var output = new MemoryStream();
        using var errors = new MemoryStream();
        var exit = await runner.RunAsync(new ActionCommand(arguments, new Dictionary<string, string>(GuestDefaults.Environment) { ["MINE"] = "x y" }, directory, "sub"),
            output, errors, cancel ?? Cancel);
        return (exit, Encoding.UTF8.GetString(output.ToArray()), Encoding.UTF8.GetString(errors.ToArray()));
    }

    [Fact]
    public async Task ACommandSeesItsDirectoryAndNothingElseOfTheMachine()
    {
        var runner = Runner(await FilesAsync());
        var secret = Path.Combine(_root, "secret");
        await File.WriteAllTextAsync(secret, "of the machine", Cancel);
        var (exit, output, errors) = await RunAsync(runner, $"""
            pwd; echo "$MINE"; echo made > made
            cat '{secret}' 2>/dev/null || echo no-secret
            test -e "{Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}" || echo no-home
            touch /usr/mine 2>/dev/null || echo no-write
            ls /sys/class/net | grep -v '^lo$' || echo no-network
            echo wrong >&2; exit 5
            """);
        Assert.Equal(5, exit);
        Assert.Equal(["/tazel-action/sub", "x y", "no-secret", "no-home", "no-write", "no-network"], output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("wrong\n", errors);
        Assert.Equal("made\n", await File.ReadAllTextAsync(Path.Combine(_root, "action", "sub", "made"), Cancel));
    }

    [Fact]
    public async Task AKeptTreeIsInTheDirectoryOfTheActionAndReadOnly()
    {
        var runner = Runner(await FilesAsync());
        var at = $".tazel-toolchains/{new string('a', 64)}";
        var tree = Directory.CreateDirectory(Path.Combine(_root, "kept", "bin")).Parent!.FullName;
        var tool = Path.Combine(tree, "bin", "cc");
        await File.WriteAllTextAsync(tool, "#!/bin/sh\necho \"ran $1\"\n", Cancel);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var kept = new KeptTree(tree, new TreeSize(2, 1), () => { });
        foreach (var name in new[] { "first", "second" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            Directory.CreateDirectory(Path.Combine(directory, at));
            using var output = new MemoryStream();
            using var errors = new MemoryStream();
            var exit = await runner.RunAsync(new ActionCommand(["/bin/sh", "-c", $"""
                {at}/bin/cc {name}; echo x 2>/dev/null >> {at}/bin/cc || echo no-write
                rm -rf {at}/bin 2>/dev/null; test -x {at}/bin/cc && echo still-there; echo made > made
                """], GuestDefaults.Environment, directory, "") { Kept = [new KeptInput(kept, at)] }, output, errors, Cancel);
            Assert.True(exit == 0, Encoding.UTF8.GetString(errors.ToArray()));
            Assert.Equal($"ran {name}\nno-write\nstill-there\n", Encoding.UTF8.GetString(output.ToArray()));
            Assert.Equal("made\n", await File.ReadAllTextAsync(Path.Combine(directory, "made"), Cancel));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(directory, at)));
        }

        Assert.Equal("#!/bin/sh\necho \"ran $1\"\n", await File.ReadAllTextAsync(tool, Cancel));
    }

    [Fact]
    public async Task AProgramOfTheInputsIsFoundFromTheWorkingDirectory()
    {
        var runner = Runner(await FilesAsync());
        var tool = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "tool", "sub", "bin")).FullName, "cc");
        await File.WriteAllTextAsync(tool, "#!/bin/sh\necho \"ran $1\"\n", Cancel);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal((0, "ran it\n", ""), await RunAsync(runner, ["bin/cc", "it"], "tool"));
        Assert.Equal((0, "ran it\n", ""), await RunAsync(runner, ["../sub/bin/cc", "it"], "tool"));
        Assert.Equal((0, "ran it\n", ""), await RunAsync(runner, ["/tazel-action/sub/bin/cc", "it"], "tool"));
        Assert.Equal((0, "found\n", ""), await RunAsync(runner, ["echo", "found"], "tool"));
    }

    [Fact]
    public async Task ActionsAtOnceDoNotMeetAndLeaveNothingRunning()
    {
        var runner = Runner(await FilesAsync());
        var results = await Task.WhenAll(new[] { "one", "two" }.Select(name => RunAsync(runner, $"echo {name} > /tmp/mark; sleep 1; cat /tmp/mark; ls /tazel-action", name)));
        Assert.Equal(["one\nsub\n", "two\nsub\n"], results.Select(result => result.Output));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(runner, "sleep 600", "stopped", stop.Token));
        Assert.DoesNotContain(System.Diagnostics.Process.GetProcessesByName("virtiofsd"),
            process => File.Exists($"/proc/{process.Id}/cmdline") && File.ReadAllText($"/proc/{process.Id}/cmdline").Contains(_root, StringComparison.Ordinal));
    }
}
