// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What <c>--offline</c> and <c>--frozen</c> leave out and refuse.</summary>
[Collection("environment")]
public sealed class NetworkTests
{
    private const string Library = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.StaticLibrary("lib", new() { Visibility = Visibility.Public });
        """;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NothingIsConnectedToWhenItIsForbidden()
    {
        // Whoever connects is let in, so that a connection made in spite of it is seen.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Network.IsForbidden = true;

        var error = Assert.Throws<ProjectException>(() => ToolchainArchives.Ensure(new string('a', 64), $"http://127.0.0.1:{port}/t.tar.xz", "//:t"));
        Assert.Contains($"//:t: the toolchain archive http://127.0.0.1:{port}/t.tar.xz is needed, and this command is offline", error.Message, StringComparison.Ordinal);
        foreach (var address in new[] { $"http://127.0.0.1:{port}", $"grpc://127.0.0.1:{port}", $"redis://127.0.0.1:{port}" })
        {
            error = Assert.Throws<ProjectException>(() => RemoteServices.OpenStore(Remote.From(address, new())));
            Assert.Contains("is offline", error.Message, StringComparison.Ordinal);
        }

        Assert.Throws<ProjectException>(() => RemoteServices.OpenReapi(Remote.From($"grpc://127.0.0.1:{port}", new()), [], null, null));
        using var files = new HttpRegistryFiles("ours", new Uri($"http://127.0.0.1:{port}"));
        await Assert.ThrowsAsync<ProjectException>(() => files.ReadAsync("a", null, Cancel));
        await Assert.ThrowsAsync<ProjectException>(() => files.CopyAsync("a", "b", 1, Cancel));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task ItGoesWithACommandAndNotToAnother()
    {
        static async Task<bool[]> SeenAsync(bool forbidden)
        {
            Network.IsForbidden = forbidden;
            await Task.Yield();
            var thread = false;
            var started = new Thread(() => thread = Network.IsForbidden);
            started.Start();
            started.Join();
            return [Network.IsForbidden, await Task.Run(() => Network.IsForbidden), thread];
        }

        var (first, second) = (Task.Run(() => SeenAsync(true)), Task.Run(() => SeenAsync(false)));
        Assert.All(await first, Assert.True);
        Assert.All(await second, Assert.False);
        Assert.False(Network.IsForbidden);
    }

    [Theory]
    [InlineData("--offline", "--remote-cache=https://cache.example")]
    [InlineData("--offline", "--remote-executor=grpcs://build.example")]
    [InlineData("--frozen", "--remote-required")]
    public void ARemoteIsNoUseWithoutANetwork(string offline, string remote)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", offline, remote]));
        Assert.Equal($"{offline} cannot be used with {remote.Split('=')[0]}, which needs a network", error.Message);
    }

    [Theory]
    [InlineData("--offline", true, false)]
    [InlineData("--frozen", true, true)]
    [InlineData("--locked", false, true)]
    public void FrozenIsLockedAndOffline(string option, bool offline, bool locked)
    {
        var flags = ((BuildCommand)CommandLine.Parse(["build", option])).Flags;
        Assert.Equal((offline, offline, locked), (flags.Offline, flags.NoRemote, flags.Locked));
    }

    [Fact]
    public async Task ABuildOfflineAsksNoRegistryAndNamesWhatIsMissing()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@base//:lib\"] });");
        using var home = new TemporaryModule();
        using var ownCache = new EnvironmentVariable("TAZEL_HOME", home.Root);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_REGISTRY_URL", portal.Address);

        string[][] commands = [["fetch"], ["build"], ["test"], ["coverage"], ["dist", "//:app"], ["run", "//:app"], ["modules", "resolve"], ["update"]];
        foreach (var command in commands)
        {
            var (refused, said) = await module.TazelAsync(".", [.. command, "--offline"]);
            Assert.True(refused != 0, said);
            Assert.Contains("base/index.json is needed", said, StringComparison.Ordinal);
        }

        Assert.Equal(0, portal.Asked);
        var (status, output) = await module.TazelAsync(".", "fetch");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 1 module", output, StringComparison.Ordinal);

        // All is here, and nothing is asked.
        var asked = portal.Asked;
        (status, output) = await module.TazelAsync(".", "fetch", "--frozen");
        Assert.True(status == 0, output);
        Assert.Contains("found, without a network, 1 module", output, StringComparison.Ordinal);
        (status, output) = await module.TazelAsync(".", "fetch", "//:app", "--offline");
        Assert.True(status == 0, output);

        // The archive is not kept, so once the unpacked module is gone it is missing.
        System.IO.Directory.Delete(Path.Combine(module.Root, ".tazel"), recursive: true);
        (status, output) = await module.TazelAsync(".", "build", "--offline");
        Assert.True(status != 0, output);
        Assert.Contains("com.example.base-1.0.0.tazel.tar.xz is needed", output, StringComparison.Ordinal);
        Assert.Equal(asked, portal.Asked);
    }
}
