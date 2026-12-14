// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Dsl.Common;
using Progmasoft.Tazel.Reapi;

namespace Progmasoft.Tazel.Cache;

/// <summary>What became of an action given to <see cref="RemoteExecution"/>.</summary>
/// <param name="Result">The exit status and output of the remote run; null when the action is to run here.</param>
/// <param name="WhyLocal">Why it runs here, when it does.</param>
internal sealed record RemoteRun(ProcessResult? Result, string? WhyLocal)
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
    Action<string>? say = null)
{
    private readonly RemoteOptions _options = options ?? RemoteOptions.None;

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

    /// <summary>The host of the executor, or the path of its socket.</summary>
    public string Host => client.Host;

    /// <summary>Whether actions must run remotely: <c>--remote-required</c>.</summary>
    public bool Required => required;

    /// <summary>Why <paramref name="action"/> runs here whatever the server says; null when it may run remotely.</summary>
    public string? WhyLocal(BuildAction action) => Volatile.Read(ref _disabled) ?? ReapiActions.WhyLocal(action);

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
            if (ReapiActions.Build(action, digests, platform, _options.DefaultExecProperties) is not { } remote)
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
                var missing = await client.FindMissingAsync(remote.Blobs.Select(blob => blob.Digest), cancel).ConfigureAwait(false);
                await client.UploadAsync(remote.Blobs.Where(blob => missing.Contains(blob.Digest)), cancel).ConfigureAwait(false);
                var response = await client.ExecuteAsync(remote.ActionDigest, skipCacheLookup, cancel).ConfigureAwait(false);
                if (response.Status is { Code: not GrpcStatusCode.Ok } status)
                {
                    throw new GrpcException(status.Code, $"the execution failed: {status.Code}: {status.Message}");
                }

                var result = response.Result ?? throw new GrpcException(GrpcStatusCode.Internal, "the execution returned no result");
                var run = await TakeAsync(action, remote, result, cancel).ConfigureAwait(false);
                Say(action, response.Message, run.ExitCode == 0);
                return new RemoteRun(run, null);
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
    /// Puts the outputs of <paramref name="result"/> in place and returns its exit status and output; a result that
    /// would write anything but the declared outputs, or a file that is not its digest, is refused.
    /// </summary>
    private async Task<ProcessResult> TakeAsync(BuildAction action, ReapiAction remote, ExecutedResult result, CancellationToken cancel)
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

        var output = new StringBuilder();
        output.Append(await TextAsync(result.StdoutRaw, result.StdoutDigest, cancel).ConfigureAwait(false));
        output.Append(await TextAsync(result.StderrRaw, result.StderrDigest, cancel).ConfigureAwait(false));
        return new ProcessResult(result.ExitCode, output.ToString());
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
