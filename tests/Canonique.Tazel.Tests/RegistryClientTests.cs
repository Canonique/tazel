// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Portal.RegistryProtocol;
using Canonique.Tazel.Project;
using NuGet.Versioning;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What the client of a registry asks for, keeps and refuses, with the same files in a directory and behind a handler.</summary>
public sealed class RegistryClientTests : IDisposable
{
    private const string Group = "com.example";
    private const string Module = "util";
    private const string IndexFile = "com.example/util/index.json";
    private const string ManifestFile = "com.example/util/versions/1.2.0/manifest.json";

    private static readonly NuGetVersion Version = NuGetVersion.Parse("1.2.0");

    private readonly string _root = Directory.CreateTempSubdirectory("tazel-registry-").FullName;
    private readonly string _registry;
    private readonly Server _server;

    public RegistryClientTests()
    {
        _registry = Directory.CreateDirectory(Path.Combine(_root, "registry")).FullName;
        _server = new Server(_registry);
        RegistryLayout.Push(_registry, Group, Module, "1.2.0", "// a library", ("com.example", "base", "1.0.0"));
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string At(string path) => Path.Combine(_registry, path);

    private RegistryClient Client(bool local, bool offline = false, string? token = null)
    {
        var address = local ? new Uri(_registry) : new Uri("https://modules.example");
        IRegistryFiles files = local ? new DirectoryRegistryFiles("ours", _registry) : new HttpRegistryFiles("ours", address, _server, _ => (token, null));
        return new RegistryClient("ours", address, files, offline, Path.Combine(_root, "cache"));
    }

    private static async Task<RegistryFileEntry> CopyAsync(RegistryClient client, string destination, Action<string>? check = null)
    {
        var (manifest, path, _) = (await client.ManifestAsync(Group, Module, Version, Cancel))!.Value;
        var file = RegistryClient.ArchiveOf(manifest);
        await client.CopyAsync(path, file, destination, check, Cancel);
        return file;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADirectoryAndAWebServerAreReadAlike(bool local)
    {
        using var client = Client(local, token: "secret");
        var (index, text) = (await client.IndexAsync(Group, Module, Cancel))!.Value;
        Assert.Equal(await File.ReadAllTextAsync(At(IndexFile), Cancel), text);
        Assert.Equal("1.2.0", Assert.Single(index.Versions).Version);

        var destination = Path.Combine(_root, "out", "a.tar.xz");
        var file = await CopyAsync(client, destination);
        Assert.Equal(file.Sha256, Sha256Sums.Sha256(destination));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(destination)!));

        Assert.Null(await client.IndexAsync(Group, "other", Cancel));
        Assert.Null(await client.ManifestAsync(Group, "other", Version, Cancel));
        Assert.Null(await client.ManifestAsync(Group, Module, NuGetVersion.Parse("2.0.0"), Cancel));
        Assert.Equal(local, _server.Asked.Count == 0);
        Assert.All(_server.Authorizations, value => Assert.Equal("Bearer secret", value));
        Assert.Equal(!local, Directory.Exists(Path.Combine(_root, "cache")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatIsNotAsItsDigestSaysIsRefusedAndNotKept(bool local)
    {
        using var client = Client(local);
        var destination = Path.Combine(_root, "out", "a.tar.xz");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await File.WriteAllTextAsync(destination, "before", Cancel);

        // Refused by its digest alone.
        var error = await Assert.ThrowsAsync<ProjectException>(() => CopyAsync(client, destination, _ => throw new ProjectException("not this one")));
        Assert.Equal("not this one", error.Message);

        // As long as it was, longer, and shorter.
        var archive = RegistryLayout.ArchivePath(_registry, Group, Module, "1.2.0");
        var right = await File.ReadAllBytesAsync(archive, Cancel);
        byte[] changed = [.. right[..^1], (byte)(right[^1] ^ 1)];
        foreach (var (bytes, message) in new[] { (changed, "and its manifest says"), ([.. right, 1], "is larger than the"), (right[..^1], "and its manifest says") })
        {
            await File.WriteAllBytesAsync(archive, bytes, Cancel);
            error = await Assert.ThrowsAsync<ProjectException>(() => CopyAsync(client, destination));
            Assert.Contains(message, error.Message, StringComparison.Ordinal);
        }

        File.Delete(archive);
        error = await Assert.ThrowsAsync<ProjectException>(() => CopyAsync(client, destination));
        Assert.Contains(local ? "is not there" : "answered 404", error.Message, StringComparison.Ordinal);
        Assert.Equal("before", await File.ReadAllTextAsync(destination, Cancel));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(destination)!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AManifestThatIsNotTheOneOfTheIndexIsRefused(bool local)
    {
        using var client = Client(local);
        await File.AppendAllTextAsync(At(ManifestFile), " ", Cancel);
        var error = await Assert.ThrowsAsync<ProjectException>(() => client.ManifestAsync(Group, Module, Version, Cancel));
        Assert.Contains("and the index of the module says", error.Message, StringComparison.Ordinal);
        File.Delete(At(ManifestFile));
        error = await Assert.ThrowsAsync<ProjectException>(() => client.ManifestAsync(Group, Module, Version, Cancel));
        Assert.Contains("the registry ours: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("is not there, and the index of the module names it", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<html>", "is not what a registry of modules has there")]
    [InlineData("null", "is empty")]
    [InlineData("""{"schemaVersion":2,"kind":"module","group":"com.example","name":"util","versions":[]}""", "schemaVersion 2")]
    [InlineData("""{"schemaVersion":1,"kind":"plugin","group":"com.example","name":"util","versions":[]}""", "expected 'module'")]
    [InlineData("""{"schemaVersion":1,"kind":"module","group":"com.example","name":"other","versions":[]}""", "does not match")]
    [InlineData("""{"schemaVersion":1,"kind":"module","group":"com.example","name":"util","versions":[{"version":"1.2.0","manifest":{"path":"../../../secret","sha256":"0000000000000000000000000000000000000000000000000000000000000000"}}]}""", "escapes")]
    public async Task AnIndexThatIsNoneIsNamed(string text, string message)
    {
        await File.WriteAllTextAsync(At(IndexFile), text, Cancel);
        foreach (var local in new[] { true, false })
        {
            using var client = Client(local);
            var error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(Group, Module, Cancel));
            Assert.Contains(message, error.Message, StringComparison.Ordinal);
            Assert.Contains("index.json", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Com.Example", "util", "group")]
    [InlineData("com.example", "..", "package name")]
    [InlineData("com.example", "a/b", "package name")]
    public async Task ANameThatCannotBeAPathIsNeverAskedFor(string group, string module, string message)
    {
        using var client = Client(local: false);
        var error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(group, module, Cancel));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Empty(_server.Asked);
    }

    [Fact]
    public async Task ADirectoryThatIsNotThereIsNoRegistryWithoutModules()
    {
        using var client = Client(local: true);
        Directory.Move(_registry, _registry + "-gone");
        var error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(Group, Module, Cancel));
        Assert.Equal($"the registry ours: there is no directory {_registry}", error.Message);
    }

    [Theory]
    [InlineData("com.example")]
    [InlineData(IndexFile)]
    public async Task ASymbolicLinkDoesNotLeadOutOfADirectory(string path)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "making a symbolic link needs a right on Windows");
        var elsewhere = Path.Combine(_root, "elsewhere");
        if (path == IndexFile)
        {
            File.Move(At(path), elsewhere);
            File.CreateSymbolicLink(At(path), elsewhere);
        }
        else
        {
            Directory.Move(At(path), elsewhere);
            Directory.CreateSymbolicLink(At(path), elsewhere);
        }

        using var client = Client(local: true);
        var error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(Group, Module, Cancel));
        Assert.Contains($"{At(path)} is a symbolic link", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileInThePlaceOfADirectoryIsNoAbsence()
    {
        using var client = Client(local: true);
        await File.WriteAllTextAsync(At("com.file"), "", Cancel);
        var error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync("com.file", Module, Cancel));
        Assert.Contains("is a file and not a directory", error.Message, StringComparison.Ordinal);
        Directory.CreateDirectory(At("com.directory/util/index.json"));
        error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync("com.directory", Module, Cancel));
        Assert.Contains("is a directory and not a file", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileThatCannotBeReadIsNoAbsence()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "the rights of a file do not stop this user");
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has rights of another kind");
            return;
        }

        using var client = Client(local: true);
        var archive = RegistryLayout.ArchivePath(_registry, Group, Module, "1.2.0");
        File.SetUnixFileMode(archive, UnixFileMode.None);
        var error = await Assert.ThrowsAsync<ProjectException>(() => CopyAsync(client, Path.Combine(_root, "out")));
        Assert.Contains("cannot be read", error.Message, StringComparison.Ordinal);
        File.SetUnixFileMode(At(IndexFile), UnixFileMode.None);
        error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(Group, Module, Cancel));
        Assert.Contains("cannot be read", error.Message, StringComparison.Ordinal);

        // Nor is what lies in a directory that cannot be looked into.
        var closed = At(Group);
        File.SetUnixFileMode(closed, UnixFileMode.None);
        try
        {
            error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(Group, Module, Cancel));
            Assert.Contains($"{Path.Combine(closed, Module)} cannot be read", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task ADirectoryIsReadOfflineAndAlwaysWhereItIs()
    {
        using var client = Client(local: true, offline: true);
        Assert.Single((await client.IndexAsync(Group, Module, Cancel))!.Value.Index.Versions);
        RegistryLayout.Push(_registry, Group, Module, "1.3.0", "// a library");
        Assert.Equal(2, (await client.IndexAsync(Group, Module, Cancel))!.Value.Index.Versions.Count);
        await CopyAsync(client, Path.Combine(_root, "out"));
    }

    [Fact]
    public async Task OfflineAWebServerIsNotAskedAndWhatIsKeptIsRead()
    {
        using var offline = Client(local: false, offline: true);
        var error = await Assert.ThrowsAsync<ProjectException>(() => offline.IndexAsync(Group, Module, Cancel));
        Assert.Contains("https://modules.example/com.example/util/index.json is needed, it is in neither vendor/ nor the cache", error.Message, StringComparison.Ordinal);

        _server.ETag = "\"v1\"";
        using (var online = Client(local: false))
        {
            await online.IndexAsync(Group, Module, Cancel);
        }

        // The index is kept and the manifest is not.
        Assert.NotNull(await offline.IndexAsync(Group, Module, Cancel));
        await Assert.ThrowsAsync<ProjectException>(() => offline.ManifestAsync(Group, Module, Version, Cancel));
        using (var online = Client(local: false))
        {
            Assert.NotNull(await online.ManifestAsync(Group, Module, Version, Cancel));
            var asked = _server.Asked.Count;
            Assert.NotNull(await online.ManifestAsync(Group, Module, Version, Cancel));
            // The index was asked for again, with its tag, and the manifest not at all.
            Assert.Equal((asked + 1, "\"v1\""), (_server.Asked.Count, _server.Conditions[^1]));
        }

        var (manifest, path, _) = (await offline.ManifestAsync(Group, Module, Version, Cancel))!.Value;
        error = await Assert.ThrowsAsync<ProjectException>(
            () => offline.CopyAsync(path, RegistryClient.ArchiveOf(manifest), Path.Combine(_root, "out"), null, Cancel));
        Assert.Contains("this command is offline", error.Message, StringComparison.Ordinal);

        // A kept manifest that was damaged is asked for again.
        await File.WriteAllTextAsync(Path.Combine(_root, "cache", ManifestFile), "{}", Cancel);
        await Assert.ThrowsAsync<ProjectException>(() => offline.ManifestAsync(Group, Module, Version, Cancel));
        // A server that stops sending a tag is asked without one from then on.
        _server.ETag = null;
        using var again = Client(local: false);
        RegistryLayout.Push(_registry, Group, Module, "1.3.0", "// a library");
        await again.IndexAsync(Group, Module, Cancel);
        await again.IndexAsync(Group, Module, Cancel);
        Assert.Null(_server.Conditions[^1]);

        // A module that is gone from the registry is gone from the cache.
        Assert.NotNull(await offline.IndexAsync(Group, Module, Cancel));
        File.Delete(At(IndexFile));
        Assert.Null(await again.IndexAsync(Group, Module, Cancel));
        await Assert.ThrowsAsync<ProjectException>(() => offline.IndexAsync(Group, Module, Cancel));
    }

    [Fact]
    public async Task AServerThatCannotBeReachedRefusesOrSendsTooMuchIsNamed()
    {
        using var client = Client(local: false);
        _server.Status = HttpStatusCode.Forbidden;
        var error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(Group, Module, Cancel));
        Assert.Contains("(403): check its credentials (tazel login --registry ours)", error.Message, StringComparison.Ordinal);
        _server.Status = HttpStatusCode.OK;
        await File.WriteAllBytesAsync(At(IndexFile), new byte[(16 * 1024 * 1024) + 1], Cancel);
        error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(Group, Module, Cancel));
        Assert.Contains("is larger than 16 MiB", error.Message, StringComparison.Ordinal);

        _server.Unreachable = true;
        error = await Assert.ThrowsAsync<ProjectException>(() => client.IndexAsync(Group, Module, Cancel));
        Assert.Equal("the registry ours at https://modules.example cannot be reached: no route", error.Message);
        var files = new HttpRegistryFiles("ours", new Uri("https://modules.example"), _server);
        error = await Assert.ThrowsAsync<ProjectException>(() => files.CopyAsync("a", Path.Combine(_root, "out"), 1, Cancel));
        Assert.Contains("cannot be reached: no route", error.Message, StringComparison.Ordinal);
        files.Dispose();
    }

    [Fact]
    public void PlainHttpIsRefusedUnlessItIsThisMachine()
    {
        var error = Assert.Throws<ProjectException>(() => new HttpRegistryFiles("ours", new Uri("http://modules.example")));
        Assert.StartsWith("the registry ours is reached over https only, not http://modules.example", error.Message, StringComparison.Ordinal);
        new HttpRegistryFiles("ours", new Uri("http://127.0.0.1:9")).Dispose();
    }

    /// <summary>Serves a directory, as a web server it was copied to would.</summary>
    private sealed class Server(string directory) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        public List<string?> Conditions { get; } = [];

        public List<string> Authorizations { get; } = [];

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string? ETag { get; set; }

        public bool Unreachable { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Unreachable)
            {
                throw new HttpRequestException("no route");
            }

            Asked.Add(request.RequestUri!.AbsoluteUri);
            var condition = request.Headers.TryGetValues("If-None-Match", out var tags) ? string.Join(',', tags) : null;
            Conditions.Add(condition);
            if (request.Headers.Authorization is { } authorization)
            {
                Authorizations.Add(authorization.ToString());
            }

            var file = Path.Combine(directory, request.RequestUri.AbsolutePath.TrimStart('/'));
            var status = Status != HttpStatusCode.OK ? Status
                : !File.Exists(file) ? HttpStatusCode.NotFound
                : condition is not null && condition == ETag ? HttpStatusCode.NotModified
                : HttpStatusCode.OK;
            var response = new HttpResponseMessage(status);
            if (status == HttpStatusCode.OK)
            {
                response.Content = new ByteArrayContent(File.ReadAllBytes(file));
                if (ETag is { } etag)
                {
                    response.Headers.TryAddWithoutValidation("ETag", etag);
                }
            }

            return Task.FromResult(response);
        }
    }
}
