// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Dsl.Build.Toolchain.Prelude;
using Progmasoft.Tazel.Dsl.Common;
using Progmasoft.Tazel.Dsl.Module.Prelude;
using Progmasoft.Tazel.Lock;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Driver;

/// <summary>Result of resolving and fetching one <see cref="ToolchainFetch"/> request.</summary>
internal sealed record FetchedToolchain(LockToolchain Pin, string BinaryPath, bool FromLockfile);

/// <summary>
/// Resolves <c>Toolchain.Fetch(ToolchainKind.Zig, version)</c> against <c>LOCK.sqlite3</c> and the Zig release index,
/// downloads and verifies the archive into the global toolchain store via <see cref="ToolchainArchives"/>, and records
/// the per-host pin in <c>LOCK.sqlite3</c>.
/// </summary>
internal static class ToolchainFetcher
{
    /// <summary>Official Zig release index.</summary>
    public const string DefaultZigIndexUrl = "https://ziglang.org/download/index.json";

    private const int MaxIndexBytes = 16 * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Effective Zig index URL (overridable via <c>TAZEL_ZIG_INDEX_URL</c> for offline mirrors and tests).</summary>
    internal static string ZigIndexUrl =>
        Environment.GetEnvironmentVariable("TAZEL_ZIG_INDEX_URL") is { Length: > 0 } configured
            ? configured
            : DefaultZigIndexUrl;

    private static readonly (Os Os, Cpu Cpu, string Key)[] ZigHostMap =
    [
        (Os.Linux, Cpu.Amd64, "x86_64-linux"),
        (Os.Linux, Cpu.Aarch64, "aarch64-linux"),
        (Os.MacOS, Cpu.Amd64, "x86_64-macos"),
        (Os.MacOS, Cpu.Aarch64, "aarch64-macos"),
        (Os.Windows, Cpu.Amd64, "x86_64-windows"),
        (Os.Windows, Cpu.Aarch64, "aarch64-windows"),
        (Os.FreeBSD, Cpu.Amd64, "x86_64-freebsd"),
        (Os.FreeBSD, Cpu.Aarch64, "aarch64-freebsd"),
    ];

    /// <summary>Canonical Zig host key for <paramref name="platform"/>, or null if unsupported.</summary>
    public static string? ZigHostKey(Platform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        foreach (var (os, cpu, key) in ZigHostMap)
        {
            if (platform.Os == os && platform.Cpu == cpu)
            {
                return key;
            }
        }

        return null;
    }

    /// <summary>Resolves, downloads, verifies, and pins <paramref name="fetch"/> for <paramref name="host"/>.</summary>
    public static async Task<FetchedToolchain> FetchAsync(
        ToolchainFetch fetch,
        Workspace workspace,
        Platform host,
        Version tazelVersion,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(tazelVersion);

        if (fetch.Kind == ToolchainKind.Llvm)
        {
            throw new ProjectException(
                $"MODULE.csx: Toolchain.Fetch(ToolchainKind.Llvm, \"{fetch.Version}\"): Progmasoft's LLVM builds are not published yet; " +
                "use Toolchain.Archive(url, sha256) or a host LLVM toolchain meanwhile");
        }

        var hostKey = ZigHostKey(host)
            ?? throw new ProjectException($"MODULE.csx: Toolchain.Fetch(ToolchainKind.Zig, \"{fetch.Version}\"): unsupported host platform {host.Name()}");
        var kind = "zig";
        var lockPath = Path.Combine(workspace.Main.Root, Lockfile.FileName);
        var existingLock = File.Exists(lockPath) ? Lockfile.Read(lockPath) : null;
        var pinned = existingLock?.PinnedToolchains.FirstOrDefault(t =>
            string.Equals(t.Kind, kind, StringComparison.Ordinal) &&
            string.Equals(t.Version, fetch.Version, StringComparison.Ordinal) &&
            string.Equals(t.Host, hostKey, StringComparison.Ordinal));

        var fromLock = pinned is not null;
        var pin = pinned ?? await ResolveZigFromIndexAsync(fetch.Version, hostKey, cancel).ConfigureAwait(false);
        var archive = Dsl.Build.Toolchain.Prelude.Toolchain.Archive(pin.Url, pin.Sha256);
        var binaryName = host.Os == Os.Windows ? "zig.exe" : "zig";
        var binaryPath = ToolchainArchives.Resolve(
            archive.File(binaryName),
            $"MODULE.csx: Toolchain.Fetch(ToolchainKind.Zig, \"{fetch.Version}\")");

        if (!fromLock)
        {
            RecordPin(lockPath, existingLock, workspace, tazelVersion, pin);
        }

        return new FetchedToolchain(pin, binaryPath, fromLock);
    }

    /// <summary>Parses a Zig <c>index.json</c> payload to extract the archive URL and SHA-256 for one version and host.</summary>
    internal static LockToolchain ParseZigIndex(string json, string version, string hostKey, string source)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty(version, out var versionObj) || versionObj.ValueKind != JsonValueKind.Object)
        {
            throw new ProjectException($"{source}: Zig version '{version}' was not found in the release index");
        }

        if (!versionObj.TryGetProperty(hostKey, out var hostObj) || hostObj.ValueKind != JsonValueKind.Object)
        {
            throw new ProjectException($"{source}: Zig {version} has no archive for host '{hostKey}'");
        }

        var tarball = hostObj.TryGetProperty("tarball", out var urlProp) ? urlProp.GetString() : null;
        var shasum = hostObj.TryGetProperty("shasum", out var shaProp) ? shaProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(tarball) || string.IsNullOrWhiteSpace(shasum))
        {
            throw new ProjectException($"{source}: Zig {version} ({hostKey}) entry is missing tarball or shasum");
        }

        var checkedArchive = Dsl.Build.Toolchain.Prelude.Toolchain.Archive(tarball, shasum.ToLowerInvariant());
        return new LockToolchain("zig", version, hostKey, checkedArchive.Url, checkedArchive.Sha256);
    }

    private static async Task<LockToolchain> ResolveZigFromIndexAsync(string version, string hostKey, CancellationToken cancel)
    {
        var indexUrl = ZigIndexUrl;
        if (!Uri.TryCreate(indexUrl, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new ProjectException($"TAZEL_ZIG_INDEX_URL must be an https:// URL (or loopback http:// for tests), not '{indexUrl}'");
        }

        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ProjectException($"failed to fetch Zig release index from {uri}: HTTP {(int)response.StatusCode}");
        }

        var stream = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxIndexBytes)
                {
                    throw new ProjectException($"{uri}: Zig release index exceeds the {MaxIndexBytes}-byte limit");
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancel).ConfigureAwait(false);
            }

            var json = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
            return ParseZigIndex(json, version, hostKey, uri.AbsoluteUri);
        }
    }

    private static void RecordPin(
        string lockPath, LockDocument? existing, Workspace workspace, Version tazelVersion, LockToolchain pin)
    {
        var updatedToolchains = (existing?.PinnedToolchains ?? [])
            .Where(t => !(string.Equals(t.Kind, pin.Kind, StringComparison.Ordinal) &&
                          string.Equals(t.Version, pin.Version, StringComparison.Ordinal) &&
                          string.Equals(t.Host, pin.Host, StringComparison.Ordinal)))
            .Append(pin)
            .ToList();

        var doc = existing is not null
            ? existing with { Toolchains = updatedToolchains }
            : new LockDocument(
                tazelVersion.ToString(),
                workspace.Main.Info.Group,
                workspace.Main.Info.Name,
                workspace.Main.Info.Version.ToNormalizedString(),
                [],
                [],
                [],
                updatedToolchains);

        Lockfile.Write(lockPath, doc);
    }
}
