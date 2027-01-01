// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Runtime;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Which symbolic links stop Tazel from writing, and which do not.</summary>
[Collection("environment")]
public sealed class OwnPathsTests : IDisposable
{
    // Short: the path of a Unix socket has at most about a hundred bytes.
    private readonly string _root = Directory.CreateTempSubdirectory("tzl").FullName;

    public OwnPathsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "real", "u", "project", "inside"));
        try
        {
            // As /home is a link to /var/home on Fedora Silverblue.
            Directory.CreateSymbolicLink(Path.Combine(_root, "home"), Path.Combine(_root, "real"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this user may not make symbolic links");
        }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Home => Path.Combine(_root, "home", "u", "h");

    private string Project => Path.Combine(_root, "home", "u", "project");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ALinkAboveTheRootsIsTheUsersOwnAffair()
    {
        OwnPaths.RejectLinks(Path.Combine(Project, "a.txt"));
        OwnPaths.RejectLinks(Path.Combine(Project, "a.txt"), Project, Home);
        OwnPaths.RejectLinks(Path.Combine(Project, "inside", "not", "there", "a.txt"), Project);
        OwnPaths.RejectLinks(Path.Combine(_root, "home", "elsewhere.txt"), Project);
    }

    [Fact]
    public void ALinkBelowARootIsRefusedAndSoIsTheFileItself()
    {
        Directory.CreateSymbolicLink(Path.Combine(Project, "away"), _root);
        File.CreateSymbolicLink(Path.Combine(Project, "file.txt"), Path.Combine(_root, "target.txt"));

        var directory = Assert.Throws<IOException>(() => OwnPaths.RejectLinks(Path.Combine(Project, "away", "a.txt"), _root, Project));
        Assert.Equal($"refusing to use '{Path.Combine(Project, "away", "a.txt")}', because '{Path.Combine(Project, "away")}' is a symbolic link", directory.Message);
        // The nearest root counts, in whatever order they come, and with a separator at its end.
        OwnPaths.RejectLinks(Path.Combine(Project, "a.txt"), Project + Path.DirectorySeparatorChar, _root);
        OwnPaths.RejectLinks(Path.Combine(Project, "a.txt"), _root, Project);
        Assert.Throws<IOException>(() => OwnPaths.RejectLinks(Path.Combine(Project, "a.txt"), _root));
        // Its target is not there, and it is a link all the same.
        Assert.Throws<IOException>(() => OwnPaths.RejectLinks(Path.Combine(Project, "file.txt")));
        Assert.Throws<IOException>(() => OwnPaths.RejectLinks(Path.Combine(_root, "home"), _root));
    }

    [Fact]
    public async Task SettingsAndRegistriesAreWrittenInAHomeBehindALink()
    {
        using var home = new EnvironmentVariable("TAZEL_HOME", Home);
        await File.WriteAllTextAsync(Path.Combine(Project, "MODULE.csx"), TemporaryModule.ModuleFile, Cancel);

        Assert.Equal(0, await Program.RunAsync(["settings", "edit", "Customize", "--properties=Color=Never", "--user"], Project, TextWriter.Null, Cancel));
        Assert.Equal(0, await Program.RunAsync(["settings", "edit", "Customize", "--properties=Color=Never"], Project, TextWriter.Null, Cancel));
        Assert.Equal(0, await Program.RunAsync(["registries", "new", "ours", "--properties=Mirror=https://r.example.com,Priority=5"], Project, TextWriter.Null, Cancel));
        Assert.True(File.Exists(Path.Combine(_root, "real", "u", "h", "User", "tazel_settings.txt")));

        // One that is refused is an error with a message, and no crash.
        File.Delete(Path.Combine(Project, "tazel_settings.txt"));
        await File.WriteAllTextAsync(Path.Combine(_root, "target.txt"), "", Cancel);
        File.CreateSymbolicLink(Path.Combine(Project, "tazel_settings.txt"), Path.Combine(_root, "target.txt"));
        using var said = new StringWriter();
        Assert.Equal(1, await Program.RunAsync(["settings", "edit", "Customize", "--properties=Color=Never"], Project, said, Cancel));
        Assert.Contains("is a symbolic link", said.ToString(), StringComparison.Ordinal);
        Assert.Equal("", await File.ReadAllTextAsync(Path.Combine(_root, "target.txt"), Cancel));
    }

    [Fact]
    public async Task TheDaemonListensInAHomeBehindALink()
    {
        var directory = Path.Combine(Home, "Daemon");
        var config = DaemonConfig.FromEnvironment() with
        {
            DirectoryPath = directory,
            SocketPath = Path.Combine(directory, "d.sock"),
            MetadataPath = Path.Combine(directory, "d.json"),
        };
        using var server = new DaemonServer(config, new Version(0, 9, 0));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var running = server.RunAsync(stop.Token);
        while (!File.Exists(config.MetadataPath) && !running.IsCompleted)
        {
            await Task.Delay(20, Cancel);
        }

        Assert.NotNull(await DaemonClient.TryStatusAsync(config, Cancel));
        await stop.CancelAsync();
        await running;
    }
}
