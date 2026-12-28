// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Portal;

/// <summary>
/// A dependency of a version in a manifest: always required, since there are no test dependencies (Resolution.md §7).
/// Its <c>version</c> is a NuGet version or range.
/// </summary>
internal sealed record ManifestDependency(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("module")] string Module,
    [property: JsonPropertyName("version")] string Version);

/// <summary>One version in a manifest.</summary>
internal sealed record ManifestVersion(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("pushed")] DateTimeOffset Pushed,
    [property: JsonPropertyName("yanked")] bool Yanked,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<ManifestDependency> Dependencies);

/// <summary>
/// <c>modules.tazel.net/$group/$module/$group.$module-manifest.json</c>: every version of one module, the document
/// resolution reads (Resolution.md §6); the global <c>index.json</c> is for search only.
/// </summary>
internal sealed record ModuleManifest(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("module")] string Module,
    [property: JsonPropertyName("versions")] IReadOnlyList<ManifestVersion> Versions);

/// <summary>One module of <c>modules.tazel.net/index.json</c>, the list that search reads.</summary>
internal sealed record CatalogEntry(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("module")] string Module,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("latest")] string? Latest);

/// <summary><c>modules.tazel.net/index.json</c>.</summary>
internal sealed record Catalog([property: JsonPropertyName("modules")] IReadOnlyList<CatalogEntry> Modules);

/// <summary>
/// The names of Tazel Portal Modules, as the JSON Schema of its index has them. A name becomes a directory below
/// vendor/ and .tazel/ and a part of an address, so a name that is not one is refused before it is used: from the
/// command line, a project file or an index the server sent.
/// </summary>
internal static partial class PortalNames
{
    /// <summary>Throws unless <paramref name="group"/> and <paramref name="module"/> are names of the portal.</summary>
    public static void Check(string group, string module, string where)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(module);
        if (!GroupPattern().IsMatch(group))
        {
            throw new ProjectException($"{where}: '{group}' is not a group: lower-case names joined by dots, such as com.example");
        }

        if (!ModulePattern().IsMatch(module) || module is "." or "..")
        {
            throw new ProjectException($"{where}: '{module}' is not the name of a module: letters, digits and _ + . -");
        }
    }

    /// <summary>Throws unless <paramref name="version"/> is a SemVer version as the index writes it.</summary>
    public static void CheckVersion(string version, string where)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (!VersionPattern().IsMatch(version))
        {
            throw new ProjectException($"{where}: '{version}' is not a SemVer version");
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9_]*(?:\\.[a-z][a-z0-9_]*)*$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GroupPattern();

    [GeneratedRegex("^[A-Za-z0-9_+.-]+$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ModulePattern();

    [GeneratedRegex("^(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?(?:\\+[0-9A-Za-z.-]+)?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VersionPattern();
}

/// <summary>
/// The client of Tazel Portal Modules, laid out as the Bazel Central Registry is: an index per module, and each version's
/// archive with its <c>.sha256sums</c> beside it. The address is <c>https://modules.tazel.net</c>, or
/// <c>TAZEL_PORTAL_MODULES_URL</c>.
/// </summary>
internal sealed class PortalModulesClient : IDisposable
{
    public const string DefaultAddress = "https://modules.tazel.net";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = false };

    private readonly HttpClient _http;

    private readonly string? _vendor;

    private readonly string? _cache;

    /// <summary>
    /// A client of the registry at <paramref name="address"/>; with <paramref name="vendor"/>, a manifest or sum found
    /// there is read from there instead. <paramref name="name"/> is the registry's name in messages and in the lock;
    /// <paramref name="token"/>, when given, is sent as a bearer token; <paramref name="cache"/> is the directory of its
    /// manifest cache (Resolution.md §6), revalidated with <c>If-None-Match</c> and read alone when offline.
    /// </summary>
    public PortalModulesClient(
        Uri? address = null, HttpMessageHandler? handler = null, string? vendor = null, bool offline = false,
        string? name = null, string? token = null, string? cache = null)
    {
        _vendor = vendor;
        _cache = cache;
        Offline = offline;
        Name = name ?? Dsl.Registries.TazelRegistriesFile.PortalModulesKeyword;
        Address = address ?? new Uri(Environment.GetEnvironmentVariable("TAZEL_PORTAL_MODULES_URL") is { Length: > 0 } set
            ? set.TrimEnd('/')
            : DefaultAddress);
        if (Address.Scheme != Uri.UriSchemeHttps && !Address.IsLoopback)
        {
            throw new ProjectException($"Tazel Portal Modules is reached over https only, not {Address}");
        }

        // Connecting takes at most 10 s (Resolution.md §2); a metadata request 30 s, set per request below. Archives
        // may be large, so the client itself allows five minutes.
        SocketsHttpHandler? ownedHandler = handler is null
            ? new SocketsHttpHandler { ConnectTimeout = ConnectTimeout }
            : null;
        try
        {
            _http = new HttpClient(ownedHandler ?? handler!);
            ownedHandler = null;
        }
        finally
        {
            ownedHandler?.Dispose();
        }
        _http.Timeout = TimeSpan.FromMinutes(5);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"tazel/{Cli.Commands.TazelVersion.ToString(3)}");
        if (token is { Length: > 0 })
        {
            _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
    }

    /// <summary>How long connecting may take.</summary>
    public static TimeSpan ConnectTimeout { get; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one metadata request may take.</summary>
    public static TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The waits before the two retries of a request that timed out or answered 5xx.</summary>
    public static IReadOnlyList<TimeSpan> Backoff { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4)];

    public Uri Address { get; }

    /// <summary>The registry's name, as <c>tazel_registries.txt</c> gives it.</summary>
    public string Name { get; }

    /// <summary>Whether no request may leave the machine (<c>--offline</c>): only vendor/ is read.</summary>
    public bool Offline { get; }

    /// <summary>The address as text without a closing slash, for the paths below it.</summary>
    private string Base => Address.ToString().TrimEnd('/');

    /// <summary>The list of every module, for search.</summary>
    public async Task<Catalog> CatalogAsync(CancellationToken cancel) =>
        await GetJsonAsync<Catalog>("index.json", cancel).ConfigureAwait(false)
            ?? throw new ProjectException($"{Base}/index.json is empty");

    /// <summary>The path of a module's manifest below the portal, and below vendor/.</summary>
    public static string ManifestPath(string group, string module) => $"{group}/{module}/{group}.{module}-manifest.json";

    /// <summary>
    /// The manifest of <paramref name="group"/>:<paramref name="module"/> and the SHA-256 of its text, or null when there
    /// is no such module.
    /// </summary>
    public async Task<(ModuleManifest Manifest, string Sha256)?> ManifestAsync(string group, string module, CancellationToken cancel)
    {
        var text = await ManifestTextAsync(group, module, cancel).ConfigureAwait(false);
        if (text is null)
        {
            return null;
        }

        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        return (Parse<ModuleManifest>(text, ManifestPath(group, module)), sha256);
    }

    /// <summary>The text of a manifest: from vendor/ when it is there, else from the portal; null for no such module.</summary>
    public async Task<string?> ManifestTextAsync(string group, string module, CancellationToken cancel)
    {
        PortalNames.Check(group, module, "Tazel Portal Modules");
        var path = ManifestPath(group, module);
        if (_vendor is not null && File.Exists(Path.Combine(_vendor, path)))
        {
            return await File.ReadAllTextAsync(Path.Combine(_vendor, path), cancel).ConfigureAwait(false);
        }

        if (_cache is null)
        {
            return await GetTextAsync(path, cancel).ConfigureAwait(false);
        }

        var cached = Path.Combine(_cache, path);
        var tag = cached + ".etag";
        if (Offline)
        {
            return File.Exists(cached)
                ? await File.ReadAllTextAsync(cached, cancel).ConfigureAwait(false)
                : throw new ProjectException(
                    $"{Base}/{path} is needed, it is in neither vendor/ nor the cache, and this command is offline");
        }

        var known = File.Exists(cached) && File.Exists(tag) ? (await File.ReadAllTextAsync(tag, cancel).ConfigureAwait(false)).Trim() : null;
        var (text, etag, unchanged) = await GetAsync(path, known, cancel).ConfigureAwait(false);
        if (unchanged)
        {
            return await File.ReadAllTextAsync(cached, cancel).ConfigureAwait(false);
        }

        if (text is null)
        {
            return null;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        await File.WriteAllTextAsync(cached + ".partial", text, cancel).ConfigureAwait(false);
        File.Move(cached + ".partial", cached, overwrite: true);
        if (etag is null)
        {
            File.Delete(tag);
        }
        else
        {
            await File.WriteAllTextAsync(tag, etag, cancel).ConfigureAwait(false);
        }

        return text;
    }

    /// <summary>
    /// The SHA-256 of a version's archive, as its <c>.sha256sums</c> says: beside the archive in vendor/ when it is there,
    /// else on the portal.
    /// </summary>
    public async Task<string> ArchiveSha256Async(string group, string module, string version, CancellationToken cancel)
    {
        PortalNames.Check(group, module, "Tazel Portal Modules");
        PortalNames.CheckVersion(version, $"{group}:{module}");
        var name = $"{ModuleArchive.BaseName(group, module, version)}{ModuleArchive.Extension}";
        var path = $"{group}/{module}/{version}/{name}.sha256sums";
        var vendored = _vendor is null ? null : Path.Combine(_vendor, name + ".sha256sums");
        var sums = vendored is not null && File.Exists(vendored)
            ? await File.ReadAllTextAsync(vendored, cancel).ConfigureAwait(false)
            : await GetTextAsync(path, cancel).ConfigureAwait(false) ?? throw new ProjectException($"{Base}/{path} is not there");
        return Sha256Sums.SumFor(sums, name, path) ?? throw new ProjectException($"{path} does not name {name}");
    }

    /// <summary>
    /// Downloads the archive of a version into <paramref name="directory"/>, checks it against its
    /// <c>.sha256sums</c>, and returns its path and SHA-256.
    /// </summary>
    public Task<(string Archive, string Sha256)> DownloadAsync(
        string group, string module, string version, string directory, CancellationToken cancel) =>
        DownloadAsync(group, module, version, directory, static _ => { }, cancel);

    /// <summary>
    /// The same, and <paramref name="check"/> may refuse the SHA-256 with an exception before the archive takes the place of
    /// one that is there.
    /// </summary>
    public async Task<(string Archive, string Sha256)> DownloadAsync(
        string group, string module, string version, string directory, Action<string> check, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(check);
        PortalNames.Check(group, module, "Tazel Portal Modules");
        PortalNames.CheckVersion(version, $"{group}:{module}");
        var name = $"{ModuleArchive.BaseName(group, module, version)}{ModuleArchive.Extension}";
        var path = $"{group}/{module}/{version}/{name}";
        var sums = await GetTextAsync(path + ".sha256sums", cancel).ConfigureAwait(false)
            ?? throw new ProjectException($"{Base}/{path}.sha256sums is not there");
        var expected = Sha256Sums.SumFor(sums, name, $"{path}.sha256sums")
            ?? throw new ProjectException($"{Base}/{path}.sha256sums does not name {name}");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, name);
        var partial = file + ".partial";
        using (var response = await _http.GetAsync(new Uri($"{Base}/{path}"), HttpCompletionOption.ResponseHeadersRead, cancel)
                   .ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new ProjectException($"{Base}/{path} answered {(int)response.StatusCode}");
            }

            var output = File.Create(partial);
            await using (output.ConfigureAwait(false))
            {
                await response.Content.CopyToAsync(output, cancel).ConfigureAwait(false);
            }
        }

        var actual = Sha256Sums.Sha256(partial);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            File.Delete(partial);
            throw new ProjectException($"{Base}/{path} has the SHA-256 {actual}, and its .sha256sums says {expected}");
        }

        try
        {
            check(actual);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }

        File.Move(partial, file, overwrite: true);
        await File.WriteAllTextAsync(file + ".sha256sums", $"{actual}  {name}\n", cancel).ConfigureAwait(false);
        return (file, actual);
    }

    /// <summary>The highest version of <paramref name="index"/> by SemVer that is not yanked; a release before any pre-release.</summary>
    public static ManifestVersion? Highest(ModuleManifest index)
    {
        ArgumentNullException.ThrowIfNull(index);
        var usable = index.Versions.Where(v => !v.Yanked && NuGetVersion.TryParseStrict(v.Version, out _))
            .Select(v => (Entry: v, Version: NuGetVersion.Parse(v.Version))).ToList();
        var releases = usable.Where(v => !v.Version.IsPrerelease).ToList();
        return (releases.Count > 0 ? releases : usable).OrderByDescending(v => v.Version).Select(v => v.Entry).FirstOrDefault();
    }

    public void Dispose() => _http.Dispose();

    private async Task<T?> GetJsonAsync<T>(string path, CancellationToken cancel)
        where T : class
    {
        var text = await GetTextAsync(path, cancel).ConfigureAwait(false);
        return text is null ? null : Parse<T>(text, path);
    }

    private T Parse<T>(string text, string path)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json)
                ?? throw new ProjectException($"{Base}/{path} is empty");
        }
        catch (JsonException error)
        {
            throw new ProjectException($"{Base}/{path} is not what Tazel Portal Modules serves: {error.Message}", error);
        }
    }

    private async Task<string?> GetTextAsync(string path, CancellationToken cancel) =>
        (await GetAsync(path, null, cancel).ConfigureAwait(false)).Text;

    /// <summary>
    /// GET <paramref name="path"/>, with <c>If-None-Match</c> when <paramref name="etag"/> is known: the text and its ETag,
    /// null text for 404, <c>Unchanged</c> for 304. Only 404 means absent (Resolution.md §2): 401 and 403 are a
    /// credentials error, other answers an error naming the registry. A timeout or a 5xx is retried twice with backoff.
    /// </summary>
    private async Task<(string? Text, string? ETag, bool Unchanged)> GetAsync(string path, string? etag, CancellationToken cancel)
    {
        if (Offline)
        {
            throw new ProjectException($"{Base}/{path} is needed and this command is offline; vendor it, or drop --offline");
        }

        var uri = new Uri($"{Base}/{path}");
        var failure = "";
        for (var attempt = 0; attempt <= Backoff.Count; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(Backoff[attempt - 1], cancel).ConfigureAwait(false);
            }

            var outcome = await GetOnceAsync(uri, etag, cancel).ConfigureAwait(false);
            if (outcome.Failure is null)
            {
                return outcome.Answer;
            }

            failure = outcome.Failure;
        }

        throw new ProjectException($"the registry {Name}: {uri} {failure}, {Backoff.Count + 1} times");
    }

    /// <summary>One GET: its answer, or why it may be retried (a timeout or a 5xx).</summary>
    private async Task<((string? Text, string? ETag, bool Unchanged) Answer, string? Failure)> GetOnceAsync(
        Uri uri, string? etag, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (etag is not null)
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
            return await AnswerAsync(uri, etag, response, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return (default, $"did not answer within {RequestTimeout.TotalSeconds:0} s");
        }
        catch (HttpRequestException error)
        {
            throw new ProjectException($"the registry {Name} at {Address} cannot be reached: {error.Message}", error);
        }
    }

    private async Task<((string? Text, string? ETag, bool Unchanged) Answer, string? Failure)> AnswerAsync(
        Uri uri, string? etag, HttpResponseMessage response, CancellationToken cancel)
    {
        var code = (int)response.StatusCode;
        return response.StatusCode switch
        {
            HttpStatusCode.NotModified when etag is not null => ((null, etag, true), null),
            HttpStatusCode.NotFound => ((null, null, false), null),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => throw new ProjectException(
                $"the registry {Name} refused {uri} ({code}): check its credentials (tazel login --registry {Name})"),
            _ when response.IsSuccessStatusCode =>
                ((await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false), response.Headers.ETag?.ToString(), false), null),
            _ when code >= 500 => (default, $"answered {code}"),
            _ => throw new ProjectException($"the registry {Name}: {uri} answered {code}"),
        };
    }
}
