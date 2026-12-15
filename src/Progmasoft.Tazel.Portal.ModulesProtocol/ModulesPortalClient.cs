// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Packaging;

namespace Progmasoft.Tazel.Portal.ModulesProtocol;

/// <summary>
/// HTTP client for Tazel Portal Modules (and compatible static or authenticated module repositories).
/// Every downloaded manifest, archive, and SBOM is verified against its expected SHA-256 before being returned.
/// </summary>
public sealed class ModulesPortalClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string? _token;

    /// <summary>Creates a client targeting the default Tazel Portal Modules addresses.</summary>
    public ModulesPortalClient()
        : this(null, null, null, null, null)
    {
    }

    /// <summary>Creates a client for a module repository and optional authenticated push/yank API.</summary>
    /// <param name="repositoryAddress">Repository base address (defaults to <see cref="ModuleProtocolConstants.DefaultRepositoryAddress"/> when null).</param>
    /// <param name="apiAddress">Authenticated API base address (defaults to <see cref="ModuleProtocolConstants.DefaultApiAddress"/> when null).</param>
    /// <param name="handler">Optional custom <see cref="HttpMessageHandler"/> for testing or proxy configuration.</param>
    /// <param name="token">Optional Personal Access Token for authenticated API calls.</param>
    /// <param name="userAgent">Optional User-Agent header value.</param>
    public ModulesPortalClient(
        Uri? repositoryAddress,
        Uri? apiAddress,
        HttpMessageHandler? handler,
        string? token,
        string? userAgent)
    {
        RepositoryAddress = NormalizeBaseAddress(repositoryAddress ?? ModuleProtocolConstants.DefaultRepositoryAddress, "repository");
        ApiAddress = NormalizeBaseAddress(apiAddress ?? ModuleProtocolConstants.DefaultApiAddress, "API");
        _token = string.IsNullOrWhiteSpace(token) ? null : token;

        SocketsHttpHandler? ownedHandler = handler is null
            ? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) }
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
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(string.IsNullOrWhiteSpace(userAgent) ? "Progmasoft.Tazel.Portal.ModulesProtocol/1.0" : userAgent);
    }

    /// <summary>The normalized repository base address (no trailing slash).</summary>
    public Uri RepositoryAddress { get; }

    /// <summary>The normalized authenticated API base address (no trailing slash).</summary>
    public Uri ApiAddress { get; }

    /// <summary>Returns the repository-relative path of a module's <c>index.json</c>.</summary>
    /// <param name="group">The module's reverse-DNS group.</param>
    /// <param name="name">The module's name.</param>
    public static string IndexPath(string group, string name)
    {
        ModuleProtocolValidation.ValidateGroup(group);
        ModuleProtocolValidation.ValidateName(name);
        return $"{group}/{name}/index.json";
    }

    /// <summary>Returns the signature path (<c>&lt;path&gt;.sig</c>) for any repository-relative file path.</summary>
    /// <param name="path">The repository-relative file path.</param>
    public static string SignaturePath(string path)
    {
        var normalized = ModuleProtocolValidation.ValidateRelativePath(path, "signature target");
        return $"{normalized}.sig";
    }

    /// <summary>
    /// Fetches and validates <c>&lt;group&gt;/&lt;name&gt;/index.json</c>, returning <see langword="null"/> on 404.
    /// </summary>
    /// <param name="group">The module's group.</param>
    /// <param name="name">The module's name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<ModuleIndexFetchResult?> GetIndexAsync(
        string group,
        string name,
        CancellationToken cancellationToken = default) =>
        GetIndexAsync(group, name, null, cancellationToken);

    /// <summary>
    /// Fetches and validates <c>&lt;group&gt;/&lt;name&gt;/index.json</c>, returning <see langword="null"/> on 404
    /// or a <c>NotModified</c> result on 304 when <paramref name="etag"/> matches.
    /// </summary>
    /// <param name="group">The module's group.</param>
    /// <param name="name">The module's name.</param>
    /// <param name="etag">Optional cached ETag sent in <c>If-None-Match</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ModuleIndexFetchResult?> GetIndexAsync(
        string group,
        string name,
        string? etag,
        CancellationToken cancellationToken = default)
    {
        var path = IndexPath(group, name);
        var uri = BuildRepositoryUri(path);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrWhiteSpace(etag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.NotModified && !string.IsNullOrWhiteSpace(etag))
        {
            return new ModuleIndexFetchResult(null, null, null, etag, NotModified: true);
        }

        await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var sha256 = ComputeUtf8Sha256(raw);
        var index = DeserializeIndex(raw, uri);
        ModuleProtocolValidation.ValidateIndex(index, group, name);
        return new ModuleIndexFetchResult(index, raw, sha256, response.Headers.ETag?.ToString(), NotModified: false);
    }

    /// <summary>
    /// Fetches a version's <c>manifest.json</c>, verifies its SHA-256 against <paramref name="reference"/> before
    /// deserializing, and validates its contents.
    /// </summary>
    /// <param name="group">The module's group.</param>
    /// <param name="name">The module's name.</param>
    /// <param name="version">The expected normalized version.</param>
    /// <param name="reference">The manifest path and SHA-256 from <c>index.json</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ModuleManifestFetchResult> GetManifestAsync(
        string group,
        string name,
        string version,
        ModuleManifestReference reference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ModuleProtocolValidation.ValidateGroup(group);
        ModuleProtocolValidation.ValidateName(name);
        ModuleProtocolValidation.ValidateVersion(version);
        var relativeManifestPath = ModuleProtocolValidation.ValidateRelativePath(reference.Path, "manifest.path");
        ModuleProtocolValidation.ValidateSha256(reference.Sha256, "manifest.sha256");

        var uri = BuildRepositoryUri($"{group}/{name}/{relativeManifestPath}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actualSha256, reference.Sha256, StringComparison.Ordinal))
        {
            throw new ModuleProtocolException(
                $"Manifest {uri} SHA-256 mismatch: expected {reference.Sha256}, got {actualSha256}.");
        }

        var raw = Encoding.UTF8.GetString(bytes);
        var manifest = DeserializeManifest(raw, uri);
        ModuleProtocolValidation.ValidateManifest(manifest, group, name, version);
        return new ModuleManifestFetchResult(manifest, raw, actualSha256);
    }

    /// <summary>Fetches a detached <c>.sig</c> signature for a file under <c>&lt;group&gt;/&lt;name&gt;/</c>, or <see langword="null"/> on 404.</summary>
    /// <param name="group">The module's group.</param>
    /// <param name="name">The module's name.</param>
    /// <param name="relativeFilePath">Path relative to <c>&lt;group&gt;/&lt;name&gt;/</c>, such as <c>index.json</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<string?> GetSignatureAsync(
        string group,
        string name,
        string relativeFilePath,
        CancellationToken cancellationToken = default)
    {
        ModuleProtocolValidation.ValidateGroup(group);
        ModuleProtocolValidation.ValidateName(name);
        var sigRelative = SignaturePath(relativeFilePath);
        var uri = BuildRepositoryUri($"{group}/{name}/{sigRelative}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads the module archive declared in <paramref name="manifest"/>, verifies both exact byte size and SHA-256
    /// before moving it into <paramref name="destinationDirectory"/>, and writes its canonical file name
    /// (<c>&lt;group&gt;.&lt;name&gt;-&lt;version&gt;.tazel.tar.xz</c>).
    /// </summary>
    /// <param name="manifestPath">The manifest's path relative to <c>&lt;group&gt;/&lt;name&gt;/</c>.</param>
    /// <param name="manifest">The validated version manifest.</param>
    /// <param name="destinationDirectory">Local directory where the verified archive will be placed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ModuleDownloadResult> DownloadArchiveAsync(
        string manifestPath,
        ModuleManifest manifest,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ModuleProtocolValidation.ValidateManifest(manifest, manifest.Group, manifest.Name, manifest.Version);

        var archiveEntry = manifest.Files.Single(f => f.Role == ModuleProtocolConstants.ArchiveFileRole);
        var manifestDir = GetParentDirectory(ModuleProtocolValidation.ValidateRelativePath(manifestPath, "manifestPath"));
        var relativeArchivePath = ModuleProtocolValidation.ResolveContainedPath(manifestDir, archiveEntry.Path, "manifest.files[archive]");
        var uri = BuildRepositoryUri($"{manifest.Group}/{manifest.Name}/{relativeArchivePath}");

        Directory.CreateDirectory(destinationDirectory);
        var identity = new TazelPackageIdentity(manifest.Group, manifest.Name, manifest.Version);
        var destinationPath = Path.Combine(destinationDirectory, identity.FileName);
        var partialPath = $"{destinationPath}.{Guid.NewGuid():N}.partial";

        try
        {
            long writtenBytes = 0;
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            using (var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);
                var networkStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (networkStream.ConfigureAwait(false))
                {
                    var outputStream = File.Create(partialPath);
                    await using (outputStream.ConfigureAwait(false))
                    {
                        var buffer = new byte[81920];
                        while (true)
                        {
                            var read = await networkStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                            if (read == 0)
                            {
                                break;
                            }

                            writtenBytes += read;
                            if (writtenBytes > ModuleProtocolConstants.MaxArchiveSizeBytes || writtenBytes > archiveEntry.Size)
                            {
                                throw new ModuleProtocolException(
                                    $"Archive {uri} exceeded declared size ({archiveEntry.Size} bytes).");
                            }

                            await outputStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }

            if (writtenBytes != archiveEntry.Size)
            {
                throw new ModuleProtocolException(
                    $"Archive {uri} size mismatch: expected {archiveEntry.Size} bytes, got {writtenBytes}.");
            }

            var actualSha256 = Sha256Sums.Sha256(partialPath);
            if (!string.Equals(actualSha256, archiveEntry.Sha256, StringComparison.Ordinal))
            {
                throw new ModuleProtocolException(
                    $"Archive {uri} SHA-256 mismatch: expected {archiveEntry.Sha256}, got {actualSha256}.");
            }

            File.Move(partialPath, destinationPath, overwrite: true);
            return new ModuleDownloadResult(destinationPath, actualSha256, writtenBytes);
        }
        catch
        {
            TryDeleteFile(partialPath);
            throw;
        }
    }

    /// <summary>
    /// Downloads and hash-verifies the optional CycloneDX SBOM declared in <paramref name="manifest"/>,
    /// returning <see langword="null"/> when the manifest lists no SBOM.
    /// </summary>
    /// <param name="manifestPath">The manifest's path relative to <c>&lt;group&gt;/&lt;name&gt;/</c>.</param>
    /// <param name="manifest">The validated version manifest.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<string?> DownloadSbomAsync(
        string manifestPath,
        ModuleManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ModuleProtocolValidation.ValidateManifest(manifest, manifest.Group, manifest.Name, manifest.Version);

        var sbomEntry = manifest.Files.SingleOrDefault(f => f.Role == ModuleProtocolConstants.SbomFileRole);
        if (sbomEntry is null)
        {
            return null;
        }

        var manifestDir = GetParentDirectory(ModuleProtocolValidation.ValidateRelativePath(manifestPath, "manifestPath"));
        var relativeSbomPath = ModuleProtocolValidation.ResolveContainedPath(manifestDir, sbomEntry.Path, "manifest.files[sbom]");
        var uri = BuildRepositoryUri($"{manifest.Group}/{manifest.Name}/{relativeSbomPath}");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.LongLength != sbomEntry.Size)
        {
            throw new ModuleProtocolException(
                $"SBOM {uri} size mismatch: expected {sbomEntry.Size} bytes, got {bytes.LongLength}.");
        }

        var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actualSha256, sbomEntry.Sha256, StringComparison.Ordinal))
        {
            throw new ModuleProtocolException(
                $"SBOM {uri} SHA-256 mismatch: expected {sbomEntry.Sha256}, got {actualSha256}.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Checks whether the authenticated PAT is authorized to push to <paramref name="group"/>.</summary>
    /// <param name="group">The reverse-DNS group to check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ModuleNamespaceStatus> CheckNamespaceAsync(
        string group,
        CancellationToken cancellationToken = default)
    {
        RequireToken();
        ModuleProtocolValidation.ValidateGroup(group);
        var uri = BuildApiUri($"v1/modules/namespaces/{Uri.EscapeDataString(group)}");
        using var request = CreateAuthenticatedRequest(HttpMethod.Get, uri);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);

        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<ModuleNamespaceStatus>(raw, ModuleProtocolJson.Options)
                ?? throw new ModuleProtocolException($"{uri} returned an empty namespace status.");
        }
        catch (JsonException ex)
        {
            throw new ModuleProtocolException($"{uri} returned invalid namespace JSON: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Validates and publishes a module version (manifest and archive) using the configured PAT.
    /// </summary>
    /// <param name="manifest">The module version manifest.</param>
    /// <param name="archivePath">Local path to the <c>.tazel.tar.xz</c> archive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task PushAsync(
        ModuleManifest manifest,
        string archivePath,
        CancellationToken cancellationToken = default) =>
        PushAsync(manifest, archivePath, null, cancellationToken);

    /// <summary>
    /// Validates and publishes a module version (manifest, archive, and optional CycloneDX SBOM) using the configured PAT.
    /// </summary>
    /// <param name="manifest">The module version manifest.</param>
    /// <param name="archivePath">Local path to the <c>.tazel.tar.xz</c> archive.</param>
    /// <param name="sbomJson">Optional CycloneDX JSON text when the manifest lists an <c>sbom</c> entry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task PushAsync(
        ModuleManifest manifest,
        string archivePath,
        string? sbomJson,
        CancellationToken cancellationToken = default)
    {
        RequireToken();
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ModuleProtocolValidation.ValidateManifest(manifest, manifest.Group, manifest.Name, manifest.Version);

        var (archiveEntry, sbomEntry) = ValidateLocalPushInputs(manifest, archivePath, sbomJson);

        var uri = BuildApiUri(
            $"v1/modules/{Uri.EscapeDataString(manifest.Group)}/{Uri.EscapeDataString(manifest.Name)}/{Uri.EscapeDataString(manifest.Version)}");
        var manifestJson = JsonSerializer.Serialize(manifest, ModuleProtocolJson.Options);

        using var multipart = new MultipartFormDataContent();
        using var manifestContent = new StringContent(manifestJson, Encoding.UTF8, "application/json");
        multipart.Add(manifestContent, "manifest", "manifest.json");

        var archiveStream = File.OpenRead(archivePath);
        await using (archiveStream.ConfigureAwait(false))
        {
            using var archiveContent = new StreamContent(archiveStream);
            archiveContent.Headers.ContentType = new MediaTypeHeaderValue("application/x-xz");
            multipart.Add(archiveContent, "archive", Path.GetFileName(archiveEntry.Path));

            StringContent? sbomContent = null;
            if (sbomEntry is not null && sbomJson is not null)
            {
                sbomContent = new StringContent(sbomJson, Encoding.UTF8, "application/vnd.cyclonedx+json");
                multipart.Add(sbomContent, "sbom", Path.GetFileName(sbomEntry.Path));
            }

            try
            {
                using var request = CreateAuthenticatedRequest(HttpMethod.Post, uri);
                request.Content = multipart;
                using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
                await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                sbomContent?.Dispose();
            }
        }
    }

    /// <summary>Yanks a published module version with a required public reason.</summary>
    /// <param name="group">The module's group.</param>
    /// <param name="name">The module's name.</param>
    /// <param name="version">The version to yank.</param>
    /// <param name="reason">Required public reason for yanking.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task YankAsync(
        string group,
        string name,
        string version,
        string reason,
        CancellationToken cancellationToken = default)
    {
        RequireToken();
        ModuleProtocolValidation.ValidateGroup(group);
        ModuleProtocolValidation.ValidateName(name);
        ModuleProtocolValidation.ValidateVersion(version);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ModuleProtocolException("A non-empty public reason is required to yank a module version.");
        }

        var uri = BuildApiUri(
            $"v1/modules/{Uri.EscapeDataString(group)}/{Uri.EscapeDataString(name)}/{Uri.EscapeDataString(version)}/yank");
        var payload = JsonSerializer.Serialize(new ModuleYankRequest(reason.Trim()), ModuleProtocolJson.Options);
        using var request = CreateAuthenticatedRequest(HttpMethod.Post, uri);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        request.Content = content;
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reverses a mistaken yank on a published module version.</summary>
    /// <param name="group">The module's group.</param>
    /// <param name="name">The module's name.</param>
    /// <param name="version">The version to unyank.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task UnyankAsync(
        string group,
        string name,
        string version,
        CancellationToken cancellationToken = default)
    {
        RequireToken();
        ModuleProtocolValidation.ValidateGroup(group);
        ModuleProtocolValidation.ValidateName(name);
        ModuleProtocolValidation.ValidateVersion(version);

        var uri = BuildApiUri(
            $"v1/modules/{Uri.EscapeDataString(group)}/{Uri.EscapeDataString(name)}/{Uri.EscapeDataString(version)}/unyank");
        using var request = CreateAuthenticatedRequest(HttpMethod.Post, uri);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, uri, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    private static Uri NormalizeBaseAddress(Uri address, string kind)
    {
        if (!address.IsAbsoluteUri)
        {
            throw new ModuleProtocolException($"The {kind} address '{address}' must be an absolute URI.");
        }

        if (!string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && !address.IsLoopback)
        {
            throw new ModuleProtocolException($"The {kind} address '{address}' must use https:// (except loopback for testing).");
        }

        if (!string.IsNullOrEmpty(address.UserInfo) || !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
        {
            throw new ModuleProtocolException($"The {kind} address '{address}' must not contain credentials, query, or fragment.");
        }

        return new Uri(address.ToString().TrimEnd('/'));
    }

    private static (ModuleFileEntry Archive, ModuleFileEntry? Sbom) ValidateLocalPushInputs(
        ModuleManifest manifest,
        string archivePath,
        string? sbomJson)
    {
        if (!File.Exists(archivePath))
        {
            throw new ModuleProtocolException($"Archive file not found: '{archivePath}'.");
        }

        var archiveEntry = manifest.Files.Single(f => f.Role == ModuleProtocolConstants.ArchiveFileRole);
        var fileInfo = new FileInfo(archivePath);
        if (fileInfo.Length != archiveEntry.Size)
        {
            throw new ModuleProtocolException(
                $"Local archive size ({fileInfo.Length}) does not match manifest size ({archiveEntry.Size}).");
        }

        var actualArchiveSha = Sha256Sums.Sha256(archivePath);
        if (!string.Equals(actualArchiveSha, archiveEntry.Sha256, StringComparison.Ordinal))
        {
            throw new ModuleProtocolException(
                $"Local archive SHA-256 ({actualArchiveSha}) does not match manifest SHA-256 ({archiveEntry.Sha256}).");
        }

        var sbomEntry = manifest.Files.SingleOrDefault(f => f.Role == ModuleProtocolConstants.SbomFileRole);
        if (sbomEntry is not null)
        {
            ValidateLocalSbom(sbomEntry, sbomJson);
        }

        return (archiveEntry, sbomEntry);
    }

    private static void ValidateLocalSbom(ModuleFileEntry sbomEntry, string? sbomJson)
    {
        if (string.IsNullOrWhiteSpace(sbomJson))
        {
            throw new ModuleProtocolException("Manifest declares an 'sbom' file, so sbomJson must be provided.");
        }

        var sbomBytes = Encoding.UTF8.GetBytes(sbomJson);
        var sbomSha = Convert.ToHexStringLower(SHA256.HashData(sbomBytes));
        if (sbomBytes.LongLength != sbomEntry.Size || !string.Equals(sbomSha, sbomEntry.Sha256, StringComparison.Ordinal))
        {
            throw new ModuleProtocolException("Provided sbomJson does not match the manifest's 'sbom' size or SHA-256.");
        }
    }

    private static string GetParentDirectory(string normalizedRelativePath)
    {
        var slash = normalizedRelativePath.LastIndexOf('/');
        return slash < 0 ? "" : normalizedRelativePath[..slash];
    }

    private static string ComputeUtf8Sha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static ModuleIndex DeserializeIndex(string raw, Uri uri)
    {
        try
        {
            return JsonSerializer.Deserialize<ModuleIndex>(raw, ModuleProtocolJson.Options)
                ?? throw new ModuleProtocolException($"{uri} returned an empty module index.");
        }
        catch (JsonException ex)
        {
            throw new ModuleProtocolException($"{uri} is not a valid module index: {ex.Message}", ex);
        }
    }

    private static ModuleManifest DeserializeManifest(string raw, Uri uri)
    {
        try
        {
            return JsonSerializer.Deserialize<ModuleManifest>(raw, ModuleProtocolJson.Options)
                ?? throw new ModuleProtocolException($"{uri} returned an empty module manifest.");
        }
        catch (JsonException ex)
        {
            throw new ModuleProtocolException($"{uri} is not a valid module manifest: {ex.Message}", ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a partial download.
        }
    }

    private void RequireToken()
    {
        if (_token is null)
        {
            throw new ModuleProtocolException("An authenticated Personal Access Token is required for this operation.");
        }
    }

    private HttpRequestMessage CreateAuthenticatedRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return request;
    }

    private Uri BuildRepositoryUri(string relativePath) => new($"{RepositoryAddress.ToString().TrimEnd('/')}/{relativePath}");

    private Uri BuildApiUri(string relativePath) => new($"{ApiAddress.ToString().TrimEnd('/')}/{relativePath}");

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ModuleProtocolException($"Request to {request.RequestUri} failed: {ex.Message}", ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, Uri uri, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var suffix = string.IsNullOrWhiteSpace(detail) ? "" : $": {detail.Trim()}";
        throw new ModuleProtocolException(
            string.Create(CultureInfo.InvariantCulture, $"{uri} returned HTTP {(int)response.StatusCode}{suffix}"),
            response.StatusCode);
    }
}
