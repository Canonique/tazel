// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Canonique.Tazel.Portal.RegistryProtocol;

namespace Canonique.Tazel.Project;

/// <summary>What a module needs to be pushed, and not to be built.</summary>
internal static class PushChecks
{
    /// <summary>Everything that is missing or wrong in <c>MODULE.csx</c>, so that it is put right at once.</summary>
    /// <param name="module">The module.</param>
    /// <param name="files">The files that go into its archive.</param>
    public static IReadOnlyList<string> Problems(LoadedModule module, IReadOnlyCollection<string> files)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(files);
        var definition = module.Info.Definition;
        var problems = new List<string>();
        Add(module.Globals.moduleArchive?.Settings.Push != true,
            "it is not meant to be pushed: write moduleArchive = ModuleArchive.Define(new() { Push = true });");
        Add(!IsGroup(definition.Group), $"the Group '{definition.Group}' has to be a reverse domain name in lower case, such as com.example");
        Add(string.IsNullOrWhiteSpace(definition.Description), "Description is missing: one sentence about the module");
        Add(!definition.Authors.Any(author => !string.IsNullOrWhiteSpace(author)), "Authors is missing: at least one name");
        Add(string.IsNullOrWhiteSpace(definition.License) && string.IsNullOrWhiteSpace(definition.LicenseFile),
            "License or LicenseFile is missing: an SPDX expression such as MIT, or the file of a license that SPDX does not list");
        AddFile("LicenseFile", definition.LicenseFile);
        AddFile("Readme", definition.Readme);
        AddAddress("Homepage", definition.Homepage);
        AddAddress("GitRepository", definition.GitRepository);
        foreach (var local in (module.Globals.dependencies?.Items ?? []).Select(dependency => dependency.Local).OfType<Dsl.Module.Prelude.LocalModuleSettings>())
        {
            problems.Add($"it depends on the LocalModule {local.Name}, which nobody else has: push that one too, and take it with Module.From");
        }

        return problems;

        void Add(bool wrong, string problem)
        {
            if (wrong)
            {
                problems.Add(problem);
            }
        }

        void AddFile(string property, string? path) =>
            Add(!string.IsNullOrWhiteSpace(path) && !files.Contains(path, StringComparer.Ordinal), $"{property} is '{path}', which is no file of the archive");

        void AddAddress(string property, string? address) =>
            Add(address is not null && !IsPublicAddress(address), $"{property} is '{Shown(address)}' and has to be an https address without a name or password");
    }

    /// <summary>What does not stop a push, and is worth a look.</summary>
    public static IReadOnlyList<string> Warnings(LoadedModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var definition = module.Info.Definition;
        return string.IsNullOrWhiteSpace(definition.License) ? [] : RegistryProtocolValidation.CheckLicense(definition.License, definition.LicenseFile);
    }

    private static bool IsGroup(string group)
    {
        try
        {
            RegistryProtocolValidation.ValidateGroup(group);
            return true;
        }
        catch (RegistryProtocolException)
        {
            return false;
        }
    }

    private static bool IsPublicAddress(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;

    // A password that was written there is not said again.
    private static string? Shown(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0 ? address!.Replace(uri.UserInfo + "@", "***@", StringComparison.Ordinal) : address;
}
