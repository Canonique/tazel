// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The Trash of .tazel/ directories and the copying it uses; they set TAZEL_HOME, so one at a time.</summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class TrashTests : IDisposable
{
    private readonly string _was = Environment.GetEnvironmentVariable(TazelHome.Variable) ?? "";
    private readonly string _home = Path.Combine(Path.GetTempPath(), "tazel-trash-home-" + Guid.NewGuid().ToString("N"));
    private readonly TemporaryModule _module = new();

    public TrashTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable(TazelHome.Variable, _home);
        _module.Write("MODULE.csx", TemporaryModule.ModuleFile);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(TazelHome.Variable, _was.Length == 0 ? null : _was);
        _module.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    private string State => Path.Combine(_module.Root, ".tazel");

    private void FillState(string text = "object code")
    {
        Directory.CreateDirectory(Path.Combine(State, "out", "lib"));
        File.WriteAllText(Path.Combine(State, "out", "lib", "a.o"), text);
        File.WriteAllText(Path.Combine(State, "notes.txt"), "kept");
    }

    private static async Task<(int Status, string Output)> RunAsync(string directory, params string[] args)
    {
        using var output = new StringWriter();
        var status = await Program.RunAsync(["--color", "never", .. args], directory, output, TestContext.Current.CancellationToken);
        return (status, output.ToString());
    }

    [Fact]
    public void TheFingerprintFollowsContentsAndNamesNotTimes()
    {
        FillState();
        var first = Trash.FingerprintOf(State);
        Assert.Matches("^[0-9a-f]{64}$", first);
        File.SetLastWriteTimeUtc(Path.Combine(State, "notes.txt"), DateTime.UtcNow.AddDays(-3));
        Assert.Equal(first, Trash.FingerprintOf(State));

        File.WriteAllText(Path.Combine(State, "notes.txt"), "changed");
        Assert.NotEqual(first, Trash.FingerprintOf(State));
        File.WriteAllText(Path.Combine(State, "notes.txt"), "kept");
        File.Move(Path.Combine(State, "notes.txt"), Path.Combine(State, "renamed.txt"));
        Assert.NotEqual(first, Trash.FingerprintOf(State));
    }

    [Fact]
    public async Task ExpungeMovesTheCacheToTheTrashAndRestoreBringsItBack()
    {
        FillState();
        var fingerprint = Trash.FingerprintOf(State);

        var (status, output) = await RunAsync(_module.Root, "clean", "--expunge");
        Assert.Equal(0, status);
        Assert.False(Directory.Exists(State));
        Assert.Contains(fingerprint[..12], output, StringComparison.Ordinal);

        var entry = Assert.Single(Trash.List());
        Assert.Equal(fingerprint, entry.Fingerprint);
        Assert.Equal(ConfigurationResolver.Canonical(_module.Root), entry.ModuleRoot);
        Assert.Equal("object code".Length + "kept".Length, entry.Bytes);

        (status, output) = await RunAsync(_module.Root, "trash", "list");
        Assert.Equal(0, status);
        Assert.Contains(fingerprint[..12], output, StringComparison.Ordinal);

        (status, output) = await RunAsync(_module.Root, "trash", "size");
        Assert.Equal(0, status);
        Assert.Contains("15 bytes in 1 entries", output, StringComparison.Ordinal);

        (status, _) = await RunAsync(_module.Root, "trash", "restore", fingerprint[..10]);
        Assert.Equal(0, status);
        Assert.Equal("object code", File.ReadAllText(Path.Combine(State, "out", "lib", "a.o")));
        Assert.Empty(Trash.List());
    }

    [Fact]
    public async Task RestoreIsRefusedWhileTheModuleHasACache()
    {
        FillState();
        await RunAsync(_module.Root, "clean", "--expunge");
        var entry = Assert.Single(Trash.List());
        FillState("a newer build");

        var (status, output) = await RunAsync(_module.Root, "trash", "restore", entry.Fingerprint);
        Assert.Equal(1, status);
        Assert.Contains("E0511", output, StringComparison.Ordinal);
        Assert.Equal("a newer build", File.ReadAllText(Path.Combine(State, "out", "lib", "a.o")));
        Assert.Single(Trash.List());
    }

    [Fact]
    public async Task TheSameContentsTwiceAreRefusedAndLeaveTheSourceAlone()
    {
        FillState();
        await RunAsync(_module.Root, "clean", "--expunge");
        FillState();

        var (status, output) = await RunAsync(_module.Root, "clean", "--expunge");
        Assert.Equal(1, status);
        Assert.Contains("E0511", output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(State, "out", "lib", "a.o")));
        Assert.Single(Trash.List());
    }

    [Fact]
    public async Task APrefixMustNameExactlyOneEntry()
    {
        FillState("first");
        await RunAsync(_module.Root, "clean", "--expunge");
        var entry = Assert.Single(Trash.List());
        // A second entry whose fingerprint starts the same: a copy of the first under a name that differs at the end.
        var last = entry.Location[^1] == '0' ? '1' : '0';
        Directory.CreateDirectory(entry.Location[..^1] + last);

        var ambiguous = Assert.Throws<TrashException>(() => Trash.Find(entry.Fingerprint[..10]));
        Assert.StartsWith($"2 Trash entries start with {entry.Fingerprint[..10]}; give more digits: ", ambiguous.Message, StringComparison.Ordinal);
        Assert.Equal(entry.Fingerprint, Trash.Find(entry.Fingerprint.ToUpperInvariant()).Fingerprint);
        Assert.Equal($"'{entry.Fingerprint[..7]}' is not a fingerprint: give at least 8 hexadecimal digits, as tazel trash list shows them",
            Assert.Throws<TrashException>(() => Trash.Find(entry.Fingerprint[..7])).Message);
        var other = new string(entry.Fingerprint[0] == 'f' ? 'e' : 'f', 64);
        Assert.Equal($"no Trash entry starts with {other}; tazel trash list shows them",
            Assert.Throws<TrashException>(() => Trash.Find(other)).Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ broken")]
    public async Task AnEntryWithoutItsRecordIsStillListedAndMeasured(string? record)
    {
        FillState();
        await RunAsync(_module.Root, "clean", "--expunge");
        var info = Directory.GetFiles(Path.GetDirectoryName(Assert.Single(Trash.List()).Location)!, "*", SearchOption.TopDirectoryOnly);
        var path = Assert.Single(info);
        if (record is null)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllText(path, record);
        }

        var entry = Assert.Single(Trash.List());

        Assert.Equal("(unknown)", entry.ModuleRoot);
        Assert.Equal("object code".Length + "kept".Length, entry.Bytes);
        var (status, output) = await RunAsync(_module.Root, "trash", "restore", entry.Fingerprint);
        Assert.Equal(1, status);
        Assert.Contains("(unknown), where this entry came from, no longer exists; nothing was restored", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyHonoursOlderThanAndDryRun()
    {
        FillState();
        await RunAsync(_module.Root, "clean", "--expunge");

        var (_, output) = await RunAsync(_module.Root, "trash", "empty", "--older-than", "1");
        Assert.Contains("removed 0 entries", output, StringComparison.Ordinal);
        (_, output) = await RunAsync(_module.Root, "trash", "empty", "--dry-run");
        Assert.Contains("would remove 1 entries", output, StringComparison.Ordinal);
        Assert.Single(Trash.List());

        var (status, _) = await RunAsync(_module.Root, "trash", "empty");
        Assert.Equal(0, status);
        Assert.Empty(Trash.List());
    }

    [Fact]
    public void AMoveAcrossFileSystemsCopiesChecksAndOnlyThenDeletes()
    {
        FillState();
        var fingerprint = Trash.FingerprintOf(State);
        var destination = Path.Combine(_home, "moved");

        Trash.Move(State, destination, fingerprint, forceCopy: true);
        Assert.False(Directory.Exists(State));
        Assert.Equal(fingerprint, Trash.FingerprintOf(destination));
        Assert.False(Directory.Exists(destination + ".partial"));
    }

    [Fact]
    public void AMoveWhoseCopyDiffersIsRefusedAndKeepsTheSource()
    {
        FillState();
        var destination = Path.Combine(_home, "moved");

        Assert.Throws<TrashException>(() => Trash.Move(State, destination, new string('0', 64), forceCopy: true));
        Assert.True(File.Exists(Path.Combine(State, "out", "lib", "a.o")));
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(destination + ".partial"));
    }

    private Trash.Entry Expunge(string text)
    {
        FillState(text);
        return Trash.MoveIn(_module.Root, State);
    }

    private void Age(Trash.Entry entry, TimeSpan by)
    {
        var info = entry.Location + Trash.InfoSuffix;
        var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(info))!;
        record["MovedAt"] = entry.MovedAt - by;
        File.WriteAllText(info, record.ToJsonString());
    }

    [Fact]
    public void TheAutomaticGcRemovesByAgeThenOldestBySize()
    {
        var old = Expunge("old");
        Age(old, TimeSpan.FromDays(40));
        var middle = Expunge("middle entry");
        Age(middle, TimeSpan.FromDays(2));
        var young = Expunge("young");

        var removed = Trash.Collect(TimeSpan.FromDays(30), young.Bytes + 4, TimeSpan.Zero);
        Assert.Equal([old.Fingerprint, middle.Fingerprint], removed.Select(entry => entry.Fingerprint).Order());
        Assert.Equal(young.Fingerprint, Assert.Single(Trash.List()).Fingerprint);
    }

    [Fact]
    public void TheAutomaticGcRunsAtMostOncePerInterval()
    {
        var entry = Expunge("aged");
        Age(entry, TimeSpan.FromDays(40));
        File.WriteAllText(Path.Combine(_home, Trash.CollectStamp), "recent");

        Assert.Empty(Trash.Collect(TimeSpan.FromDays(30), long.MaxValue, TimeSpan.FromDays(1)));
        Assert.Single(Trash.List());
        File.SetLastWriteTimeUtc(Path.Combine(_home, Trash.CollectStamp), DateTime.UtcNow.AddDays(-2));
        Assert.Single(Trash.Collect(TimeSpan.FromDays(30), long.MaxValue, TimeSpan.FromDays(1)));
    }

    [Fact]
    public void TheAutomaticGcSkipsWhileAnotherTazelHoldsItsLock()
    {
        var entry = Expunge("aged");
        Age(entry, TimeSpan.FromDays(40));
        using var held = new FileStream(Path.Combine(_home, Trash.CollectStamp), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Assert.Empty(Trash.Collect(TimeSpan.FromDays(30), long.MaxValue, TimeSpan.Zero));
        Assert.Single(Trash.List());
    }

    [Fact]
    public void TrashLimitsComeFromTheUsersOptionsOnly()
    {
        Directory.CreateDirectory(Path.Combine(_home, "User"));
        File.WriteAllText(Path.Combine(_home, "User", "tazel_options.txt"), "trash-max-age: 7;\ntrash-max-size: 512;\n");
        var options = Dsl.Options.TazelOptionsFile.Effective(_module.Root).Options;
        Assert.Equal(7, options.TrashMaxAgeDays);
        Assert.Equal(512, options.TrashMaxSizeMiB);

        _module.Write("tazel_options.txt", "trash-max-age: 1;\n");
        var error = Assert.Throws<Dsl.Options.TazelOptionsException>(() => Dsl.Options.TazelOptionsFile.Effective(_module.Root));
        Assert.Contains("only the user's own", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TrashLimitsKeepTheirDefaultsAndRefuseBadValues()
    {
        var defaults = new Dsl.Options.TazelOptions();
        Assert.Equal(30, defaults.TrashMaxAgeDays);
        Assert.Equal(10240, defaults.TrashMaxSizeMiB);

        Directory.CreateDirectory(Path.Combine(_home, "User"));
        File.WriteAllText(Path.Combine(_home, "User", "tazel_options.txt"), "trash-max-age: soon;\n");
        Assert.Throws<Dsl.Options.TazelOptionsException>(() => Dsl.Options.TazelOptionsFile.Effective(_module.Root));
    }

    [Theory]
    [InlineData("trash")]
    [InlineData("trash lst")]
    [InlineData("trash restore")]
    [InlineData("trash list --dry-run")]
    [InlineData("trash empty --older-than soon")]
    public void BadTrashCommandLinesAreRefused(string line) =>
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(line.Split(' ')));

    [Fact]
    public void AShortOrUnknownFingerprintIsRefused()
    {
        Assert.Throws<TrashException>(() => Trash.Find("abc"));
        Assert.Throws<TrashException>(() => Trash.Find("0123456789"));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void FileCloneKeepsTheSourcesModeWhicheverWayItCopies()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix modes");
        var source = Path.Combine(_home, "tool");
        File.WriteAllBytes(source, new byte[FileClone.Threshold * 2]);
        const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(source, Executable);

        var destination = Path.Combine(_home, "tool-copy");
        FileClone.Copy(source, destination);
        Assert.Equal(Executable, File.GetUnixFileMode(destination));
    }

    [Fact]
    public void FileCloneNeverRemovesAFileThatWasAlreadyThere()
    {
        var source = Path.Combine(_home, "big.bin");
        File.WriteAllBytes(source, new byte[FileClone.Threshold * 2]);
        var destination = Path.Combine(_home, "already-there");
        File.WriteAllBytes(destination, []);

        Assert.Throws<IOException>(() => FileClone.Copy(source, destination));
        Assert.True(File.Exists(destination));
        Assert.Equal(0, new FileInfo(destination).Length);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(200_000)]
    public void FileCloneCopiesExactlyWhicheverWayItCopies(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        var source = Path.Combine(_home, "source.bin");
        var destination = Path.Combine(_home, "copy.bin");
        File.WriteAllBytes(source, bytes);

        var how = FileClone.Copy(source, destination);
        Assert.Equal(bytes, File.ReadAllBytes(destination));
        if (length < FileClone.Threshold)
        {
            Assert.Equal(FileClone.Result.Copied, how);
        }

        // Writing to the copy never changes the original, cloned or not.
        File.WriteAllBytes(destination, [1, 2, 3]);
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }
}
