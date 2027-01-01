// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Portal;

/// <summary>What a registry says for one path.</summary>
/// <param name="Bytes">The file; null when it is not there, and when it is as it was.</param>
/// <param name="ETag">The tag to ask for it again with, when there is one.</param>
/// <param name="Unchanged">Whether it is still what the given tag stands for.</param>
internal readonly record struct RegistryAnswer(byte[]? Bytes, string? ETag, bool Unchanged);

/// <summary>
/// The files of a registry. The layout is the same wherever they are, so a directory can be copied to a web server as it is.
/// Only a file that is not there is an absence; whatever else keeps it from being read is an error, since Tazel would
/// otherwise go on to the next registry and could take a module of the same name from somebody else.
/// </summary>
internal interface IRegistryFiles
{
    /// <summary>Whether reading them needs no network.</summary>
    bool AreLocal { get; }

    /// <summary>Where <paramref name="path"/> is, for a message.</summary>
    string Show(string path);

    /// <summary>The small file at <paramref name="path"/>, asked for with <paramref name="etag"/> when it is known.</summary>
    Task<RegistryAnswer> ReadAsync(string path, string? etag, CancellationToken cancel);

    /// <summary>Writes the file at <paramref name="path"/> to <paramref name="destination"/>, and refuses more than <paramref name="size"/> bytes.</summary>
    Task CopyAsync(string path, string destination, long size, CancellationToken cancel);
}

/// <summary>A registry in a directory of this machine.</summary>
internal sealed class DirectoryRegistryFiles(string name, string root) : IRegistryFiles
{
    public bool AreLocal => true;

    public string Show(string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

    public async Task<RegistryAnswer> ReadAsync(string path, string? etag, CancellationToken cancel)
    {
        if (Find(path) is not { } file)
        {
            return default;
        }

        try
        {
            return new RegistryAnswer(await File.ReadAllBytesAsync(file, cancel).ConfigureAwait(false), null, Unchanged: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw CannotRead(file, error);
        }
    }

    public async Task CopyAsync(string path, string destination, long size, CancellationToken cancel)
    {
        var file = Find(path) ?? throw MirrorListRegistryFiles.MarkFallback(new ProjectException($"the registry {name}: {Show(path)} is not there"));
        try
        {
            var input = File.OpenRead(file);
            await using (input.ConfigureAwait(false))
            {
                await HttpRegistryFiles.CopyAsync(input, destination, size, file, cancel).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw CannotRead(file, error);
        }
    }

    // The file, or null when there is none. The directory itself has to be there: a drive that is not mounted is no registry
    // without modules.
    private string? Find(string path)
    {
        if (!Directory.Exists(root))
        {
            throw MirrorListRegistryFiles.MarkFallback(new ProjectException($"the registry {name}: there is no directory {root}"));
        }

        return Walk($"the registry {name}", root, path);
    }

    /// <summary>
    /// The file at <paramref name="path"/> below <paramref name="root"/>, or null when it is not there. What lies on the way has
    /// to be a directory that can be read, and nothing a symbolic link: a link may lead out of <paramref name="root"/>, and
    /// what cannot be looked at is no absence.
    /// </summary>
    public static string? Walk(string shown, string root, string path)
    {
        var at = root;
        var parts = path.Split('/');
        for (var index = 0; index < parts.Length; index++)
        {
            at = Path.Combine(at, parts[index]);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(at);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new ProjectException($"{shown}: {at} cannot be read: {error.Message}", error);
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint) && new FileInfo(at).LinkTarget is not null)
            {
                throw new ProjectException($"{shown}: {at} is a symbolic link, which may lead somewhere else; put what it stands for there itself");
            }

            var isLast = index == parts.Length - 1;
            if (attributes.HasFlag(FileAttributes.Directory) == isLast)
            {
                throw new ProjectException($"{shown}: {at} is {(isLast ? "a directory and not a file" : "a file and not a directory")}");
            }
        }

        return at;
    }

    private ProjectException CannotRead(string file, Exception error) => new($"the registry {name}: {file} cannot be read: {error.Message}", error);
}

/// <summary>A registry behind HTTPS.</summary>
internal sealed class HttpRegistryFiles : IRegistryFiles, IDisposable
{
    private const long MaxMetadataSize = 16 * 1024 * 1024;

    private readonly HttpClient _http;

    private readonly string _name;

    private readonly string _address;

    private readonly Func<CancellationToken, (string? Token, string? Problem)>? _token;

    /// <param name="name">The registry's name, for messages.</param>
    /// <param name="address">Its address; over plain HTTP only on this machine.</param>
    /// <param name="handler">What answers in its place, for tests.</param>
    /// <param name="token">
    /// Gives the token that is sent as a bearer token, or why it is not known; asked before each request and not before the first.
    /// </param>
    public HttpRegistryFiles(string name, Uri address, HttpMessageHandler? handler = null,
        Func<CancellationToken, (string? Token, string? Problem)>? token = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.Scheme != Uri.UriSchemeHttps && !address.IsLoopback)
        {
            throw new ProjectException($"the registry {name} is reached over https only, not {address}");
        }

        (_name, _address, _token) = (name, address.ToString().TrimEnd('/'), token);
        // Connecting takes at most 10 s (Resolution.md §2) and a small file 30 s. An archive may be large, so the client
        // itself allows five minutes.
        var own = handler is null ? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10), AllowAutoRedirect = false } : null;
        try
        {
            _http = new HttpClient(own ?? handler!) { Timeout = TimeSpan.FromMinutes(5), MaxResponseContentBufferSize = MaxMetadataSize };
            own = null;
        }
        finally
        {
            own?.Dispose();
        }

        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"tazel/{Cli.Commands.TazelVersion.ToString(3)}");
    }

    /// <summary>How long a small file may take.</summary>
    public static TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The waits before a timeout or a 5xx is tried again.</summary>
    public static IReadOnlyList<TimeSpan> Backoff { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4)];

    public bool AreLocal => false;

    public string Show(string path) => $"{_address}/{path}";

    /// <summary>
    /// Only 404 means absent (Resolution.md §2): 401 and 403 are a credentials error, other answers an error naming the
    /// registry. A timeout or a 5xx is tried again twice.
    /// </summary>
    public async Task<RegistryAnswer> ReadAsync(string path, string? etag, CancellationToken cancel)
    {
        Network.Check(Show(path));
        // Not within the time limit of a request, since the keyring may ask for a password.
        var (token, problem) = _token?.Invoke(cancel) ?? default;
        var failure = "";
        for (var attempt = 0; attempt <= Backoff.Count; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(Backoff[attempt - 1], cancel).ConfigureAwait(false);
            }

            var (answer, failed) = await ReadOnceAsync(path, etag, token, problem, cancel).ConfigureAwait(false);
            if (failed is null)
            {
                // Some registries say "not found" to those who may not know. The next registry could have a module of the
                // same name from somebody else.
                return problem is not null && answer is { Bytes: null, Unchanged: false }
                    ? throw Refused(path, HttpStatusCode.NotFound, problem)
                    : answer;
            }

            failure = failed;
        }

        throw MirrorListRegistryFiles.MarkFallback(new ProjectException($"the registry {_name}: {Show(path)} {failure}, {Backoff.Count + 1} times"));
    }

    public async Task CopyAsync(string path, string destination, long size, CancellationToken cancel)
    {
        Network.Check(Show(path));
        var (token, problem) = _token?.Invoke(cancel) ?? default;
        using var request = Request(path, token);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = Refused(path, response.StatusCode, problem);
                if ((response.StatusCode == HttpStatusCode.NotFound && problem is null) || (int)response.StatusCode >= 500)
                {
                    throw MirrorListRegistryFiles.MarkFallback(error);
                }

                throw error;
            }

            var input = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
            await using (input.ConfigureAwait(false))
            {
                await CopyAsync(input, destination, size, Show(path), cancel).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException error) when (!cancel.IsCancellationRequested)
        {
            throw MirrorListRegistryFiles.MarkFallback(new ProjectException($"the registry {_name}: {Show(path)} timed out", error));
        }
        catch (HttpRequestException error)
        {
            throw Unreachable(error);
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Writes <paramref name="input"/> to <paramref name="destination"/>, and stops when it is more than <paramref name="size"/> bytes.</summary>
    internal static async Task CopyAsync(Stream input, string destination, long size, string shown, CancellationToken cancel)
    {
        var output = File.Create(destination);
        await using (output.ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            var left = size;
            while (await input.ReadAsync(buffer, cancel).ConfigureAwait(false) is > 0 and var read)
            {
                left -= read;
                if (left < 0)
                {
                    throw new ProjectException($"{shown} is larger than the {size} bytes its manifest says");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
            }
        }
    }

    private HttpRequestMessage Request(string path, string? token) => new(HttpMethod.Get, new Uri(Show(path)))
    {
        Headers = { Authorization = token is { Length: > 0 } ? new AuthenticationHeaderValue("Bearer", token) : null },
    };

    // One request: its answer, or why it may be tried again.
    private async Task<(RegistryAnswer Answer, string? Failure)> ReadOnceAsync(
        string path, string? etag, string? token, string? problem, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(RequestTimeout);
        try
        {
            using var request = Request(path, token);
            if (etag is not null)
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
            return response.StatusCode switch
            {
                HttpStatusCode.NotModified when etag is not null => (new RegistryAnswer(null, etag, Unchanged: true), null),
                HttpStatusCode.NotFound => (default, null),
                _ when response.IsSuccessStatusCode => (new RegistryAnswer(
                    await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false), response.Headers.ETag?.ToString(), Unchanged: false), null),
                _ when (int)response.StatusCode >= 500 => (default, $"answered {(int)response.StatusCode}"),
                _ => throw Refused(path, response.StatusCode, problem),
            };
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return (default, $"did not answer within {RequestTimeout.TotalSeconds:0} s");
        }
        catch (HttpRequestException error)
        {
            throw error.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded
                ? new ProjectException($"the registry {_name}: {Show(path)} is larger than {MaxMetadataSize / 1024 / 1024} MiB", error)
                : Unreachable(error);
        }
    }

    private ProjectException Refused(string path, HttpStatusCode code, string? problem) => new(
        problem is not null
        ? $"the registry {_name}: {Show(path)} answered {(int)code} without a token, and the keyring that may have one could not be read ({problem}): " +
          $"unlock it, or set {Dsl.Registries.TazelRegistriesFile.TokenEnvironmentVariableFor(_name) ?? "the variable of its token"}"
        : code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
        ? $"the registry {_name} refused {Show(path)} ({(int)code}): check its credentials (tazel login --registry {_name})"
        : $"the registry {_name}: {Show(path)} answered {(int)code}");

    private ProjectException Unreachable(HttpRequestException error) =>
        MirrorListRegistryFiles.MarkFallback(new ProjectException($"the registry {_name} at {_address} cannot be reached: {error.Message}", error));
}

/// <summary>
/// Tries multiple mirrors of one registry in file order (FIFO): falls through on unreachable/5xx/timeout errors
/// (never on 401/403 authentication errors), and treats a module as absent only when every mirror reports it absent.
/// </summary>
internal sealed class MirrorListRegistryFiles(IReadOnlyList<IRegistryFiles> mirrors) : IRegistryFiles, IDisposable
{
    private const string FallbackDataKey = "Tazel.MirrorFallback";

    public bool AreLocal
    {
        get
        {
            foreach (var mirror in mirrors)
            {
                if (!mirror.AreLocal)
                {
                    return false;
                }
            }

            return true;
        }
    }

    public string Show(string path) => mirrors[0].Show(path);

    public async Task<RegistryAnswer> ReadAsync(string path, string? etag, CancellationToken cancel)
    {
        var (scopedIndex, scopedTag) = UnwrapMirrorETag(etag);
        ProjectException? lastFailure = null;
        for (var i = 0; i < mirrors.Count; i++)
        {
            var mirror = mirrors[i];
            var mirrorEtag = scopedIndex == i ? scopedTag : null;
            try
            {
                var answer = await mirror.ReadAsync(path, mirrorEtag, cancel).ConfigureAwait(false);
                if (answer.Unchanged)
                {
                    return new RegistryAnswer(null, WrapMirrorETag(i, answer.ETag ?? mirrorEtag), Unchanged: true);
                }

                if (answer.Bytes is not null)
                {
                    return new RegistryAnswer(answer.Bytes, WrapMirrorETag(i, answer.ETag), Unchanged: false);
                }
            }
            catch (ProjectException error) when (IsFallbackEligible(error))
            {
                lastFailure = error;
            }
        }

        if (lastFailure is not null)
        {
            throw lastFailure;
        }

        return default;
    }

    private static string? WrapMirrorETag(int mirrorIndex, string? rawEtag) =>
        rawEtag is null ? null : string.Create(CultureInfo.InvariantCulture, $"m{mirrorIndex}|{rawEtag}");

    private static (int MirrorIndex, string? RawEtag) UnwrapMirrorETag(string? etag)
    {
        if (string.IsNullOrEmpty(etag) || etag[0] != 'm')
        {
            return (-1, null);
        }

        var pipe = etag.IndexOf('|');
        if (pipe <= 1 || !int.TryParse(etag.AsSpan(1, pipe - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            return (-1, null);
        }

        return (index, etag[(pipe + 1)..]);
    }

    public async Task CopyAsync(string path, string destination, long size, CancellationToken cancel)
    {
        ProjectException? lastFailure = null;
        foreach (var mirror in mirrors)
        {
            try
            {
                await mirror.CopyAsync(path, destination, size, cancel).ConfigureAwait(false);
                return;
            }
            catch (ProjectException error) when (IsFallbackEligible(error))
            {
                lastFailure = error;
            }
        }

        throw lastFailure ?? new ProjectException($"no mirror could provide {path}");
    }

    public void Dispose()
    {
        foreach (var mirror in mirrors)
        {
            (mirror as IDisposable)?.Dispose();
        }
    }

    internal static ProjectException MarkFallback(ProjectException error)
    {
        error.Data[FallbackDataKey] = true;
        return error;
    }

    internal static bool IsFallbackEligible(ProjectException error) =>
        error.Data.Contains(FallbackDataKey) && error.Data[FallbackDataKey] is true;
}
