// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Packaging;

namespace Canonique.Tazel.PluginHost;

/// <summary>What a trusted plugin may ask of Tazel beyond its own computation.</summary>
[Flags]
internal enum PluginCapabilities
{
    /// <summary>Nothing: it may declare steps, log, and write the files of its own steps.</summary>
    None = 0,

    /// <summary>Its steps may ask Tazel to run programs (<c>IStepContext.RunAsync</c>) and look them up.</summary>
    RunPrograms = 1,
}

/// <summary>One plugin the user trusts: who it is, the full SHA-256 of its archive, and what it may do.</summary>
/// <param name="Sha256">The SHA-256 of the archive, lower-case hexadecimal.</param>
/// <param name="Id">The group and name, as <c>com.example.plugins.greeter</c>.</param>
/// <param name="Version">The version its manifest names.</param>
/// <param name="Capabilities">What it may ask of Tazel.</param>
internal sealed record TrustedPlugin(string Sha256, string Id, string Version, PluginCapabilities Capabilities);

/// <summary>Why a plugin may not run.</summary>
internal sealed class PluginTrustException : Exception
{
    /// <summary>Why.</summary>
    public PluginTrustException(string message)
        : base(message)
    {
    }

    /// <summary>Nothing to say.</summary>
    public PluginTrustException()
    {
    }

    /// <summary>Why, and its cause.</summary>
    public PluginTrustException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// The trust policy of plugins: deny by default. A plugin runs only when the user trusts exactly its archive, by the
/// full SHA-256 of the archive, in <c>$TAZEL_HOME/User/trusted-plugins.txt</c>; a plugin whose archive changed, even by
/// one byte, is refused until it is trusted again. The policy lives in the user's settings only: nothing a project
/// brings (its files, its options, its environment) can trust a plugin or widen what it may do. A trusted plugin may
/// compute and declare; running programs is a capability the user grants separately.
/// </summary>
/// <remarks>
/// Each line is <c>&lt;sha256&gt; &lt;group&gt;.&lt;name&gt; &lt;version&gt; [run-programs]</c>; <c>#</c> starts a comment.
/// A line that is not one of these makes the whole file an error rather than a smaller policy, so a damaged file never
/// trusts more or less than the user wrote.
/// </remarks>
internal static class PluginTrust
{
    /// <summary>The name of the file, in <c>$TAZEL_HOME/User/</c>.</summary>
    public const string FileName = "trusted-plugins.txt";

    /// <summary>The name of the capability in the file and on the command line.</summary>
    public const string RunProgramsName = "run-programs";

    private const string Header =
        "# The plugins this user trusts; written by tazel plugins trust and untrust.\n" +
        "# <sha256 of the archive> <group>.<name> <version> [run-programs]\n";

    private static readonly AsyncLocal<string?> Override = new();

    /// <summary>The file of the policy: <c>$TAZEL_HOME/User/trusted-plugins.txt</c>.</summary>
    public static string StoreFile => Override.Value ?? Path.Combine(TazelHome.Directory(), "User", FileName);

    /// <summary>Makes <paramref name="file"/> the policy for this flow of work until the result is disposed; for tests.</summary>
    public static IDisposable UseStore(string file)
    {
        var previous = Override.Value;
        Override.Value = file;
        return new Restore(() => Override.Value = previous);
    }

    /// <summary>Every plugin the user trusts, in the order of the file.</summary>
    /// <exception cref="PluginTrustException">The file cannot be read or is not a policy.</exception>
    public static IReadOnlyList<TrustedPlugin> List()
    {
        var file = StoreFile;
        string text;
        try
        {
            if (!File.Exists(file))
            {
                return [];
            }

            if (new FileInfo(file).Length > 1024 * 1024)
            {
                throw new PluginTrustException($"{file} is over 1 MiB, which no list of trusted plugins is");
            }

            text = File.ReadAllText(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new PluginTrustException($"{file} cannot be read, so no plugin is trusted: {error.Message}", error);
        }

        return Parse(text, file);
    }

    /// <summary>Reads the text of a policy file; <paramref name="shown"/> names it in messages.</summary>
    public static IReadOnlyList<TrustedPlugin> Parse(string text, string shown)
    {
        ArgumentNullException.ThrowIfNull(text);
        var entries = new List<TrustedPlugin>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var comment = line.IndexOf('#', StringComparison.Ordinal);
            var words = (comment < 0 ? line : line[..comment]).Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            if (words.Length is < 3 or > 4 || !IsSha256(words[0]) || !IsPluginId(words[1]) || !TazelPackageIdentity.IsSemVer(words[2]) ||
                (words.Length == 4 && words[3] != RunProgramsName))
            {
                throw new PluginTrustException(
                    $"{shown}:{i + 1}: '{line.Trim()}' is not '<sha256> <group>.<name> <version> [{RunProgramsName}]', so no plugin is trusted");
            }

            if (entries.Any(entry => entry.Sha256 == words[0]))
            {
                throw new PluginTrustException($"{shown}:{i + 1}: the archive {words[0]} is trusted twice");
            }

            entries.Add(new TrustedPlugin(words[0], words[1], words[2],
                words.Length == 4 ? PluginCapabilities.RunPrograms : PluginCapabilities.None));
        }

        return entries;
    }

    /// <summary>
    /// The capabilities of the plugin <paramref name="manifest"/> describes, whose archive has <paramref name="sha256"/>;
    /// <paramref name="shown"/> names the archive. A plugin that is not trusted is refused with what to do.
    /// </summary>
    /// <exception cref="PluginTrustException">The plugin is not trusted, or its archive changed since it was.</exception>
    public static PluginCapabilities Check(TazelPluginManifest manifest, string sha256, string shown)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var id = $"{manifest.Group}.{manifest.Name}";
        var entries = List();
        var exact = entries.FirstOrDefault(entry => entry.Sha256 == sha256);
        if (exact is not null)
        {
            return exact.Id == id && exact.Version == manifest.Version
                ? exact.Capabilities
                : throw new PluginTrustException(
                    $"{shown} is trusted as {exact.Id} {exact.Version}, and its manifest says {id} {manifest.Version}, so it did not run");
        }

        if (entries.Any(entry => entry.Id == id))
        {
            throw new PluginTrustException(
                $"the plugin {id} {manifest.Version} ({shown}) is not the archive you trusted: its SHA-256 is {sha256}. " +
                $"If you trust this one, run: tazel plugins trust {shown}");
        }

        throw new PluginTrustException(
            $"the plugin {id} {manifest.Version} ({shown}) is not trusted, so it did not run; plugins run only once you trust " +
            $"them: tazel plugins trust {shown}");
    }

    /// <summary>
    /// Trusts <paramref name="entry"/>, replacing any earlier entry of the same plugin, and writes the file whole: to a
    /// file beside it, then moved over it.
    /// </summary>
    public static void Trust(TrustedPlugin entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var entries = List().Where(other => other.Id != entry.Id && other.Sha256 != entry.Sha256).Append(entry).ToList();
        Write(entries);
    }

    /// <summary>Stops trusting the plugin <paramref name="idOrSha256"/> names; the entries removed.</summary>
    public static IReadOnlyList<TrustedPlugin> Untrust(string idOrSha256)
    {
        ArgumentNullException.ThrowIfNull(idOrSha256);
        var entries = List();
        var removed = entries.Where(entry => entry.Id == idOrSha256 || entry.Sha256 == idOrSha256).ToList();
        if (removed.Count > 0)
        {
            Write(entries.Except(removed).ToList());
        }

        return removed;
    }

    /// <summary>The name of a capability, as the file and <c>tazel plugins trusted</c> write it.</summary>
    public static string Describe(PluginCapabilities capabilities) =>
        capabilities.HasFlag(PluginCapabilities.RunPrograms) ? RunProgramsName : "none";

    private static void Write(IReadOnlyList<TrustedPlugin> entries)
    {
        var file = StoreFile;
        var text = new StringBuilder(Header);
        foreach (var entry in entries)
        {
            text.Append(entry.Sha256).Append(' ').Append(entry.Id).Append(' ').Append(entry.Version);
            if (entry.Capabilities.HasFlag(PluginCapabilities.RunPrograms))
            {
                text.Append(' ').Append(RunProgramsName);
            }

            text.Append('\n');
        }

        var partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(partial, text.ToString());
            File.Move(partial, file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // File.Delete throws when the directory could not be made, which would hide what follows.
            if (File.Exists(partial))
            {
                File.Delete(partial);
            }

            throw new PluginTrustException($"{file} cannot be written: {error.Message}", error);
        }
    }

    private static bool IsSha256(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigitLower);

    private static bool IsPluginId(string text)
    {
        var dot = text.LastIndexOf('.');
        return dot > 0 && TazelPackageIdentity.IsGroup(text[..dot]) && TazelPackageIdentity.IsName(text[(dot + 1)..]);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
