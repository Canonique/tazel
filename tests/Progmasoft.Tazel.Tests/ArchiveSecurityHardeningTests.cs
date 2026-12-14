// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using LzmaNet;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Dsl.Configuration;
using Progmasoft.Tazel.Packaging;
using Progmasoft.Tazel.Project;
using Xunit;

namespace Progmasoft.Tazel.Tests;

/// <summary>Security regression tests for archive extraction in <see cref="ToolchainArchives"/> and <see cref="TazelPackageArchive"/>.</summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class ArchiveSecurityHardeningTests : IDisposable
{
    private readonly string _previousHome = Environment.GetEnvironmentVariable(TazelHome.Variable) ?? string.Empty;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-archsec-" + Guid.NewGuid().ToString("N"));

    public ArchiveSecurityHardeningTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(TazelHome.Variable, Path.Combine(_root, "home"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(TazelHome.Variable, _previousHome.Length == 0 ? null : _previousHome);
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient cleanup locks on Windows.
        }
    }

    private static byte[] MakeTarGz(params TarEntry[] entries)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    private static byte[] MakeTarXz(params TarEntry[] entries)
    {
        using var output = new MemoryStream();
        using (var xz = new XzCompressStream(output, new XzCompressOptions(), leaveOpen: true))
        using (var writer = new TarWriter(xz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    private static PaxTarEntry RegularEntry(string name, string content) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };

    private static PaxTarEntry SymlinkEntry(string name, string linkTarget) =>
        new(TarEntryType.SymbolicLink, name) { LinkName = linkTarget };

    [Fact]
    public void TazelPackageArchiveRejectsColonDriveLetterEntry()
    {
        var archiveBytes = MakeTarXz(RegularEntry("C:/MODULE.csx", "module = Module.Define(new());\n"));
        var archivePath = Path.Combine(_root, "drive.tazel.tar.xz");
        File.WriteAllBytes(archivePath, archiveBytes);

        var dest = Path.Combine(_root, "dest");
        var err = Assert.Throws<TazelPackageException>(() =>
            TazelPackageArchive.Unpack(archivePath, dest, "MODULE.csx"));
        Assert.Contains("not a path inside the archive", err.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CopyBoundedCountsActualBytesAndRejectsOverflow()
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("0123456789"));
        using var dest = new MemoryStream();
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var written = ToolchainArchives.CopyBounded(source, dest, 10, "too large", hasher);
        Assert.Equal(10, written);
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("0123456789"))),
            Convert.ToHexStringLower(hasher.GetHashAndReset()));

        using var tooBig = new MemoryStream(Encoding.UTF8.GetBytes("0123456789X"));
        using var dest2 = new MemoryStream();
        var err = Assert.Throws<ProjectException>(() =>
            ToolchainArchives.CopyBounded(tooBig, dest2, 10, "exceeded limit", null));
        Assert.Contains("exceeded limit", err.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolchainArchivesRejectsSymlinkChainEscapeInTar()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var cancel = TestContext.Current.CancellationToken;
        // First symlink reduces depth inside top; second symlink traverses the first and escapes top.
        var tarBytes = MakeTarGz(
            new PaxTarEntry(TarEntryType.Directory, "top/"),
            new PaxTarEntry(TarEntryType.Directory, "top/a/"),
            new PaxTarEntry(TarEntryType.Directory, "top/a/x/"),
            new PaxTarEntry(TarEntryType.Directory, "top/a/x/e/"),
            new PaxTarEntry(TarEntryType.Directory, "top/a/x/e/f/"),
            new PaxTarEntry(TarEntryType.Directory, "top/a/b/"),
            new PaxTarEntry(TarEntryType.Directory, "top/a/b/c/"),
            SymlinkEntry("top/a/b/c/d", "../../x"),
            SymlinkEntry("top/a/b/c/d/e/f/g", "../../../../../escape"));

        var sha = Convert.ToHexStringLower(SHA256.HashData(tarBytes));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var server = new HttpListener();
        var url = $"http://127.0.0.1:{port}/evil.tar.gz";
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var serveTask = Task.Run(async () =>
        {
            var ctx = await server.GetContextAsync();
            ctx.Response.ContentLength64 = tarBytes.Length;
            await ctx.Response.OutputStream.WriteAsync(tarBytes, cancel);
            ctx.Response.Close();
        }, cancel);

        try
        {
            var err = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(sha, url, "test"));
            Assert.Contains("symbolic link", err.Message, StringComparison.Ordinal);
        }
        finally
        {
            server.Close();
            await serveTask;
        }
    }

    [Fact]
    public async Task ToolchainArchivesRejectsSymlinkWithColonTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var cancel = TestContext.Current.CancellationToken;
        var tarBytes = MakeTarGz(
            new PaxTarEntry(TarEntryType.Directory, "top/"),
            SymlinkEntry("top/link", "C:/Windows/win.ini"));

        var sha = Convert.ToHexStringLower(SHA256.HashData(tarBytes));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var server = new HttpListener();
        var url = $"http://127.0.0.1:{port}/colon.tar.gz";
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var serveTask = Task.Run(async () =>
        {
            var ctx = await server.GetContextAsync();
            ctx.Response.ContentLength64 = tarBytes.Length;
            await ctx.Response.OutputStream.WriteAsync(tarBytes, cancel);
            ctx.Response.Close();
        }, cancel);

        try
        {
            var err = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(sha, url, "test"));
            Assert.Contains("outside the archive", err.Message, StringComparison.Ordinal);
        }
        finally
        {
            server.Close();
            await serveTask;
        }
    }

    [Fact]
    public async Task ToolchainArchivesRejectsTwoHopSymlinkResolvingOutsideTop()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var cancel = TestContext.Current.CancellationToken;
        // First link stays lexically inside top, second link chains through it to escape top via ResolveLinkTarget.
        var tarBytes = MakeTarGz(
            new PaxTarEntry(TarEntryType.Directory, "top/"),
            new PaxTarEntry(TarEntryType.Directory, "top/a/"),
            new PaxTarEntry(TarEntryType.Directory, "top/a/c/"),
            SymlinkEntry("top/a/b", ".."),
            SymlinkEntry("top/a/c/escape", "../b/.."));

        var sha = Convert.ToHexStringLower(SHA256.HashData(tarBytes));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var server = new HttpListener();
        var url = $"http://127.0.0.1:{port}/twohop.tar.gz";
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var serveTask = Task.Run(async () =>
        {
            var ctx = await server.GetContextAsync();
            ctx.Response.ContentLength64 = tarBytes.Length;
            await ctx.Response.OutputStream.WriteAsync(tarBytes, cancel);
            ctx.Response.Close();
        }, cancel);

        try
        {
            var err = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(sha, url, "test"));
            Assert.Contains("outside the archive", err.Message, StringComparison.Ordinal);
        }
        finally
        {
            server.Close();
            await serveTask;
        }
    }
}
