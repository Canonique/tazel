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

namespace Canonique.Tazel.Driver;

/// <summary>
/// One action of a build: a command line with its environment, the files it reads and the files it writes, all relative
/// to the directory it runs in. Inputs the command finds by itself, such as headers, come from its depfile.
/// </summary>
/// <summary>What an action does, which decides what <c>--recompile</c> forces.</summary>
internal enum ActionKind
{
    /// <summary>A step of a plugin or a custom build action.</summary>
    Step,

    /// <summary>Compiling one source file to an object file.</summary>
    Compile,

    /// <summary>Compiling and linking in one command, as zig does.</summary>
    CompileAndLink,

    /// <summary>Linking objects and libraries into a program or a shared library.</summary>
    Link,

    /// <summary>Archiving objects into a static library.</summary>
    Archive,
}

/// <summary>What a build may take from its caches: everything, nothing for compilations, or nothing at all.</summary>
internal enum CachePolicy
{
    /// <summary>The caches as configured.</summary>
    Normal,

    /// <summary><c>--recompile</c>: compilations run, and other actions follow from what they wrote.</summary>
    Recompile,

    /// <summary><c>--nocache</c>: every action runs, and no cache is read or written.</summary>
    NoCache,
}

internal sealed class BuildAction
{
    /// <summary>What the action does; a step unless a planner says otherwise.</summary>
    public ActionKind Kind { get; init; } = ActionKind.Step;

    /// <summary>
    /// The command with the compiler's own cache moved to the directory it is given, for a run that must really compile;
    /// null when the compiler keeps no cache of its own that Tazel knows of. The key stays that of <see cref="Command"/>.
    /// </summary>
    public Func<string, IReadOnlyList<string>>? WithCompilerCache { get; init; }

    public required string Description { get; init; }

    /// <summary>The label of the target the action belongs to, for <c>tazel log why</c>; null for none.</summary>
    public string? Target { get; init; }

    public required IReadOnlyList<string> Command { get; init; }

    public required string Directory { get; init; }

    public required IReadOnlyList<string> Inputs { get; init; }

    public required IReadOnlyList<string> Outputs { get; init; }

    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The Make-style dependency file the command writes, if it writes one.</summary>
    public string? Depfile { get; init; }

    /// <summary>
    /// The logical output of the action, relative to the main module root with <c>/</c>, when its files live in an action
    /// directory named by its ActionId (Next.md §14.1.1); null when the first output is that identity itself.
    /// </summary>
    public string? Identity { get; init; }

    /// <summary>Whether the action writes the same when only comments of its sources and headers change, see <see cref="CodeText"/>.</summary>
    public bool ReadsCode { get; init; }

    /// <summary>The file that keeps what the command printed the last time it ran, if the action has one.</summary>
    public string? LogFile { get; init; }

    /// <summary>What to say when the command succeeded but did not write one of its outputs.</summary>
    public IReadOnlyDictionary<string, string> MissingOutputHints { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Work done in Tazel after the command succeeded, such as the links of a shared library.</summary>
    public Action? After { get; init; }

    /// <summary>Work that runs in Tazel instead of <see cref="Command"/>, such as a step of a plugin.</summary>
    public Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<ProcessResult>>? Work { get; init; }

    /// <summary>The actions whose outputs this one reads.</summary>
    public List<BuildAction> Prerequisites { get; } = [];

    /// <summary>The digest of what the action is apart from its files: command, directory and environment.</summary>
    public string Key => _key ??= MakeKey();

    // What it is made of is set once and is read-only (Planner.ActionEnvironment); a build asks for it several times.
    private string? _key;

    /// <summary>The ActionId; see <see cref="ActionStore.IdOf(BuildAction)"/>.</summary>
    public string Id => _id ??= ActionStore.IdOf(Target, Kind,
        Identity ?? Path.GetRelativePath(Directory, Full(Outputs[0])).Replace('\\', '/'));

    private string? _id;

    /// <summary>
    /// The digest of the action as it was planned, with every action it reads. Only for an action whose
    /// <see cref="Prerequisites"/> are complete, as they are once its target is planned: it is made once, since the
    /// targets above ask for it again and again.
    /// </summary>
    public string PlanDigest => _planDigest ??= MakePlanDigest();

    private string? _planDigest;

    /// <summary>
    /// Whether this action, or one it reads, runs code of the module or a plugin. Such an action holds the module it was
    /// planned from, so it does not outlive the command. As <see cref="PlanDigest"/>, only for a planned action.
    /// </summary>
    public bool HoldsCode => _holdsCode ??= Work is not null || Prerequisites.Exists(action => action.HoldsCode);

    private bool? _holdsCode;

    /// <summary>
    /// Whether this action, or one it reads, compiles for link-time optimization. As <see cref="PlanDigest"/>, only for a
    /// planned action.
    /// </summary>
    public bool ForLinkTimeOptimization => _forLinkTimeOptimization ??=
        Command.Any(argument => argument.StartsWith("-flto", StringComparison.Ordinal)) ||
        Prerequisites.Exists(action => action.ForLinkTimeOptimization);

    private bool? _forLinkTimeOptimization;

    private string MakePlanDigest()
    {
        var text = new StringBuilder();
        Append(text, Id);
        Append(text, Kind.ToString());
        Append(text, Key);
        Append(text, Depfile ?? "");
        Append(text, Identity ?? "");
        Append(text, LogFile ?? "");
        // The key names a step, not its code: a step planned again is another one to what holds the old action.
        Append(text, Work is null ? "" : PlanInputs.IdentityOf(Work));
        foreach (var list in new[] { Inputs, Outputs, [.. Prerequisites.Select(action => action.PlanDigest)] })
        {
            text.Append('[').Append(list.Count).Append(']');
            foreach (var item in list)
            {
                Append(text, item);
            }
        }

        return Digests.Sha256(Encoding.UTF8.GetBytes(text.ToString()));

        // With its length, so no two different actions are written alike.
        static void Append(StringBuilder text, string field) => text.Append(field.Length).Append(':').Append(field);
    }

    private string MakeKey()
    {
        var text = new StringBuilder();
        foreach (var part in Command)
        {
            text.Append(part).Append('\0');
        }

        text.Append('\u0001').Append(Directory).Append('\u0001');
        foreach (var (name, value) in Environment.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            text.Append(name).Append('=').Append(value).Append('\0');
        }

        return Digests.Sha256(Encoding.UTF8.GetBytes(text.ToString()));
    }

    public string Full(string path) => Path.GetFullPath(Path.Combine(Directory, path));
}

/// <summary>
/// The SHA-256 of files, each read once in a build: what a file holds is taken the first time an action asks, and kept
/// until a build writes it (<see cref="Forget"/>). A file most compilations include, a header of the standard library,
/// is read and looked at once, not once per compilation that names it.
/// </summary>
internal sealed class Digests
{
    // A digest, or null for a file that was not there or could not be read.
    private readonly ConcurrentDictionary<string, string?> _known = new(StringComparer.Ordinal);

    /// <summary>The SHA-256 of <paramref name="bytes"/> as lower-case hexadecimal.</summary>
    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>The digest of <paramref name="file"/>, or null when it is not a readable regular file.</summary>
    public string? Of(string file) => _known.GetOrAdd(file, Read);

    // As _known, for the code of a file apart from its comments; null for a file whose bytes must be compared.
    private readonly ConcurrentDictionary<string, CodeDigest?> _code = new(StringComparer.Ordinal);

    /// <summary>What a compiler sees of <paramref name="file"/>; null when only <see cref="Of"/> can tell a change of it.</summary>
    public CodeDigest? CodeOf(string file) => _code.GetOrAdd(file, ReadCode);

    // As _known, for the programs that actions start.
    private readonly ConcurrentDictionary<string, string> _tools = new(StringComparer.Ordinal);

    /// <summary>What tells <paramref name="program"/> from another version of itself, see <see cref="Tools.IdentityOf"/>.</summary>
    public string ToolOf(string program) => _tools.GetOrAdd(program, path => Tools.IdentityOf(path) ?? Tools.Missing);

    private readonly ConcurrentDictionary<BuildAction, IReadOnlyList<string>> _programs = new(ReferenceEqualityComparer.Instance);

    private readonly ConcurrentDictionary<string, string?> _found = new(StringComparer.Ordinal);

    /// <summary>The programs of this machine that make the outputs of <paramref name="action"/>, see <see cref="Tools.Of"/>.</summary>
    public IReadOnlyList<string> ProgramsOf(BuildAction action) =>
        _programs.GetOrAdd(action, asked => Tools.Of(asked, name => _found.GetOrAdd(name, Host.Which)));

    /// <summary>The digest that <paramref name="file"/> has now, to compare with its own.</summary>
    public string? NowOf(RecordedFile file) => file.Role == RecordedRole.Tool ? ToolOf(file.Path) : Of(file.Path);

    /// <summary>
    /// What binds a shared result of <paramref name="action"/> to the programs of this machine that made it; empty when it
    /// names none, and null when one cannot be read.
    /// </summary>
    public string? ToolsOf(BuildAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var tools = ProgramsOf(action);
        if (tools.Count == 0)
        {
            return Path.IsPathFullyQualified(action.Command[0]) ? Of(action.Command[0]) : "";
        }

        var identities = tools.Select(ToolOf).ToList();
        return identities.Contains(Tools.Missing, StringComparer.Ordinal) ? null : Sha256(Encoding.UTF8.GetBytes(string.Join('\n', identities)));
    }

    /// <summary>Forgets <paramref name="file"/>, before or after a build writes it.</summary>
    public void Forget(string file)
    {
        _known.TryRemove(file, out _);
        _tools.TryRemove(file, out _);
        _code.TryRemove(file, out _);
    }

    /// <summary>How many files this build has read, for the tests.</summary>
    internal int Count => _known.Count;

    private static CodeDigest? ReadCode(string file)
    {
        try
        {
            return CodeText.Of(File.ReadAllBytes(file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Read(string file)
    {
        if (!File.Exists(file))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// Action-level incremental builds. Each action has a record in the module's <see cref="ActionStore"/>: its key, and
/// the digest of every input it read and every output it wrote. An action is current while its key is the same, every
/// input has the digest it had, and every output is still what it wrote. Inputs are compared by content, so touching a
/// file reruns nothing, and an output rebuilt to the same bytes reruns none of the actions that read it.
/// </summary>
internal sealed class ActionCache(Digests digests, ActionStore store, bool enabled = true)
{
    /// <summary>Whether <paramref name="action"/> would write what it wrote last time; never, when the cache is off.</summary>
    public bool IsCurrent(BuildAction action) => Why(action) is null;

    /// <summary>
    /// Why <paramref name="action"/> is not current, the first reason found; null when it is. Inputs are looked at before
    /// outputs, in the record's order, so the same files give the same reason.
    /// </summary>
    public RebuildReason? Why(BuildAction action)
    {
        if (!enabled)
        {
            return Reason(action, RebuildCause.Forced, null, null, null);
        }

        var record = store.Read(ActionStore.IdOf(action));
        if (record is null)
        {
            return Reason(action, RebuildCause.NoRecord, null, null, null);
        }

        if (record.Key != action.Key)
        {
            return Reason(action, RebuildCause.CommandChanged, null, null, null);
        }

        var files = record.ByPath();

        var outputs = action.Outputs.Select(action.Full).ToHashSet(StringComparer.Ordinal);
        foreach (var (file, recorded) in files.OrderBy(entry => outputs.Contains(entry.Key)).ThenBy(entry => entry.Key, StringComparer.Ordinal))
        {
            var (was, now) = (recorded.Digest, digests.NowOf(recorded));
            if (now != was)
            {
                var cause = outputs.Contains(file) ? RebuildCause.OutputChanged : RebuildCause.InputChanged;
                return Reason(action, cause, file, was, now);
            }
        }

        foreach (var file in action.Inputs.Concat(action.Outputs).Select(action.Full))
        {
            if (!files.ContainsKey(file))
            {
                var cause = outputs.Contains(file) ? RebuildCause.OutputChanged : RebuildCause.InputAdded;
                return Reason(action, cause, file, null, digests.Of(file));
            }
        }

        // A record of Tazel 0.8 names no program, so nobody knows which one made the outputs.
        return digests.ProgramsOf(action).FirstOrDefault(tool => !files.ContainsKey(tool)) is { } unknown
            ? Reason(action, RebuildCause.InputAdded, unknown, null, digests.ToolOf(unknown))
            : null;
    }

    /// <summary>A reason for <paramref name="action"/>.</summary>
    public static RebuildReason Reason(BuildAction action, RebuildCause cause, string? file, string? was, string? now) =>
        new(action.Target, action.Description, cause, file, was, now, [.. action.Outputs.Select(action.Full)]);

    /// <summary>Records <paramref name="action"/> after it succeeded.</summary>
    public void Record(BuildAction action)
    {
        foreach (var output in action.Outputs)
        {
            digests.Forget(action.Full(output));
        }

        var discovered = Depfiles.InputsOf(action);
        // An output wins over an input of the same path, and a declared input over a discovered one.
        var files = new SortedDictionary<string, RecordedRole>(StringComparer.Ordinal);
        foreach (var (paths, role) in new[]
        {
            (digests.ProgramsOf(action), RecordedRole.Tool), (discovered, RecordedRole.Discovered), (action.Inputs, RecordedRole.Input), (action.Outputs, RecordedRole.Output),
        })
        {
            foreach (var path in paths)
            {
                files[action.Full(path)] = role;
            }
        }

        var recorded = files.Select(entry => new RecordedFile(
            entry.Key, (entry.Value == RecordedRole.Tool ? digests.ToolOf(entry.Key) : digests.Of(entry.Key)) ?? throw new IOException($"{entry.Key} was not written or cannot be read"), entry.Value));
        store.Write(new ActionRecord(
            ActionStore.IdOf(action), action.Full(action.Outputs[0]), action.Key, action.Kind, action.Target, [.. recorded]));
    }

    /// <summary>
    /// Forgets what this process knows of the outputs of <paramref name="action"/> and keeps its record, which a later
    /// build checks against the files before it trusts it.
    /// </summary>
    public void ForgetOutputs(BuildAction action)
    {
        foreach (var output in action.Outputs)
        {
            digests.Forget(action.Full(output));
        }
    }

    /// <summary>Forgets <paramref name="action"/>, so that a failed or stopped run is redone.</summary>
    public void Forget(BuildAction action)
    {
        store.Delete(ActionStore.IdOf(action));
        ForgetOutputs(action);
    }
}

/// <summary>Make-style dependency files, as compilers write them with <c>-MD -MF</c>.</summary>
internal static class Depfiles
{
    /// <summary>The inputs that <paramref name="action"/> found by itself the last time it ran; none when it wrote no depfile.</summary>
    public static IReadOnlyList<string> InputsOf(BuildAction action) =>
        action.Depfile is { } depfile && File.Exists(action.Full(depfile)) ? Inputs(File.ReadAllText(action.Full(depfile))) : [];

    /// <summary>
    /// The depfile <paramref name="text"/> with each input as <paramref name="map"/> gives it, and without those it gives
    /// null for; its target stays.
    /// </summary>
    public static string Rewrite(string text, Func<string, string?> map)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(map);
        var colon = Colon(text);
        if (colon < 0)
        {
            return text;
        }

        var rewritten = new StringBuilder(text, 0, colon + 1, text.Length);
        foreach (var input in Inputs(text).Select(map).OfType<string>())
        {
            rewritten.Append(" \\\n  ").Append(input.Replace("$", "$$", StringComparison.Ordinal).Replace(" ", "\\ ", StringComparison.Ordinal));
        }

        return rewritten.Append('\n').ToString();
    }

    // Where the colon after the target is; -1 for a text that is no depfile.
    private static int Colon(string text)
    {
        var colon = text.IndexOf(": ", StringComparison.Ordinal);
        return colon < 0 ? text.IndexOf(":\n", StringComparison.Ordinal) : colon;
    }

    /// <summary>
    /// The inputs a depfile names: the target, a colon, then the inputs, with <c>\ </c> for a space and a backslash at
    /// the end of a line to go on.
    /// </summary>
    public static IReadOnlyList<string> Inputs(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var colon = Colon(text);
        if (colon < 0)
        {
            return [];
        }

        var body = text[(colon + 1)..];
        var inputs = new List<string>();
        var current = new StringBuilder();
        var index = 0;
        while (index < body.Length)
        {
            var rest = body.AsSpan(index);
            var step = 1;
            if (rest.StartsWith("\\ "))
            {
                current.Append(' ');
                step = 2;
            }
            else if (rest.StartsWith("\\\n"))
            {
                Flush();
                step = 2;
            }
            else if (rest.StartsWith("\\\r\n"))
            {
                Flush();
                step = 3;
            }
            else if (rest.StartsWith("$$"))
            {
                current.Append('$');
                step = 2;
            }
            else if (char.IsWhiteSpace(rest[0]))
            {
                Flush();
            }
            else
            {
                current.Append(rest[0]);
            }

            index += step;
        }

        Flush();
        return inputs;

        void Flush()
        {
            if (current.Length > 0)
            {
                inputs.Add(current.ToString());
            }

            current.Clear();
        }
    }
}
