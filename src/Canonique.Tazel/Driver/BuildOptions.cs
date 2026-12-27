// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>How a command builds, from its command line and the module.</summary>
internal sealed record BuildOptions
{
    public BuildMode Mode { get; init; } = BuildMode.Debug;

    public Platform Platform { get; init; } = Host.Platform;

    /// <summary>How many actions run at once: <c>--jobs</c>, no more than the <c>CPU</c> of <see cref="Resources"/>.</summary>
    public int Jobs { get; init; } = Environment.ProcessorCount;

    /// <summary>What local actions may use at once, from <c>--local-resources</c>, <c>tazel_options.txt</c> and the defaults.</summary>
    public IReadOnlyList<ResourceLimit> Resources { get; init; } = [];

    public bool KeepGoing { get; init; }

    public IReadOnlyList<string> FeaturesOn { get; init; } = [];

    public IReadOnlyList<string> FeaturesOff { get; init; } = [];

    public IReadOnlyList<string> CompilerOptions { get; init; } = [];

    public IReadOnlyList<string> CCompilerOptions { get; init; } = [];

    public IReadOnlyList<string> CppCompilerOptions { get; init; } = [];

    public IReadOnlyList<string> LinkerOptions { get; init; } = [];

    public IReadOnlyList<string> ZigCompilerOptions { get; init; } = [];

    /// <summary>Non-default effective build settings sorted by canonical label as <c>label=value</c>.</summary>
    public IReadOnlyList<string> BuildSettings { get; init; } = [];

    /// <summary>Whether C-family code is built with LLVM source-based coverage, for <c>tazel coverage</c>.</summary>
    public bool Coverage { get; init; }

    /// <summary><c>--source-digests</c>: whether Clang writes a digest of each source into debug information; see <see cref="SourceDigests"/>.</summary>
    public bool SourceDigests { get; init; }

    /// <summary>What the build may take from its caches: <c>--recompile</c> and <c>--nocache</c>.</summary>
    public CachePolicy CachePolicy { get; init; } = CachePolicy.Normal;

    /// <summary>How the tests of the command run; it changes no output of the build.</summary>
    public TestOptions Test { get; init; } = TestOptions.None;
}

/// <summary>Where a build writes, below the state directory of the main module.</summary>
internal sealed class OutputLayout(string mainRoot, BuildOptions options)
{
    /// <summary>The root of the main module, where every action runs.</summary>
    public string MainRoot { get; } = mainRoot;

    /// <summary>
    /// The directory of this platform and mode, <c>.tazel/out/&lt;platform&gt;-&lt;mode&gt;[-coverage]</c>, relative to
    /// <see cref="MainRoot"/>: one directory per configuration fingerprint, and the <see cref="Alias"/>.
    /// </summary>
    public string ConfigurationsRoot => $"{ModuleFiles.StateDirectory}/out/{ConfigurationName}";

    /// <summary>
    /// The name of this platform and mode, <c>&lt;platform&gt;-&lt;mode&gt;[-coverage]</c>. The platform is named by its
    /// constraint values (<see cref="Platform.DirectoryName"/>), so two names of one platform share the directory.
    /// </summary>
    public string ConfigurationName { get; } =
        $"{options.Platform.DirectoryName}-{options.Mode.ToString().ToLowerInvariant()}" + (options.Coverage ? "-coverage" : "");

    /// <summary>
    /// The private action storage of this platform and mode, <c>.tazel/build/&lt;platform&gt;-&lt;mode&gt;[-coverage]</c>,
    /// relative to <see cref="MainRoot"/>. Nothing outside Tazel reads it.
    /// </summary>
    public string BuildRoot => $"{ModuleFiles.StateDirectory}/build/{ConfigurationName}";

    /// <summary>
    /// The directory of the action <paramref name="id"/>, with <c>out/</c>, <c>deps/</c> and <c>logs/</c>, relative to
    /// <see cref="MainRoot"/>. The ActionId separates configurations, so no fingerprint is needed here.
    /// </summary>
    public string ActionDirectory(string id) => $"{BuildRoot}/actions/{id}";

    /// <summary>The configuration fingerprint of the build (Next.md §14.1.1).</summary>
    public string Fingerprint { get; } = ConfigurationFingerprint(options);

    /// <summary>The outputs of this configuration, relative to <see cref="MainRoot"/>.</summary>
    public string OutRoot => $"{ConfigurationsRoot}/{Fingerprint}";

    /// <summary>
    /// The link to the configuration directory of the last successful build of this platform and mode, relative to
    /// <see cref="MainRoot"/>. For people and scripts only: no action may read or write through it.
    /// </summary>
    public string Alias => $"{ConfigurationsRoot}/{AliasName}";

    /// <summary>The name of <see cref="Alias"/>.</summary>
    public const string AliasName = "current";

    /// <summary>Where <c>tazel coverage</c> writes its report, relative to <see cref="MainRoot"/>.</summary>
    public string CoverageRoot => $"{OutRoot}/{CoverageDirectory}";

    /// <summary>Where the tests of this configuration write their logs, relative to <see cref="MainRoot"/>.</summary>
    public string TestLogs => $"{OutRoot}/{TestLogsDirectory}";

    /// <summary>The name of the directory of test logs in a configuration directory.</summary>
    public const string TestLogsDirectory = "testlogs";

    /// <summary>The name of the directory of the coverage report in a configuration directory.</summary>
    public const string CoverageDirectory = "coverage";

    /// <summary>
    /// The name a test's state takes below <see cref="TestLogs"/>: the label made readable, then the first 16 hexadecimal
    /// digits of the SHA-256 of the canonical label, so <c>//a_b:c</c> and <c>//a:b_c</c>, or <c>//a/b:c</c> and
    /// <c>//a:b/c</c>, never share one.
    /// </summary>
    public static string TestKey(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        var readable = new StringBuilder();
        foreach (var character in label.TrimStart('@', '/', ':'))
        {
            readable.Append(char.IsAsciiLetterOrDigit(character) || character is '-' or '.' ? character : '_');
        }

        return $"{readable}-{Digests.Sha256(Encoding.UTF8.GetBytes(label))[..16]}";
    }

    /// <summary>
    /// The configuration directories below the state directory <paramref name="state"/>,
    /// <c>.tazel/out/&lt;platform&gt;-&lt;mode&gt;/&lt;fingerprint&gt;</c>, full paths in order; the <c>current</c> links are
    /// not among them.
    /// </summary>
    public static IReadOnlyList<string> Configurations(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var outRoot = Path.Combine(state, "out");
        if (!Directory.Exists(outRoot))
        {
            return [];
        }

        return Directory.EnumerateDirectories(outRoot)
            .Where(directory => new DirectoryInfo(directory).LinkTarget is null)
            .SelectMany(Directory.EnumerateDirectories)
            .Where(directory => new DirectoryInfo(directory).LinkTarget is null)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>zig's own cache, relative to <see cref="MainRoot"/>.</summary>
    public string ZigCache { get; } = $"{ModuleFiles.StateDirectory}/zig-cache";

    /// <summary>The output directory of the package of <paramref name="target"/>, relative to <see cref="MainRoot"/>.</summary>
    public string PackageOut(ProjectTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var package = target.Label.Package;
        var prefix = package.Repository is null ? OutRoot : $"{OutRoot}/external/{package.Repository}";
        return package.Path.Length == 0 ? prefix : $"{prefix}/{package.Path}";
    }

    /// <summary>The full path of <paramref name="relative"/>.</summary>
    public string Full(string relative) => Path.GetFullPath(Path.Combine(MainRoot, relative));

    /// <summary>
    /// The first 16 hexadecimal digits of the SHA-256 of what in <paramref name="options"/> changes outputs: the
    /// platform's identity (its constraint values, not its name), mode, coverage, the features turned on and off (as sets) and the option lists (in order). Jobs, keep-going and
    /// the cache policy do not change outputs, so they are left out. Fields are length-prefixed, so no two different
    /// configurations serialize alike. What MODULE.csx and BUILD.csx set is not in it: the action keys cover that.
    /// </summary>
    public static string ConfigurationFingerprint(BuildOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var text = new StringBuilder();
        void Field(string value) => text.Append(Encoding.UTF8.GetByteCount(value)).Append(':').Append(value);
        void List(IEnumerable<string> values)
        {
            var all = values.ToList();
            text.Append('[').Append(all.Count).Append(']');
            all.ForEach(Field);
        }

        Field("3");
        Field(options.Platform.Identity);
        Field(options.Mode.ToString());
        Field(options.Coverage ? "coverage" : "");
        List(options.FeaturesOn.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        List(options.FeaturesOff.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        List(options.CompilerOptions);
        List(options.CCompilerOptions);
        List(options.CppCompilerOptions);
        List(options.LinkerOptions);
        List(options.ZigCompilerOptions);
        List(options.BuildSettings);
        if (options.SourceDigests)
        {
            Field("source-digests");
        }

        return Digests.Sha256(Encoding.UTF8.GetBytes(text.ToString()))[..16];
    }
}
