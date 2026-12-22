// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Canonique.Tazel.PluginApi;

namespace Canonique.Tazel.PluginHost;

/// <summary>A request the worker refuses to carry out; the message says why.</summary>
internal sealed class PluginRefusedException : Exception
{
    /// <summary>Why.</summary>
    public PluginRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Nothing to say.</summary>
    public PluginRefusedException()
    {
    }

    /// <summary>Why, and its cause.</summary>
    public PluginRefusedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>A plugin the worker loaded: its load context, its assemblies (the entry first) and its plugin class.</summary>
internal sealed class LoadedPlugin(LoadPluginRequest request, PluginLoadContext context, IReadOnlyList<Assembly> assemblies, Type entry)
{
    public LoadPluginRequest Request { get; } = request;

    public PluginLoadContext Context { get; } = context;

    public IReadOnlyList<Assembly> Assemblies { get; } = assemblies;

    /// <summary>The one public class of the entry assembly that implements <see cref="ITazelPlugin"/>.</summary>
    public Type Entry { get; } = entry;
}

/// <summary>
/// Loads a plugin: every file of its directory must be one Tazel named, with the SHA-256 Tazel gave, before any is
/// loaded, so what the worker runs is exactly what Tazel's trust policy admitted. The assemblies load into a
/// collectible context of their own; Canonique.Tazel.PluginApi and Canonique.Tazel.Dsl are the worker's, shared by
/// every plugin.
/// </summary>
internal static class PluginLoading
{
    /// <summary>The assemblies every plugin shares with the worker.</summary>
    public static readonly string[] Shared = ["Canonique.Tazel.PluginApi", "Canonique.Tazel.Dsl"];

    /// <summary>The most files a plugin may have.</summary>
    public const int MaxFiles = 100_000;

    public static LoadedPlugin Load(LoadPluginRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Path.IsPathFullyQualified(request.Directory) || !Directory.Exists(request.Directory))
        {
            throw new PluginRefusedException($"{request.PluginId}: '{request.Directory}' is not a directory");
        }

        if (request.Files.Count > MaxFiles)
        {
            throw new PluginRefusedException($"{request.PluginId} has more than {MaxFiles} files");
        }

        var root = Path.GetFullPath(request.Directory);
        var files = Verify(request, root);
        var entryPath = files.GetValueOrDefault(request.EntryAssembly);
        if (request.EntryAssembly.Contains('/', StringComparison.Ordinal) || entryPath is null)
        {
            throw new PluginRefusedException($"{request.PluginId}: its entry assembly {request.EntryAssembly} is not one of its files");
        }

        var managed = files.Where(file => !file.Key.Contains('/', StringComparison.Ordinal) &&
                file.Key.EndsWith(".dll", StringComparison.Ordinal) &&
                !Shared.Contains(Path.GetFileNameWithoutExtension(file.Key), StringComparer.Ordinal))
            .OrderBy(file => file.Key == request.EntryAssembly ? 0 : 1)
            .ThenBy(file => file.Key, StringComparer.Ordinal)
            .ToList();
        var context = new PluginLoadContext(request.PluginId, files);
        try
        {
            var assemblies = managed.Select(file => LoadAssembly(context, file.Value, request.PluginId)).ToList();
            RefuseOldApi(assemblies[0], request.PluginId);
            return new LoadedPlugin(request, context, assemblies, EntryType(assemblies[0], request.PluginId));
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    /// <summary>
    /// The files of the plugin by their path below its directory, each checked: inside the directory, a regular file
    /// and not a link, with the SHA-256 Tazel gave; and the directory holds nothing else.
    /// </summary>
    private static Dictionary<string, string> Verify(LoadPluginRequest request, string root)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in request.Files)
        {
            if (file.Path.Length == 0 || file.Path.Contains('\\', StringComparison.Ordinal) || Path.IsPathRooted(file.Path) ||
                file.Path.Split('/').Any(part => part is "" or "." or ".."))
            {
                throw new PluginRefusedException($"{request.PluginId}: '{file.Path}' is not a path below its directory");
            }

            var full = Path.GetFullPath(Path.Combine(root, file.Path));
            if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new PluginRefusedException($"{request.PluginId}: '{file.Path}' is outside its directory");
            }

            var info = new FileInfo(full);
            if (!info.Exists || info.LinkTarget is not null || AnyLinkBetween(root, full))
            {
                throw new PluginRefusedException($"{request.PluginId}: {file.Path} is not a file of it");
            }

            using (var stream = File.OpenRead(full))
            {
                var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
                if (!string.Equals(actual, file.Sha256, StringComparison.Ordinal))
                {
                    throw new PluginRefusedException(
                        $"{request.PluginId}: {file.Path} has the SHA-256 {actual}, and Tazel admitted {file.Sha256}");
                }
            }

            if (!files.TryAdd(file.Path, full))
            {
                throw new PluginRefusedException($"{request.PluginId}: {file.Path} is named twice");
            }
        }

        foreach (var present in Directory.EnumerateFiles(root, "*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None, ReturnSpecialDirectories = false,
                 }))
        {
            var relative = Path.GetRelativePath(root, present).Replace(Path.DirectorySeparatorChar, '/');
            if (!files.ContainsKey(relative))
            {
                throw new PluginRefusedException($"{request.PluginId}: its directory holds {relative}, which Tazel did not admit");
            }
        }

        return files;
    }

    private static bool AnyLinkBetween(string root, string full)
    {
        for (var directory = Path.GetDirectoryName(full); directory is not null && directory.Length > root.TrimEnd(Path.DirectorySeparatorChar).Length;
             directory = Path.GetDirectoryName(directory))
        {
            if (new DirectoryInfo(directory).LinkTarget is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static Assembly LoadAssembly(PluginLoadContext context, string file, string plugin)
    {
        try
        {
            return context.LoadFromAssemblyPath(file);
        }
        catch (BadImageFormatException error)
        {
            throw new PluginRefusedException($"{plugin}: {Path.GetFileName(file)} is not a .NET assembly: {error.Message}", error);
        }
        catch (FileLoadException error)
        {
            throw new PluginRefusedException($"{plugin}: {Path.GetFileName(file)} cannot be loaded: {error.Message}", error);
        }
    }

    // Compiled code cannot be renamed as a project file is, so a plugin of the packages before 0.8.0 needs a new build.
    private static void RefuseOldApi(Assembly entry, string plugin)
    {
        if (entry.GetReferencedAssemblies().Any(name => name.Name?.StartsWith("Progmasoft.Tazel.", StringComparison.Ordinal) == true))
        {
            throw new PluginRefusedException(
                $"{plugin} is built for Tazel 0.7 or earlier, against Progmasoft.Tazel.PluginApi; it needs a build with " +
                "Canonique.Tazel.PluginSdk, which took its place in 0.8.0");
        }
    }

    private static Type EntryType(Assembly entry, string plugin)
    {
        Type[] types;
        try
        {
            types = entry.GetExportedTypes();
        }
        catch (Exception error) when (error is ReflectionTypeLoadException or FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw new PluginRefusedException($"the plugin {plugin} cannot be loaded: {error.Message}", error);
        }

        var candidates = types.Where(type => typeof(ITazelPlugin).IsAssignableFrom(type) && type is { IsClass: true, IsAbstract: false })
            .ToList();
        if (candidates.Count != 1)
        {
            throw new PluginRefusedException(
                $"the entry assembly of {plugin} has {candidates.Count} public classes that implement ITazelPlugin; it needs one");
        }

        return candidates[0].GetConstructor(Type.EmptyTypes) is null
            ? throw new PluginRefusedException($"{candidates[0].FullName} of {plugin} has no public constructor without parameters")
            : candidates[0];
    }
}

/// <summary>
/// The load context of one plugin: its own managed assemblies from the top of its directory, its native libraries from
/// <c>runtimes/&lt;rid&gt;/native/</c> for this machine, and the shared assemblies from the worker. It is collectible,
/// so the worker can unload it; the worker's end releases whatever a native library holds.
/// </summary>
internal sealed class PluginLoadContext(string name, IReadOnlyDictionary<string, string> files) : AssemblyLoadContext(name, isCollectible: true)
{
    /// <summary>The runtime identifiers whose native libraries this machine runs, the most specific first.</summary>
    public static IReadOnlyList<string> RuntimeIdentifiers { get; } = ComputeRuntimeIdentifiers();

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is null || PluginLoading.Shared.Contains(assemblyName.Name, StringComparer.Ordinal))
        {
            return null;
        }

        return files.TryGetValue(assemblyName.Name + ".dll", out var file) ? LoadFromAssemblyPath(file) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        ArgumentNullException.ThrowIfNull(unmanagedDllName);
        var names = new[] { unmanagedDllName, $"lib{unmanagedDllName}.so", $"{unmanagedDllName}.so", $"lib{unmanagedDllName}.dylib", $"{unmanagedDllName}.dll" };
        foreach (var rid in RuntimeIdentifiers)
        {
            foreach (var candidate in names)
            {
                if (files.TryGetValue($"runtimes/{rid}/native/{candidate}", out var file))
                {
                    return LoadUnmanagedDllFromPath(file);
                }
            }
        }

        return IntPtr.Zero;
    }

    private static List<string> ComputeRuntimeIdentifiers() =>
        ComputeRuntimeIdentifiers(
            RuntimeInformation.ProcessArchitecture,
            RuntimeInformation.RuntimeIdentifier,
            RuntimeInformation.OSDescription,
            OperatingSystem.IsWindows(),
            OperatingSystem.IsMacOS(),
            OperatingSystem.IsFreeBSD(),
            OperatingSystem.IsLinux());

    internal static List<string> ComputeRuntimeIdentifiers(
        Architecture architecture,
        string runtimeIdentifier,
        string osDescription,
        bool isWindows,
        bool isMacOS,
        bool isFreeBSD,
        bool isLinux)
    {
        var arch = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            var other => other.ToString().ToLowerInvariant(),
        };
        var musl = isLinux && runtimeIdentifier.Contains("musl", StringComparison.Ordinal);
        var os = isWindows ? "win"
            : isMacOS ? "osx"
            : isFreeBSD ? "freebsd"
            : musl ? "linux-musl"
            : isLinux ? "linux"
            : osDescription.Split(' ')[0].ToLowerInvariant();
        // A musl machine never takes glibc libraries, nor the reverse: the portable fallback keeps the C library.
        return new[] { runtimeIdentifier, $"{os}-{arch}" }.Distinct(StringComparer.Ordinal).ToList();
    }
}
