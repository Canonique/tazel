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
