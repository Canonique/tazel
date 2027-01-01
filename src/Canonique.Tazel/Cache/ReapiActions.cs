// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Reapi;
using Re = Build.Bazel.Remote.Execution.V2;

namespace Canonique.Tazel.Cache;

/// <summary>A file of the input root of a remote action: its path there, its path here, its digest and mode.</summary>
internal sealed record InputFile(string Path, string Full, Digest Digest, bool IsExecutable);

/// <summary>
/// An action as the Remote Execution API sends it: the <c>Action</c> and its digest, the <c>Command</c>, the
/// <c>Directory</c> messages of its input root, and the files of that root. The files of its toolchain archives, which
/// most actions of a build share, are apart in <c>Toolchains</c>.
/// </summary>
internal sealed record ReapiAction(
    Digest ActionDigest, byte[] Action, byte[] Command, IReadOnlyList<byte[]> Directories, IReadOnlyList<InputFile> Files,
    IReadOnlyList<string> OutputPaths, IReadOnlyList<ToolchainTree> Toolchains)
{
    /// <summary>
    /// Every blob a server needs to run the action beside those of <see cref="Toolchains"/>: the messages and the input files.
    /// </summary>
    public IEnumerable<Blob> Blobs =>
        new[] { Blob.Of(Action), Blob.Of(Command) }.Concat(Directories.Select(Blob.Of))
            .Concat(Files.Select(file => new Blob(file.Digest, null, file.Full)));
}

/// <summary>
/// Writes the REAPI messages of an action of Tazel (Remote.md §2), and says whether it may run remotely (§4).
/// </summary>
/// <remarks>
/// <para>
/// The <c>Command</c> holds the arguments, the environment without the variables that only name this user's directories
/// (sorted by name), and the outputs with the depfile (sorted), relative to the directory the action runs in, which is
/// the input root. The input root is the Merkle tree of the declared inputs. The <c>Action</c> holds both digests and the
/// platform: <c>OSFamily</c> and <c>ISA</c> of the execution platform, and for a program named by an absolute path, a
/// tool of this host, <c>tazel-host-tool</c> with what tells its version, and that of the linker it starts, from others
/// (<see cref="Tools"/>), so its result is bound to them as the key of the HTTP cache is. Every message is written canonically, so the same action gives the same digest on any machine.
/// </para>
/// <para>
/// An action to be run remotely is built from its <see cref="RemoteForm"/>: its command then names the files of a
/// toolchain archive below the input root, where they are inputs, so its program is no tool of this host.
/// </para>
/// <para>
/// The Action digest is the key of a result in a REAPI cache; it is built from the same inputs as the HTTP key and the
/// ActionFingerprint, so they change together.
/// </para>
/// </remarks>
internal static partial class ReapiActions
{
    /// <summary>The variables that name the directories of this user, left out of keys and remote commands.</summary>
    public static readonly HashSet<string> UserDirectories = new(StringComparer.Ordinal) { "HOME", "TMPDIR", "TMP", "TEMP" };

    /// <summary>The platform property that binds a result to a program of this host.</summary>
    public const string HostToolProperty = "tazel-host-tool";

    /// <summary>
    /// The REAPI form of <paramref name="action"/> for <paramref name="platform"/>; null when a declared input cannot be
    /// read, or a path cannot be part of an input root (absolute, or leaving the directory the action runs in).
    /// <paramref name="form"/> is the form a remote run takes; without one the action is written as it runs here.
    /// </summary>
    public static ReapiAction? Build(
        BuildAction action, Digests digests, Platform platform, IReadOnlyList<(string Name, string Value)>? defaults = null,
        RemoteForm? form = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(digests);
        var arguments = form?.Command ?? action.Command;
        var toolchains = form?.Toolchains ?? [];
        var outputs = Wanted(action).Select(Portable).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (!outputs.All(IsRelative))
        {
            return null;
        }

        var files = new List<InputFile>();
        foreach (var input in action.Inputs.Select(Portable).Distinct(StringComparer.Ordinal))
        {
            var full = action.Full(input);
            if (!IsRelative(input) || digests.Of(full) is not { } hash)
            {
                return null;
            }

            files.Add(new InputFile(input, full, new Digest(hash, new FileInfo(full).Length), IsExecutable(full)));
        }

        var directories = new List<byte[]>();
        if (Tree(files, toolchains, directories) is not { } root)
        {
            return null;
        }

        // The platform's own values first: its settings by name, then ExecProperties, which may name a container
        // image; OSFamily and ISA, the properties servers know, come last and always hold.
        var properties = new SortedDictionary<string, string>(StringComparer.Ordinal);
        // --remote-default-exec-properties lie under everything the platform says.
        foreach (var (name, value) in defaults ?? [])
        {
            properties[name] = value;
        }

        foreach (var value in platform.Constraints)
        {
            properties[value.Setting.Name] = value.Name;
        }

        foreach (var (name, value) in platform.ExecProperties)
        {
            properties[name] = value;
        }

        properties["ISA"] = IsaOf(platform.Cpu);
        properties["OSFamily"] = OSFamilyOf(platform.GetOS());
        // In the form of a remote run the programs are inputs, unless it still names one of this host.
        if (form is null || Path.IsPathFullyQualified(arguments[0]))
        {
            if (digests.ToolsOf(action) is not { } tools)
            {
                return null;
            }

            if (tools.Length > 0)
            {
                properties[HostToolProperty] = tools;
            }
        }

        var platformMessage = new Re.Platform();
        platformMessage.Properties.AddRange(properties.Select(property =>
            new Re.Platform.Types.Property { Name = property.Key, Value = property.Value }));

        var command = new Re.Command();
        command.Arguments.AddRange(arguments);
        command.EnvironmentVariables.AddRange(action.Environment.Where(entry => !UserDirectories.Contains(entry.Key))
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new Re.Command.Types.EnvironmentVariable { Name = entry.Key, Value = entry.Value }));
#pragma warning disable CS0612 // Command.platform is deprecated since v2.2; servers older than that look for the platform there.
        command.Platform = platformMessage;
#pragma warning restore CS0612
        command.OutputPaths.AddRange(outputs);

        // Google.Protobuf writes fields in ascending number and leaves defaults out: the canonical form the API's
        // digests are taken of.
        var commandBytes = command.ToByteArray();
        var actionBytes = new Re.Action
        {
            CommandDigest = Digest.Of(commandBytes).ToMessage(),
            InputRootDigest = root.ToMessage(),
            Platform = platformMessage,
        }.ToByteArray();
        return new ReapiAction(Digest.Of(actionBytes), actionBytes, commandBytes, directories, files, outputs, toolchains);
    }

    /// <summary>
    /// Why <paramref name="action"/> must run here rather than remotely (Remote.md §4, "What can run remotely"); null
    /// when it may run remotely. Only a hermetic action may: its program is one of its inputs or a file of a toolchain
    /// archive in <paramref name="toolchains"/>, sent with it, and nothing of its command or environment names this host
    /// or carries what looks like a secret.
    /// </summary>
    public static string? WhyLocal(BuildAction action, RemoteToolchains? toolchains = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action.Work is not null)
        {
            return "it runs inside Tazel";
        }

        var translated = toolchains?.Translate(action.Command);
        var command = translated?.Arguments ?? action.Command;
        var program = command[0];
        if (Path.IsPathFullyQualified(program))
        {
            return $"it runs {program}, a tool of this host";
        }

        if (translated?.HasProgram != true && !action.Inputs.Select(Portable).Contains(Portable(program), StringComparer.Ordinal))
        {
            return $"its program {program} is not one of its inputs";
        }

        if (command.Skip(1).FirstOrDefault(argument => NamesHostPath(argument) || toolchains?.NamesStore(argument) == true) is { } absolute)
        {
            return $"its command names {absolute}, a path of this host";
        }

        if (action.Environment.FirstOrDefault(entry => !UserDirectories.Contains(entry.Key) && toolchains?.NamesStore(entry.Value) == true) is { Key: { } variable })
        {
            return $"its {variable} names a toolchain archive of this host";
        }

        if (action.Environment.Keys.FirstOrDefault(name => !UserDirectories.Contains(name) && SecretName().IsMatch(name)) is { } secret)
        {
            return $"its environment has {secret}, which looks like a secret";
        }

        return null;
    }

    /// <summary>The files a result holds: the outputs, and the depfile.</summary>
    public static IEnumerable<string> Wanted(BuildAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Depfile is { } depfile ? action.Outputs.Append(depfile).Distinct(StringComparer.Ordinal) : action.Outputs;
    }

    /// <summary>A path as the API writes it: with <c>/</c>.</summary>
    public static string Portable(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Replace('\\', '/');
    }

    /// <summary>Whether <paramref name="path"/> stays below the directory it is relative to.</summary>
    public static bool IsRelative(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length > 0 && !Path.IsPathRooted(path) && !path.Contains('\\', StringComparison.Ordinal) &&
            !path.Contains(':', StringComparison.Ordinal) && path.Split('/').All(part => part is { Length: > 0 } and not "." and not "..");
    }

    /// <summary>The ISA property of a CPU: x86-64 and aarch64 as Bazel's platforms write them, else the CPU's name.</summary>
    private static string IsaOf(Cpu cpu) =>
        cpu == Cpu.Amd64 ? "x86-64" : cpu == Cpu.Aarch64 ? "aarch64" : cpu.Name;

    private static string OSFamilyOf(OS os) => os switch
    {
        OS.Linux => "linux",
        OS.Windows => "windows",
        OS.MacOS => "macos",
        OS.FreeBSD => "freebsd",
        OS.OpenBSD => "openbsd",
        _ => "dragonfly",
    };

    // An argument that is, or ends with after an option's = or its letters, an absolute path: -I/usr/include, --sysroot=/x.
    private static bool NamesHostPath(string argument) =>
        Path.IsPathFullyQualified(argument) || AbsoluteInOption().IsMatch(argument);

    private static bool IsExecutable(string file) =>
        !OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != UnixFileMode.None;

    /// <summary>
    /// The digest of the root <c>Directory</c> of <paramref name="files"/> and <paramref name="toolchains"/>, with every
    /// <c>Directory</c> message of the tree but those of the toolchains added to <paramref name="directories"/>; null when
    /// a path is both a file and a directory, or both an input and in a toolchain.
    /// </summary>
    private static Digest? Tree(List<InputFile> files, IReadOnlyList<ToolchainTree> toolchains, List<byte[]> directories)
    {
        var root = new Node();
        foreach (var file in files)
        {
            var parts = file.Path.Split('/');
            var node = root;
            foreach (var part in parts[..^1])
            {
                if (node.Files.ContainsKey(part))
                {
                    return null;
                }

                if (!node.Directories.TryGetValue(part, out var child))
                {
                    child = new Node();
                    node.Directories[part] = child;
                }

                node = child;
            }

            if (node.Directories.ContainsKey(parts[^1]))
            {
                return null;
            }

            node.Files[parts[^1]] = file;
        }

        if (toolchains.Count > 0)
        {
            // The name is Tazel's own; a project that has it for something else cannot have its action sent.
            if (root.Files.ContainsKey(RemoteToolchains.InputDirectory) || root.Directories.ContainsKey(RemoteToolchains.InputDirectory))
            {
                return null;
            }

            var below = new Node();
            foreach (var toolchain in toolchains)
            {
                below.Toolchains[toolchain.Sha256] = toolchain.Root;
            }

            root.Directories[RemoteToolchains.InputDirectory] = below;
        }

        return Encode(root, directories);
    }

    private static Digest Encode(Node node, List<byte[]> directories)
    {
        var message = new Re.Directory();
        message.Files.AddRange(node.Files.Select(entry => new Re.FileNode
        {
            Name = entry.Key,
            Digest = entry.Value.Digest.ToMessage(),
            IsExecutable = entry.Value.IsExecutable,
        }));
        foreach (var (name, child) in node.Directories)
        {
            message.Directories.Add(new Re.DirectoryNode { Name = name, Digest = Encode(child, directories).ToMessage() });
        }

        foreach (var (name, digest) in node.Toolchains)
        {
            message.Directories.Add(new Re.DirectoryNode { Name = name, Digest = digest.ToMessage() });
        }

        var bytes = message.ToByteArray();
        directories.Add(bytes);
        return Digest.Of(bytes);
    }

    [GeneratedRegex("(?:TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|PRIVATE|API_?KEY|ACCESS_?KEY|_KEY$|^KEY$)", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"^-{1,2}[A-Za-z][A-Za-z0-9_-]*=?(/|[A-Za-z]:[\\/])", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AbsoluteInOption();

    /// <summary>A directory of the input root, its entries sorted by name as the API asks.</summary>
    private sealed class Node
    {
        public SortedDictionary<string, InputFile> Files { get; } = new(StringComparer.Ordinal);

        public SortedDictionary<string, Node> Directories { get; } = new(StringComparer.Ordinal);

        /// <summary>The toolchains below it, already encoded; a directory that has them has nothing else.</summary>
        public SortedDictionary<string, Digest> Toolchains { get; } = new(StringComparer.Ordinal);
    }
}
