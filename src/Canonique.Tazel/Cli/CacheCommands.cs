// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary><c>tazel cache validate [--remote]</c> and <c>tazel cache repair [--remote]</c>.</summary>
internal sealed record CacheCheckCommand(OutputOptions Output, bool Repair, bool Remote) : Command(Output);

/// <summary>
/// A broken entry of a cache: the file it is, or for an action record the output it is named after, why it is broken,
/// and how <c>tazel cache repair</c> removes it; null deletes <paramref name="File"/>.
/// </summary>
internal sealed record BrokenEntry(string File, string Reason, Action? Remove = null);

/// <summary>What the local caches hold, by kind.</summary>
internal sealed record CacheCensus(int Valid, int Stale, IReadOnlyList<BrokenEntry> Broken, IReadOnlyList<string> Leftovers);

/// <summary>
/// Checks the caches of a module. An action record of <c>.tazel/state.sqlite3</c> is valid when every file it names has
/// the digest it recorded; stale when an input changed, which only means the next build runs it; broken when it does
/// not name its own output, or that output is missing or changed while everything else is as recorded. The index is
/// broken as a whole when it does not open or has another schema. Files a write left half done, and the
/// <c>*.action</c> files of Tazel before the index, are leftovers. A test result is broken
/// without its log or with a key that is not a digest. A compiled project file is broken when its metadata does not
/// read; an empty one is the image of a file of usings only.
/// </summary>
internal sealed class CacheChecks(string root)
{
    private readonly string _state = Path.Combine(root, ModuleFiles.StateDirectory);

    /// <summary>The action records of <c>.tazel/state.sqlite3</c>, read without changing the database.</summary>
    public CacheCensus Actions()
    {
        // Recorded passes were files in testlogs/.passed/ before schema 2.
        var leftovers = Files("*.partial").Concat(Files("*.action")).Concat(OldPasses()).Order(StringComparer.Ordinal).ToList();
        var path = Path.Combine(_state, ActionStore.FileName);
        if (!File.Exists(path))
        {
            return new CacheCensus(0, 0, [], leftovers);
        }

        if (ActionStore.Problem(path) is { } problem)
        {
            return new CacheCensus(0, 0, [new BrokenEntry(path, problem, () => ActionStore.Remove(path))], leftovers);
        }

        var (valid, stale) = (0, 0);
        var broken = new List<BrokenEntry>();
        using var store = ActionStore.Open(_state);
        foreach (var record in store.All())
        {
            switch (Classify(record, out var reason))
            {
                case RecordState.Valid:
                    valid++;
                    break;
                case RecordState.Stale:
                    stale++;
                    break;
                default:
                    var id = record.Id;
                    broken.Add(new BrokenEntry(record.Output, reason!, () =>
                    {
                        using var writable = ActionStore.Open(_state);
                        writable.Delete(id);
                    }));
                    break;
            }
        }

        return new CacheCensus(valid, stale, broken, leftovers);
    }

    /// <summary>
    /// The recorded passes of tests in <c>.tazel/state.sqlite3</c>: each needs a key that is a SHA-256 digest and the log
    /// of the run it records, <c>testlogs/&lt;key&gt;/test.log</c> in its configuration directory.
    /// </summary>
    public CacheCensus Tests()
    {
        var path = Path.Combine(_state, ActionStore.FileName);
        if (!File.Exists(path) || ActionStore.Problem(path) is not null)
        {
            // Actions() reports a database that does not open.
            return new CacheCensus(0, 0, [], []);
        }

        var (valid, broken) = (0, new List<BrokenEntry>());
        using var store = ActionStore.Open(_state);
        foreach (var test in store.AllTests().Where(test => test.Passed is not null))
        {
            var log = Path.Combine(_state, "out", test.Configuration, OutputLayout.TestLogsDirectory,
                OutputLayout.TestKey(test.Label), "test.log");
            var reason = !IsDigest(test.Passed!) ? "its key is not a SHA-256 digest"
                : !File.Exists(log) ? "the log of the run it records is not there"
                : null;
            if (reason is null)
            {
                valid++;
                continue;
            }

            var (configuration, label) = (test.Configuration, test.Label);
            broken.Add(new BrokenEntry($"{label} ({configuration})", reason, () =>
            {
                using var writable = ActionStore.Open(_state);
                writable.WritePass(configuration, label, null);
            }));
        }

        return new CacheCensus(valid, 0, broken, []);
    }

    /// <summary>The files of recorded passes that Tazel before schema 2 kept in <c>testlogs/.passed/</c>.</summary>
    private IEnumerable<string> OldPasses() => OutputLayout.Configurations(_state)
        .Select(configuration => Path.Combine(configuration, OutputLayout.TestLogsDirectory, TestRunner.PassedDirectory))
        .Where(Directory.Exists)
        .SelectMany(directory => Directory.EnumerateFiles(directory));

    /// <summary>The compiled project files in <c>.tazel/scripts</c>.</summary>
    public CacheCensus Scripts()
    {
        var directory = Path.Combine(_state, ScriptCache.Directory);
        if (!Directory.Exists(directory))
        {
            return new CacheCensus(0, 0, [], []);
        }

        var (valid, broken) = (0, new List<BrokenEntry>());
        foreach (var file in Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.Ordinal))
        {
            if (!IsDigest(Path.GetFileNameWithoutExtension(file)))
            {
                broken.Add(new BrokenEntry(file, "its name is not the SHA-256 digest of a project file"));
            }
            else if (!ReadsAsAssembly(file))
            {
                broken.Add(new BrokenEntry(file, "it is not an assembly whose metadata reads"));
            }
            else
            {
                valid++;
            }
        }

        return new CacheCensus(valid, 0, broken, Directory.EnumerateFiles(directory, "*.partial").ToList());
    }

    private IEnumerable<string> Files(string pattern) => Directory.Exists(_state)
        ? FileTree.Files(_state, pattern)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}{ScriptCache.Directory}{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
        : [];

    private enum RecordState
    {
        Valid,
        Stale,
        Broken,
    }

    private static RecordState Classify(ActionRecord record, out string? reason)
    {
        reason = null;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var programs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in record.Files)
        {
            files[file.Path] = file.Digest;
            if (file.Role == RecordedRole.Tool)
            {
                programs.Add(file.Path);
            }
        }

        var output = record.Output;
        if (!files.TryGetValue(output, out var recorded))
        {
            reason = "its record does not name the output it is kept for";
            return RecordState.Broken;
        }

        var changed = files.Where(entry =>
            (programs.Contains(entry.Key) ? Driver.Tools.IdentityOf(entry.Key) ?? Driver.Tools.Missing : DigestOf(entry.Key)) != entry.Value).Select(entry => entry.Key).ToList();
        if (changed.Count == 0)
        {
            return RecordState.Valid;
        }

        if (changed is [var only] && only == output)
        {
            reason = DigestOf(output) is null
                ? $"{output} is gone while its inputs are as recorded"
                : $"{output} changed while its inputs are as recorded (it was {recorded[..12]}…)";
            return RecordState.Broken;
        }

        return RecordState.Stale;
    }

    private static string? DigestOf(string file)
    {
        try
        {
            return File.Exists(file) ? Digests.Sha256(File.ReadAllBytes(file)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsDigest(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigitLower);

    // Read, never loaded: the metadata of an assembly, or nothing at all for a file of usings only.
    private static bool ReadsAsAssembly(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            if (stream.Length == 0)
            {
                return true;
            }

            using var reader = new PEReader(stream);
            return reader.HasMetadata && System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(reader).IsAssembly;
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>The local part of <c>tazel cache validate</c> and <c>tazel cache repair</c>.</summary>
internal sealed class CacheCommands(Reporter reporter, string workingDirectory)
{
    /// <summary>Says what the local caches hold; with <paramref name="repair"/>, removes what is broken. The broken left.</summary>
    public int RunLocal(bool repair)
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        var checks = new CacheChecks(root);
        var broken = 0;
        foreach (var (name, census) in new[] { ("action records", checks.Actions()), ("test results", checks.Tests()), ("compiled project files", checks.Scripts()) })
        {
            reporter.Plain($"{name}: {census.Valid} valid, {census.Stale} stale, {census.Broken.Count} broken" +
                (census.Leftovers.Count > 0 ? $", {census.Leftovers.Count} left half written" : ""));
            foreach (var (file, reason, remove) in census.Broken)
            {
                if (repair)
                {
                    (remove ?? (() => File.Delete(file)))();
                    reporter.Plain($"removed {Shown(file)}: {reason}");
                }
                else
                {
                    reporter.Error(ErrorCodes.CacheBroken, $"{Shown(file)}: {reason}", "tazel cache repair removes it, and the next build redoes it");
                    broken++;
                }
            }

            if (repair)
            {
                foreach (var leftover in census.Leftovers)
                {
                    File.Delete(leftover);
                }
            }
        }

        return broken;
    }

    private string Shown(string file)
    {
        var relative = Path.GetRelativePath(workingDirectory, file);
        return relative.StartsWith("..", StringComparison.Ordinal) ? file : relative.Replace('\\', '/');
    }
}
