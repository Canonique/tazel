// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

[Collection(nameof(TazelHomeCollection))]
public sealed class ToolchainArchivesAndResolutionPass7BranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-tar7-cov-{Guid.NewGuid():N}");
    private readonly string? _oldHome;
    private static readonly Version TestVersion = new(0, 7, 0);

    public ToolchainArchivesAndResolutionPass7BranchCoverageTests()
    {
        Directory.CreateDirectory(_root);
        _oldHome = Environment.GetEnvironmentVariable("TAZEL_HOME");
        Environment.SetEnvironmentVariable("TAZEL_HOME", Path.Combine(_root, "home"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TAZEL_HOME", _oldHome);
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

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return Task.FromResult(respond(request));
        }
    }

    private static byte[] MakeTarGz(Action<TarWriter> writeEntries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            writeEntries(tar);
        }

        return ms.ToArray();
    }

    private static byte[] MakeZip(Action<ZipArchive> writeEntries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            writeEntries(zip);
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task ToolchainArchivesCoversTarAndZipEdgeCasesAndStaleDestination()
    {
        var ct = TestContext.Current.CancellationToken;
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/empty.tar.gz"] = MakeTarGz(_ => { }),
            ["/two-top.tar.gz"] = MakeTarGz(tar =>
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "a/f.txt") { DataStream = new MemoryStream("1"u8.ToArray()) });
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "b/f.txt") { DataStream = new MemoryStream("2"u8.ToArray()) });
            }),
            ["/bad-type.tar.gz"] = MakeTarGz(tar =>
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "a/f.txt") { DataStream = new MemoryStream("1"u8.ToArray()) });
                tar.WriteEntry(new PaxTarEntry(TarEntryType.Fifo, "a/pipe"));
            }),
            ["/escape-link.tar.gz"] = MakeTarGz(tar =>
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "a/link") { LinkName = "../../outside" });
            }),
            ["/abs-link.tar.gz"] = MakeTarGz(tar =>
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "a/link") { LinkName = "/etc/passwd" });
            }),
            ["/empty.zip"] = MakeZip(_ => { }),
            ["/two-top.zip"] = MakeZip(zip =>
            {
                using (var s = zip.CreateEntry("a/f.txt").Open())
                {
                    s.Write("1"u8);
                }

                using var s2 = zip.CreateEntry("b/f.txt").Open();
                s2.Write("2"u8);
            }),
            ["/good.zip"] = MakeZip(zip =>
            {
                zip.CreateEntry("top/sub/");
                using var s = zip.CreateEntry("top/sub/tool.bin").Open();
                s.Write("ok"u8);
            }),
        };

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    using var stream = client.GetStream();
                    var buf = new byte[2048];
                    var read = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                    var reqLine = Encoding.ASCII.GetString(buf, 0, read).Split("\r\n")[0];
                    var path = reqLine.Split(' ')[1];
                    if (payloads.TryGetValue(path, out var body))
                    {
                        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(header, cts.Token).ConfigureAwait(false);
                        await stream.WriteAsync(body, cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        var resp = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(resp, cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception error) when (error is SocketException or ObjectDisposedException)
                {
                    break;
                }
            }
        }, ct);

        try
        {
            string UrlOf(string name) => $"http://127.0.0.1:{port}{name}";
            string ShaOf(string name) => Convert.ToHexStringLower(SHA256.HashData(payloads[name]));

            foreach (var bad in new[] { "/empty.tar.gz", "/two-top.tar.gz", "/bad-type.tar.gz", "/escape-link.tar.gz", "/abs-link.tar.gz", "/empty.zip", "/two-top.zip" })
            {
                Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(ShaOf(bad), UrlOf(bad), "test"));
            }

            // Pre-create stale destination without marker so Directory.Delete(destination) branch runs
            var goodSha = ShaOf("/good.zip");
            var staleDest = Path.Combine(_root, "home", "Toolchains", goodSha);
            Directory.CreateDirectory(staleDest);
            File.WriteAllText(Path.Combine(staleDest, "stale.txt"), "old");

            var unpacked = ToolchainArchives.Ensure(goodSha, UrlOf("/good.zip"), "test");
            Assert.True(File.Exists(Path.Combine(unpacked, "sub", "tool.bin")));

            // Resolve with empty relative path returns top directory
            var topRef = ToolchainArchiveReference.Format(new ToolchainArchive(UrlOf("/good.zip"), goodSha), "");
            Assert.Equal(unpacked, ToolchainArchives.Resolve(topRef, "test"));
        }
        finally
        {
            await cts.CancelAsync();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task ModuleResolutionCoversPinnedRegistryConflictLocalsAndManifestErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var modDir = Path.Combine(_root, "mr");
        Directory.CreateDirectory(Path.Combine(modDir, "deps"));
        var existingArchive = Path.Combine(modDir, "deps", "a.tazel.tar.xz");
        File.WriteAllText(existingArchive, "archive-bytes");
        File.WriteAllText(Path.Combine(modDir, "MODULE.csx"), """
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "demo", Name = "mr", Version = "1.0.0" });
            dependencies = Dependencies.Define(
                LocalModule.From(new() { Name = "loc_real", Include = "deps/a.tazel.tar.xz", Sha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }),
                LocalModule.From(new() { Name = "loc_miss", Include = "deps/missing.tazel.tar.xz", Sha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }));
            """);
        var main = await Workspace.LoadMainModuleAsync(modDir, TestVersion);

        // 1. Conflicting registry pins for the same module
        using var emptyHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var reg1 = Client("reg1", 8081, emptyHandler);
        using var reg2 = Client("reg2", 8082, emptyHandler);
        using var regs = Registries.Of(reg1, reg2);

        var conflicting = new[]
        {
            new LockRequest("com.example", "lib", "^1.0.0", null, "reg1"),
            new LockRequest("com.example", "lib", "^1.0.0", null, "reg2"),
        };
        var pinEx = await Assert.ThrowsAsync<ProjectException>(() =>
            ModuleResolution.ResolveAsync(main, conflicting, new Dictionary<string, IReadOnlyList<LockRequest>>(), null, regs, TestVersion, ct));
        Assert.Contains("pinned to two registries", pinEx.Message, StringComparison.Ordinal);

        // 2. Pinned registry missing module (404) + AddLocals with real file, missing file, and undeclared local
        var locals = new Dictionary<string, IReadOnlyList<LockRequest>>(StringComparer.Ordinal)
        {
            ["loc_real"] = [],
            ["loc_miss"] = [],
            ["loc_undeclared"] = [],
        };
        var missPinEx = await Assert.ThrowsAsync<ProjectException>(() =>
            ModuleResolution.ResolveAsync(main, [new LockRequest("com.example", "nope", "^1.0.0", null, "reg1")], locals, null, regs, TestVersion, ct));
        Assert.Contains("the registry reg1 has no module", missPinEx.Message, StringComparison.Ordinal);

        // 3. Unparseable version in an index
        using var badVerHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"schemaVersion":1,"kind":"module","group":"com.example","name":"bad","versions":[{"version":"not-a-semver","pushed":"2026-01-01T00:00:00Z","yanked":false,"dependencies":[]}]}""", Encoding.UTF8, "application/json"),
        });
        using var badClient = Client("badreg", 8083, badVerHandler);
        using var badRegs = Registries.Of(badClient);
        var badVerEx = await Assert.ThrowsAsync<ProjectException>(() =>
            ModuleResolution.ResolveAsync(main, [new LockRequest("com.example", "bad", "^1.0.0", null, null)], locals, null, badRegs, TestVersion, ct));
        Assert.Contains("the registry badreg: http://127.0.0.1:8083/com.example/bad/index.json: 'not-a-semver' is not a valid", badVerEx.Message, StringComparison.Ordinal);
    }

    private static RegistryClient Client(string name, int port, HttpMessageHandler handler)
    {
        var address = new Uri($"http://127.0.0.1:{port}");
        return new RegistryClient(name, address, new HttpRegistryFiles(name, address, handler));
    }

    [Fact]
    public void LockfileCoversReadSchemaErrorsDiffAndVerifyBranches()
    {
        // Missing lockfile
        Assert.Throws<InvalidOperationException>(() => Lockfile.Read(Path.Combine(_root, "no-lock.sqlite3")));

        // Unsupported schema version (user_version = 99)
        var badVerDb = Path.Combine(_root, "badver.sqlite3");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={badVerDb};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99;";
            cmd.ExecuteNonQuery();
        }

        Assert.Throws<InvalidOperationException>(() => Lockfile.Read(badVerDb));

        // Schema v1 lockfile (no toolchains table)
        var v1Db = Path.Combine(_root, "v1.sqlite3");
        Lockfile.Write(v1Db, new LockDocument("0.7.0", "demo", "app", "1.0.0", [], [], []));
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={v1Db};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE IF EXISTS toolchains; PRAGMA user_version = 1;";
            cmd.ExecuteNonQuery();
        }

        var v1Doc = Lockfile.Read(v1Db);
        Assert.Empty(v1Doc.PinnedToolchains);

        // Diff with null baseline & empty markdown diff
        Assert.Empty(Lockfile.Diff(null, v1Doc));
        Assert.Equal("No module changes.\n", Lockfile.FormatDiffMarkdown([]));

        // Verify: changed request, missing resolved module, dangling edge source & target
        var req = new LockRequest("com.example", "a", "^1.0.0", null, null);
        var changedReq = new LockRequest("com.example", "a", "^2.0.0", null, null);
        var doc = new LockDocument("0.7.0", "demo", "app", "1.0.0",
            [req],
            [],
            [new LockEdge("ghost", "src", "ghost", "dst", "^1.0.0")]);
        var errors = Lockfile.Verify(doc, [changedReq]);
        Assert.Contains(errors, e => e.Contains("changed since LOCK.sqlite3", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("resolved module", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("dangling edge source", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("dangling edge target", StringComparison.Ordinal));
    }
}
