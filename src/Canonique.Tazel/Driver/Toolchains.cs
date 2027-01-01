// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>A program and the arguments that always come first, such as <c>zig cc</c>.</summary>
/// <param name="Program">The program, a full path.</param>
/// <param name="Prefix">The arguments before any other.</param>
internal sealed record Tool(string Program, IReadOnlyList<string> Prefix)
{
    public IEnumerable<string> Command => Prefix.Prepend(Program);

    public override string ToString() => string.Join(' ', Command);
}

/// <summary>The machine Tazel runs on, and programs on its PATH.</summary>
internal static class Host
{
    /// <summary>The platform of this machine.</summary>
    public static Platform Platform { get; } = Detect();

    public static bool IsWindows => OperatingSystem.IsWindows();

    /// <summary>The full path of <paramref name="name"/>: as written when it has a directory, else from PATH.</summary>
    public static string? Which(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal))
        {
            return File.Exists(name) ? Path.GetFullPath(name) : null;
        }

        var extensions = IsWindows
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(directory => extensions.Prepend("").Select(extension => Path.Combine(directory, name + extension)))
            .FirstOrDefault(IsProgram);
    }

    /// <summary>Whether a file is there and may be started.</summary>
    internal static Func<string, bool> IsProgram { get; } = ProgramsOf(IsWindows);

    /// <summary>What tells a program from another file: on Windows its name does, elsewhere its mode.</summary>
    internal static Func<string, bool> ProgramsOf(bool windows) => windows ? File.Exists : file => File.Exists(file) && IsExecutable(file);

    private static bool IsExecutable(string file) =>
        !OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != UnixFileMode.None;

    private static Platform Detect()
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        var description = RuntimeInformation.OSDescription;
        // The first system that is this one names the platform; Linux is what is left. Windows is windows-x64 or
        // windows-arm64, with the Microsoft C runtime: the system alone does not say which compiler a user has, and
        // that is the default of every Windows machine (Next.md §11.1).
        (bool Here, Platform Arm, Platform Other)[] systems =
        [
            (OperatingSystem.IsWindows(), Platform.WindowsArm64, Platform.WindowsX64),
            (OperatingSystem.IsMacOS(), Platform.MacOSArm64, Platform.MacOSX86_64),
            (OperatingSystem.IsFreeBSD(), Platform.FreeBSDAarch64, Platform.FreeBSDAmd64),
            (description.Contains("OpenBSD", StringComparison.OrdinalIgnoreCase), Platform.OpenBSDAarch64, Platform.OpenBSDAmd64),
            (description.Contains("DragonFly", StringComparison.OrdinalIgnoreCase), Platform.DragonFlyBSDAmd64, Platform.DragonFlyBSDAmd64),
        ];
        var (here, armPlatform, otherPlatform) = systems.FirstOrDefault(system => system.Here);
        return here ? (arm ? armPlatform : otherPlatform) : Linux(arm, IsMusl(RuntimeInformation.RuntimeIdentifier));
    }

    /// <summary>The Linux platform of a machine: glibc unless its C library is musl.</summary>
    internal static Platform Linux(bool arm, bool musl) => (arm, musl) switch
    {
        (true, true) => Platform.LinuxMuslAarch64,
        (false, true) => Platform.LinuxMuslAmd64,
        (true, false) => Platform.LinuxAarch64,
        _ => Platform.LinuxAmd64,
    };

    /// <summary>
    /// Whether the .NET runtime of this process, named by <paramref name="runtimeIdentifier"/>, is built for musl: it
    /// runs on the machine's own C library, so that is the C library of the machine.
    /// </summary>
    internal static bool IsMusl(string runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(runtimeIdentifier);
        return runtimeIdentifier.StartsWith("linux-musl-", StringComparison.Ordinal);
    }
}

/// <summary>The C-family tools of a build, the features targets may turn on, and the system root they take.</summary>
internal sealed class CCToolchain(
    string name, Tool c, Tool cpp, Tool linker, Tool archiver, IReadOnlyList<Feature> features, string? sysroot = null,
    bool leavesLinkerToCompiler = true)
{
    /// <summary>
    /// Whether the program that links is one of this machine, so that <see cref="FastLinker"/> may be asked about it. One of
    /// an archive, or with a system root, comes with its own linker. <c>Tools.Linker</c> names a compiler that calls a
    /// linker, so naming one says nothing here.
    /// </summary>
    public bool LeavesLinkerToCompiler { get; } = leavesLinkerToCompiler;

    public string Name { get; } = name;

    public Tool C { get; } = c;

    public Tool Cpp { get; } = cpp;

    public Tool Linker { get; } = linker;

    public Tool Archiver { get; } = archiver;

    public IReadOnlyList<Feature> Features { get; } = features;

    /// <summary>The <c>--sysroot</c> of compiling and linking, as commands take it; null: the compiler's own.</summary>
    public string? Sysroot { get; } = sysroot;

    /// <summary>Whether the archiver is Apple's libtool, which takes <c>-static -o</c> instead of <c>rcs</c>.</summary>
    public bool ArchiverIsLibtool =>
        Path.GetFileNameWithoutExtension(Archiver.Program).Equals("libtool", StringComparison.Ordinal);
}

/// <summary>The zig of a build, and the <c>--sysroot</c> it takes, as commands take it.</summary>
internal sealed record ZigToolchain(string Name, Tool Zig, string? Sysroot = null);

/// <summary>A registered toolchain as a platform sees it: whether it matches, and why not when it does not.</summary>
/// <param name="Toolchain">The toolchain.</param>
/// <param name="Mismatch">Why it does not match, or null when it does.</param>
internal sealed record ToolchainCandidate(ProjectToolchain Toolchain, string? Mismatch);

/// <summary>Chooses the toolchain of each family for a platform.</summary>
internal sealed class ToolchainChooser(Workspace workspace, Platform platform)
{
    private readonly Dictionary<Family, object> _chosen = [];

    public Platform Platform { get; } = platform;

    /// <summary>The C-family toolchains this build chose.</summary>
    public IEnumerable<CCToolchain> UsedCC => _chosen.Values.OfType<CCToolchain>();

    /// <summary>
    /// The first toolchain the module registers for <paramref name="family"/> that runs here and builds for the platform;
    /// without one, this machine's own tools, and only when the platform is this machine's.
    /// </summary>
    public CCToolchain CC(Family family)
    {
        if (_chosen.TryGetValue(family, out var known))
        {
            return (CCToolchain)known;
        }

        var registered = Find(family);
        CCToolchain chosen;
        if (registered is not null)
        {
            var settings = (CCToolchainSettings)registered.Settings;
            var tools = settings.Tools;
            var c = Required(tools.CCompiler, "CCompiler", registered);
            var cpp = Required(tools.CppCompiler ?? tools.CCompiler, "CppCompiler", registered);
            var linker = tools.Linker is null ? cpp : Required(tools.Linker, "Linker", registered);
            var archiver = Required(tools.Archiver ?? "ar", "Archiver", registered);
            chosen = new CCToolchain(registered.Label.ToString(), c, cpp, linker, archiver, settings.Features,
                SysrootOf(settings.Sysroot, registered),
                settings.Sysroot is null && !ToolchainArchives.IsReference(tools.Linker ?? tools.CppCompiler ?? tools.CCompiler));
        }
        else
        {
            chosen = HostCC(family);
        }

        _chosen[family] = chosen;
        return chosen;
    }

    /// <summary>The zig of the build, chosen as <see cref="CC"/> chooses.</summary>
    public ZigToolchain Zig()
    {
        if (_chosen.TryGetValue(Family.Zig, out var known))
        {
            return (ZigToolchain)known;
        }

        var registered = Find(Family.Zig);
        ZigToolchain chosen;
        if (registered is not null)
        {
            var settings = (ZigToolchainSettings)registered.Settings;
            chosen = new ZigToolchain(registered.Label.ToString(), Required(settings.Tools.Zig ?? "zig", "Zig", registered),
                SysrootOf(settings.Sysroot, registered));
        }
        else
        {
            RequireHost(Family.Zig);
            var zig = Host.Which("zig") ?? throw new ProjectException(
                "no zig on PATH; install Zig or register a Zig toolchain in MODULE.csx");
            chosen = new ZigToolchain("zig on PATH", new Tool(zig, []));
        }

        _chosen[Family.Zig] = chosen;
        return chosen;
    }

    private ProjectToolchain? Find(Family family) =>
        Candidates(family).FirstOrDefault(candidate => candidate.Mismatch is null)?.Toolchain;

    /// <summary>
    /// The toolchains the module registers for <paramref name="family"/>, in its order, each with why it does not
    /// match: a toolchain matches when every constraint value of its ExecutionPlatform holds for this machine and
    /// every one of its TargetPlatform holds for the platform of the command.
    /// </summary>
    public IReadOnlyList<ToolchainCandidate> Candidates(Family family) =>
        workspace.Registered.Where(toolchain => toolchain.Family == family)
            .Select(toolchain => new ToolchainCandidate(toolchain, Mismatch(toolchain)))
            .ToList();

    private string? Mismatch(ProjectToolchain toolchain)
    {
        var (execution, target) = PlatformsOf(toolchain);
        if (execution.FirstMissingFrom(Host.Platform) is { } notHere)
        {
            return $"its ExecutionPlatform {execution.Name()} needs {notHere}, and this machine, {Host.Platform.Name()}, has " +
                ValueOf(Host.Platform, notHere.Setting);
        }

        return target.FirstMissingFrom(Platform) is { } notThere
            ? $"its TargetPlatform {target.Name()} needs {notThere}, and {Platform.Name()} has {ValueOf(Platform, notThere.Setting)}"
            : null;
    }

    /// <summary>The platform a toolchain runs on and the one it builds for.</summary>
    public static (Platform Execution, Platform Target) PlatformsOf(ProjectToolchain toolchain)
    {
        ArgumentNullException.ThrowIfNull(toolchain);
        return toolchain.Settings is ZigToolchainSettings zig
            ? (zig.ExecutionPlatform, zig.TargetPlatform)
            : (((CCToolchainSettings)toolchain.Settings).ExecutionPlatform, ((CCToolchainSettings)toolchain.Settings).TargetPlatform);
    }

    // The value a platform has of a setting, as messages say it.
    private static string ValueOf(Platform platform, ConstraintSetting setting) =>
        platform.Values.FirstOrDefault(value => value.Setting.Id == setting.Id)?.ToString()
        ?? (setting.DefaultValue is { } fallback ? $"{fallback} by default" : $"no value of {setting}");

    /// <summary>
    /// The system root of a toolchain as commands take it: below the main module, relative to its root (where every
    /// action runs), so the keys of the actions are the same on every machine; elsewhere, the full path. Null leaves
    /// the compiler its own; an empty path, or one that is not a directory, is an error.
    /// </summary>
    private string? SysrootOf(string? sysroot, ProjectToolchain toolchain)
    {
        if (sysroot is null)
        {
            return null;
        }

        if (ToolchainArchives.IsReference(sysroot))
        {
            var directory = ToolchainArchives.Resolve(sysroot, $"{toolchain.Place}: {toolchain.Label}");
            return Directory.Exists(directory)
                ? directory
                : throw new ProjectException($"{toolchain.Place}: the Sysroot of {toolchain.Label} is a file of its archive, not a directory");
        }

        if (sysroot.Trim().Length == 0)
        {
            throw new ProjectException(
                $"{toolchain.Place}: the Sysroot of {toolchain.Label} is empty; leave it out for the compiler's own");
        }

        var root = workspace.Main.Root;
        var full = Path.GetFullPath(Path.Combine(root, sysroot));
        if (!Directory.Exists(full))
        {
            throw new ProjectException($"{toolchain.Place}: the Sysroot '{sysroot}' of {toolchain.Label} is not a directory");
        }

        var relative = Path.GetRelativePath(root, full);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? full
            : relative.Replace('\\', '/');
    }

    private static Tool Required(string? name, string what, ProjectToolchain toolchain)
    {
        if (name is null)
        {
            throw new ProjectException($"{toolchain.Place}: the toolchain {toolchain.Label} has no {what}");
        }

        if (ToolchainArchives.IsReference(name))
        {
            var file = ToolchainArchives.Resolve(name, $"{toolchain.Place}: {toolchain.Label}");
            return File.Exists(file)
                ? new Tool(file, [])
                : throw new ProjectException($"{toolchain.Place}: the {what} of {toolchain.Label} is a directory of its archive, not a program");
        }

        var found = Host.Which(name)
            ?? throw new ProjectException($"{toolchain.Place}: the {what} '{name}' of {toolchain.Label} is not found");
        return new Tool(found, []);
    }

    private void RequireHost(Family family)
    {
        if (Platform != Host.Platform)
        {
            throw new ProjectException(
                $"no {FamilyName(family)} toolchain of MODULE.csx runs on {Host.Platform.Name()} and builds for " +
                $"{Platform.Name()}; this machine's own tools build only for {Host.Platform.Name()}");
        }
    }

    private static CCToolchain? HostClang()
    {
        var clang = Host.Which("clang");
        var archiver = Host.Which("llvm-ar") ?? Host.Which("ar");
        if (clang is null || archiver is null)
        {
            return null;
        }

        var clangxx = Host.Which("clang++") ?? clang;
        return new CCToolchain("clang on PATH", new Tool(clang, []), new Tool(clangxx, []), new Tool(clangxx, []), new Tool(archiver, []), []);
    }

    private static CCToolchain? HostGcc() =>
        Host.Which("gcc") is { } gcc && Host.Which("g++") is { } gxx && (Host.Which("gcc-ar") ?? Host.Which("ar")) is { } ar
            ? new CCToolchain("gcc on PATH", new Tool(gcc, []), new Tool(gxx, []), new Tool(gxx, []), new Tool(ar, []), [])
            : null;

    private static CCToolchain? HostZig() =>
        Host.Which("zig") is { } zig
            ? new CCToolchain("zig cc on PATH", new Tool(zig, ["cc"]), new Tool(zig, ["c++"]), new Tool(zig, ["c++"]), new Tool(zig, ["ar"]), [])
            : null;

    private CCToolchain HostCC(Family family)
    {
        RequireHost(family);
        var found = HostClang() ?? (family == Family.CC ? HostGcc() ?? HostZig() : null);
        return found ?? throw new ProjectException(
            $"no {FamilyName(family)} compiler on PATH (clang{(family == Family.CC ? ", gcc or zig" : "")}); " +
            "install one or register a toolchain in MODULE.csx");
    }

    /// <summary>
    /// The tools of this machine a build for it takes for <paramref name="family"/> when no registered toolchain
    /// matches, in the order they are looked for (clang, then gcc and zig cc for C and C++), or null when none is here.
    /// </summary>
    public static string? HostToolsOf(Family family) =>
        family == Family.Zig
            ? Host.Which("zig") is null ? null : "zig on PATH"
            : (HostClang() ?? (family == Family.CC ? HostGcc() ?? HostZig() : null))?.Name;

    /// <summary>
    /// The files that the tools of the registered toolchains and of this machine are, by name; null for one that is not
    /// here. For <see cref="PlanInputs"/>: a plan names its tools by their full paths.
    /// </summary>
    public IReadOnlyDictionary<string, string?> ToolsFound()
    {
        var found = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var toolchain in workspace.Registered)
        {
            var (names, sysroot) = toolchain.Settings is ZigToolchainSettings zig
                ? ([zig.Tools.Zig], zig.Sysroot)
                : NamesOf((CCToolchainSettings)toolchain.Settings);
            // The path in an archive is that of its SHA-256, which the settings have.
            foreach (var name in names.OfType<string>().Where(name => !ToolchainArchives.IsReference(name)))
            {
                found[name] = Host.Which(name);
            }

            // A plan only names the directory. Its headers are inputs of the actions that read them.
            if (sysroot is not null && !ToolchainArchives.IsReference(sysroot))
            {
                found["sysroot " + sysroot] = Directory.Exists(Path.Combine(workspace.Main.Root, sysroot)) ? "" : null;
            }
        }

        foreach (var name in HostToolNames)
        {
            found[name] = Host.Which(name);
        }

        return found;
    }

    private static (string?[] Tools, string? Sysroot) NamesOf(CCToolchainSettings cc) =>
        ([cc.Tools.CCompiler, cc.Tools.CppCompiler, cc.Tools.Linker, cc.Tools.Archiver], cc.Sysroot);

    // Every program that HostClang, HostGcc, HostZig, FastLinker and the defaults of a registered toolchain look for.
    private static readonly string[] HostToolNames = ["clang", "clang++", "llvm-ar", "ar", "gcc", "g++", "gcc-ar", "zig", FastLinker.Program];

    /// <summary>How messages name the languages of <paramref name="family"/>.</summary>
    public static string FamilyName(Family family) => family switch
    {
        Family.CC => "C and C++",
        Family.ObjectiveC => "Objective-C",
        _ => "Zig",
    };
}
