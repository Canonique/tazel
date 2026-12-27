// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Toolchain archives (Platforms.md §3): pinned, fetched once into $TAZEL_HOME/Toolchains/, unpacked safely.</summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class ToolchainArchiveTests : IDisposable
{
    private readonly string _was = Environment.GetEnvironmentVariable(TazelHome.Variable) ?? "";
    private readonly string _home = Path.Combine(Path.GetTempPath(), "tazel-toolchains-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _server = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly string _base;
    private int _requests;
    private TaskCompletionSource? _hold;

    public ToolchainArchiveTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable(TazelHome.Variable, _home);
        var port = FreePort();
        _base = $"http://127.0.0.1:{port}/";
        _server.Prefixes.Add(_base);
        _server.Start();
        _ = Task.Run(ServeAsync);
    }

    public void Dispose()
    {
        _server.Close();
        Environment.SetEnvironmentVariable(TazelHome.Variable, _was.Length == 0 ? null : _was);
        Directory.Delete(_home, recursive: true);
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private async Task ServeAsync()
    {
        while (_server.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _server.GetContextAsync();
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            _requests++;
            if (_hold is { } hold)
            {
                await hold.Task;
            }

            var name = context.Request.Url!.AbsolutePath.TrimStart('/');
            if (_files.TryGetValue(name, out var bytes))
            {
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            else
            {
                context.Response.StatusCode = 404;
            }

            context.Response.Close();
        }
    }

    private static byte[] TarXz(params (string Name, string? Text, string? Link)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var xz = new LzmaNet.XzCompressStream(buffer, new LzmaNet.XzCompressOptions { Threads = 1 }, leaveOpen: true))
        using (var tar = new TarWriter(xz, TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var (name, text, link) in entries)
            {
                var entry = new PaxTarEntry(link is not null ? TarEntryType.SymbolicLink : text is null ? TarEntryType.Directory : TarEntryType.RegularFile, name)
                {
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                };
                if (link is not null)
                {
                    entry.LinkName = link;
                }
                else if (text is not null)
                {
                    entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text));
                }

                tar.WriteEntry(entry);
            }
        }

        return buffer.ToArray();
    }

    private string Serve(string name, byte[] bytes)
    {
        _files[name] = bytes;
        return _base + name;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public void AnArchiveIsFetchedOnceCheckedAndUnpacked()
    {
        var bytes = TarXz(("zig-1/", null, null), ("zig-1/zig", "#!/bin/sh\n", null), ("zig-1/lib/std.zig", "pub fn x() void {}\n", null),
            ("zig-1/zig-alias", null, "zig"));
        var url = Serve("zig-1.tar.xz", bytes);
        var zig = Toolchain.Archive(url, Sha(bytes)).File("zig");
        Assert.True(ToolchainArchives.IsReference(zig));

        var path = ToolchainArchives.Resolve(zig, "test");
        Assert.Equal("#!/bin/sh\n", File.ReadAllText(path));
        Assert.StartsWith(Path.Combine(_home, "Toolchains", Sha(bytes)), path, StringComparison.Ordinal);
        Assert.True(Directory.Exists(ToolchainArchives.Resolve(Toolchain.Archive(url, Sha(bytes)).Directory("lib"), "test")));
        Assert.True(File.Exists(ToolchainArchives.Resolve(Toolchain.Archive(url, Sha(bytes)).File("zig-alias"), "test")));
        Assert.Equal(1, _requests);

        // A second resolution takes the store and asks the network nothing.
        Assert.Equal(path, ToolchainArchives.Resolve(zig, "test"));
        Assert.Equal(1, _requests);
        var missing = Assert.Throws<ProjectException>(() => ToolchainArchives.Resolve(Toolchain.Archive(url, Sha(bytes)).File("bin/clang"), "test"));
        Assert.Contains("has no bin/clang", missing.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("../elsewhere")]
    [InlineData("t/../../elsewhere")]
    [InlineData("<absolute>")]
    [InlineData("gone")]
    public void AMarkerThatNamesNoDirectoryOfTheArchiveIsNotFollowed(string marker)
    {
        var elsewhere = Path.Combine(_home, "Toolchains", "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "tool"), "not from the archive");
        var bytes = TarXz(("t/", null, null), ("t/tool", "from the archive", null));
        var tool = Toolchain.Archive(Serve("t.tar.xz", bytes), Sha(bytes)).File("tool");
        var path = ToolchainArchives.Resolve(tool, "test");
        File.WriteAllText(Path.Combine(_home, "Toolchains", Sha(bytes), ".tazel-complete"), marker == "<absolute>" ? elsewhere : marker);

        // The archive is fetched, checked and unpacked again.
        Assert.Equal(path, ToolchainArchives.Resolve(tool, "test"));
        Assert.Equal("from the archive", File.ReadAllText(path));
        Assert.Equal(2, _requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../elsewhere")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void WhatIsNoSha256NamesNothingInTheStore(string sha256)
    {
        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(sha256, _base + "t.tar.xz", "test"));
        Assert.Contains("is not the SHA-256", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, _requests);
    }

    [Fact]
    public void ALinkInPlaceOfTheUnpackedDirectoryIsNotFollowed()
    {
        var elsewhere = Path.Combine(_home, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "tool"), "not from the archive");
        var bytes = TarXz(("t/", null, null), ("t/tool", "from the archive", null));
        var tool = Toolchain.Archive(Serve("t.tar.xz", bytes), Sha(bytes)).File("tool");
        var path = ToolchainArchives.Resolve(tool, "test");
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        Directory.CreateSymbolicLink(Path.GetDirectoryName(path)!, elsewhere);

        Assert.Equal(path, ToolchainArchives.Resolve(tool, "test"));
        Assert.Equal("from the archive", File.ReadAllText(path));
        // Making room for the archive removed the link, not what it led to.
        Assert.Equal("not from the archive", File.ReadAllText(Path.Combine(elsewhere, "tool")));
    }

    [Fact]
    public void AnArchiveThatIsNotItsSha256IsNeverUnpacked()
    {
        var bytes = TarXz(("t/", null, null), ("t/tool", "x", null));
        var url = Serve("t.tar.xz", bytes);
        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Resolve(Toolchain.Archive(url, new string('0', 64)).File("tool"), "test"));
        Assert.Contains("nothing of it was unpacked", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_home, "Toolchains", new string('0', 64))));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/../../escape")]
    [InlineData("/abs")]
    public void AnEntryOutsideTheArchiveIsRefused(string name)
    {
        var bytes = TarXz(("a/", null, null), (name, "x", null));
        var url = Serve($"bad-{Guid.NewGuid():N}.tar.xz", bytes);
        Assert.Throws<ProjectException>(() => ToolchainArchives.Resolve(Toolchain.Archive(url, Sha(bytes)).File("x"), "test"));
        Assert.False(File.Exists(Path.Combine(_home, "escape")));
    }

    [Fact]
    public void ALinkOutOfTheArchiveIsRefused()
    {
        var bytes = TarXz(("a/", null, null), ("a/link", null, "../../../etc/passwd"));
        var url = Serve("link.tar.xz", bytes);
        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Resolve(Toolchain.Archive(url, Sha(bytes)).File("link"), "test"));
        Assert.Contains("outside the archive", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ZipArchivesAreUnpackedToo()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("zig-win/zig.exe").Open());
            writer.Write("MZ");
        }

        var bytes = buffer.ToArray();
        var url = Serve("zig-win.zip", bytes);
        Assert.Equal("MZ", File.ReadAllText(ToolchainArchives.Resolve(Toolchain.Archive(url, Sha(bytes)).File("zig.exe"), "test")));
    }

    [Fact]
    public void AMissingArchiveSaysSo()
    {
        var error = Assert.Throws<ProjectException>(() =>
            ToolchainArchives.Resolve(Toolchain.Archive(_base + "nothing.tar.xz", new string('1', 64)).File("x"), "test"));
        Assert.Contains("answered 404", error.Message, StringComparison.Ordinal);
    }

    // A tar holding nothing but its two closing blocks of zeros.
    private static byte[] EndOfTarXz()
    {
        using var buffer = new MemoryStream();
        using (var xz = new LzmaNet.XzCompressStream(buffer, new LzmaNet.XzCompressOptions { Threads = 1 }, leaveOpen: true))
        {
            xz.Write(new byte[1024]);
        }

        return buffer.ToArray();
    }

    private static byte[] TarGz(params PaxTarEntry[] entries)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            Array.ForEach(entries, tar.WriteEntry);
        }

        return buffer.ToArray();
    }

    private static PaxTarEntry TarFile(string name, string text, UnixFileMode mode = UnixFileMode.UserRead) =>
        new(TarEntryType.RegularFile, name) { Mode = mode, DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };

    private static PaxTarEntry TarLink(TarEntryType type, string name, string target) => new(type, name) { LinkName = target };

    [Fact]
    public void AHardLinkIsACopyOfTheFileItNames()
    {
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        var bytes = TarGz(TarFile("gcc/bin/gcc", "the compiler", mode), TarLink(TarEntryType.HardLink, "gcc/other/bin/gcc-15", "gcc/bin/gcc"),
            TarLink(TarEntryType.HardLink, "gcc/bin/again", "gcc/other/bin/gcc-15"), TarLink(TarEntryType.SymbolicLink, "gcc/bin/cc", "../other/bin/gcc-15"));
        var top = ToolchainArchives.Ensure(Sha(bytes), Serve("hard.tar.gz", bytes), "cc");

        foreach (var name in new[] { "bin/gcc", "other/bin/gcc-15", "bin/again", "bin/cc" })
        {
            var file = Path.Combine(top, name);
            Assert.Equal("the compiler", File.ReadAllText(file));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(mode, File.GetUnixFileMode(file));
            }
        }

        // Each is a file of its own.
        var changed = Path.Combine(top, "other", "bin", "gcc-15");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(changed, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.AppendAllText(changed, ", changed");
        Assert.Equal("the compiler", File.ReadAllText(Path.Combine(top, "bin", "gcc")));
        Assert.Equal("the compiler", File.ReadAllText(Path.Combine(top, "bin", "again")));
    }

    [Fact]
    public void AHardLinkToAFileNobodyMayReadIsACopyToo()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "files have no mode there");
        const UnixFileMode mode = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        var bytes = TarGz(TarFile("a/f", "secret", mode), TarLink(TarEntryType.HardLink, "a/g", "a/f"));
        var top = ToolchainArchives.Ensure(Sha(bytes), Serve("unreadable.tar.gz", bytes), "cc");
        Assert.All(new[] { "f", "g" }, name =>
        {
            var file = new FileInfo(Path.Combine(top, name));
            Assert.Equal((6L, mode), (file.Length, file.UnixFileMode));
        });
    }

    [Theory]
    [InlineData("later", "a/z", "is a hard link to 'a/z', which is no file that comes before it in the archive")]
    [InlineData("itself", "a/hard", "is a hard link to 'a/hard', which is no file that comes before it in the archive")]
    [InlineData("missing", "a/none", "is a hard link to 'a/none', which is no file that comes before it in the archive")]
    [InlineData("directory", "a/d", "is a hard link to 'a/d', which is no file that comes before it in the archive")]
    [InlineData("other-top", "b/f", "is a hard link to 'b/f', which is no file that comes before it in the archive")]
    [InlineData("a-link", "a/link", "is a hard link to 'a/link', which is no file that comes before it in the archive")]
    [InlineData("through-a-link", "a/dirlink/f", "is a hard link to 'a/dirlink/f', which is no file that comes before it in the archive")]
    [InlineData("absolute", "/etc/hostname", "'/etc/hostname' is not a path inside the archive")]
    [InlineData("above", "a/../../f", "'a/../../f' is not a path inside the archive")]
    public void AHardLinkToAnythingElseIsRefused(string how, string target, string said)
    {
        var bytes = TarGz(new PaxTarEntry(TarEntryType.Directory, "a/d/"), TarFile("a/d/f", "x"), TarLink(TarEntryType.SymbolicLink, "a/link", "d/f"),
            TarLink(TarEntryType.SymbolicLink, "a/dirlink", "d"), TarLink(TarEntryType.HardLink, "a/hard", target), TarFile("a/z", "later"));
        var url = Serve($"{how}.tar.gz", bytes);
        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(Sha(bytes), url, "cc"));
        Assert.Contains(said, error.Message, StringComparison.Ordinal);
        AssertNothingIsLeft();
    }

    [Fact]
    public void ACopyForAHardLinkCountsInFull()
    {
        var file = Path.Combine(Directory.CreateDirectory(_home).FullName, "file");
        File.WriteAllText(file, "ten bytes!");
        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.CopyHardLinkBounded(file, file + "1", 9, "too much"));
        Assert.Equal("too much", error.Message);
        Assert.False(File.Exists(file + "1"));
        Assert.Equal(10, ToolchainArchives.CopyHardLinkBounded(file, file + "1", 10, "too much"));
    }

    private static byte[] Zip(params string[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
            }
        }

        return buffer.ToArray();
    }

    [Fact]
    public void ALinkToADirectoryLeadsThere()
    {
        var bytes = TarXz(("a/", null, null), ("a/d", null, "sub"), ("a/sub/", null, null), ("a/sub/x", "content", null));
        var url = Serve("directory-link.tar.xz", bytes);

        var x = ToolchainArchives.Resolve(Toolchain.Archive(url, Sha(bytes)).File("sub/x"), "cc");

        var link = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(x)!)!, "d"));
        Assert.Equal("sub", link.LinkTarget);
        Assert.Equal("content", File.ReadAllText(Path.Combine(link.FullName, "x")));
    }

    // a/p/q/r/d leads to a/p, so each ".." after it starts one directory higher than the text of a target says.
    [Theory]
    [InlineData("after a link")]
    [InlineData("before the link it goes through")]
    [InlineData("after a chain of links")]
    [InlineData("behind a link that comes first")]
    [InlineData("to beside the top directory")]
    public void ALinkThatLeavesTheArchiveThroughAnotherLinkIsRefused(string how)
    {
        (string, string?, string?) down = ("a/p/q/r/d", null, "../..");
        (string, string?, string?) out_ = ("a/l", null, "p/q/r/d/../../../../secret");
        (string, string?, string?)[] links = how switch
        {
            "after a link" => [down, out_],
            "before the link it goes through" => [out_, down],
            "after a chain of links" =>
                [down, ("a/p/q/r/c", null, "d"), ("a/p/q/r/b", null, "c"), ("a/l", null, "p/q/r/b/../../../../secret")],
            "behind a link that comes first" => [("a/l", null, "m"), ("a/m", null, "p/q/r/d/../../../../secret"), down],
            // To what is beside a/ while the archive is unpacked.
            _ => [("a/p/q/up", null, ".."), ("a/l", null, "p/q/up/../../secret")],
        };
        var bytes = TarXz([("a/", null, null), ("a/p/q/r/", null, null), .. links]);
        var url = Serve("leaves.tar.xz", bytes);
        // Where the links above lead, outside the archive.
        var secret = Path.Combine(_home, "secret");
        File.WriteAllText(secret, "not of the archive");

        var read = "";
        var error = Record.Exception(() =>
        {
            var top = ToolchainArchives.Ensure(Sha(bytes), url, "cc");
            read = File.ReadAllText(Path.Combine(top, "l"));
        });

        Assert.Equal("", read);
        var refused = Assert.IsType<ProjectException>(error);
        Assert.StartsWith($"cc: {url}: a symbolic link resolves to '", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith("', outside the archive", refused.Message, StringComparison.Ordinal);
        AssertNothingIsLeft();
        Assert.Equal("not of the archive", File.ReadAllText(secret));
    }

    // As the archives of LLVM, GCC and Zig have them: to files, directories and other links, with ".." in them.
    [Fact]
    public void TheLinksOfAToolchainLeadWhereTheySay()
    {
        var bytes = TarXz(
            ("a/", null, null),
            ("a/lib64", null, "lib"),
            ("a/bin/cc", null, "clang"),
            ("a/bin/here", null, "./clang"),
            ("a/bin/clang", null, "clang-22"),
            ("a/bin/clang-22", "compiler", null),
            ("a/bin/libfoo.so", null, "../lib/libfoo.so.1"),
            ("a/bin/through", null, "../lib64/libfoo.so.1"),
            ("a/bin/back", null, "../lib64/../bin/clang"),
            ("a/bin/again", null, "../../a/lib/libfoo.so.1"),
            ("a/include", null, "share/include"),
            ("a/share/include", null, "../headers"),
            ("a/headers/x.h", "header", null),
            ("a/later", null, "missing/thing"),
            ("a/lib/libfoo.so.1", "library", null));

        var top = ToolchainArchives.Ensure(Sha(bytes), Serve("toolchain.tar.xz", bytes), "cc");

        string Read(params string[] parts) => File.ReadAllText(Path.Combine([top, .. parts]));
        Assert.Equal("compiler", Read("bin", "cc"));
        Assert.Equal("compiler", Read("bin", "here"));
        Assert.Equal("compiler", Read("bin", "back"));
        Assert.All(new[] { "libfoo.so", "through", "again" }, name => Assert.Equal("library", Read("bin", name)));
        Assert.Equal("library", Read("lib64", "libfoo.so.1"));
        // Links to directories that are links themselves, one of them made before the other.
        Assert.Equal("header", Read("include", "x.h"));
        Assert.Equal("header", Read("share", "include", "x.h"));
        Assert.NotNull(new FileInfo(Path.Combine(top, "later")).LinkTarget);
    }

    [Theory]
    [InlineData("a/l", "l", null, null)]
    [InlineData("a/l", "m", "a/m", "l")]
    [InlineData("a/l", "l/x", null, null)]
    [InlineData("a/l", "m/x", "a/m", "l")]
    public void ALoopOfLinksIsRefused(string name, string target, string? other, string? otherTarget)
    {
        (string, string?, string?)[] links = other is null ? [(name, null, target)] : [(name, null, target), (other, null, otherTarget)];
        var bytes = TarXz([("a/", null, null), .. links]);
        var url = Serve("loop.tar.xz", bytes);

        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(Sha(bytes), url, "cc"));

        Assert.StartsWith($"cc: {url}: '", error.Message, StringComparison.Ordinal);
        Assert.EndsWith("' leads into a loop of symbolic links", error.Message, StringComparison.Ordinal);
        AssertNothingIsLeft();
    }

    // Linux follows forty links for one path, and one more is ELOOP.
    [Theory]
    [InlineData(40, true)]
    [InlineData(41, false)]
    public void AChainOfLinksIsAsLongAsLinuxFollows(int links, bool taken)
    {
        var bytes = TarXz([("a/", null, null), ("a/l0", "end", null), .. Enumerable.Range(1, links).Select(i => ($"a/l{i}", (string?)null, (string?)$"l{i - 1}"))]);
        var url = Serve("chain.tar.xz", bytes);

        if (taken)
        {
            var root = ToolchainArchives.Ensure(Sha(bytes), url, "cc");
            Assert.All(Enumerable.Range(1, links), i => Assert.Equal($"l{i - 1}", new FileInfo(Path.Combine(root, $"l{i}")).LinkTarget));
            // An archive may be meant for a worker with Linux, so all of it is taken here too; macOS itself follows 32, with /var among them.
            Assert.Equal("end", File.ReadAllText(Path.Combine(root, $"l{(OperatingSystem.IsMacOS() ? 30 : links)}")));
            return;
        }

        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(Sha(bytes), url, "cc"));
        Assert.EndsWith("' leads into a loop of symbolic links", error.Message, StringComparison.Ordinal);
        AssertNothingIsLeft();
    }

    // TarWriter writes no empty link name, so one is blanked in a header it wrote and the checksum done again.
    [Fact]
    public void ALinkToNothingAtAllIsRefused()
    {
        using var buffer = new MemoryStream();
        using (var tar = new TarWriter(buffer, TarEntryFormat.Ustar, leaveOpen: true))
        {
            tar.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, "a/sub/l") { LinkName = "x" });
        }

        var raw = buffer.ToArray();
        var header = raw.AsSpan(0, 512);
        header[157..257].Clear();
        header[148..156].Fill((byte)' ');
        var sum = 0;
        foreach (var value in header)
        {
            sum += value;
        }

        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header[148..156]);
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(raw);
        }

        var bytes = packed.ToArray();
        var url = Serve("nothing.tar.gz", bytes);

        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(Sha(bytes), url, "cc"));

        Assert.Equal($"cc: {url}: a symbolic link points to '', outside the archive", error.Message);
        AssertNothingIsLeft();
    }

    private void AssertNothingIsLeft() =>
        Assert.Empty(Directory.GetDirectories(Path.Combine(_home, "Toolchains")));

    [Theory]
    [InlineData("empty.tar.xz", "is empty")]
    [InlineData("empty.zip", "is empty")]
    [InlineData("two-tops.tar.xz", "'b/x' is not below a/")]
    [InlineData("two-tops.zip", "'b/x' is not below a/")]
    [InlineData("through-a-link.tar.xz", "'a/d/inner' traverses a symbolic link")]
    public void AnArchiveThatIsNotOneDirectoryOfFilesIsRefused(string name, string said)
    {
        var bytes = name switch
        {
            "empty.tar.xz" => EndOfTarXz(),
            "empty.zip" => Zip(),
            "two-tops.tar.xz" => TarXz(("a/", null, null), ("b/x", "x", null)),
            "two-tops.zip" => Zip("a/x", "b/x"),
            _ => TarXz(("a/", null, null), ("a/sub/", null, null), ("a/d", null, "sub"), ("a/d/inner", null, "x")),
        };
        var url = Serve(name, bytes);

        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Resolve(Toolchain.Archive(url, Sha(bytes)).File("x"), "cc"));

        Assert.StartsWith("cc: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(said, error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_home, "Toolchains", Sha(bytes), ".tazel-toolchain")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_home, "Toolchains"), "*.unpack"));
    }

    [Fact]
    public void AServerThatIsNotThereIsSaidWithTheAddress()
    {
        var url = $"http://127.0.0.1:{FreePort()}/tool.tar.xz";

        var error = Assert.Throws<ProjectException>(() =>
            ToolchainArchives.Resolve(Toolchain.Archive(url, new string('2', 64)).File("x"), "cc"));

        Assert.StartsWith($"cc: the toolchain archive {url} could not be fetched: ", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoThatNeedOneArchiveDownloadItOnce()
    {
        var bytes = TarXz(("t/", null, null), ("t/tool", "x", null));
        var reference = Toolchain.Archive(Serve("once.tar.xz", bytes), Sha(bytes)).File("tool");
        _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => ToolchainArchives.Resolve(reference, "cc"), TestContext.Current.CancellationToken);
        while (Volatile.Read(ref _requests) == 0)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        // The second finds the archive locked by the first and sleeps between its tries.
        string? found = null;
        var second = new Thread(() => found = ToolchainArchives.Resolve(reference, "cc"));
        second.Start();
        while (!second.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin))
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        _hold.SetResult();
        var path = await first;
        second.Join();

        Assert.Equal(path, found);
        Assert.Equal(1, _requests);
    }

    [Theory]
    [InlineData("http://example.com/a.tar.xz", "https://")]
    [InlineData("ftp://example.com/a.tar.xz", "https://")]
    [InlineData("https://example.com/a.tar.xz", "SHA-256")]
    public void TheDslChecksAddressAndHash(string url, string said)
    {
        var error = Assert.Throws<DslException>(() => Toolchain.Archive(url, said == "SHA-256" ? "ABC" : new string('a', 64)));
        Assert.Contains(said, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("/x")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("")]
    public void PathsInsideTheArchiveAreChecked(string path) =>
        Assert.Throws<DslException>(() => Toolchain.Archive("https://example.com/a.tar.xz", new string('a', 64)).File(path));

    [Theory]
    [InlineData("escape")]
    [InlineData("upper")]
    public void AHandWrittenReferenceWithABadSha256IsNotAReference(string kind)
    {
        // 64 characters, as a SHA-256, but a path out of the store, or not lower-case hexadecimal.
        var sha256 = kind == "escape" ? string.Concat(Enumerable.Repeat("../", 21)) + "x" : new string('A', 64);
        Assert.Equal(64, sha256.Length);
        var reference = $"tazel-toolchain:{sha256}:bin/zig:https://example.com/zig.tar.xz";
        Assert.False(ToolchainArchives.IsReference(reference));
        Assert.Throws<ProjectException>(() => ToolchainArchives.Resolve(reference, "test"));
        Assert.False(Directory.Exists(Path.Combine(_home, "Toolchains")));
    }

    [Theory]
    [InlineData("../../etc/passwd", "https://example.com/a.tar.xz")]
    [InlineData("bin//zig", "https://example.com/a.tar.xz")]
    [InlineData("bin/zig", "http://example.com/a.tar.xz")]
    [InlineData("bin/zig", "file:///etc/a.tar.xz")]
    public void AHandWrittenReferenceWithABadPathOrAddressIsNotAReference(string path, string url) =>
        Assert.False(ToolchainArchives.IsReference($"tazel-toolchain:{new string('a', 64)}:{path}:{url}"));

    [Fact]
    public async Task ToolchainFetchDownloadsWhatTheRegisteredToolchainsName()
    {
        var bytes = TarXz(("zig-2/", null, null), ("zig-2/zig", "#!/bin/sh\n", null));
        var url = Serve("zig-2.tar.xz", bytes);
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile + "\ntoolchains = Toolchains.Define(\"//toolchains:zig\");\n")
            .Write("toolchains/BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                using Canonique.Tazel.Dsl.Common;
                var zig = Toolchain.Archive("{{url}}", "{{Sha(bytes)}}");
                Zig.Toolchain("zig", new() { ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}}, TargetPlatform = Platform.LinuxMuslAmd64, Tools = new() { Zig = zig.File("zig") } });
                """);
        var (status, output) = await module.TazelAsync(".", "--color", "never", "toolchain", "fetch");
        Assert.True(status == 0, output);
        Assert.Contains("1 file of toolchain archives are in the store", output, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(_home, "Toolchains", Sha(bytes))));
    }
}
