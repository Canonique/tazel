// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Reapi;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Cache;

/// <summary>A toolchain archive as inputs of remote actions.</summary>
/// <param name="Sha256">The SHA-256 of the archive, which names its directory in the input root.</param>
/// <param name="Root">The digest of the <c>Directory</c> message of its top directory.</param>
/// <param name="Blobs">Its files and <c>Directory</c> messages, each once.</param>
internal sealed record ToolchainTree(string Sha256, Digest Root, IReadOnlyList<Blob> Blobs);

/// <summary>A command as it names its toolchains in an input root.</summary>
/// <param name="Arguments">The program and its arguments.</param>
/// <param name="Archives">The SHA-256 of each archive it names, in order.</param>
/// <param name="HasProgram">Whether its program is a file of one of them.</param>
internal sealed record TranslatedCommand(IReadOnlyList<string> Arguments, IReadOnlyList<string> Archives, bool HasProgram);

/// <summary>What of an action differs when it runs remotely: its command, and the toolchains that are its inputs there.</summary>
internal sealed record RemoteForm(IReadOnlyList<string> Command, IReadOnlyList<ToolchainTree> Toolchains);

/// <summary>
/// The toolchain archives of <c>$TAZEL_HOME/Toolchains/</c> as remote actions have them: the files of the archive
/// <c>&lt;sha256&gt;</c> are inputs below <c>.tazel-toolchains/&lt;sha256&gt;/</c>, and commands name them there.
/// </summary>
/// <remarks>
/// <para>
/// Nothing of the path on this machine reaches the server, so the action is the same whoever sends it. The digests of an
/// archive are taken once, when the first action needs them.
/// </para>
/// <para>
/// What comes back is translated the other way (<see cref="TranslateDepfile"/>): the next build looks at the headers of
/// the toolchain where they are here.
/// </para>
/// </remarks>
internal sealed class RemoteToolchains(Digests digests, string store)
{
    /// <summary>The directory of the input root the archives are in.</summary>
    public const string InputDirectory = ".tazel-toolchains";

    private const int HashLength = 64;

    // What ends a path within an argument, as in -Wl,-rpath,/a and /a:/b, or comes before one, as in --sysroot=/a.
    private static readonly SearchValues<char> Delimiters = SearchValues.Create("=,;: \"'");

    private readonly string _store = Path.TrimEndingDirectorySeparator(store);
    private readonly ConcurrentDictionary<string, string?> _tops = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<ToolchainTree>>> _trees = new(StringComparer.Ordinal);

    /// <summary><paramref name="command"/> with every path of an archive as the input root has it.</summary>
    public TranslatedCommand Translate(IReadOnlyList<string> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var archives = new SortedSet<string>(StringComparer.Ordinal);
        var arguments = new string[command.Count];
        for (var i = 0; i < arguments.Length; i++)
        {
            arguments[i] = Translate(command[i], archives);
        }

        return new TranslatedCommand(arguments, [.. archives],
            !ReferenceEquals(arguments[0], command[0]) && arguments[0].StartsWith(InputDirectory + "/", StringComparison.Ordinal));
    }

    /// <summary>Whether <paramref name="argument"/> names the store of this machine, as no translated argument should.</summary>
    public bool NamesStore(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        return argument.Contains(_store, StringComparison.Ordinal);
    }

    /// <summary>The form <paramref name="action"/> takes to run remotely, with the digests of its toolchains.</summary>
    /// <exception cref="IOException">A file of a toolchain cannot be read, or cannot be an input.</exception>
    public async Task<RemoteForm> FormOfAsync(BuildAction action, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(action);
        var translated = Translate(action.Command);
        var trees = new List<ToolchainTree>();
        foreach (var archive in translated.Archives)
        {
            var tree = _trees.GetOrAdd(archive, sha256 => new Lazy<Task<ToolchainTree>>(() => Task.Run(() => Read(sha256), CancellationToken.None)));
            trees.Add(await tree.Value.WaitAsync(cancel).ConfigureAwait(false));
        }

        return new RemoteForm(translated.Arguments, trees);
    }

    /// <summary>
    /// The depfile of a remote run as this machine reads it: a file of a toolchain is named where it is here, and one of
    /// the input root relative to the directory the action runs in, wherever the server had that root. The other absolute
    /// paths are files of the server's machine, such as its <c>/usr/include</c>, and are left out: whatever is here under
    /// the same name had no part in the result. Files of the project are declared inputs, recorded with or without it.
    /// </summary>
    /// <returns>The depfile, and whether it named files of the server's machine.</returns>
    public (string Text, bool NamedServerFiles) TranslateDepfile(string text)
    {
        var inputs = Depfiles.Inputs(text);
        var roots = inputs.Select(RootOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // Most name nothing but files of the project, and stay byte for byte.
        return inputs.All(input => Translated(input) == input) ? (text, false)
            : (Depfiles.Rewrite(text, Translated), inputs.Any(input => Translated(input) is null));

        string? Translated(string input)
        {
            var path = roots.FirstOrDefault(root => input.StartsWith(root, StringComparison.Ordinal)) is { } above ? input[above.Length..] : input;
            if (path.StartsWith('/') || Path.IsPathFullyQualified(path))
            {
                return null;
            }

            return path.StartsWith(InputDirectory + "/", StringComparison.Ordinal) && path.Length > InputDirectory.Length + 1 + HashLength &&
                TopOf(path.Substring(InputDirectory.Length + 1, HashLength)) is { } top
                ? top + path[(InputDirectory.Length + 1 + HashLength)..]
                : path;
        }
    }

    // The input root an absolute path of a depfile shows, with the / after it; null when it shows none.
    private static string? RootOf(string input)
    {
        var at = input.StartsWith('/') ? input.IndexOf($"/{InputDirectory}/", StringComparison.Ordinal) : -1;
        return at < 0 ? null : input[..(at + 1)];
    }

    private string Translate(string argument, SortedSet<string> archives)
    {
        var from = argument.IndexOf(_store, StringComparison.Ordinal);
        if (from < 0)
        {
            return argument;
        }

        var translated = new StringBuilder();
        var done = 0;
        for (; from >= 0; from = argument.IndexOf(_store, from + 1, StringComparison.Ordinal))
        {
            if (from < done || Match(argument, from) is not var (sha256, end))
            {
                continue;
            }

            archives.Add(sha256);
            var rest = argument.AsSpan(end).IndexOfAny(Delimiters);
            var stop = rest < 0 ? argument.Length : end + rest;
            translated.Append(argument, done, from - done).Append(InputDirectory).Append('/').Append(sha256)
                .Append(argument[end..stop].Replace(Path.DirectorySeparatorChar, '/'));
            done = stop;
        }

        return done == 0 ? argument : translated.Append(argument, done, argument.Length - done).ToString();
    }

    /// <summary>
    /// The archive whose top directory <paramref name="argument"/> names at <paramref name="from"/>, where the store
    /// begins, and where the name of that directory ends; null when it names something else.
    /// </summary>
    private (string Sha256, int End)? Match(string argument, int from)
    {
        // /mnt/home/me/.Tazel/... has the store in it and is another directory.
        var before = argument.AsSpan(0, from);
        if (before[(before.LastIndexOfAny(Delimiters) + 1)..].IndexOfAny('/', '\\') >= 0)
        {
            return null;
        }

        var name = from + _store.Length + 1;
        if (argument.Length < name + HashLength || !Digest.IsHash(argument.Substring(name, HashLength)))
        {
            return null;
        }

        var sha256 = argument.Substring(name, HashLength);
        if (TopOf(sha256) is not { } top || string.CompareOrdinal(argument, from, top, 0, top.Length) != 0)
        {
            return null;
        }

        var end = from + top.Length;
        return end == argument.Length || argument[end] is '/' or '\\' || Delimiters.Contains(argument[end]) ? (sha256, end) : null;
    }

    private string? TopOf(string sha256) => _tops.GetOrAdd(sha256, hash => ToolchainArchives.Unpacked(_store, hash));

    private ToolchainTree Read(string sha256)
    {
        var top = new DirectoryInfo(TopOf(sha256) ?? throw new IOException($"the toolchain archive {sha256} is not in {_store}"));
        // Hashing is most of the work, and an archive may be gigabytes.
        Parallel.ForEach(FilesBelow(top), file => digests.Of(file.FullName));
        var blobs = new Dictionary<Digest, Blob>();
        return new ToolchainTree(sha256, Encode(top, blobs), [.. blobs.Values]);
    }

    private static IEnumerable<FileInfo> FilesBelow(DirectoryInfo directory) =>
        directory.EnumerateFileSystemInfos().Where(entry => entry.LinkTarget is null)
            .SelectMany(entry => entry is DirectoryInfo child ? FilesBelow(child) : [(FileInfo)entry]);

    private Digest Encode(DirectoryInfo directory, Dictionary<Digest, Blob> blobs)
    {
        var message = new Re.Directory();
        foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            if (entry.LinkTarget is { } target)
            {
                // An archive has relative links alone; Windows may give them back otherwise.
                message.Symlinks.Add(!Path.IsPathRooted(target)
                    ? new Re.SymlinkNode { Name = entry.Name, Target = target.Replace(Path.DirectorySeparatorChar, '/') }
                    : throw new IOException($"{entry.FullName} is a link to {target}, and only relative links can be inputs"));
            }
            else if (entry is DirectoryInfo child)
            {
                message.Directories.Add(new Re.DirectoryNode { Name = entry.Name, Digest = Encode(child, blobs).ToMessage() });
            }
            else
            {
                var hash = digests.Of(entry.FullName) ?? throw new IOException($"{entry.FullName} cannot be read");
                var digest = new Digest(hash, ((FileInfo)entry).Length);
                blobs.TryAdd(digest, new Blob(digest, null, entry.FullName));
                message.Files.Add(new Re.FileNode
                {
                    Name = entry.Name,
                    Digest = digest.ToMessage(),
                    IsExecutable = !OperatingSystem.IsWindows() && entry.UnixFileMode.HasFlag(UnixFileMode.UserExecute),
                });
            }
        }

        var blob = Blob.Of(message.ToByteArray());
        blobs.TryAdd(blob.Digest, blob);
        return blob.Digest;
    }
}
