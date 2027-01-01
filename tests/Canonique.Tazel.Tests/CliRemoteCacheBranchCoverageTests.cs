// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CliRemoteCacheBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-rc-cov-{Guid.NewGuid():N}");
    private static readonly OutputOptions PlainOutput = new(When.Never, When.Never, Quiet: false, MessageFormat.ScriptFriendlyStdio);

    public CliRemoteCacheBranchCoverageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    private static Reporter PlainReporter() =>
        new(MessageFormat.ScriptFriendlyStdio, TextWriter.Null, When.Never, quiet: false, When.Never);

    private static (TcpListener Listener, int Port, Task Loop, CancellationTokenSource Stop) StartHttp404Server()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var stop = new CancellationTokenSource();
        var response = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var loop = Task.Run(async () =>
        {
            try
            {
                while (!stop.Token.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                    await using var stream = client.GetStream();
                    var buf = new byte[1024];
                    _ = await stream.ReadAsync(buf, stop.Token).ConfigureAwait(false);
                    await stream.WriteAsync(response, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Server shutdown.
            }
            catch (SocketException)
            {
                // Listener closed.
            }
        });
        return (listener, port, loop, stop);
    }

    [Fact]
    public async Task RemoteCacheCheckCoversNoneKeysMatchingMismatchedAndRepairBranches()
    {
        var ct = TestContext.Current.CancellationToken;
        using var reporter = PlainReporter();
        var cmds = new Commands(reporter, _root);

        // 1. MODULE.csx sets no remote cache
        File.WriteAllText(Path.Combine(_root, "MODULE.csx"), TemporaryModule.ModuleFile);
        File.WriteAllText(Path.Combine(_root, "a.c"), "int f(void) { return 0; }\n");
        File.WriteAllText(Path.Combine(_root, "BUILD.csx"),
            "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"a\", new() { Sources = [\"a.c\"] });\n");
        Assert.Equal(0, await cmds.RunAsync(new CacheCheckCommand(PlainOutput, Repair: false, Remote: true), ct));

        var (listener, port, loop, stop) = StartHttp404Server();
        try
        {
            var url = $"http://127.0.0.1:{port}";
            var (pub1, sign1) = CacheKey.Generate(SigningAlgorithm.Ed25519);
            var (_, sign2) = CacheKey.Generate(SigningAlgorithm.Ed25519);
            var (enc1, dec1) = CacheEncryptionKey.Generate();
            var (_, dec2) = CacheEncryptionKey.Generate();

            // 2. Valid remote cache, no keys, repair=true with Write=false
            File.WriteAllText(Path.Combine(_root, "MODULE.csx"), $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
                cache = Cache.Define(new() { Remote = Remote.From("{{url}}", new() { Write = false }) });
                """);
            Assert.Equal(0, await cmds.RunAsync(new CacheCheckCommand(PlainOutput, Repair: true, Remote: true), ct));

            // 3. Matching signing + encryption keys, repair=true with Write=true
            File.WriteAllText(Path.Combine(_root, "MODULE.csx"), $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
                cache = Cache.Define(new()
                {
                    Remote = Remote.From("{{url}}", new()
                    {
                        Write = true,
                        PublicKey = "{{pub1}}",
                        SigningKey = "{{sign1}}",
                        EncryptionKey = "{{enc1}}",
                        DecryptionKey = ["{{dec2}}", "{{dec1}}"],
                    })
                });
                """);
            Assert.Equal(0, await cmds.RunAsync(new CacheCheckCommand(PlainOutput, Repair: true, Remote: true), ct));

            // 4. PublicKey only + EncryptionKey only
            File.WriteAllText(Path.Combine(_root, "MODULE.csx"), $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
                cache = Cache.Define(new()
                {
                    Remote = Remote.From("{{url}}", new()
                    {
                        PublicKey = "{{pub1}}",
                        EncryptionKey = "{{enc1}}",
                    })
                });
                """);
            Assert.Equal(0, await cmds.RunAsync(new CacheCheckCommand(PlainOutput, Repair: false, Remote: true), ct));

            // 4b. DecryptionKey only
            File.WriteAllText(Path.Combine(_root, "MODULE.csx"), $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
                cache = Cache.Define(new() { Remote = Remote.From("{{url}}", new() { DecryptionKey = "{{dec1}}" }) });
                """);
            Assert.Equal(0, await cmds.RunAsync(new CacheCheckCommand(PlainOutput, Repair: false, Remote: true), ct));

            // 5. Mismatched signing + encryption keys -> fails (returns 1)
            File.WriteAllText(Path.Combine(_root, "MODULE.csx"), $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "demo", Name = "app", Version = "1.0.0" });
                cache = Cache.Define(new()
                {
                    Remote = Remote.From("{{url}}", new()
                    {
                        PublicKey = "{{pub1}}",
                        SigningKey = "{{sign2}}",
                        EncryptionKey = "{{enc1}}",
                        DecryptionKey = "{{dec2}}",
                    })
                });
                """);
            Assert.Equal(1, await cmds.RunAsync(new CacheCheckCommand(PlainOutput, Repair: false, Remote: true), ct));
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await loop;
            stop.Dispose();
        }
    }
}
