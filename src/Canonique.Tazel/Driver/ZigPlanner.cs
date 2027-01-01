// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>The Zig part of <see cref="Planner"/>: zig build-exe, build-lib and test on a root file.</summary>
internal sealed partial class Planner
{
    /// <summary>
    /// The target of zig's <c>-target</c> for a platform: the CPU's <c>ZigTarget</c>, the operating system, and the
    /// ABI where the platform names one (glibc, musl, the Microsoft C runtime or MinGW), as in
    /// <c>x86_64-linux-gnu</c>; macOS and the BSDs take none, as in <c>aarch64-macos</c>.
    /// </summary>
    /// <exception cref="ProjectException">The platform's CPU has no <c>ZigTarget</c>.</exception>
    public static string ZigTriple(Platform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var cpu = platform.Cpu.Settings.ZigTarget ?? throw new ProjectException(
            $"the CPU {platform.Cpu.Label ?? platform.Cpu.Name} of {platform.Name()} has no ZigTarget, so zig cannot build for it; " +
            "set ZigTarget in its Cpu.Define");
        return ZigStyleTriple(cpu, platform);
    }

    /// <summary>A triple as zig writes it for <paramref name="arch"/> on <paramref name="platform"/>.</summary>
    internal static string ZigStyleTriple(string arch, Platform platform)
    {
        var os = platform.GetOS() switch
        {
            OS.Linux => "linux",
            OS.Windows => "windows",
            OS.MacOS => "macos",
            OS.FreeBSD => "freebsd",
            OS.OpenBSD => "openbsd",
            _ => "dragonfly",
        };
        return $"{arch}-{os}{AbiSuffix(platform.Abi)}";
    }

    /// <summary>The ABI part of a zig or clang triple, with its dash; none for <see cref="Abi.None"/>.</summary>
    internal static string AbiSuffix(Abi abi) =>
        abi == Abi.Gnu || abi == Abi.Mingw ? "-gnu"
        : abi == Abi.Musl ? "-musl"
        : abi == Abi.Msvc ? "-msvc"
        : "";

    private static string OptimizationName(ZigOptimization optimization) => optimization.ToString();

    /// <summary>The file a Zig target makes, and what it tells dependents.</summary>
    private (string Output, Action? After) ZigOutput(
        ProjectTarget target, ZigCompiledSettings settings, TargetProducts products, string directory, List<string> command)
    {
        if (target.Kind == TargetKind.StaticLibrary)
        {
            var library = $"{directory}/{StaticLibraryName(target.Label.Name)}";
            products.Library = library;
            return (library, null);
        }

        if (target.Kind != TargetKind.SharedLibrary)
        {
            var program = $"{directory}/{ExecutableName(target.Label.Name)}";
            products.Executable = program;
            return (program, null);
        }

        var version = ((ZigSharedLibrarySettings)settings).LibraryVersion;
        var (file, linkWith, soname) = SharedLibraryNames(directory, target.Label.Name, version);
        products.Library = linkWith;
        products.IsShared = true;
        if (soname is not null && Options.Platform.GetOS() != OS.Windows)
        {
            command.Add($"-fsoname={soname}");
        }

        if (IsMinGW)
        {
            command.Add($"-femit-implib={linkWith}");
        }

        return (file, SonameLinks(file, soname, target.Label.Name));
    }

    /// <summary>The switches of the settings: libc, stripping, LTO and the test filter.</summary>
    private static List<string> Switches(ZigCompiledSettings settings)
    {
        var switches = new List<string>();
        switches.AddRange(settings.LinkCStandardLibrary ? ["-lc"] : []);
        switches.AddRange(settings.StripSymbols ? ["-fstrip"] : []);
        switches.AddRange(settings.LinkTimeOptimization ? ["-flto"] : []);
        if (settings is ZigTestSettings test)
        {
            switches.AddRange(test.TestFilter is { } filter ? ["--test-filter", filter] : []);
            switches.Add("--test-no-exec");
        }

        return switches;
    }

    /// <summary>
    /// The root module and those it imports: per-module options come before the -M of the module they belong to,
    /// the root module first. Returns the files they read.
    /// </summary>
    private List<string> AddModules(
        ProjectTarget target, ZigCompiledSettings settings, ZigOptimization defaultOptimization, List<string> includeDirectories,
        List<string> command)
    {
        var inputs = new List<string>();
        command.AddRange(ModuleOptions(target, settings, settings.OptimizationMode ?? defaultOptimization, inputs, includeDirectories));
        var cSources = FilesOf(target, settings.CSources);
        AddCSources(command, settings, cSources);
        inputs.AddRange(cSources);
        var modules = ImportedModules(target);
        var names = ModuleNames(modules);
        command.AddRange(target.ZigImports.SelectMany(entry => new[] { "--dep", $"{entry.Key}={names[entry.Value]}" }));
        command.Add($"-Mroot={RootFile(target)}");
        foreach (var module in modules)
        {
            var moduleSettings = (ZigModuleSettings)module.Settings;
            command.AddRange(ModuleOptions(module, moduleSettings,
                moduleSettings.OptimizationMode ?? settings.OptimizationMode ?? defaultOptimization, inputs, []));
            command.AddRange(module.ZigImports.SelectMany(entry => new[] { "--dep", $"{entry.Key}={names[entry.Value]}" }));
            command.Add($"-M{names[module]}={RootFile(module)}");
        }

        return inputs;
    }

    private TargetProducts PlanZig(ProjectTarget target)
    {
        var products = new TargetProducts();
        if (target.Kind == TargetKind.Module)
        {
            // A module is compiled by what imports it; it makes nothing of its own.
            return products;
        }

        if (Options.Platform.Cpu.Settings.ZigTarget is null)
        {
            throw new ProjectException(
                $"{target.Place}: {target.Label} is Zig, and the CPU {Options.Platform.Cpu.Label} of {Options.Platform.Name()} " +
                "has no ZigTarget; set ZigTarget in its Cpu.Define");
        }

        var zig = Toolchains.Zig();
        // zig brings the libc of FreeBSD and OpenBSD, so it links for them on any host, but not DragonFly's: there it
        // compiles and archives, and links only with the Sysroot of a registered Zig toolchain.
        if (Options.Platform.GetOS() == OS.DragonFlyBSD && target.Kind != TargetKind.StaticLibrary && zig.Sysroot is null)
        {
            throw new ProjectException(
                $"{target.Place}: zig brings no libc for DragonFly BSD, so it cannot link {target.Label} for " +
                $"{Options.Platform.Name()}; Zig static libraries build for it, and programs build with a registered " +
                "Zig or CC toolchain whose Sysroot is a DragonFly system root");
        }

        var settings = (ZigCompiledSettings)target.Settings;
        var directory = Layout.PackageOut(target);
        var defaultOptimization = Options.Mode == BuildMode.Debug ? ZigOptimization.Debug : ZigOptimization.ReleaseSafe;
        var command = new List<string>(zig.Zig.Command)
        {
            target.Kind switch
            {
                TargetKind.Executable => "build-exe",
                TargetKind.Test => "test",
                _ => "build-lib",
            },
        };
        if (target.Kind == TargetKind.SharedLibrary)
        {
            command.Add("-dynamic");
        }

        command.AddRange(["--cache-dir", Layout.ZigCache]);
        if (zig.Sysroot is { } sysroot)
        {
            command.AddRange(["--sysroot", sysroot]);
        }

        var (output, after) = ZigOutput(target, settings, products, directory, command);
        command.Add($"-femit-bin={output}");
        var outputs = new List<string> { output };
        var emitHeader = settings switch
        {
            ZigStaticLibrarySettings library => library.EmitHeader,
            ZigSharedLibrarySettings library => library.EmitHeader,
            _ => null,
        };
        if (emitHeader is not null)
        {
            var header = $"{directory}/{FileSets.PathIn(emitHeader, target.PackageDirectory, target.PackageDirectory, target.Place, mustExist: false)}";
            command.Add($"-femit-h={header}");
            outputs.Add(header);
            products.PublicIncludes.Add(Path.GetDirectoryName(header)!.Replace('\\', '/'));
        }

        command.AddRange(Switches(settings));
        command.AddRange(settings.ZigCompilerOptions);
        command.AddRange(Options.ZigCompilerOptions);

        // The libraries this target links, and the headers of C-family ones for @cImport.
        // zig takes libraries as files and has no -Wl, so a library is linked as it is, AlwaysLink or not.
        var (arguments, libraryInputs, libraryActions, sharedDirectories) = LinkLibraries(target, directory, forZig: true);
        var includeDirectories = new List<string>();
        foreach (var dependency in Closure(target))
        {
            Add(includeDirectories, Plan(dependency).PublicIncludes);
        }

        command.AddRange(arguments);
        foreach (var shared in sharedDirectories)
        {
            command.AddRange(["-rpath", Options.Platform.GetOS() == OS.MacOS ? "@loader_path/" + Relative(directory, shared)
                : "$ORIGIN/" + Relative(directory, shared)]);
        }

        command.AddRange(settings.LinkerOptions);
        command.AddRange(Options.LinkerOptions);

        var inputs = AddModules(target, settings, defaultOptimization, includeDirectories, command);

        // zig keeps what it compiled in its cache: a forced run gets a cache of its own, so it compiles again.
        var cacheAt = command.IndexOf("--cache-dir") + 1;
        var action = new BuildAction
        {
            Kind = ActionKind.CompileAndLink,
            WithCompilerCache = WithCache(command, cacheAt),
            Description = $"{(target.Kind == TargetKind.Test ? "Building test" : "Compiling")} {target.Label}",
            Target = target.Label.ToString(),
            Command = command,
            Directory = Layout.MainRoot,
            Inputs = inputs.Concat(libraryInputs).Distinct(StringComparer.Ordinal).ToList(),
            Outputs = outputs,
            Environment = ActionEnvironment,
            After = after,
            MissingOutputHints = outputs.Skip(1).ToDictionary(header => header, _ =>
                "zig accepts -femit-h, and the zig compilers since 0.11 do not write the header; write it by hand and add it to Headers of a CC library",
                StringComparer.Ordinal),
        };
        action.Prerequisites.AddRange(libraryActions);
        foreach (var dependency in Closure(target))
        {
            action.Prerequisites.AddRange(Plan(dependency).HeaderActions);
        }

        products.Main = action;
        products.SharedLibraryDirectories.AddRange(sharedDirectories);
        if (emitHeader is not null)
        {
            products.HeaderActions.Add(action);
        }

        if (target.Kind == TargetKind.StaticLibrary)
        {
            products.LinkTail.AddRange(settings.LinkerOptions);
        }

        return products;
    }

    private static string Relative(string from, string to) =>
        Path.GetRelativePath(from, to).Replace('\\', '/') is var relative && relative == "." ? "" : relative;

    private string RootFile(ProjectTarget target) =>
        FileSets.PathIn(((ZigModuleSettings)target.Settings).RootSourceFile, target.PackageDirectory, Layout.MainRoot,
            target.Place, mustExist: true);

    /// <summary>The options of one module: optimization, target, PIC and include directories; adds its files to the inputs.</summary>
    private List<string> ModuleOptions(
        ProjectTarget target, ZigModuleSettings settings, ZigOptimization optimization, List<string> inputs,
        IReadOnlyList<string> includeDirectories)
    {
        // The target is always named, so the output is the same on every machine that builds it: zig's baseline CPU
        // of the platform, never the features of the processor that runs the build.
        var options = new List<string> { "-O", OptimizationName(optimization), "-target", ZigTriple(Options.Platform) };

        if (settings is ZigCompiledSettings { PositionIndependentCode: true })
        {
            options.Add("-fPIC");
        }

        options.AddRange(includeDirectories.Select(include => "-I" + include));
        var root = RootFile(target);
        inputs.Add(root);
        inputs.AddRange(FilesOf(target, ZigSourcesOf(target, settings)));
        return options;
    }

    /// <summary>The sources of a Zig target that names none: every .zig file below the directory of its root file.</summary>
    internal static Files DefaultZigSources(ZigModuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var directory = (Path.GetDirectoryName(settings.RootSourceFile) ?? "").Replace('\\', '/');
        return new Glob(directory.Length == 0 ? "**/*.zig" : $"{directory}/**/*.zig");
    }

    // The sources a Zig target names, or without any, every .zig file below the directory of its root file.
    private Files ZigSourcesOf(ProjectTarget target, ZigModuleSettings settings)
    {
        if (settings.Sources.Items.Count > 0)
        {
            return settings.Sources;
        }

        if (!_defaultZigSources.TryGetValue(target, out var files))
        {
            _defaultZigSources[target] = files = DefaultZigSources(settings);
        }

        return files;
    }

    private void AddCSources(List<string> command, ZigCompiledSettings settings, IReadOnlyList<string> cSources)
    {
        foreach (var cxx in new[] { false, true })
        {
            var files = cSources.Where(file => LanguageOf(file) is { } language &&
                (language is SourceLanguage.Cpp) == cxx && language != SourceLanguage.Header).ToList();
            if (files.Count == 0)
            {
                continue;
            }

            command.Add("-cflags");
            command.AddRange(ModeFlags().Where(flag => flag != "-O2"));
            command.AddRange(settings.CompilerOptions);
            command.AddRange(cxx ? settings.CppCompilerOptions : settings.CCompilerOptions);
            command.AddRange(Options.CompilerOptions);
            command.AddRange(cxx ? Options.CppCompilerOptions : Options.CCompilerOptions);
            command.Add("--");
            command.AddRange(files);
        }
    }

    /// <summary>Every Zig module <paramref name="target"/> imports, near or far, each once and in a fixed order.</summary>
    private static List<ProjectTarget> ImportedModules(ProjectTarget target)
    {
        var order = new List<ProjectTarget>();
        var seen = new HashSet<ProjectTarget>();
        Visit(target);
        return order;

        void Visit(ProjectTarget from)
        {
            foreach (var module in from.ZigImports.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value))
            {
                if (seen.Add(module))
                {
                    order.Add(module);
                    Visit(module);
                }
            }
        }
    }

    /// <summary>The names the modules have on zig's command line: their target names, made unique when two clash.</summary>
    private static Dictionary<ProjectTarget, string> ModuleNames(List<ProjectTarget> modules)
    {
        var names = new Dictionary<ProjectTarget, string>();
        var clashing = modules.GroupBy(module => module.Label.Name, StringComparer.Ordinal).Where(group => group.Count() > 1)
            .SelectMany(group => group).ToHashSet();
        foreach (var module in modules)
        {
            names[module] = clashing.Contains(module) ? Sanitized(module.Label.ToString().TrimStart('/', '@')) : module.Label.Name;
            if (names[module] == "root")
            {
                names[module] = "root_" + Sanitized(module.Label.Package.Path);
            }
        }

        return names;
    }

    // Of its own, so that it holds the command only: an action the daemon keeps must not keep the module with it.
    private static Func<string, IReadOnlyList<string>> WithCache(List<string> command, int cacheAt) => fresh =>
    {
        var forced = command.ToList();
        forced[cacheAt] = fresh;
        return forced;
    };
}
