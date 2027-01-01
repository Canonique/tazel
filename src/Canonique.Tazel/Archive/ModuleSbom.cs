// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Canonique.Tazel.Portal.RegistryProtocol;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Archive;

/// <summary>
/// The CycloneDX 1.6 SBOM of a module that is pushed: the module, the commit it is made of, and the modules that its
/// <c>MODULE.csx</c> asks for. Which versions those become belongs to whoever depends on it.
/// </summary>
internal static class ModuleSbom
{
    /// <summary>Renders the SBOM, the same bytes for the same module.</summary>
    /// <param name="module">The module.</param>
    /// <param name="archive">The archive.</param>
    /// <param name="revision">The commit, or null when a file of the archive is in none.</param>
    /// <param name="dependencies">What the module depends on.</param>
    /// <param name="tazelVersion">The version of this Tazel.</param>
    public static string Render(
        LoadedModule module, RegistryFileEntry archive, string? revision, IReadOnlyList<RegistryDependency> dependencies, Version tazelVersion)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(tazelVersion);
        var definition = module.Info.Definition;
        var version = module.Info.Version.ToNormalizedString();
        var self = Reference(module.Info.Group, module.Info.Name, version);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("bomFormat", "CycloneDX");
            writer.WriteString("specVersion", "1.6");
            writer.WriteNumber("version", 1);

            writer.WriteStartObject("metadata");
            writer.WriteStartObject("tools");
            writer.WriteStartArray("components");
            writer.WriteStartObject();
            writer.WriteString("type", "application");
            writer.WriteString("group", "Canonique");
            writer.WriteString("name", "tazel");
            writer.WriteString("version", tazelVersion.ToString(3));
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WriteStartObject("component");
            WriteIdentity(writer, self, module.Info.Group, module.Info.Name, version);
            writer.WriteString("description", definition.Description);
            writer.WriteStartArray("hashes");
            writer.WriteStartObject();
            writer.WriteString("alg", "SHA-256");
            writer.WriteString("content", archive.Sha256);
            writer.WriteEndObject();
            writer.WriteEndArray();
            WriteLicense(writer, definition.License);
            WriteAddresses(writer, definition.Homepage, definition.GitRepository, revision);
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteStartArray("components");
            foreach (var dependency in dependencies)
            {
                writer.WriteStartObject();
                WriteIdentity(writer, Reference(dependency.Group, dependency.Name, dependency.Version), dependency.Group, dependency.Name, dependency.Version);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("dependencies");
            writer.WriteStartObject();
            writer.WriteString("ref", self);
            writer.WriteStartArray("dependsOn");
            foreach (var dependency in dependencies)
            {
                writer.WriteStringValue(Reference(dependency.Group, dependency.Name, dependency.Version));
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static string Reference(string group, string name, string version) => $"{group}:{name}@{version}";

    private static void WriteIdentity(Utf8JsonWriter writer, string reference, string group, string name, string version)
    {
        writer.WriteString("type", "library");
        writer.WriteString("bom-ref", reference);
        writer.WriteString("group", group);
        writer.WriteString("name", name);
        writer.WriteString("version", version);
    }

    // CycloneDX takes an expression of SPDX only, so a license of one's own is a name.
    private static void WriteLicense(Utf8JsonWriter writer, string? license)
    {
        if (string.IsNullOrWhiteSpace(license))
        {
            return;
        }

        writer.WriteStartArray("licenses");
        writer.WriteStartObject();
        if (SpdxLicenses.IsListed(license))
        {
            writer.WriteString("expression", license);
        }
        else
        {
            writer.WriteStartObject("license");
            writer.WriteString("name", license);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    private static void WriteAddresses(Utf8JsonWriter writer, string? homepage, string? gitRepository, string? revision)
    {
        writer.WriteStartArray("externalReferences");
        Write("website", homepage, null);
        Write("vcs", gitRepository, revision is null ? null : $"commit {revision}");
        writer.WriteEndArray();

        void Write(string type, string? address, string? comment)
        {
            if (address is null)
            {
                return;
            }

            writer.WriteStartObject();
            writer.WriteString("type", type);
            writer.WriteString("url", address);
            if (comment is not null)
            {
                writer.WriteString("comment", comment);
            }

            writer.WriteEndObject();
        }
    }
}
