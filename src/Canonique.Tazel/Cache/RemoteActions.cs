// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Reapi;

namespace Canonique.Tazel.Cache;

/// <summary>
/// Takes the results of actions from a remote cache, and gives it the results of actions run here.
/// </summary>
/// <remarks>
/// <para>
/// The key of an action is the SHA-256 of what decides its outputs on any machine: the platform Tazel runs on, the
/// command, the digest of the program it runs, the environment without the variables that only name this user's
/// directories, and the path and digest of each input it declares. The directory it runs in is not part of it, so two
/// checkouts of a module share their results.
/// </para>
/// <para>
/// The inputs a compiler finds by itself, such as headers, are known only after it ran. Tazel stores them with the
/// result, each with its digest, as a file of the result named <see cref="DiscoveredInputs"/>; a result is taken only
/// when every one of them has here the digest it had there. Each file is checked against its SHA-256 and size before it
/// is put in place, and a result whose paths would leave the action's directory is refused.
/// </para>
/// <para>
/// With a <c>SigningKey</c>, each result written carries a signature, as one more file named <see cref="Signature"/>:
/// its algorithm and the signature of the action's key and the result's other files. With a <c>PublicKey</c>, only a
/// result signed with the algorithm of that key, and verified by it, is taken; with several, one of them has to verify it.
/// </para>
/// <para>
/// With an <c>EncryptionKey</c>, each result written is sealed for the holders of its <c>DecryptionKey</c>
/// (<see cref="CacheEncryptionKey"/>): ML-KEM-768 and AES-256-GCM, with the encapsulation as one more file named
/// <see cref="Encryption"/>, which also names the pair it is for. A reader with a DecryptionKey takes only sealed results; a reader without one takes none.
/// </para>
/// <para>
/// A cache that cannot be reached or answers with an error is said once, and the build goes on without it.
/// </para>
/// <para>
/// Over the Remote Execution API (<see cref="IRemoteStore.UsesActionDigests"/>), the key of a result is the digest of
/// the action's REAPI <c>Action</c> (<see cref="ReapiActions"/>), which holds the same things: the platform, the
/// command, the program of this host it runs, the environment and the declared inputs.
/// </para>
/// </remarks>
internal sealed class RemoteActions(
    IRemoteStore cache, bool read, bool write, Digests digests, Action<string> warn, IReadOnlyList<CacheKey>? trusted = null,
    CacheKey? signing = null, CacheEncryptionKey? encrypting = null, IReadOnlyList<CacheEncryptionKey>? decrypting = null)
{
    private readonly IReadOnlyList<CacheKey> _trusted = trusted ?? [];

    private readonly IReadOnlyList<CacheEncryptionKey> _decrypting = decrypting ?? [];

    /// <summary>The name, in a result, of the list of the inputs the action found by itself.</summary>
    public const string DiscoveredInputs = "@tazel/discovered-inputs";

    /// <summary>The name, in a result, of its signature.</summary>
    public const string Signature = "@tazel/signature";

    /// <summary>The name, in a result, of its encryption record: the scheme and the encapsulation of its secret.</summary>
    public const string Encryption = "@tazel/encryption";

    private int _sealedState;

    private int _unsigned;

    private int _broken;

    /// <summary>Whether results of actions run here are given to the cache.</summary>
    public bool Writes => write && Volatile.Read(ref _broken) == 0;

    private bool Reads => read && Volatile.Read(ref _broken) == 0;

    /// <summary>The key of <paramref name="action"/>, or null when one of its declared inputs cannot be read.</summary>
    public string? KeyOf(BuildAction action) => RemoteKeyOf(action)?.Hash;

    /// <summary>
    /// The key of <paramref name="action"/> with the size of what it digests, as the cache takes it; null when one of
    /// its declared inputs cannot be read, or, over REAPI, a path cannot be part of an input root.
    /// </summary>
    public Digest? RemoteKeyOf(BuildAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (cache.UsesActionDigests)
        {
            return ReapiActions.Build(action, digests, Host.Platform)?.ActionDigest;
        }

        var text = new StringBuilder("tazel action 2\n")
            .Append(RuntimeInformation.OSDescription.Split(' ')[0]).Append('-').Append(RuntimeInformation.OSArchitecture)
            .Append('\n');
        foreach (var part in action.Command)
        {
            text.Append(part).Append('\0');
        }

        if (digests.ToolsOf(action) is not { } tools)
        {
            return null;
        }

        text.Append('\u0001').Append(tools).Append('\u0001');
        foreach (var (name, value) in action.Environment.Where(entry => !ReapiActions.UserDirectories.Contains(entry.Key))
                     .OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            text.Append(name).Append('=').Append(value).Append('\0');
        }

        text.Append('\u0001');
        foreach (var input in action.Inputs.Order(StringComparer.Ordinal))
        {
            if (digests.Of(action.Full(input)) is not { } digest)
            {
                return null;
            }

            text.Append(Portable(input)).Append('\0').Append(digest).Append('\0');
        }

        return Digest.Of(Encoding.UTF8.GetBytes(text.ToString()));
    }

    /// <summary>
    /// Puts the outputs of <paramref name="action"/> in place from the cache; false when the cache has no result for it
    /// that holds here.
    /// </summary>
    public async Task<bool> FetchAsync(BuildAction action, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!Reads || action.Work is not null || RemoteKeyOf(action) is not { } key)
        {
            return false;
        }

        try
        {
            return await FetchAsync(action, key, cancel).ConfigureAwait(false);
        }
        catch (Exception error) when (IsCacheTrouble(error, cancel))
        {
            Broken(error);
            return false;
        }
    }

    /// <summary>
    /// Whether the cache holds a result for <paramref name="action"/> that this reader would take: there, readable and
    /// signed as the PublicKey wants; true for an action the cache has no place for.
    /// </summary>
    public async Task<bool> HoldsTrustedAsync(BuildAction action, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action.Work is not null || RemoteKeyOf(action) is not { } key)
        {
            return true;
        }

        return await cache.GetActionAsync(key, cancel).ConfigureAwait(false) is { } message &&
            ActionResultMessage.Decode(message) is { } files &&
            await IsTrustedAsync(key, files, cancel).ConfigureAwait(false) &&
            (await SealKeyAsync(key, files, cancel).ConfigureAwait(false)).Readable;
    }

    /// <summary>Gives the cache the outputs of <paramref name="action"/>, which just succeeded here.</summary>
    public async Task StoreAsync(BuildAction action, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!Writes || action.Work is not null || RemoteKeyOf(action) is not { } key)
        {
            return;
        }

        try
        {
            await StoreAsync(action, key, cancel).ConfigureAwait(false);
        }
        catch (Exception error) when (IsCacheTrouble(error, cancel))
        {
            Broken(error);
        }
    }

    private async Task<bool> FetchAsync(BuildAction action, Digest key, CancellationToken cancel)
    {
        if (await cache.GetActionAsync(key, cancel).ConfigureAwait(false) is not { } message ||
            ActionResultMessage.Decode(message) is not { } files)
        {
            return false;
        }

        if (!await IsTrustedAsync(key, files, cancel).ConfigureAwait(false))
        {
            SayUntrusted();
            return false;
        }

        var (readable, sealKey) = await SealKeyAsync(key, files, cancel).ConfigureAwait(false);
        if (!readable)
        {
            SaySealed();
            return false;
        }

        var wanted = Wanted(action).Select(Portable).ToList();
        if (ByPath(files) is not { } byPath || !wanted.All(byPath.ContainsKey) ||
            !byPath.TryGetValue(DiscoveredInputs, out var list) ||
            !await DiscoveredInputsHoldAsync(action, list, Sealing(sealKey, files, list), cancel).ConfigureAwait(false))
        {
            return false;
        }

        foreach (var path in wanted)
        {
            if (!await DownloadAsync(action, byPath[path], Sealing(sealKey, files, byPath[path]), cancel).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The AES-256 key and the index of <paramref name="file"/> in a sealed result; null in a plain one.</summary>
    private static (byte[] Key, int Index)? Sealing(byte[]? sealKey, List<OutputFile> files, OutputFile file) =>
        sealKey is null ? null : (sealKey, files.IndexOf(file));

    /// <summary>
    /// Whether this reader can read a result, and the AES-256 key of a sealed one: a reader with a DecryptionKey reads
    /// only results sealed for it, and a reader without one only plain results.
    /// </summary>
    private async Task<(bool Readable, byte[]? Key)> SealKeyAsync(Digest key, List<OutputFile> files, CancellationToken cancel)
    {
        var records = files.Where(file => file.Path == Encryption).ToList();
        if (records.Count == 0)
        {
            return (_decrypting.Count == 0, null);
        }

        if (_decrypting.Count == 0 || records.Count > 1 || records[0].Size > 64 * 1024 ||
            await cache.GetContentAsync(ContentOf(records[0]), cancel).ConfigureAwait(false) is not { } record ||
            Digests.Sha256(record) != records[0].Hash)
        {
            return (false, null);
        }

        var lines = Encoding.UTF8.GetString(record).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // A wrong key of ML-KEM opens to a wrong secret and not to an error, so the record says whose it is.
        if (lines is not ["tazel encryption 2", $"scheme {CacheEncryptionKey.Scheme}", var pair, var line] ||
            _decrypting.FirstOrDefault(own => pair == $"key {own.PairId}") is not { } opening || !line.StartsWith("encapsulation ", StringComparison.Ordinal))
        {
            return (false, null);
        }

        try
        {
            var sealKey = opening.Decapsulate(Convert.FromBase64String(line["encapsulation ".Length..]), key.Hash);
            return (sealKey is not null, sealKey);
        }
        catch (FormatException)
        {
            return (false, null);
        }
    }

    /// <summary>Says once that results are left in the cache because they are sealed, or not, unlike this reader wants.</summary>
    private void SaySealed()
    {
        if (Interlocked.Exchange(ref _sealedState, 1) == 0)
        {
            warn(_decrypting.Count == 0
                ? $"the remote cache at {cache.Host} holds sealed results and MODULE.csx has no DecryptionKey; they are not taken"
                : $"the remote cache at {cache.Host} holds results not sealed for the DecryptionKey; they are not taken");
        }
    }

    /// <summary>The files of a result by their paths; null when one of them would leave the action's directory.</summary>
    private static Dictionary<string, OutputFile>? ByPath(List<OutputFile> files)
    {
        var byPath = new Dictionary<string, OutputFile>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file.Path is not (DiscoveredInputs or Signature or Encryption) && !IsInside(file.Path))
            {
                return null;
            }

            byPath[file.Path] = file;
        }

        return byPath;
    }

    /// <summary>Says once that results not signed with the trusted key are left in the cache.</summary>
    private void SayUntrusted()
    {
        if (Interlocked.Exchange(ref _unsigned, 1) == 0)
        {
            warn($"the remote cache at {cache.Host} holds results that are not signed with the PublicKey " +
                $"({string.Join(", ", _trusted.Select(own => CacheKey.NameOf(own.Algorithm)).Distinct(StringComparer.Ordinal))}); they are not taken");
        }
    }

    /// <summary>Whether every input the action found by itself there has here the digest it had there.</summary>
    private async Task<bool> DiscoveredInputsHoldAsync(BuildAction action, OutputFile list, (byte[] Key, int Index)? sealing,
        CancellationToken cancel)
    {
        if (list.Size > CacheEncryptionKey.SealedLength(16 * 1024 * 1024) ||
            await cache.GetContentAsync(ContentOf(list), cancel).ConfigureAwait(false) is not { } bytes ||
            Digests.Sha256(bytes) != list.Hash)
        {
            return false;
        }

        if (sealing is var (sealKey, index))
        {
            using var opened = new MemoryStream();
            using var source = new MemoryStream(bytes);
            if (!await CacheEncryptionKey.OpenAsync(sealKey, index, list.Path, source, opened, cancel).ConfigureAwait(false))
            {
                // A wrong DecryptionKey gives a wrong secret rather than an error (ML-KEM), so this is where it shows.
                SaySealed();
                return false;
            }

            bytes = opened.ToArray();
        }

        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length < 66 || line[64] != ' ' || digests.Of(action.Full(line[65..])) != line[..64])
            {
                return false;
            }
        }

        return true;
    }

    private async Task<bool> DownloadAsync(BuildAction action, OutputFile file, (byte[] Key, int Index)? sealing,
        CancellationToken cancel)
    {
        var destination = action.Full(file.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial = destination + ".remote";
        var opened = destination + ".opened";
        try
        {
            var stream = new FileStream(partial, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            await using (stream.ConfigureAwait(false))
            {
                if (!await cache.GetContentAsync(ContentOf(file), stream, cancel).ConfigureAwait(false) || stream.Length != file.Size)
                {
                    return false;
                }

                stream.Position = 0;
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel).ConfigureAwait(false)) != file.Hash)
                {
                    return false;
                }

                if (sealing is var (sealKey, index))
                {
                    stream.Position = 0;
                    var plain = new FileStream(opened, FileMode.Create, FileAccess.Write, FileShare.None);
                    await using (plain.ConfigureAwait(false))
                    {
                        if (!await CacheEncryptionKey.OpenAsync(sealKey, index, file.Path, stream, plain, cancel).ConfigureAwait(false))
                        {
                            return false;
                        }
                    }
                }
            }

            if (sealing is not null)
            {
                File.Move(opened, partial, overwrite: true);
            }

            if (file.IsExecutable && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(partial, File.GetUnixFileMode(partial) | UnixFileMode.UserExecute |
                    UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            File.Move(partial, destination, overwrite: true);
            digests.Forget(destination);
            return true;
        }
        finally
        {
            File.Delete(partial);
            File.Delete(opened);
        }
    }

    private async Task StoreAsync(BuildAction action, Digest key, CancellationToken cancel)
    {
        var files = new List<OutputFile>();
        var sealing = encrypting?.Encapsulate(key.Hash);
        foreach (var output in Wanted(action))
        {
            var full = action.Full(output);
            digests.Forget(full);
            if (digests.Of(full) is not { } hash)
            {
                return;
            }

            var executable = !OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(full) & UnixFileMode.UserExecute) != UnixFileMode.None;
            if (sealing is { } secret)
            {
                files.Add(await StoreSealedAsync(full, Portable(output), secret.Key, files.Count, executable, cancel)
                    .ConfigureAwait(false));
                continue;
            }

            var content = new Digest(hash, new FileInfo(full).Length);
            files.Add(new OutputFile(Portable(output), hash, content.Size, executable));
            if (!await cache.HasContentAsync(content, cancel).ConfigureAwait(false))
            {
                await cache.PutContentAsync(content, full, cancel).ConfigureAwait(false);
            }
        }

        var list = new StringBuilder();
        var found = action.Depfile is { } depfile && File.Exists(action.Full(depfile))
            ? Depfiles.Inputs(await File.ReadAllTextAsync(action.Full(depfile), cancel).ConfigureAwait(false))
            : [];
        foreach (var input in found.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (digests.Of(action.Full(input)) is not { } digest)
            {
                return;
            }

            list.Append(digest).Append(' ').Append(input).Append('\n');
        }

        var bytes = Encoding.UTF8.GetBytes(list.ToString());
        if (sealing is { } listSecret)
        {
            using var sealedList = new MemoryStream();
            await CacheEncryptionKey.SealAsync(listSecret.Key, files.Count, DiscoveredInputs, new MemoryStream(bytes), sealedList, cancel)
                .ConfigureAwait(false);
            bytes = sealedList.ToArray();
        }

        var listContent = Digest.Of(bytes);
        await cache.PutContentAsync(listContent, bytes, cancel).ConfigureAwait(false);
        files.Add(new OutputFile(DiscoveredInputs, listContent.Hash, bytes.Length, IsExecutable: false));
        if (sealing is { } recordSecret)
        {
            var encryption = Encoding.UTF8.GetBytes($"tazel encryption 2\nscheme {CacheEncryptionKey.Scheme}\nkey {encrypting!.PairId}\n" +
                $"encapsulation {Convert.ToBase64String(recordSecret.Encapsulation)}\n");
            var encryptionContent = Digest.Of(encryption);
            await cache.PutContentAsync(encryptionContent, encryption, cancel).ConfigureAwait(false);
            files.Add(new OutputFile(Encryption, encryptionContent.Hash, encryption.Length, IsExecutable: false));
        }
        if (signing is not null)
        {
            var record = Encoding.UTF8.GetBytes(
                $"tazel signature 1\nalgorithm {CacheKey.NameOf(signing.Algorithm)}\n" +
                $"signature {Convert.ToBase64String(signing.Sign(SignedMessage(key.Hash, files)))}\n");
            var recordContent = Digest.Of(record);
            await cache.PutContentAsync(recordContent, record, cancel).ConfigureAwait(false);
            files.Add(new OutputFile(Signature, recordContent.Hash, record.Length, IsExecutable: false));
        }

        await cache.PutActionAsync(key, ActionResultMessage.Encode(files), cancel).ConfigureAwait(false);
    }

    /// <summary>Seals the output <paramref name="full"/> as file <paramref name="index"/> of a result, and stores it.</summary>
    private async Task<OutputFile> StoreSealedAsync(string full, string path, byte[] sealKey, int index, bool executable,
        CancellationToken cancel)
    {
        var sealedPath = full + ".sealed";
        try
        {
            var source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            var destination = new FileStream(sealedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            string hash;
            await using (source.ConfigureAwait(false))
            await using (destination.ConfigureAwait(false))
            {
                await CacheEncryptionKey.SealAsync(sealKey, index, path, source, destination, cancel).ConfigureAwait(false);
                destination.Position = 0;
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(destination, cancel).ConfigureAwait(false));
            }

            // A sealed file is new each time, under a secret of its own, so the cache cannot already hold it.
            var size = new FileInfo(sealedPath).Length;
            await cache.PutContentAsync(new Digest(hash, size), sealedPath, cancel).ConfigureAwait(false);
            return new OutputFile(path, hash, size, executable);
        }
        finally
        {
            File.Delete(sealedPath);
        }
    }

    /// <summary>
    /// Whether a result may be taken: any result when no PublicKey is trusted; otherwise one whose signature record
    /// names the algorithm of a trusted key and whose signature that key verifies.
    /// </summary>
    private async Task<bool> IsTrustedAsync(Digest key, List<OutputFile> files, CancellationToken cancel)
    {
        if (_trusted.Count == 0)
        {
            return true;
        }

        var signed = files.Where(file => file.Path != Signature).ToList();
        if (files.Count - signed.Count != 1 || files[^1].Path != Signature ||
            await SignatureOfAsync(files[^1], cancel).ConfigureAwait(false) is not { } record)
        {
            return false;
        }

        var message = SignedMessage(key.Hash, signed);
        return _trusted.Any(own => record.Algorithm == own.Algorithm && own.Verify(message, record.Signature));
    }

    /// <summary>The algorithm and signature of a signature record; null when it is not one.</summary>
    private async Task<(SigningAlgorithm Algorithm, byte[] Signature)?> SignatureOfAsync(OutputFile file, CancellationToken cancel)
    {
        if (file.Size > 64 * 1024 || await cache.GetContentAsync(ContentOf(file), cancel).ConfigureAwait(false) is not { } record ||
            Digests.Sha256(record) != file.Hash)
        {
            return null;
        }

        var lines = Encoding.UTF8.GetString(record).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines is not ["tazel signature 1", var algorithm, var signature] ||
            !algorithm.StartsWith("algorithm ", StringComparison.Ordinal) ||
            CacheKey.AlgorithmNamed(algorithm["algorithm ".Length..]) is not { } named ||
            !signature.StartsWith("signature ", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return (named, Convert.FromBase64String(signature["signature ".Length..]));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>What a signature covers: the action's key, and the result's files but the signature, in their order.</summary>
    private static byte[] SignedMessage(string key, IEnumerable<OutputFile> files) =>
        [.. Encoding.UTF8.GetBytes($"tazel signed result 1\n{key}\n"), .. ActionResultMessage.Encode(files)];

    /// <summary>The files of a result: the outputs, and the depfile, which the local cache reads after a hit.</summary>
    private static IEnumerable<string> Wanted(BuildAction action) => ReapiActions.Wanted(action);

    /// <summary>The content of a file of a result.</summary>
    private static Digest ContentOf(OutputFile file) => new(file.Hash, file.Size);

    /// <summary>A path of an action as a result stores it: relative, with <c>/</c>.</summary>
    private static string Portable(string path) => path.Replace('\\', '/');

    /// <summary>Whether a path of a result stays below the action's directory.</summary>
    private static bool IsInside(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.Contains('\\', StringComparison.Ordinal) &&
        !path.Contains(':', StringComparison.Ordinal) &&
        path.Split('/').All(part => part.Length > 0 && part != "." && part != "..");

    private static bool IsCacheTrouble(Exception error, CancellationToken cancel) =>
        error is HttpRequestException or RemoteCacheException or GrpcException or IOException or UnauthorizedAccessException ||
        (error is OperationCanceledException && !cancel.IsCancellationRequested);

    private void Broken(Exception error)
    {
        if (Interlocked.Exchange(ref _broken, 1) == 0)
        {
            warn($"the remote cache at {cache.Host} cannot be used ({error.Message}); building without it");
        }
    }
}
