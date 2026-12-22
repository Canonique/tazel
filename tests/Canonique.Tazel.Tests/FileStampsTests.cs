// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The stamps by which the Cadre Celeste graph decides, without reading a file, that it did not change.</summary>
public sealed class FileStampsTests
{
    [Fact]
    public void AFileKeepsItsStampUntilItIsTouched()
    {
        using var module = new TemporaryModule();
        module.Write("a.c", "int a;");
        var path = Path.Combine(module.Root, "a.c");
        var first = FileStamps.Of(path);
        Assert.NotNull(first);
        Assert.Equal(first, FileStamps.Of(path));

        module.Write("a.c", "int a = 1;");
        Assert.NotEqual(first!.Value.Stamp, FileStamps.Of(path)!.Value.Stamp);
    }

    [Fact]
    public void NoFileAndADirectoryHaveNoStamp()
    {
        using var module = new TemporaryModule();
        module.Write("dir/a.c", "x");
        Assert.Null(FileStamps.Of(Path.Combine(module.Root, "missing.c")));
        Assert.Null(FileStamps.Of(Path.Combine(module.Root, "dir")));
        Assert.Null(FileStamps.Of(Path.Combine(module.Root, "dir", "a.c", "below")));
    }

    [Fact]
    public void AChangeThatKeepsSizeAndModificationTimeChangesTheStamp()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsWindows(),
            "macOS and the BSDs stamp a file by size and modification time only");
        using var module = new TemporaryModule();
        module.Write("a.c", "int a = 1;");
        var path = Path.Combine(module.Root, "a.c");
        var modified = File.GetLastWriteTimeUtc(path);
        var before = FileStamps.Of(path)!.Value.Stamp;

        // The same size and, put back, the same modification time: what `cp -p` and `touch -r` leave.
        Thread.Sleep(20);
        File.WriteAllText(path, "int a = 2;");
        File.SetLastWriteTimeUtc(path, modified);
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));

        Assert.NotEqual(before, FileStamps.Of(path)!.Value.Stamp);
    }

    [Fact]
    public void AFileReplacedByAnotherChangesTheStamp()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsWindows(),
            "macOS and the BSDs stamp a file by size and modification time only");
        using var module = new TemporaryModule();
        module.Write("a.c", "int a = 1;").Write("b.c", "int a = 2;");
        var path = Path.Combine(module.Root, "a.c");
        var other = Path.Combine(module.Root, "b.c");
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(path));
        var before = FileStamps.Of(path)!.Value.Stamp;

        File.Move(other, path, overwrite: true);

        Assert.NotEqual(before, FileStamps.Of(path)!.Value.Stamp);
    }

    [Fact]
    public void TheTouchedTimeIsRecent()
    {
        using var module = new TemporaryModule();
        module.Write("a.c", "x");
        var touched = FileStamps.Of(Path.Combine(module.Root, "a.c"))!.Value.Touched;
        Assert.InRange(DateTime.UtcNow - touched, TimeSpan.FromSeconds(-5), TimeSpan.FromMinutes(1));
    }
}
