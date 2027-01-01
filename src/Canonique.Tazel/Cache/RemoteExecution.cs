// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Reapi;

namespace Canonique.Tazel.Cache;

/// <summary>What became of an action given to <see cref="RemoteExecution"/>.</summary>
/// <param name="Result">The exit status and output of the remote run; null when the action is to run here.</param>
/// <param name="WhyLocal">Why it runs here, when it does.</param>
/// <param name="ReadServerFiles">
/// Whether it read files of the server's own machine, such as its <c>/usr/include</c>. Nobody who takes the result from a
/// cache could tell that they are others there, so it is not given to one.
/// </param>
internal sealed record RemoteRun(ProcessResult? Result, string? WhyLocal, bool ReadServerFiles = false)
{
    public static RemoteRun Local(string why) => new(null, why);
}

/// <summary>An action that must run remotely and cannot, under <c>--remote-required</c> (Remote.md §14).</summary>
public sealed class RemoteRequiredException(string message) : Exception(message);

/// <summary>
/// Runs actions on a REAPI executor (Remote.md §4, phase 2): uploads what the server lacks, runs the action with
/// <c>Execute</c>, following its operation to the end, and puts its outputs in place.
/// </summary>
/// <remarks>
/// <para>
/// Only hermetic actions run remotely (<see cref="ReapiActions.WhyLocal"/>). Inputs are uploaded only when
/// <c>FindMissingBlobs</c> says the server lacks them, small ones in batches and large ones with <c>ByteStream</c>.
/// </para>
/// <para>
/// A toolchain archive goes with the actions that use it (<see cref="RemoteToolchains"/>). It has thousands of files, so
/// the server is asked for them once and not for each action; when it then cannot run an action, they are asked for once
/// more, since it may have dropped some.
/// </para>
/// <para>
/// Every output path of the result is checked against the action's declared outputs before a byte is written, and
/// every file against its digest; a result with another path, a directory or a symbolic link is refused (Next.md
/// §17.1). A remote run that fails for a reason other than the action's own exit status (the server unavailable, a
/// worker lost) is tried twice more with backoff, then the action runs here. <c>FAILED_PRECONDITION</c>, no worker for
/// the platform, runs it here at once. An action whose exit status is not 0 fails the build, as a local one does, and
/// is not tried again. Under <c>--remote-required</c>, every way to running here is a
/// <see cref="RemoteRequiredException"/> instead.
/// </para>
/// <para>
/// A server that does not execute, does not take SHA-256, or refuses the credentials is said once, and every action of
/// the command runs here.
/// </para>
/// </remarks>
internal sealed class RemoteExecution(
    ReapiClient client, Digests digests, Action<string> warn, bool required, Platform platform, RemoteOptions? options = null,
    Action<string>? say = null, string? toolchainStore = null)
{
    private readonly RemoteOptions _options = options ?? RemoteOptions.None;
    private readonly RemoteToolchains _toolchains = new(digests, toolchainStore ?? ToolchainArchives.Store);
    private readonly ConcurrentDictionary<string, Held> _held = new(StringComparer.Ordinal);

    /// <summary>The most bytes of standard output or error read back from a remote run.</summary>
    private const int MaxOutput = 16 * 1024 * 1024;

    private static readonly GrpcStatusCode[] Transient =
    [
        GrpcStatusCode.Unavailable, GrpcStatusCode.ResourceExhausted, GrpcStatusCode.Aborted, GrpcStatusCode.DeadlineExceeded,
        GrpcStatusCode.Internal, GrpcStatusCode.Unknown, GrpcStatusCode.DataLoss,
    ];

    private string? _disabled;
    private int _said;
    private int _saidFallback;

    /// <summary>The waits before the second and third tries; tests make them short.</summary>
    internal TimeSpan[] Backoff { get; init; } = [.. (options ?? RemoteOptions.None).Backoff()];

    /// <summary>
    /// How long a toolchain is not asked for again after it was asked for in vain: an action no worker takes fails as one
    /// whose inputs are gone does, and there may be many of them.
    /// </summary>
    internal TimeSpan AskAgainAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The host of the executor, or the path of its socket.</summary>
    public string Host => client.Host;

    /// <summary>Whether actions must run remotely: <c>--remote-required</c>.</summary>
    public bool Required => required;

    /// <summary>Why <paramref name="action"/> runs here whatever the server says; null when it may run remotely.</summary>
    public string? WhyLocal(BuildAction action) => Volatile.Read(ref _disabled) ?? ReapiActions.WhyLocal(action, _toolchains);

    /// <summary>
    /// Runs <paramref name="action"/> remotely; the result says its exit status and output, or why it is to run here.
    /// <paramref name="skipCacheLookup"/> asks the server not to answer from its own cache, for <c>--nocache</c> and
    /// <c>--recompile</c>.
    /// </summary>
    public async Task<RemoteRun> RunAsync(BuildAction action, bool skipCacheLookup, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (WhyLocal(action) is { } why)
        {
            return Local(action, why);
        }

        string? unusable;
        try
        {
            unusable = await UnusableAsync(cancel).ConfigureAwait(false);
        }
        catch (GrpcException error)
        {
            unusable = $"the executor at {Host} cannot be used ({error.Message})";
        }

        if (unusable is not null)
        {
            return Local(action, Disable(unusable));
        }

        try
        {
            var form = await _toolchains.FormOfAsync(action, cancel).ConfigureAwait(false);
            if (ReapiActions.Build(action, digests, platform, _options.DefaultExecProperties, form) is not { } remote)
            {
                return Local(action, "one of its inputs cannot be read, or a path leaves the directory it runs in");
            }

            return await RunWithRetriesAsync(action, remote, skipCacheLookup, cancel).ConfigureAwait(false);
        }
        catch (GrpcException error) when (!Transient.Contains(error.Code))
        {
            // Credentials refused, a method the server does not have: no other action would fare better.
            return Local(action, Disable($"the executor at {Host} refused: {error.Message}"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Local(action, $"its files could not be read or written: {error.Message}");
        }
    }

    private async Task<RemoteRun> RunWithRetriesAsync(BuildAction action, ReapiAction remote, bool skipCacheLookup, CancellationToken cancel)
    {
        // The last try returns, whether it succeeds or not.
        for (var attempt = 0; attempt <= Backoff.Length; attempt++)
        {
            try
            {
                var response = await UploadAndExecuteAsync(remote, skipCacheLookup, cancel).ConfigureAwait(false);
                var result = response.Result ?? throw new GrpcException(GrpcStatusCode.Internal, "the execution returned no result");
                var (run, readServerFiles) = await TakeAsync(action, remote, result, cancel).ConfigureAwait(false);
                Say(action, response.Message, run.ExitCode == 0);
                return new RemoteRun(run, null, readServerFiles);
            }
            catch (GrpcException error) when (error.Code == GrpcStatusCode.FailedPrecondition)
            {
                return Local(action, $"the executor at {Host} cannot run it ({error.Message})");
            }
            catch (GrpcException error) when (Transient.Contains(error.Code))
            {
                if (attempt >= Backoff.Length)
                {
                    var why = $"its remote run failed {attempt + 1} times ({error.Message})";
                    Say(action, error.Message, succeeded: false);
                    if (!required && !_options.LocalFallback)
                    {
                        // --noremote-local-fallback: the action fails as a local one that failed would.
                        return new RemoteRun(new ProcessResult(-1, $"{why}, and --noremote-local-fallback keeps it from running here\n"), null);
                    }

                    if (!required && Interlocked.Exchange(ref _saidFallback, 1) == 0)
                    {
                        warn($"\"{action.Description}\" {why}; it runs on this machine, and so may others");
                    }

                    return Local(action, why);
                }

                await Task.Delay(Backoff[attempt], cancel).ConfigureAwait(false);
            }
        }

        throw new System.Diagnostics.UnreachableException("the last try of a remote run returns");
    }

    private async Task<ExecuteResponse> UploadAndExecuteAsync(ReapiAction remote, bool skipCacheLookup, CancellationToken cancel)
    {
        var rounds = new int[remote.Toolchains.Count];
        IReadOnlyList<Digest> named = [];
        for (var again = false; ; again = true)
        {
            for (var i = 0; i < rounds.Length; i++)
            {
                rounds[i] = await HoldAsync(remote.Toolchains[i], rounds[i], named, cancel).ConfigureAwait(false);
            }

            await StoreMissingAsync(remote.Blobs, cancel).ConfigureAwait(false);
            try
            {
                var response = await client.ExecuteAsync(remote.ActionDigest, skipCacheLookup, cancel).ConfigureAwait(false);
                return response.Status is { Code: not GrpcStatusCode.Ok } status
                    ? throw new GrpcException(status.Code, $"the execution failed: {status.Code}: {status.Message}") { Missing = status.Missing }
                    : response;
            }
            catch (GrpcException error) when (!again && error.Missing is not null)
            {
                // The server has dropped an input since it was asked for it; the next round uploads what it lacks.
                named = error.Missing;
            }
            catch (GrpcException error) when (!again && error.Code is GrpcStatusCode.FailedPrecondition or GrpcStatusCode.NotFound &&
                remote.Toolchains.Any(toolchain => _held[toolchain.Sha256].MayAskAgain(AskAgainAfter)))
            {
                // Either no worker takes the action, or a file of a toolchain has gone since it was asked for.
            }
        }
    }

    /// <summary>
    /// Sees to it that the server has <paramref name="toolchain"/>, once for all actions of the command, and once more for
    /// all that had it in the round <paramref name="after"/>; returns the round it was in. Asking again waits for a while when
    /// it was in vain before, unless the server has <paramref name="named"/> a file of it as missing.
    /// </summary>
    private async Task<int> HoldAsync(ToolchainTree toolchain, int after, IReadOnlyList<Digest> named, CancellationToken cancel)
    {
        var lacks = named.Count > 0 && toolchain.Blobs.Any(blob => named.Contains(blob.Digest));
        var held = _held.GetOrAdd(toolchain.Sha256, _ => new Held());
        int round;
        Task<int> work;
        lock (held)
        {
            if (held.Work is null or { IsFaulted: true } or { IsCanceled: true } || (held.Round <= after && (lacks || held.MayAskAgain(AskAgainAfter))))
            {
                held.Round++;
                held.Work = Task.Run(() => StoreMissingAsync(toolchain.Blobs, cancel), cancel);
            }

            (round, work) = (held.Round, held.Work);
        }

        if (await work.ConfigureAwait(false) == 0 && after > 0)
        {
            // It was all there, so that was not why; asking for it again for every action would only take time.
            held.InVain();
        }

        return round;
    }

    /// <summary>Stores those of <paramref name="blobs"/> the server lacks, and says how many they were.</summary>
    private async Task<int> StoreMissingAsync(IEnumerable<Blob> blobs, CancellationToken cancel)
    {
        var all = blobs.ToList();
        var missing = await client.FindMissingAsync(all.Select(blob => blob.Digest), cancel).ConfigureAwait(false);
        await client.UploadAsync(all.Where(blob => missing.Contains(blob.Digest)), cancel).ConfigureAwait(false);
        return missing.Count;
    }

    /// <summary>Why the server cannot run actions at all; null when it can.</summary>
    private async Task<string?> UnusableAsync(CancellationToken cancel)
    {
        var capabilities = await client.CapabilitiesAsync(cancel).ConfigureAwait(false);
        return !capabilities.HasExecution || !capabilities.ExecEnabled
            ? $"the REAPI server at {Host} does not run actions"
            : !capabilities.ExecutionTakesSha256
                ? $"the executor at {Host} does not take SHA-256 digests"
                : null;
    }

    /// <summary>
    /// Puts the outputs of <paramref name="result"/> in place and returns its exit status and output, and whether the action
    /// read files of the server's machine; a result that
    /// would write anything but the declared outputs, or a file that is not its digest, is refused.
    /// </summary>
    private async Task<(ProcessResult Run, bool ReadServerFiles)> TakeAsync(BuildAction action, ReapiAction remote, ExecutedResult result, CancellationToken cancel)
    {
        var declared = new HashSet<string>(remote.OutputPaths, StringComparer.Ordinal);
        if (result.OtherOutputs.Count > 0)
        {
            var other = result.OtherOutputs[0];
            throw new GrpcException(GrpcStatusCode.DataLoss, $"the result has {other}, a directory or symbolic link no action declares");
        }

        if (result.Files.FirstOrDefault(file => !declared.Contains(file.Path)) is { } stranger)
        {
            throw new GrpcException(GrpcStatusCode.DataLoss, $"the result has {stranger.Path}, which the action does not declare");
        }

        if (result.Files.Select(file => file.Path).Distinct(StringComparer.Ordinal).Count() != result.Files.Count)
        {
            throw new GrpcException(GrpcStatusCode.DataLoss, "the result names an output twice");
        }

        foreach (var file in result.Files)
        {
            await DownloadAsync(action, file, cancel).ConfigureAwait(false);
        }

        var readServerFiles = false;
        if (action.Depfile is { } depfile && result.Files.Any(file => file.Path == ReapiActions.Portable(depfile)))
        {
            var full = action.Full(depfile);
            var text = await File.ReadAllTextAsync(full, cancel).ConfigureAwait(false);
            (text, readServerFiles) = _toolchains.TranslateDepfile(text);
            await File.WriteAllTextAsync(full, text, cancel).ConfigureAwait(false);
            digests.Forget(full);
        }

        var output = new StringBuilder();
        output.Append(await TextAsync(result.StdoutRaw, result.StdoutDigest, cancel).ConfigureAwait(false));
        output.Append(await TextAsync(result.StderrRaw, result.StderrDigest, cancel).ConfigureAwait(false));
        return (new ProcessResult(result.ExitCode, output.ToString()), readServerFiles);
    }

    private async Task DownloadAsync(BuildAction action, ResultFile file, CancellationToken cancel)
    {
        var destination = action.Full(file.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial = destination + ".remote";
        try
        {
            var stream = new FileStream(partial, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            await using (stream.ConfigureAwait(false))
            {
                if (file.Contents is { } inline)
                {
                    await stream.WriteAsync(inline, cancel).ConfigureAwait(false);
                }
                else if (!await client.ReadAsync(file.Digest, stream, cancel).ConfigureAwait(false))
                {
                    throw new GrpcException(GrpcStatusCode.DataLoss, $"the CAS lost {file.Path} ({file.Digest})");
                }

                stream.Position = 0;
                if (stream.Length != file.Digest.Size ||
                    Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel).ConfigureAwait(false)) != file.Digest.Hash)
                {
                    throw new GrpcException(GrpcStatusCode.DataLoss, $"{file.Path} is not the file its digest says");
                }
            }

            if (file.IsExecutable && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(partial, File.GetUnixFileMode(partial) | UnixFileMode.UserExecute |
                    UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            File.Move(partial, destination, overwrite: true);
            digests.Forget(destination);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private async Task<string> TextAsync(byte[]? raw, Digest? digest, CancellationToken cancel)
    {
        if (raw is { Length: > 0 })
        {
            return Encoding.UTF8.GetString(raw);
        }

        if (digest is not { Size: > 0 } found)
        {
            return "";
        }

        if (found.Size > MaxOutput)
        {
            return $"(the output of {found.Size} bytes is left on the server: {found})\n";
        }

        var bytes = await client.ReadAsync(found, cancel).ConfigureAwait(false);
        return bytes is not null && Digest.Of(bytes) == found ? Encoding.UTF8.GetString(bytes) : "";
    }

    // --remote-print-execution-messages: the executor's message of a run, for the runs it names.
    private void Say(BuildAction action, string message, bool succeeded)
    {
        if (message.Length > 0 && (_options.PrintExecutionMessages == ExecutionMessages.All ||
                                   (_options.PrintExecutionMessages == ExecutionMessages.Success) == succeeded))
        {
            say?.Invoke($"the executor at {Host} on \"{action.Description}\": {message}");
        }
    }

    private RemoteRun Local(BuildAction action, string why) =>
        required
            ? throw new RemoteRequiredException($"\"{action.Description}\" must run remotely under --remote-required, and cannot: {why}")
            : RemoteRun.Local(why);

    /// <summary>What the server is known to have of one toolchain archive.</summary>
    private sealed class Held
    {
        /// <summary>How often it was asked for.</summary>
        public int Round { get; set; }

        /// <summary>The asking of that round, and the storing of what was missing.</summary>
        public Task<int>? Work { get; set; }

        // When it was asked for again after a failed run and nothing was missing; 0 for never.
        private long _inVain;

        public void InVain() => Volatile.Write(ref _inVain, System.Diagnostics.Stopwatch.GetTimestamp());

        public bool MayAskAgain(TimeSpan wait) =>
            Volatile.Read(ref _inVain) is var at && (at == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(at) >= wait);
    }

    /// <summary>Stops remote execution for the rest of the command, saying why once.</summary>
    private string Disable(string why)
    {
        Interlocked.CompareExchange(ref _disabled, why, null);
        if (Interlocked.Exchange(ref _said, 1) == 0)
        {
            warn($"{why}; actions run on this machine");
        }

        return why;
    }
}
