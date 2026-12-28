// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Label;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class QueryTests
{
    private const string Build = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        var core = CC.StaticLibrary("core", new() { Sources = ["core.c"], Visibility = Visibility.Module });
        var util = CC.StaticLibrary("util", new() { Sources = ["util.c"], Depends = ["//:core"], Visibility = Visibility.Module });
        CC.Executable("app", new() { Sources = ["main.c"], Depends = ["//:util"] });
        CC.Test("util_test", new() { Sources = ["test.c"], Depends = ["//:util"] });
        ObjectiveC.StaticLibrary("mac", new());
        """;

    private static TemporaryModule Module() => new TemporaryModule()
        .Write("MODULE.csx", TemporaryModule.ModuleFile).Write("BUILD.csx", Build)
        .Write("core.c", "").Write("util.c", "").Write("main.c", "").Write("test.c", "");

    [Theory]
    [InlineData("deps(//:app)", "//:app //:core //:util")]
    [InlineData("deps(//:app, 1)", "//:app //:util")]
    [InlineData("rdeps(//..., //:core)", "//:app //:core //:util //:util_test")]
    [InlineData("rdeps(//..., //:core, 1)", "//:core //:util")]
    [InlineData("kind(Test, //...)", "//:util_test")]
    [InlineData("tests(//...)", "//:util_test")]
    [InlineData("//... - tests(//...) - //:mac", "//:app //:core //:util")]
    [InlineData("deps(//:app) ^ deps(//:util_test)", "//:core //:util")]
    [InlineData("(//:app union //:core) except //:app", "//:core")]
    [InlineData(":app", "//:app")]
    [InlineData("//:core + //:app", "//:app //:core")]
    [InlineData("deps(//:app) intersect (//:util + //:util_test)", "//:util")]
    public async Task QueriesTheTargetGraph(string expression, string expected)
    {
        using var module = Module();
        var workspace = await module.LoadAsync();
        var found = new Query(workspace, PackageId.Root).Evaluate(expression);
        Assert.Equal(expected, string.Join(' ', found.Select(target => target.Label.ToString())));
    }

    [Theory]
    [InlineData("deps(//:app", "ends where it needs ')'")]
    [InlineData("//:nope", "//:nope is not a target")]
    [InlineData("//:app //:core", "has '//:core' where it should end")]
    [InlineData("deps(//:app, x)", "'x' is not a depth")]
    [InlineData("  ", "the query is empty")]
    [InlineData("(//:app //:core)", "has '//:core' where it needs ')'")]
    [InlineData("//:app +", "ends where it needs more")]
    [InlineData("//:a:b", "//:a:b")]
    public async Task SaysWhatIsWrongWithAQuery(string expression, string message)
    {
        using var module = Module();
        var workspace = await module.LoadAsync();
        var error = Assert.Throws<Project.ProjectException>(() => new Query(workspace, PackageId.Root).Evaluate(expression));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CQueryLeavesOutWhatDoesNotBuildAndAQueryPrintsActions()
    {
        using var module = Module();
        var (status, output) = await module.TazelAsync(".", "cquery", "//...", "--platform", "linux-amd64", "--quiet");
        Assert.True(status == 0, output);
        Assert.Contains("//:app (linux-amd64-debug)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("//:mac", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "query", "//...", "--output", "labelkind", "--quiet");
        Assert.True(status == 0, output);
        Assert.Contains("ObjectiveC.StaticLibrary //:mac", output, StringComparison.Ordinal);

        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null && Host.Which("zig") is null, "no C compiler");
        (status, output) = await module.TazelAsync(".", "aquery", "//:util", "--quiet");
        Assert.True(status == 0, output);
        Assert.Contains("action 'Compiling //:util util.c'", output, StringComparison.Ordinal);
        Assert.Contains("action 'Archiving //:util'", output, StringComparison.Ordinal);
        Assert.DoesNotContain("//:core core.c", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryObjectiveCKindAndEveryPlatformTransitionReachTheGraph()
    {
        using var module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("table", new() { Sources = ["table.c"] });
                CC.StaticLibrary("image", new() { Sources = ["image.c"] });
                CC.StaticLibrary("probe", new() { Sources = ["probe.c"] });
                CC.StaticLibrary("trace", new() { Sources = ["trace.c"] });
                var board = Platform.LinuxAarch64;
                CC.StaticLibrary("app", new()
                {
                    Sources = [Build.Arch == Arch.Arm64 && Build.OS == OS.Linux && Build.Abi == Abi.Gnu ? "arm.c" : "other.c"],
                    Depends =
                    [
                        OnPlatform("//:table", "linux-aarch64", BuildMode.Release), OnPlatform("//:image", board),
                        OnPlatform("//:probe", board, BuildMode.Release), Exec("//:trace", BuildMode.Release),
                    ],
                });
                ObjectiveC.SharedLibrary("shared", new());
                ObjectiveC.Executable("tool", new());
                ObjectiveC.Test("tool_test", new());
                """)
            .Write("table.c", "").Write("image.c", "").Write("probe.c", "").Write("trace.c", "").Write("arm.c", "");

        var (status, output) = await module.TazelAsync(".", "query", "//...", "--output", "labelkind", "--quiet");
        Assert.True(status == 0, output);
        Assert.Contains("ObjectiveC.SharedLibrary //:shared", output, StringComparison.Ordinal);
        Assert.Contains("ObjectiveC.Executable //:tool", output, StringComparison.Ordinal);
        Assert.Contains("ObjectiveC.Test //:tool_test", output, StringComparison.Ordinal);

        var app = (await module.LoadAsync()).Targets.Values.Single(target => target.Label.ToString() == "//:app");
        Assert.Equal(
            "//:table platform:linux-aarch64:release, //:image platform:linux-aarch64, //:probe platform:linux-aarch64:release, //:trace exec:release",
            string.Join(", ", app.DependencyEdges.Select(edge => $"{edge.Target.Label} {edge.Transition}")));
    }
}

public sealed class HelpTests
{
    [Fact]
    public void EveryCommandHasShortAndLongHelp()
    {
        foreach (var command in CommandLine.Commands)
        {
            var brief = Help.Text(command);
            var full = Help.Text(command, @long: true);
            Assert.Contains($"tazel help {command} --long", brief, StringComparison.Ordinal);
            Assert.True(full.Length > brief.Length, command);
        }

        Assert.Contains("Exit status", Help.Text(null, @long: true), StringComparison.Ordinal);
        Assert.DoesNotContain("Exit status", Help.Text(null), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "help" }, null, false)]
    [InlineData(new[] { "help", "--long" }, null, true)]
    [InlineData(new[] { "help", "query" }, "query", false)]
    [InlineData(new[] { "help", "query", "--long" }, "query", true)]
    public void ReadsHelpAndLong(string[] arguments, string? topic, bool @long)
    {
        var help = Assert.IsType<HelpCommand>(CommandLine.Parse(arguments));
        Assert.Equal(topic, help.Topic);
        Assert.Equal(@long, help.Long);
    }
}

public sealed class PortalCommandLineTests
{
    [Fact]
    public void FetchTakesTargetPatterns()
    {
        Assert.Empty(Assert.IsType<FetchCommand>(CommandLine.Parse(["fetch"])).Patterns);
        var fetch = Assert.IsType<FetchCommand>(CommandLine.Parse(["fetch", "//...", "@json//:lib", "--locked"]));
        Assert.Equal(["//...", "@json//:lib"], fetch.Patterns);
        Assert.True(fetch.Locked);
    }

    [Theory]
    [InlineData(new[] { "portal-modules", "search", "json" }, "is not a command of tazel")]
    [InlineData(new[] { "portal-modules", "info", "json" }, "is not a command of tazel")]
    [InlineData(new[] { "build", "--exact" }, "--exact is not an option")]
    public void RefusesWhatIsWrong(string[] arguments, string message)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(arguments));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }
}

/// <summary>Tazel Portal Modules served from a directory by a server on this machine.</summary>
internal sealed class FakePortal : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Dictionary<(string, string), List<Dictionary<string, object>>> _versions = [];
    private readonly CancellationTokenSource _stop = new();
    private bool _disposed;

    public FakePortal(string directory)
    {
        Directory = directory;
        var port = FreePort();
        Address = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(Address + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string Directory { get; }

    public string Address { get; }

    /// <summary>Puts a module with these versions and dependencies on the portal, its archive with its .sha256sums.</summary>
    public void Push(string group, string module, string version, string build, params (string Group, string Module, string Version)[] dependencies)
    {
        var source = Path.Combine(Directory, "sources", $"{module}-{version}");
        System.IO.Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "MODULE.csx"), $$"""
            using Canonique.Tazel.Dsl.Module.Prelude;
            module = Module.Define(new() { Group = "{{group}}", Name = "{{module}}", Version = "{{version}}" });
            """);
        File.WriteAllText(Path.Combine(source, "BUILD.csx"), build);
        var name = ModuleArchive.BaseName(group, module, version);
        var directory = Path.Combine(Directory, group, module, version);
        var archive = Path.Combine(directory, name + ModuleArchive.Extension);
        ModuleArchive.Write(source, name, archive, ["BUILD.csx", "MODULE.csx"]);
        File.WriteAllText(archive + ".sha256sums", Sha256Sums.SumsLine(archive));
        if (!_versions.TryGetValue((group, module), out var versions))
        {
            versions = [];
            _versions[(group, module)] = versions;
        }

        versions.Add(new Dictionary<string, object>
        {
            ["version"] = version,
            ["pushed"] = "2026-11-20T10:00:00Z",
            ["yanked"] = false,
            ["dependencies"] = dependencies.Select(d => new Dictionary<string, object>
            {
                ["group"] = d.Group,
                ["module"] = d.Module,
                ["version"] = d.Version,
            }).ToList(),
        });
        File.WriteAllText(Path.Combine(Directory, group, module, $"{group}.{module}-manifest.json"), System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<string, object> { ["group"] = group, ["module"] = module, ["versions"] = versions }));
    }

    public void Catalog(params (string Group, string Module, string Latest, string Description)[] modules) =>
        File.WriteAllText(Path.Combine(Directory, "index.json"),
            "{\"modules\":[" + string.Join(",", modules.Select(m =>
                $$"""{"group":"{{m.Group}}","module":"{{m.Module}}","latest":"{{m.Latest}}","description":"{{m.Description}}"}""")) + "]}");

    public void Dispose()
    {
        // A test stops the portal on purpose before its using does.
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        _listener.Close();
        _stop.Dispose();
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            // The portal serves the files of its own directory, found by listing it: what a request asks for is only
            // compared with them, never made into a path.
            var wanted = context.Request.Url!.AbsolutePath.TrimStart('/');
            var file = System.IO.Directory.EnumerateFiles(Directory, "*", SearchOption.AllDirectories)
                .FirstOrDefault(path => Path.GetRelativePath(Directory, path).Replace('\\', '/') == wanted);
            if (file is not null)
            {
                var bytes = await File.ReadAllBytesAsync(file);
                context.Response.StatusCode = 200;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            else
            {
                context.Response.StatusCode = 404;
            }

            context.Response.Close();
        }
    }
}

[Collection("environment")]
public sealed class PortalTests
{
    private const string Library = """
        using Canonique.Tazel.Dsl.Build.Prelude;
        CC.StaticLibrary("lib", new() { Visibility = Visibility.Public });
        """;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ResolvesFetchesAndVendorsModulesOfThePortal()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        portal.Push("com.example", "base", "1.2.0", Library);
        portal.Push("com.example", "json", "2.0.0", Library, ("com.example", "base", "1.2.0"));
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(
                    Module.From(new() { Group = "com.example", Name = "json", Version = "2.0.0" }),
                    Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0", Alias = "base" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@json//:lib\", \"@base//:lib\"] });");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", portal.Address);

        var workspace = await module.LoadAsync();
        // The highest version anything asks for: json asks for base 1.2.0.
        Assert.Equal(["com.example:base 1.2.0", "com.example:json 2.0.0"],
            workspace.PortalModules.Select(m => $"{m.Key} {m.Version}"));

        var (status, output) = await module.TazelAsync(".", "vendor");
        Assert.True(status == 0, output);
        Assert.True(File.Exists(Path.Combine(module.Root, "vendor", "com.example.json-2.0.0.tazel.tar.xz.sha256sums")));

        // With vendor/ and no state, nothing is downloaded: the portal may be gone.
        System.IO.Directory.Delete(Path.Combine(module.Root, ".tazel"), recursive: true);
        portal.Dispose();
        (status, output) = await module.TazelAsync(".", "fetch");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 2 modules (2 of Tazel Portal Modules)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FetchWithPatternsFetchesOnlyWhatTheirTargetsNeed()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        portal.Push("com.example", "json", "2.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(
                    Module.From(new() { Group = "com.example", Name = "json", Version = "2.0.0" }),
                    Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\":parser\"] });\n" +
                "CC.StaticLibrary(\"parser\", new() { Depends = [\"@json//:lib\"] });\n")
            .Write("tools/BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"tool\", new() { Depends = [\"@base//:lib\"] });\n");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", portal.Address);

        // //:app needs json through //:parser, and not base.
        var (status, output) = await module.TazelAsync(".", "fetch", "//:app");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 1 module (1 of Tazel Portal Modules) and 0 plugins for 1 target; " +
            "1 module of Tazel Portal Modules not needed by them (com.example:base)", output, StringComparison.Ordinal);

        // A pattern of a module of Tazel Portal Modules fetches it.
        (status, output) = await module.TazelAsync(".", "fetch", "@base//...");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 1 module (1 of Tazel Portal Modules) and 0 plugins for 1 target; " +
            "1 module of Tazel Portal Modules not needed by them (com.example:json)", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "fetch", "//...");
        Assert.True(status == 0, output);
        Assert.Contains("fetched 2 modules (2 of Tazel Portal Modules) and 0 plugins for 3 targets", output, StringComparison.Ordinal);
        Assert.DoesNotContain("not needed", output, StringComparison.Ordinal);

        (status, output) = await module.TazelAsync(".", "fetch", "//nowhere/...");
        Assert.NotEqual(0, status);
        Assert.Contains("names no package", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildsResolveWithZ3KeepTheLockAndUpdateMovesIt()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        portal.Push("com.example", "base", "1.2.0", Library);
        portal.Push("com.example", "json", "2.0.0", Library, ("com.example", "base", "1.2.0"));
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "json", Version = "2.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@json//:lib\"] });");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", portal.Address);

        var workspace = await module.LoadAsync();
        Assert.Equal(["com.example:base 1.2.0", "com.example:json 2.0.0"], workspace.PortalModules.Select(m => $"{m.Key} {m.Version}"));
        var lockPath = Path.Combine(module.Root, Lock.Lockfile.FileName);
        var written = Lock.Lockfile.Read(lockPath);
        var json = written.Modules.Single(m => m.Key == "com.example:json");
        Assert.Equal("registry", json.SourceKind);
        Assert.Equal("portal-modules", json.Registry);
        Assert.Matches("^[0-9a-f]{64}$", json.ManifestSha256);
        var archive = Path.Combine(served.Root, "com.example", "json", "2.0.0", "com.example.json-2.0.0.tazel.tar.xz");
        Assert.Equal(Archive.Sha256Sums.Sha256(archive), json.ArchiveSha256);

        // A newer base on the portal: builds keep what the lock says ...
        portal.Push("com.example", "base", "1.5.0", Library);
        workspace = await module.LoadAsync();
        Assert.Contains("com.example:base 1.2.0", workspace.PortalModules.Select(m => $"{m.Key} {m.Version}"));

        // ... and tazel update takes the newest version the requests allow (json asks for base 1.2.0 or later).
        var (status, output) = await module.TazelAsync(".", "update");
        Assert.True(status == 0, output);
        Assert.Equal("1.5.0", Lock.Lockfile.Read(lockPath).Modules.Single(m => m.Key == "com.example:base").Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnArchiveThatIsNotTheLockedOneIsRefused(bool vendored)
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@base//:lib\"] });");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", portal.Address);
        await module.LoadAsync();
        var locked = Lock.Lockfile.Read(Path.Combine(module.Root, Lock.Lockfile.FileName)).Modules.Single().ArchiveSha256;

        const string Name = "com.example.base-1.0.0.tazel.tar.xz";
        var changed = Path.Combine(served.Root, "com.example", "base", "1.0.0", Name);
        var (right, rightSums) = (await File.ReadAllBytesAsync(changed, Cancel), await File.ReadAllTextAsync(changed + ".sha256sums", Cancel));

        // The registry has another archive for the same version now, with a sum that fits it.
        portal.Push("com.example", "base", "1.0.0", Library + "\n// changed\n");
        Assert.NotEqual(locked, Archive.Sha256Sums.Sha256(changed));

        // What is unpacked already is the locked one, and nothing is asked for it.
        await module.LoadAsync();
        System.IO.Directory.Delete(Path.Combine(module.Root, ".tazel"), recursive: true);
        if (vendored)
        {
            var vendor = System.IO.Directory.CreateDirectory(Path.Combine(module.Root, "vendor")).FullName;
            File.Copy(changed, Path.Combine(vendor, Name));
            File.Copy(changed + ".sha256sums", Path.Combine(vendor, Name + ".sha256sums"));
        }

        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("is not the one LOCK.sqlite3 has", error.Message, StringComparison.Ordinal);
        Assert.Contains(locked, error.Message, StringComparison.Ordinal);
        Assert.Contains(vendored ? "vendor/" : "portal-modules", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(module.Root, ".tazel", "downloads", Name)));

        var (status, output) = await module.TazelAsync(".", "vendor");
        Assert.True(status != 0, output);
        Assert.Contains("is not the one LOCK.sqlite3 has", output, StringComparison.Ordinal);
        Assert.Equal(vendored, File.Exists(Path.Combine(module.Root, "vendor", Name)));

        // With the right archive back in the registry, tazel vendor puts it in the place of the other.
        await File.WriteAllBytesAsync(changed, right, Cancel);
        await File.WriteAllTextAsync(changed + ".sha256sums", rightSums, Cancel);
        (status, output) = await module.TazelAsync(".", "vendor");
        Assert.True(status == 0, output);
        Assert.Equal(locked, Archive.Sha256Sums.Sha256(Path.Combine(module.Root, "vendor", Name)));

        // The sum beside an archive that is right is written again when it is gone or wrong.
        var sums = Path.Combine(module.Root, "vendor", Name + ".sha256sums");
        if (vendored)
        {
            await File.WriteAllTextAsync(sums, $"{new string('0', 64)}  {Name}\n", Cancel);
        }
        else
        {
            File.Delete(sums);
        }

        error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("run tazel vendor again", error.Message, StringComparison.Ordinal);
        (status, output) = await module.TazelAsync(".", "vendor");
        Assert.True(status == 0, output);
        Assert.Equal(rightSums, await File.ReadAllTextAsync(sums, Cancel));
        Assert.Single((await module.LoadAsync()).PortalModules);
    }

    [Fact]
    public async Task AModuleThatIsUnpackedIsNotDownloadedAgain()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

                dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0" }));
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.StaticLibrary(\"app\", new() { Depends = [\"@base//:lib\"] });");
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", portal.Address);
        await module.LoadAsync();

        portal.Dispose();
        Assert.Single((await module.LoadAsync()).PortalModules);
    }

    [Fact]
    public async Task AnOfflineClientReadsVendorOnlyAndRefusesTheNetwork()
    {
        using var vendored = new TemporaryModule();
        var name = Archive.ModuleArchive.BaseName("com.example", "base", "1.0.0") + Archive.ModuleArchive.Extension;
        File.WriteAllText(Path.Combine(vendored.Root, name + ".sha256sums"), $"{new string('a', 64)}  {name}\n");
        using var client = new Portal.PortalModulesClient(new Uri("http://127.0.0.1:9"), vendor: vendored.Root, offline: true);
        Assert.True(client.Offline);

        Assert.Equal(new string('a', 64),
            await client.ArchiveSha256Async("com.example", "base", "1.0.0", TestContext.Current.CancellationToken));
        var error = await Assert.ThrowsAsync<Project.ProjectException>(
            () => client.ManifestAsync("com.example", "base", TestContext.Current.CancellationToken));
        Assert.Contains("offline", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneModuleUnderTwoNamesIsRefused()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

            dependencies = Dependencies.Define(
                Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0", Alias = "one" }),
                Module.From(new() { Group = "com.example", Name = "base", Version = "1.0.0", Alias = "two" }));
            """);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", portal.Address);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("is named twice", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestNoVersionMeetsIsAnErrorThatSaysSo()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "base", "1.0.0", Library);
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

            dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "base", Version = "[2.0.0]" }));
            """);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", portal.Address);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("cannot be resolved", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(module.Root, Lock.Lockfile.FileName)));
    }

    [Theory]
    [InlineData("com.example", "..", "is not the name of a module")]
    [InlineData("../etc", "json", "is not a group")]
    [InlineData("Com.Example", "json", "is not a group")]
    public async Task ANameThatIsNotOneIsRefusedBeforeItBecomesAPath(string group, string name, string message)
    {
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + $$"""

            dependencies = Dependencies.Define(Module.From(new() { Group = "{{group}}", Name = "{{name}}", Version = "1.0.0" }));
            """);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", "http://127.0.0.1:9");
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AManifestThatNamesAPathIsRefused()
    {
        using var served = new TemporaryModule();
        using var portal = new FakePortal(served.Root);
        portal.Push("com.example", "json", "1.0.0", Library, ("com.example", "..", "1.0.0"));
        using var module = new TemporaryModule();
        module.Write("MODULE.csx", TemporaryModule.ModuleFile + """

            dependencies = Dependencies.Define(Module.From(new() { Group = "com.example", Name = "json", Version = "1.0.0" }));
            """);
        using var address = new EnvironmentVariable("TAZEL_PORTAL_MODULES_URL", portal.Address);
        var error = await Assert.ThrowsAsync<Project.ProjectException>(() => module.LoadAsync());
        Assert.Contains("the manifest of com.example:json: '..' is not the name of a module", error.Message, StringComparison.Ordinal);
    }

}

/// <summary>Sets an environment variable for one test and puts it back.</summary>
internal sealed class EnvironmentVariable : IDisposable
{
    private readonly string _name;
    private readonly string? _old;

    public EnvironmentVariable(string name, string value)
    {
        _name = name;
        _old = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose() => Environment.SetEnvironmentVariable(_name, _old);
}

[CollectionDefinition("environment", DisableParallelization = true)]
public sealed class EnvironmentCollection;

public sealed class CoverageTests
{
    [Fact]
    public async Task WritesTheCoverageOfTheTests()
    {
        Assert.SkipWhen(Host.Which("clang") is null || Host.Which("llvm-profdata") is null || Host.Which("llvm-cov") is null,
            "clang, llvm-profdata and llvm-cov are not all on PATH");
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile + """

                toolchains = Toolchains.Define("//toolchains:clang");
                """)
            .Write("toolchains/BUILD.csx", $$"""
                using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
                CC.Toolchain("clang", new()
                {
                    ExecutionPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    TargetPlatform = Platform.{{TemporaryModule.HostPlatformMember}},
                    Tools = new() { CCompiler = "clang", CppCompiler = "clang++", Archiver = "{{(Host.Which("llvm-ar") is null ? "ar" : "llvm-ar")}}" },
                });
                """)
            .Write("BUILD.csx", """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.Test("half_test", new() { Sources = ["half.c"] });
                """)
            .Write("half.c", "int half(int x) { if (x < 0) { return -1; } return x / 2; }\nint main(void) { return half(4) == 2 ? 0 : 1; }\n");
        var (status, output) = await module.TazelAsync(".", "coverage", "//...");
        Assert.True(status == 0, output);
        var lcov = await File.ReadAllTextAsync(Path.Combine(module.Root, ".tazel", "out", $"{Canonique.Tazel.Dsl.Common.Platforms.Name(Host.Platform)}-debug-coverage", "current", "coverage", "coverage.lcov"),
            TestContext.Current.CancellationToken);
        Assert.Contains("SF:", lcov, StringComparison.Ordinal);
        Assert.Contains("half.c", lcov, StringComparison.Ordinal);
        Assert.True(System.IO.Directory.Exists(System.IO.Directory.GetDirectories(Path.Combine(module.Root, ".tazel", "out"))
            .Single(d => d.EndsWith("-coverage", StringComparison.Ordinal))));
    }
}
