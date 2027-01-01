// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Reapi;
using Google.Protobuf;
using Microsoft.Win32.SafeHandles;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Worker;

/// <summary>Why an action cannot be run or its outputs not be taken; the code decides whether another worker may try.</summary>
internal class ActionException(GrpcStatusCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>What the Ferme is told.</summary>
    public GrpcStatusCode Code { get; } = code;
}

/// <summary>The Ferme does not have a blob that the action needs.</summary>
internal sealed class MissingInputException(Digest digest)
    : ActionException(GrpcStatusCode.FailedPrecondition, $"the Ferme does not have {digest}, which the action needs")
{
    /// <summary>The blob.</summary>
    public Digest Digest { get; } = digest;
}

/// <summary>The inputs have more bytes than they may.</summary>
internal sealed class InputsTooLargeException(long limit)
    : ActionException(GrpcStatusCode.InvalidArgument, $"the inputs are more than {limit} bytes");

/// <summary>A tree the worker keeps, in the place of a directory of the inputs.</summary>
/// <param name="Tree">The tree.</param>
/// <param name="At">Where the action has it, relative to its directory; on this machine that directory is empty.</param>
internal sealed record KeptInput(KeptTree Tree, string At);

/// <summary>The trees an action uses of those the worker keeps, until it is done.</summary>
/// <param name="trees">Where they are kept.</param>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class KeptInputs(KeptTrees trees) : IDisposable
{
    // Each is a process beside the MicroVM and a word on its kernel's command line, which has 2048 characters.
    private const int Max = 4;

    private readonly List<KeptInput> _used = [];

    /// <summary>The trees in use.</summary>
    public IReadOnlyList<KeptInput> Used => _used;

    /// <summary>The directory whose directories may be kept, each named by a hash.</summary>
    public const string Directory = RemoteToolchains.InputDirectory;

    /// <summary>Takes the tree for the directory <paramref name="name"/>; null when the action needs its own copy.</summary>
    public async Task<KeptTree?> TakeAsync(string name, Digest digest, CancellationToken cancel)
    {
        if (_used.Count == Max || !Digest.IsHash(name) || await trees.HoldAsync(digest, cancel).ConfigureAwait(false) is not { } tree)
        {
            return null;
        }

        _used.Add(new KeptInput(tree, $"{Directory}/{name}"));
        return tree;
    }

    /// <summary>Lets go of all.</summary>
    public void Dispose() => _used.ForEach(input => input.Tree.Dispose());
}

/// <summary>Where a worker gets the inputs of an action.</summary>
internal interface IInputSource
{
    /// <summary>The bytes of a message, checked against <paramref name="digest"/>.</summary>
    Task<byte[]> ReadAsync(Digest digest, CancellationToken cancel);

    /// <summary>Says that <paramref name="digests"/> are needed soon, so that they can come together; it need not do anything.</summary>
    Task FetchAheadAsync(IEnumerable<Digest> digests, CancellationToken cancel) => Task.CompletedTask;

    /// <summary>
    /// Makes the new file <paramref name="path"/> with the checked content of <paramref name="digest"/>. The file is the
    /// action's own: nothing it does to it may change what another action gets.
    /// </summary>
    Task CopyToAsync(Digest digest, string path, CancellationToken cancel);
}

/// <summary>What one action may bring and leave.</summary>
/// <param name="MaxEntries">The files, directories and links of its inputs, and as many of its outputs.</param>
/// <param name="MaxInputBytes">The bytes of its inputs, each counted as often as it is placed.</param>
/// <param name="MaxOutputBytes">The bytes of its outputs.</param>
internal sealed record ActionLimits(int MaxEntries, long MaxInputBytes, long MaxOutputBytes)
{
    /// <summary>What each input counts beside its content.</summary>
    public long BytesPerInput { get; init; }
}

/// <summary>What is left of an action: the result without exit status and streams, and the blobs it names.</summary>
internal sealed record CollectedOutputs(Re.ActionResult Result, IReadOnlyList<Blob> Blobs);

/// <summary>
/// The directory an action runs in: made from its input root before, and read for its outputs after. The command had it
/// to itself, so what is read is untrusted: no link is followed, and nothing but files, directories and links is taken.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static partial class ActionDirectory
{
    // Deeper than any real tree, and shallow enough for the recursion here.
    private const int MaxDepth = 128;
    private const int ParallelCopies = 8;
    private const int MaxLinksFollowed = 40;

    /// <summary>Lays the tree <paramref name="root"/> out below <paramref name="directory"/>, which is empty.</summary>
    /// <returns>What the tree has, with what <paramref name="kept"/> gave.</returns>
    /// <param name="source">Where its files come from.</param>
    /// <param name="root">Its digest.</param>
    /// <param name="directory">Where it goes.</param>
    /// <param name="limits">How large it may be.</param>
    /// <param name="cancel">Stops it.</param>
    /// <param name="kept">Gives toolchains the worker has laid out already; their directories stay empty here.</param>
    /// <exception cref="ActionException">The tree is not one, or is larger than <paramref name="limits"/>.</exception>
    public static async Task<TreeSize> LayOutAsync(
        IInputSource source, Digest root, string directory, ActionLimits limits, CancellationToken cancel, KeptInputs? kept = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        var files = new List<(Digest Digest, string Path, bool Executable)>();
        var messages = new Dictionary<Digest, Re.Directory>();
        var entries = 0;
        long bytes = 0;

        // Counted before anything is made: a few small messages can name one another into a tree without end.
        void Count(int moreEntries, long moreBytes)
        {
            if (moreEntries > limits.MaxEntries - entries)
            {
                throw Invalid($"the inputs are more than {limits.MaxEntries} files and directories");
            }

            entries += moreEntries;
            // By what is left: a client may name any size, and a sum of two could be too large for a number.
            if (moreEntries * limits.BytesPerInput > limits.MaxInputBytes - bytes ||
                moreBytes > limits.MaxInputBytes - bytes - (moreEntries * limits.BytesPerInput))
            {
                throw new InputsTooLargeException(limits.MaxInputBytes);
            }

            bytes += moreBytes + (moreEntries * limits.BytesPerInput);
        }

        async Task PlaceAsync(Digest digest, string at, int depth, bool toolchains = false)
        {
            if (depth > MaxDepth)
            {
                throw Invalid($"the inputs are more than {MaxDepth} directories deep");
            }

            if (!messages.TryGetValue(digest, out var message))
            {
                message = Parse(Re.Directory.Parser, await source.ReadAsync(digest, cancel).ConfigureAwait(false), $"the input directory {digest}");
                messages[digest] = message;
            }

            Count(message.Files.Count + message.Directories.Count + message.Symlinks.Count, 0);
            var names = new HashSet<string>(StringComparer.Ordinal);
            string PathOf(string name) =>
                !IsName(name) ? throw Invalid($"'{name}' cannot be the name of an input")
                : !names.Add(name) ? throw Invalid($"the inputs have '{name}' twice in one directory")
                : Path.Combine(at, name);

            foreach (var file in message.Files)
            {
                var content = DigestOf(file.Digest);
                Count(0, content.Size);
                files.Add((content, PathOf(file.Name), file.IsExecutable));
            }

            foreach (var link in message.Symlinks)
            {
                // Where it leads matters inside the MicroVM alone. An absolute one would name a path of the machine that asks.
                if (link.Target.Length == 0 || link.Target[0] == '/' || link.Target.Contains('\0', StringComparison.Ordinal))
                {
                    throw Invalid($"the input {link.Name} is a link to '{link.Target}'; only relative links can be inputs");
                }

                File.CreateSymbolicLink(PathOf(link.Name), link.Target);
            }

            // The kept trees first: what is fetched ahead may push out one that nobody holds yet.
            var holds = kept is not null && depth == 0;
            foreach (var child in message.Directories.Where(child => holds && child.Name == KeptInputs.Directory))
            {
                await PlaceChildAsync(child).ConfigureAwait(false);
            }

            var others = message.Directories.Where(child => !holds || child.Name != KeptInputs.Directory).ToList();
            if (!toolchains)
            {
                await source.FetchAheadAsync(others.Select(child => DigestOf(child.Digest)), cancel).ConfigureAwait(false);
            }

            foreach (var child in others)
            {
                await PlaceChildAsync(child).ConfigureAwait(false);
            }

            async Task PlaceChildAsync(Re.DirectoryNode child)
            {
                var path = PathOf(child.Name);
                Directory.CreateDirectory(path);
                var tree = DigestOf(child.Digest);
                if (toolchains && await kept!.TakeAsync(child.Name, tree, cancel).ConfigureAwait(false) is { } laidOut)
                {
                    Count(laidOut.Size.Entries, laidOut.Size.Bytes);
                    return;
                }

                await PlaceAsync(tree, path, depth + 1, holds && child.Name == KeptInputs.Directory).ConfigureAwait(false);
            }
        }

        await PlaceAsync(root, directory, 0).ConfigureAwait(false);
        await source.FetchAheadAsync(files.Select(file => file.Digest), cancel).ConfigureAwait(false);
        // Every directory above a file was made here, and no name comes twice, so no copy goes through a link.
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = ParallelCopies, CancellationToken = cancel },
            async (file, stop) =>
            {
                await source.CopyToAsync(file.Digest, file.Path, stop).ConfigureAwait(false);
                File.SetUnixFileMode(file.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead |
                    (file.Executable ? UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : UnixFileMode.None));
            }).ConfigureAwait(false);
        return new TreeSize(entries, bytes);
    }

    /// <summary>The directory <paramref name="command"/> runs in; it has to be one of the inputs.</summary>
    public static string WorkingDirectoryOf(Re.Command command, string directory)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.WorkingDirectory.Length == 0)
        {
            return directory;
        }

        return IsBelow(command.WorkingDirectory) && KindOf(directory, command.WorkingDirectory) is Kind.Directory
            ? Path.Combine(directory, command.WorkingDirectory)
            : throw Invalid($"the working directory '{command.WorkingDirectory}' is not a directory of the inputs");
    }

    /// <summary>The paths of the outputs, relative to the working directory, and whether each has to be a directory.</summary>
    public static IReadOnlyList<string> OutputsOf(Re.Command command)
    {
        ArgumentNullException.ThrowIfNull(command);
#pragma warning disable CS0612 // Clients of the API before 2.1 name their outputs in these two.
        var paths = command.OutputPaths.Count > 0 ? command.OutputPaths : command.OutputFiles.Concat(command.OutputDirectories);
#pragma warning restore CS0612
        var outputs = paths.Distinct(StringComparer.Ordinal).ToList();
        return outputs.Find(path => !IsBelow(path)) is { } wrong
            ? throw Invalid($"the output '{wrong}' is not a path below the working directory")
            : outputs;
    }

    /// <summary>Makes the directories above the outputs, as the API promises the command.</summary>
    public static void MakeParents(string working, IReadOnlyList<string> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        foreach (var output in outputs)
        {
            if (Path.GetDirectoryName(output) is not { Length: > 0 } parent)
            {
                continue;
            }

            // An input may be a link in the place of a directory; what is made has to stay in the action's own.
            var at = "";
            foreach (var part in parent.Split('/'))
            {
                at = at.Length == 0 ? part : $"{at}/{part}";
                switch (KindOf(working, at))
                {
                    case Kind.Directory:
                        break;
                    case Kind.Missing:
                        Directory.CreateDirectory(Path.Combine(working, at));
                        break;
                    default:
                        throw Invalid($"the output {output} would be below {at}, which is an input and no directory");
                }
            }
        }
    }

    /// <summary>
    /// Takes the outputs the command left; one that is not there is not in the result. Nothing may run in the action's
    /// <paramref name="directory"/> any more, and no link among the outputs may lead out of it.
    /// </summary>
    public static async Task<CollectedOutputs> CollectAsync(
        string directory, string working, IReadOnlyList<string> outputs, ActionLimits limits, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(limits);
        var result = new Re.ActionResult();
        var blobs = new Dictionary<Digest, Blob>();
        var entries = 0;
        long bytes = 0;

        void Count(int more)
        {
            entries += more;
            if (entries > limits.MaxEntries)
            {
                throw new ActionException(GrpcStatusCode.FailedPrecondition, $"the outputs are more than {limits.MaxEntries} files and directories");
            }
        }

        async Task<(Digest Digest, bool Executable)> FileAsync(string path, string shown)
        {
            using var handle = OpenFile(path, shown);
            var size = RandomAccess.GetLength(handle);
            bytes = checked(bytes + size);
            if (bytes > limits.MaxOutputBytes)
            {
                throw new ActionException(GrpcStatusCode.FailedPrecondition, $"the outputs are more than {limits.MaxOutputBytes} bytes");
            }

            var stream = new FileStream(handle, FileAccess.Read);
            await using (stream.ConfigureAwait(false))
            {
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel).ConfigureAwait(false));
                var digest = new Digest(hash, size);
                blobs.TryAdd(digest, new Blob(digest, null, path));
                return (digest, File.GetUnixFileMode(handle).HasFlag(UnixFileMode.UserExecute));
            }
        }

        async Task<Re.Directory> DirectoryAsync(string path, string shown, List<Re.Directory> children, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new ActionException(GrpcStatusCode.FailedPrecondition, $"the output {shown} is more than {MaxDepth} directories deep");
            }

            var message = new Re.Directory();
            // Sorted by code point, as the API's digests need them.
            var names = new DirectoryInfo(path).EnumerateFileSystemInfos().Select(entry => entry.Name).ToList();
            Count(names.Count);
            names.Sort(StringComparer.Ordinal);
            foreach (var name in names)
            {
                cancel.ThrowIfCancellationRequested();
                var full = Path.Combine(path, name);
                switch (KindOf(path, name))
                {
                    case Kind.File:
                        var (digest, executable) = await FileAsync(full, $"{shown}/{name}").ConfigureAwait(false);
                        message.Files.Add(new Re.FileNode { Name = name, Digest = digest.ToMessage(), IsExecutable = executable });
                        break;
                    case Kind.Directory:
                        var child = await DirectoryAsync(full, $"{shown}/{name}", children, depth + 1).ConfigureAwait(false);
                        children.Add(child);
                        message.Directories.Add(new Re.DirectoryNode { Name = name, Digest = Digest.Of(child.ToByteArray()).ToMessage() });
                        break;
                    case Kind.Link:
                        message.Symlinks.Add(new Re.SymlinkNode { Name = name, Target = TargetOf(directory, full, $"{shown}/{name}") });
                        break;
                    default:
                        throw Strange($"{shown}/{name}");
                }
            }

            return message;
        }

        foreach (var output in outputs)
        {
            Count(1);
            var full = Path.Combine(working, output);
            switch (KindOf(working, output))
            {
                case Kind.Missing:
                    break;
                case Kind.File:
                    var (digest, executable) = await FileAsync(full, output).ConfigureAwait(false);
                    result.OutputFiles.Add(new Re.OutputFile { Path = output, Digest = digest.ToMessage(), IsExecutable = executable });
                    break;
                case Kind.Directory:
                    var children = new List<Re.Directory>();
                    var tree = new Re.Tree { Root = await DirectoryAsync(full, output, children, 0).ConfigureAwait(false) };
                    // Each once, however often the tree has it.
                    tree.Children.AddRange(children.DistinctBy(child => Digest.Of(child.ToByteArray())));
                    var blob = Blob.Of(tree.ToByteArray());
                    blobs.TryAdd(blob.Digest, blob);
                    result.OutputDirectories.Add(new Re.OutputDirectory { Path = output, TreeDigest = blob.Digest.ToMessage() });
                    break;
                case Kind.Link:
                    result.OutputSymlinks.Add(new Re.OutputSymlink { Path = output, Target = TargetOf(directory, full, output) });
                    break;
                default:
                    throw Strange(output);
            }
        }

        return new CollectedOutputs(result, [.. blobs.Values]);
    }

    /// <summary>Parses a message a client stored.</summary>
    public static T Parse<T>(MessageParser<T> parser, byte[] bytes, string what)
        where T : IMessage<T>
    {
        ArgumentNullException.ThrowIfNull(parser);
        try
        {
            return parser.ParseFrom(bytes);
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new ActionException(GrpcStatusCode.InvalidArgument, $"{what} is not what it should be: {error.Message}", error);
        }
    }

    private static ActionException Invalid(string message) => new(GrpcStatusCode.InvalidArgument, message);

    private static ActionException Strange(string output) =>
        new(GrpcStatusCode.FailedPrecondition, $"the output {output} is neither a file nor a directory nor a link");

    private static Digest DigestOf(Re.Digest? message)
    {
        try
        {
            return Digest.From(message);
        }
        catch (GrpcException error)
        {
            throw new ActionException(GrpcStatusCode.InvalidArgument, $"the inputs name '{message?.Hash}', which is no digest", error);
        }
    }

    private static bool IsName(string name) =>
        name is { Length: > 0 } and not "." and not ".." && name.AsSpan().IndexOfAny('/', '\0') < 0;

    private static bool IsBelow(string path) => path.Split('/').All(IsName);

    // A link says where it leads. One that leads out of the action's directory would name a file of the client's machine.
    private static string TargetOf(string directory, string path, string shown)
    {
        var target = new FileInfo(path).LinkTarget ?? throw Strange(shown);
        return target.StartsWith('/')
            ? throw new ActionException(GrpcStatusCode.FailedPrecondition, $"the output {shown} is a link to {target}; only relative links can be outputs")
            : StaysInside(directory, Path.GetRelativePath(directory, Path.GetDirectoryName(path)!), target)
                ? target
                : throw new ActionException(GrpcStatusCode.FailedPrecondition, $"the output {shown} is a link to {target}, which leads out of the action's directory");
    }

    // Step by step and through every link on the way, since a ".." after a link starts where that link leads.
    private static bool StaysInside(string directory, string from, string target)
    {
        var rest = new Stack<string>();
        void Then(string path)
        {
            foreach (var part in path.Split('/').Reverse())
            {
                rest.Push(part);
            }
        }

        Then(target);
        Then(from);
        var reached = new List<string>();
        var followed = 0;
        while (rest.TryPop(out var part))
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (reached.Count == 0)
                {
                    return false;
                }

                reached.RemoveAt(reached.Count - 1);
                continue;
            }

            reached.Add(part);
            var at = Path.Combine([directory, .. reached]);
            if (KindOf(at) != Kind.Link)
            {
                continue;
            }

            // As Linux, which takes a longer way for a loop.
            if (++followed > MaxLinksFollowed || new FileInfo(at).LinkTarget is not { } next || next.StartsWith('/'))
            {
                return false;
            }

            reached.RemoveAt(reached.Count - 1);
            Then(next);
        }

        return true;
    }

    private enum Kind
    {
        Missing,
        File,
        Directory,
        Link,
        Other,
    }

    // What is at path below directory, with no link followed on the way: one in the place of a directory is an error.
    private static Kind KindOf(string directory, string path)
    {
        var parts = path.Split('/');
        var at = directory;
        for (var i = 0; i < parts.Length; i++)
        {
            at = Path.Combine(at, parts[i]);
            var kind = KindOf(at);
            if (i == parts.Length - 1 || kind == Kind.Missing)
            {
                return kind;
            }

            if (kind != Kind.Directory)
            {
                throw new ActionException(GrpcStatusCode.FailedPrecondition,
                    $"{string.Join('/', parts[..(i + 1)])} is in the place of a directory above {path}");
            }
        }

        return Kind.Directory;
    }

    // struct statx has the same layout on every architecture: 256 bytes, with the mode as 16 bits at 28.
    private static unsafe Kind KindOf(string path)
    {
        const int currentDirectory = -100;
        const int noFollow = 0x100;
        const uint typeMask = 0x1;
        const int noEntry = 2;
        const int notDirectory = 20;
        const int nameTooLong = 36;
        var status = stackalloc byte[256];
        if (Statx(currentDirectory, path, noFollow, typeMask, status) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            return error switch
            {
                noEntry or notDirectory => Kind.Missing,
                nameTooLong => throw new PathTooLongException($"{path} is too long a path"),
                _ => throw new IOException($"{path} cannot be looked at: {Marshal.GetPInvokeErrorMessage(error)}"),
            };
        }

        return (*(ushort*)(status + 28) & 0xF000) switch
        {
            0x8000 => Kind.File,
            0x4000 => Kind.Directory,
            0xA000 => Kind.Link,
            _ => Kind.Other,
        };
    }

    // Opened without following a link and without waiting for the other end of a pipe.
    private static SafeFileHandle OpenFile(string path, string shown)
    {
        const int readOnly = 0;
        const int nonBlocking = 0x800;
        const int closeOnExec = 0x80000;
        // O_NOFOLLOW is one of the few flags that differ: 0x8000 on arm64, 0x20000 on x86-64.
        var noFollow = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x8000 : 0x20000;
        var descriptor = Open(path, readOnly | nonBlocking | closeOnExec | noFollow);
        return descriptor < 0
            ? throw new ActionException(GrpcStatusCode.FailedPrecondition,
                $"the output {shown} cannot be read: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}")
            : new SafeFileHandle(descriptor, ownsHandle: true);
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial int Statx(int directory, string path, int flags, uint mask, byte* status);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);
}
