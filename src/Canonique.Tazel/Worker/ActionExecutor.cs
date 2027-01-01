// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Reapi;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Worker;

/// <summary>A command to run in a directory of its own.</summary>
/// <param name="Arguments">The program and its arguments.</param>
/// <param name="Environment">Every variable it gets.</param>
/// <param name="Directory">The directory of the action on this machine: all it may write to.</param>
/// <param name="Working">Where it starts, relative to that; empty for the directory itself.</param>
internal sealed record ActionCommand(
    IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, string Directory, string Working)
{
    /// <summary>What the command finds in empty directories of its own, and may only read.</summary>
    public IReadOnlyList<KeptInput> Kept { get; init; } = [];
}

/// <summary>Runs the command of an action, away from the machine and from other actions.</summary>
internal interface IActionRunner
{
    /// <summary>Runs <paramref name="command"/> and returns its exit status. Nothing of it runs any more afterwards.</summary>
    Task<int> RunAsync(ActionCommand command, Stream output, Stream errors, CancellationToken cancel);
}

/// <summary>What became of an action: its result, or why there is none.</summary>
internal sealed record ActionOutcome(Re.ActionResult? Result, RpcStatus Status)
{
    /// <summary>The blob that the Ferme lacks, when that is why there is no result.</summary>
    public Digest? Missing { get; init; }
}

/// <summary>Stores blobs in the Ferme.</summary>
internal delegate Task StoreBlobs(IReadOnlyList<Blob> blobs, CancellationToken cancel);

/// <summary>
/// Does one action after another: fetches it, lays out its inputs, runs its command, and stores what it made. An action
/// has a new directory below <c>scratch</c>, which is gone afterwards.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class ActionExecutor(
    IInputSource inputs, StoreBlobs store, IActionRunner runner, string scratch, ActionLimits limits, DiskSpace disk, TimeProvider clock, KeptTrees? trees = null)
{
    /// <summary>What a command may print to each of standard output and standard error; more ends the action.</summary>
    internal const long MaxPrintedBytes = 64 << 20;

    // Small enough to stand in the result itself.
    private const int MaxInlineBytes = 16 * 1024;

    /// <summary>
    /// Does the action <paramref name="digest"/>. Never throws for what an action or the Ferme does wrong; only
    /// <paramref name="cancel"/> comes out, as <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<ActionOutcome> ExecuteAsync(Digest digest, TimeSpan timeout, CancellationToken cancel)
    {
        var directory = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            return await disk.GuardAsync(stop => DoAsync(digest, directory, timeout, stop), cancel).ConfigureAwait(false);
        }
        catch (ActionException error)
        {
            return Failed(error.Code, error.Message) with { Missing = (error as MissingInputException)?.Digest };
        }
        catch (GrpcException error)
        {
            // The Ferme did not answer, or not well; the action has no part in it.
            return Failed(GrpcStatusCode.Unavailable, error.Message);
        }
        catch (PathTooLongException error)
        {
            // An input or an output of that name fits on no worker.
            return Failed(GrpcStatusCode.InvalidArgument, error.Message);
        }
        catch (Exception error) when (error is MicroVMException or IOException or UnauthorizedAccessException)
        {
            cancel.ThrowIfCancellationRequested();
            return Failed(GrpcStatusCode.Internal, error.Message);
        }
        finally
        {
            DirectoryRemoval.Remove(directory);
        }
    }

    private static ActionOutcome Failed(GrpcStatusCode code, string message) => new(null, new RpcStatus(code, message));

    private async Task<ActionOutcome> DoAsync(Digest digest, string directory, TimeSpan timeout, CancellationToken cancel)
    {
        var metadata = new Re.ExecutedActionMetadata { WorkerStartTimestamp = Now(), InputFetchStartTimestamp = Now() };
        var action = ActionDirectory.Parse(Re.Action.Parser, await inputs.ReadAsync(digest, cancel).ConfigureAwait(false), $"the action {digest}");
        var command = ActionDirectory.Parse(Re.Command.Parser,
            await inputs.ReadAsync(DigestOf(action.CommandDigest, "command"), cancel).ConfigureAwait(false), "the command of the action");
        if (command.Arguments.Count == 0 || command.Arguments[0].Length == 0)
        {
            throw new ActionException(GrpcStatusCode.InvalidArgument, "the command of the action names no program");
        }

        var root = Path.Combine(directory, "root");
        Directory.CreateDirectory(root);
        var outputs = ActionDirectory.OutputsOf(command);
        // One that works or writes among the toolchains needs its own.
        using var kept = trees is null || outputs.Append(command.WorkingDirectory).Any(IsAmongToolchains) ? null : new KeptInputs(trees);
        await ActionDirectory.LayOutAsync(inputs, DigestOf(action.InputRootDigest, "input root"), root, limits, cancel, kept).ConfigureAwait(false);
        var working = ActionDirectory.WorkingDirectoryOf(command, root);
        ActionDirectory.MakeParents(working, outputs);
        metadata.InputFetchCompletedTimestamp = Now();

        var environment = new Dictionary<string, string>(GuestDefaults.Environment, StringComparer.Ordinal);
        foreach (var variable in command.EnvironmentVariables)
        {
            environment[variable.Name] = variable.Value;
        }

        var output = new LimitedFile(Path.Combine(directory, "stdout"), MaxPrintedBytes);
        await using var _ = output.ConfigureAwait(false);
        var errors = new LimitedFile(Path.Combine(directory, "stderr"), MaxPrintedBytes);
        await using var __ = errors.ConfigureAwait(false);

        metadata.ExecutionStartTimestamp = Now();
        var status = new RpcStatus(GrpcStatusCode.Ok, "");
        var exit = 0;
        using (var limit = new CancellationTokenSource(timeout, clock))
        using (var either = CancellationTokenSource.CreateLinkedTokenSource(cancel, limit.Token))
        {
            try
            {
                exit = await runner.RunAsync(new ActionCommand([.. command.Arguments], environment, root, command.WorkingDirectory) { Kept = kept?.Used ?? [] },
                    output, errors, either.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                status = new RpcStatus(GrpcStatusCode.DeadlineExceeded, $"the action took longer than {timeout.TotalSeconds:0.###} s");
            }
        }

        metadata.ExecutionCompletedTimestamp = Now();
        metadata.OutputUploadStartTimestamp = Now();
        // Of a command that was stopped, only what it printed is worth anything.
        var left = status.Code == GrpcStatusCode.Ok
            ? await ActionDirectory.CollectAsync(root, working, outputs, limits, cancel).ConfigureAwait(false)
            : new CollectedOutputs(new Re.ActionResult(), []);
        var blobs = left.Blobs.ToList();
        var result = left.Result;
        result.ExitCode = exit;
        (result.StdoutRaw, result.StdoutDigest) = await PrintedAsync(output, blobs, cancel).ConfigureAwait(false);
        (result.StderrRaw, result.StderrDigest) = await PrintedAsync(errors, blobs, cancel).ConfigureAwait(false);
        await store(blobs, cancel).ConfigureAwait(false);
        metadata.OutputUploadCompletedTimestamp = Now();
        metadata.WorkerCompletedTimestamp = Now();
        result.ExecutionMetadata = metadata;
        return new ActionOutcome(result, status);
    }

    private static bool IsAmongToolchains(string path) =>
        path == KeptInputs.Directory || path.StartsWith(KeptInputs.Directory + "/", StringComparison.Ordinal);

    private static async Task<(ByteString Raw, Re.Digest? Digest)> PrintedAsync(LimitedFile file, List<Blob> blobs, CancellationToken cancel)
    {
        await file.FlushAsync(cancel).ConfigureAwait(false);
        if (file.Length <= MaxInlineBytes)
        {
            return (ByteString.CopyFrom(await File.ReadAllBytesAsync(file.Path, cancel).ConfigureAwait(false)), null);
        }

        var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await using (stream.ConfigureAwait(false))
        {
            var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancel).ConfigureAwait(false);
            var digest = new Digest(Convert.ToHexStringLower(hash), file.Length);
            blobs.Add(new Blob(digest, null, file.Path));
            return (ByteString.Empty, digest.ToMessage());
        }
    }

    private Timestamp Now() => Timestamp.FromDateTimeOffset(clock.GetUtcNow());

    private static Digest DigestOf(Re.Digest? message, string what)
    {
        try
        {
            return Digest.From(message);
        }
        catch (GrpcException error)
        {
            throw new ActionException(GrpcStatusCode.InvalidArgument, $"the action has no digest for its {what}", error);
        }
    }
}
