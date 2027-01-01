// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Canonique.Tazel.Dsl.Common;

namespace Canonique.Tazel.Dsl.Module.Prelude;

/// <summary>What a module says about itself.</summary>
public sealed class ModuleDefinition
{
    /// <summary>The group, as in <c>com.example</c>.</summary>
    public string Group { get; init; } = "";

    /// <summary>The name of the module.</summary>
    public string Name { get; init; } = "";

    /// <summary>The SemVer version.</summary>
    public string Version { get; init; } = "";

    /// <summary>One sentence about the module.</summary>
    public string? Description { get; init; }

    /// <summary>Who wrote it.</summary>
    public IReadOnlyList<string> Authors { get; init; } = [];

    /// <summary>The SPDX expression of its license (recommended for SPDX License List licenses).</summary>
    public string? License { get; init; }

    /// <summary>Relative path to the license file inside the module archive (recommended for non-SPDX licenses).</summary>
    public string? LicenseFile { get; init; }

    /// <summary>Optional HTTPS homepage URL of the module.</summary>
    public string? Homepage { get; init; }

    /// <summary>Optional HTTPS Git repository URL of the module (without embedded credentials).</summary>
    public string? GitRepository { get; init; }

    /// <summary>Its README; default: README.md.</summary>
    public string Readme { get; init; } = "README.md";

    /// <summary>The Tazel versions it builds with; default: any.</summary>
    public TazelVersion? Compatibility { get; init; }
}

/// <summary>The module of a <c>MODULE.csx</c>.</summary>
public sealed class Module
{
    private Module(ModuleDefinition definition) => Definition = definition;

    /// <summary>What the module says about itself.</summary>
    public ModuleDefinition Definition { get; }

    /// <summary>The module of this file.</summary>
    public static Module Define(ModuleDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new Module(definition);
    }

    /// <summary>A dependency on a module of Tazel Portal Modules.</summary>
    public static Dependency From(ModuleCoordinates coordinates)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        return new Dependency(coordinates, null);
    }
}

/// <summary>A module of Tazel Portal Modules, by group, name and version.</summary>
public sealed class ModuleCoordinates
{
    /// <summary>The group.</summary>
    public string Group { get; init; } = "";

    /// <summary>The name.</summary>
    public string Name { get; init; } = "";

    /// <summary>The version.</summary>
    public string Version { get; init; } = "";

    /// <summary>The name its labels use instead of <see cref="Name"/>.</summary>
    public string? Alias { get; init; }

    /// <summary>Optional registry name pinning where this module is resolved from.</summary>
    public string? Registry { get; init; }
}

/// <summary>A module in an archive of this module.</summary>
public sealed class LocalModuleSettings
{
    /// <summary>The name its labels use: <c>@name//:x</c>.</summary>
    public string Name { get; init; } = "";

    /// <summary>The archive, a <c>.tazel.tar.xz</c> file.</summary>
    public string Include { get; init; } = "";

    /// <summary>The SHA-256 of the archive.</summary>
    public string? Sha256 { get; init; }

    /// <summary>A <c>.sha256sums</c> file that names the archive.</summary>
    public string? Sha256Sums { get; init; }
}

/// <summary>A module in an archive of this module.</summary>
public static class LocalModule
{
    /// <summary>A dependency on an archive.</summary>
    public static Dependency From(LocalModuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new Dependency(null, settings);
    }
}

/// <summary>A module this module depends on.</summary>
public sealed class Dependency
{
    internal Dependency(ModuleCoordinates? portal, LocalModuleSettings? local)
    {
        Portal = portal;
        Local = local;
    }

    /// <summary>The module of Tazel Portal Modules, if it is one.</summary>
    public ModuleCoordinates? Portal { get; }

    /// <summary>The archive, if it is one.</summary>
    public LocalModuleSettings? Local { get; }
}

/// <summary>The modules a module depends on.</summary>
public sealed class Dependencies
{
    private Dependencies(IReadOnlyList<Dependency> items) => Items = items;

    /// <summary>The dependencies, in their order.</summary>
    public IReadOnlyList<Dependency> Items { get; }

    /// <summary>The dependencies of this module.</summary>
    public static Dependencies Define(params Dependency[] items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return new Dependencies(items);
    }
}

/// <summary>What <c>tazel package</c> writes and <c>tazel push</c> sends to Tazel Portal Modules.</summary>
public sealed class ModuleArchiveSettings
{
    /// <summary>Whether <c>tazel push</c> may push it; default: false.</summary>
    public bool Push { get; init; }

    /// <summary>Files left out of its archive.</summary>
    public Files Exclude { get; init; } = Files.None;
}

/// <summary>What <c>tazel package</c> writes and <c>tazel push</c> sends to Tazel Portal Modules.</summary>
public sealed class ModuleArchive
{
    private ModuleArchive(ModuleArchiveSettings settings) => Settings = settings;

    /// <summary>The settings.</summary>
    public ModuleArchiveSettings Settings { get; }

    /// <summary>The settings of this module's archive.</summary>
    public static ModuleArchive Define(ModuleArchiveSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new ModuleArchive(settings);
    }
}

/// <summary>A remote cache or remote execution service.</summary>
public sealed class RemoteSettings
{
    /// <summary>Whether results are read from it; default: true.</summary>
    public bool Read { get; init; } = true;

    /// <summary>Whether results are written to it; default: false.</summary>
    public bool Write { get; init; }

    /// <summary>The token that signs in.</summary>
    public string? Token { get; init; }

    /// <summary>The keys that check what is read: what one of them signed is taken. Without a key everything is.</summary>
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public KeyList PublicKey { get; init => field = value ?? []; } = [];

    /// <summary>The key that signs what is written.</summary>
    public string? SigningKey { get; init; }

    /// <summary>The key (<c>ml-kem-768:</c>) that seals what is written, for the holders of the DecryptionKey.</summary>
    public string? EncryptionKey { get; init; }

    /// <summary>The keys (<c>ml-kem-768:</c>) that open what is read; with one, only results sealed for it are taken.</summary>
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public KeyList DecryptionKey { get; init => field = value ?? []; } = [];

    /// <summary>The instance name of a REAPI server (<c>grpcs://</c>, <c>grpc://</c>, <c>grpc+unix://</c>); default: "".</summary>
    public string Instance { get; init; } = "";

    /// <summary>The PEM file of the client certificate, for mutual TLS; with <see cref="ClientKey"/>.</summary>
    public string? ClientCertificate { get; init; }

    /// <summary>The PEM file of the private key of <see cref="ClientCertificate"/>.</summary>
    public string? ClientKey { get; init; }

    /// <summary>
    /// The region of an <c>s3://</c> bucket; default: the AWS chain's (<c>AWS_REGION</c>, the profile). Credentials
    /// always come from the AWS chain, never from MODULE.csx.
    /// </summary>
    public string? Region { get; init; }

    /// <summary>
    /// The endpoint of an S3-compatible store (MinIO, Cloudflare R2, GCS interoperability) for <c>s3://</c>, over
    /// <c>https://</c> (<c>http://</c> only on this machine); default: AWS.
    /// </summary>
    public string? Endpoint { get; init; }

    /// <summary>How long a <c>redis://</c> or <c>rediss://</c> cache keeps what is written; default: as long as Redis does.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>
    /// The largest blob a <c>redis://</c> or <c>rediss://</c> cache stores; a larger one is not stored, and the build
    /// says so once. Default: 4 MiB.
    /// </summary>
    public ByteSize? MaxBlobSize { get; init; }
}

/// <summary>A service at a URL.</summary>
public sealed class Remote
{
    private Remote(Uri url, RemoteSettings settings)
    {
        Url = url;
        Settings = settings;
    }

    /// <summary>Where the service is.</summary>
    public Uri Url { get; }

    /// <summary>How it is used.</summary>
    public RemoteSettings Settings { get; }

    /// <summary>
    /// The service at <paramref name="url"/>: <c>https://</c> for Bazel's HTTP cache (<c>http://</c> only on this
    /// machine), <c>grpcs://</c> for the Remote Execution API over TLS, <c>grpc://</c> for it without TLS, which takes no
    /// Token and no client certificate, and <c>grpc+unix://</c> for it over a Unix domain socket.
    /// </summary>
    public static Remote From(string url, RemoteSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            throw new DslException($"'{url}' is not a URL");
        }

        if (!Takes(parsed))
        {
            throw new DslException(
                $"'{url}' is not an https://, grpcs://, grpc://, grpc+unix://, s3://<bucket>, redis:// or rediss:// URL (http:// only on this machine)");
        }

        CheckStore(url, parsed, settings);

        if (parsed.Scheme == "grpc" && (settings.Token is { Length: > 0 } || settings.ClientCertificate is not null))
        {
            throw new DslException($"'{url}' has no TLS, so a Token or a client certificate would travel in the clear; use grpcs://");
        }

        if (parsed.Scheme is "grpcs" or "grpc" && parsed.AbsolutePath is not ("/" or ""))
        {
            throw new DslException($"'{url}' has a path; the REAPI instance name goes in Instance");
        }

        if ((settings.ClientCertificate is null) != (settings.ClientKey is null))
        {
            throw new DslException($"the Remote at '{url}' needs both ClientCertificate and ClientKey, or neither");
        }

        return new Remote(parsed, settings);
    }

    // http only for a service on this machine, such as a cache beside the build.
    internal static bool Takes(Uri url) => url.Scheme switch
    {
        "https" or "grpcs" => true,
        "http" => url.IsLoopback,
        "grpc" => true,
        "grpc+unix" => url.AbsolutePath.Length > 1,
        "s3" => url.Host.Length > 0,
        "redis" or "rediss" => url.Host.Length > 0,
        _ => false,
    };

    // What an s3:// or redis:// cache takes, and what its settings may not say.
    private static void CheckStore(string url, Uri parsed, RemoteSettings settings)
    {
        if (parsed.Scheme != "s3" && (settings.Region is not null || settings.Endpoint is not null))
        {
            throw new DslException($"Region and Endpoint are for an s3:// cache, not '{url}'");
        }

        if (parsed.Scheme is not ("redis" or "rediss") && (settings.TimeToLive is not null || settings.MaxBlobSize is not null))
        {
            throw new DslException($"TimeToLive and MaxBlobSize are for a redis:// or rediss:// cache, not '{url}'");
        }

        if (parsed.Scheme == "s3")
        {
            CheckS3(url, settings);
        }
        else if (parsed.Scheme is "redis" or "rediss")
        {
            CheckRedis(url, parsed, settings);
        }
    }

    private static void CheckS3(string url, RemoteSettings settings)
    {
        if (settings.Token is not null || settings.ClientCertificate is not null)
        {
            throw new DslException($"'{url}' signs in with the AWS chain (environment, profile, instance role), never with a Token or a client certificate of MODULE.csx");
        }

        if (settings.Endpoint is { } endpoint && !IsEndpoint(endpoint))
        {
            throw new DslException($"the Endpoint of '{url}' is an https:// URL (http:// only on this machine), not '{endpoint}'");
        }
    }

    private static bool IsEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var at) && (at.Scheme == "https" || (at.Scheme == "http" && at.IsLoopback));

    private static void CheckRedis(string url, Uri parsed, RemoteSettings settings)
    {
        if (parsed.AbsolutePath is not ("/" or "") || parsed.UserInfo.Length > 0)
        {
            throw new DslException($"'{url}' is redis://host:port or rediss://host:port; a password goes in Token");
        }

        if (parsed.Scheme == "redis" && settings.Token is { Length: > 0 })
        {
            throw new DslException($"'{url}' has no TLS, so a Token would travel in the clear; use rediss://");
        }

        if (settings.ClientCertificate is not null)
        {
            throw new DslException($"'{url}' takes no client certificate; a password goes in Token");
        }

        CheckRedisLimits(url, settings);
    }

    private static void CheckRedisLimits(string url, RemoteSettings settings)
    {
        if (settings.TimeToLive is { } ttl && ttl < TimeSpan.FromSeconds(1))
        {
            throw new DslException($"the TimeToLive of '{url}' is at least one second");
        }

        if (settings.MaxBlobSize is { } max && (max.Bytes < 1 || max.Bytes > 512L * 1024 * 1024))
        {
            throw new DslException($"the MaxBlobSize of '{url}' is from 1 byte to 512 MiB, the most Redis keeps under one key");
        }
    }
}

/// <summary>The local and remote cache of results.</summary>
public sealed class CacheSettings
{
    /// <summary>Whether results are kept on this machine; default: true.</summary>
    public bool Local { get; init; } = true;

    /// <summary>How many results are kept per target; default: 8.</summary>
    public int Keep { get; init; } = 8;

    /// <summary>A remote cache; default: none.</summary>
    public Remote? Remote { get; init; }
}

/// <summary>The cache of a module.</summary>
public sealed class Cache
{
    private Cache(CacheSettings settings) => Settings = settings;

    /// <summary>The settings.</summary>
    public CacheSettings Settings { get; }

    /// <summary>The cache of this module.</summary>
    public static Cache Define(CacheSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new Cache(settings);
    }
}

/// <summary>How a build runs.</summary>
public sealed class ExecutionSettings
{
    /// <summary>How many actions run at once; default: the processors.</summary>
    public int? Jobs { get; init; }

    /// <summary>How much memory the actions may use together; default: no limit.</summary>
    public ByteSize? Memory { get; init; }

    /// <summary>Whether a build goes on after an action failed; default: false.</summary>
    public bool KeepGoing { get; init; }

    /// <summary>A remote execution service, a REAPI server (<c>grpcs://</c>, <c>grpc://</c>, <c>grpc+unix://</c>); default: none.</summary>
    public Remote? Remote { get; init; }
}

/// <summary>How the builds of a module run.</summary>
public sealed class Execution
{
    private Execution(ExecutionSettings settings) => Settings = settings;

    /// <summary>The settings.</summary>
    public ExecutionSettings Settings { get; }

    /// <summary>How the builds of this module run.</summary>
    public static Execution Define(ExecutionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new Execution(settings);
    }
}

/// <summary>A plugin, from Tazel Portal or from an archive of this module.</summary>
public sealed class PluginReference
{
    internal PluginReference(string? group, string? name, string? version, string? path)
    {
        Group = group;
        Name = name;
        Version = version;
        Path = path;
    }

    /// <summary>The group of a plugin of Tazel Portal.</summary>
    public string? Group { get; }

    /// <summary>The name of a plugin of Tazel Portal.</summary>
    public string? Name { get; }

    /// <summary>The version; none takes the highest by SemVer.</summary>
    public string? Version { get; }

    /// <summary>The archive of a local plugin.</summary>
    public string? Path { get; }
}

/// <summary>A plugin of Tazel Portal.</summary>
public static class Plugin
{
    /// <summary>The plugin <paramref name="group"/>.<paramref name="name"/>, at a version or the highest.</summary>
    public static PluginReference From(string group, string name) => From(group, name, null);

    /// <inheritdoc cref="From(string, string)"/>
    public static PluginReference From(string group, string name, string? version) =>
        new(group, name, version, null);
}

/// <summary>A plugin in an archive of this module.</summary>
public static class LocalPlugin
{
    /// <summary>The plugin in the <c>.tazel.tar.xz</c> at <paramref name="path"/>.</summary>
    public static PluginReference From(string path) => new(null, null, null, path);
}

/// <summary>The plugins of a module.</summary>
public sealed class Plugins
{
    private Plugins(IReadOnlyList<PluginReference> items) => Items = items;

    /// <summary>The plugins, in their order.</summary>
    public IReadOnlyList<PluginReference> Items { get; }

    /// <summary>The plugins of this module.</summary>
    public static Plugins Define(params PluginReference[] items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return new Plugins(items);
    }
}

/// <summary>The binary toolchain families Tazel fetches by itself (Platforms.md §3).</summary>
public enum ToolchainKind
{
    /// <summary>Zig, which cross-compiles C, C++ and Zig for every built-in target.</summary>
    Zig,

    /// <summary>Canonique's LLVM builds (clang, lld, libc++).</summary>
    Llvm,
}

/// <summary>A binary toolchain Tazel fetches by exact version and pins in <c>LOCK.sqlite3</c>.</summary>
/// <param name="Kind">The toolchain family.</param>
/// <param name="Version">The exact toolchain version, such as <c>0.15.2</c>.</param>
public sealed record ToolchainFetch(ToolchainKind Kind, string Version);

/// <summary>Declares toolchains Tazel fetches itself in <c>MODULE.csx</c>.</summary>
public static class Toolchain
{
    /// <summary>Requests <paramref name="kind"/> at exact version <paramref name="version"/>.</summary>
    public static ToolchainFetch Fetch(ToolchainKind kind, string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (!Enum.IsDefined(kind))
        {
            throw new DslException($"Toolchain.Fetch: unsupported toolchain kind '{kind}'");
        }

        if (version.Length == 0 || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+'))
        {
            throw new DslException($"Toolchain.Fetch takes an exact version such as \"0.15.2\", not '{version}'");
        }

        return new ToolchainFetch(kind, version);
    }
}

/// <summary>One item passed to <see cref="Toolchains.Define(ToolchainEntry[])"/>: a toolchain label or a <see cref="ToolchainFetch"/>.</summary>
public sealed class ToolchainEntry
{
    private ToolchainEntry(string? label, ToolchainFetch? fetch)
    {
        Label = label;
        Fetch = fetch;
    }

    /// <summary>The toolchain label when registered from a <c>BUILD.csx</c>, or null.</summary>
    public string? Label { get; }

    /// <summary>The fetched toolchain request when declared with <see cref="Toolchain.Fetch"/>, or null.</summary>
    public ToolchainFetch? Fetch { get; }

    /// <summary>Wraps a toolchain target label.</summary>
    public static implicit operator ToolchainEntry(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        return new ToolchainEntry(label, null);
    }

    /// <summary>Wraps a <see cref="Toolchain.Fetch"/> request.</summary>
    public static implicit operator ToolchainEntry(ToolchainFetch fetch)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        return new ToolchainEntry(null, fetch);
    }
}

/// <summary>The toolchains a module registers, in the order they are tried.</summary>
public sealed class Toolchains
{
    private Toolchains(IReadOnlyList<string> labels, IReadOnlyList<ToolchainFetch> fetched)
    {
        Labels = labels;
        Fetched = fetched;
    }

    /// <summary>The labels of the toolchains.</summary>
    public IReadOnlyList<string> Labels { get; }

    /// <summary>The toolchains Tazel fetches itself, in declaration order.</summary>
    public IReadOnlyList<ToolchainFetch> Fetched { get; }

    /// <summary>Registers toolchains by label.</summary>
    public static Toolchains Define(params string[] labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        return new Toolchains(labels, []);
    }

    /// <summary>Registers toolchains by label and/or <see cref="Toolchain.Fetch"/> requests.</summary>
    public static Toolchains Define(params ToolchainEntry[] entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var labels = new List<string>();
        var fetched = new List<ToolchainFetch>();
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                throw new ArgumentNullException(nameof(entries), "a toolchain entry cannot be null");
            }
            if (entry.Label is not null)
            {
                labels.Add(entry.Label);
            }
            else
            {
                fetched.Add(entry.Fetch!);
            }
        }

        return new Toolchains(labels, fetched);
    }
}

/// <summary>The release matrix of a module, used by <c>tazel dist</c> and matrix builds.</summary>
public sealed class ReleaseSettings
{
    /// <summary>The platforms of the release matrix (built-in names, MODULE.csx short names, or platform labels).</summary>
    public IReadOnlyList<string> Platforms { get; init; } = [];

    /// <summary>The target labels of the release matrix (for example <c>["//app"]</c>).</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];

    /// <summary>The build modes of the release matrix; empty defaults to release.</summary>
    public IReadOnlyList<BuildMode> Modes { get; init; } = [];
}

/// <summary>The named release matrix declared in <c>MODULE.csx</c>.</summary>
public sealed class Release
{
    private Release(ReleaseSettings settings) => Settings = settings;

    /// <summary>The release matrix settings.</summary>
    public ReleaseSettings Settings { get; }

    /// <summary>Declares the module's release matrix.</summary>
    public static Release Define(ReleaseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Platforms.Any(string.IsNullOrWhiteSpace))
        {
            throw new DslException("Release.Define: Platforms cannot contain an empty platform name");
        }

        if (settings.Targets.Any(string.IsNullOrWhiteSpace))
        {
            throw new DslException("Release.Define: Targets cannot contain an empty target label");
        }

        return new Release(settings);
    }
}

/// <summary>What a <c>MODULE.csx</c> sets.</summary>
public sealed class ModuleGlobals
{
    /// <summary>The module.</summary>
    public Module? module { get; set; }

    /// <summary>The modules it depends on.</summary>
    public Dependencies? dependencies { get; set; }

    /// <summary>The archive <c>tazel package</c> writes and <c>tazel push</c> sends.</summary>
    public ModuleArchive? moduleArchive { get; set; }

    /// <summary>Its cache.</summary>
    public Cache? cache { get; set; }

    /// <summary>How its builds run.</summary>
    public Execution? execution { get; set; }

    /// <summary>Its plugins.</summary>
    public Plugins? plugins { get; set; }

    /// <summary>Its toolchains.</summary>
    public Toolchains? toolchains { get; set; }

    /// <summary>The short names of its platforms, for <c>--platform</c>.</summary>
    public PlatformNames? platforms { get; set; }

    /// <summary>The module's release matrix, for <c>tazel dist</c>.</summary>
    public Release? release { get; set; }
}
