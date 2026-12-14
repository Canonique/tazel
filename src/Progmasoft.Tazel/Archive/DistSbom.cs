// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Progmasoft.Tazel.Archive;

/// <summary>One component recorded in a <c>tazel dist</c> CycloneDX 1.6 SBOM.</summary>
internal sealed record DistSbomComponent(
    string Type,
    string? Group,
    string Name,
    string Version,
    string? License,
    string? Sha256,
    string? Purl);

/// <summary>One build toolchain recorded in the CycloneDX 1.6 <c>formulation</c> section.</summary>
internal sealed record DistSbomToolchain(string Name, string Version, string? Path);

/// <summary>Input data for generating a CycloneDX 1.6 JSON SBOM alongside a <c>tazel dist</c> archive.</summary>
internal sealed record DistSbomInput(
    string ArtifactName,
    string Group,
    string Version,
    string ArchiveFileName,
    string ArchiveSha256,
    string Platform,
    string Mode,
    string? License,
    string TazelVersion,
    bool MissingLicenseTextAllowed,
    IReadOnlyList<DistSbomComponent> Components,
    IReadOnlyList<DistSbomToolchain> Toolchains);

/// <summary>Writes deterministic CycloneDX 1.6 JSON SBOMs for <c>tazel dist</c> artifacts.</summary>
internal static class DistSbom
{
    /// <summary>Renders <paramref name="input"/> as deterministic, indented CycloneDX 1.6 JSON.</summary>
    public static string Render(DistSbomInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("bomFormat", "CycloneDX");
            writer.WriteString("specVersion", "1.6");
            writer.WriteNumber("version", 1);

            writer.WritePropertyName("metadata");
            writer.WriteStartObject();
            WriteTool(writer, input.TazelVersion);
            WriteMainComponent(writer, input);
            writer.WriteEndObject();

            writer.WritePropertyName("components");
            writer.WriteStartArray();
            foreach (var component in input.Components)
            {
                WriteComponent(writer, component);
            }

            writer.WriteEndArray();

            if (input.Toolchains.Count > 0)
            {
                WriteFormulation(writer, input.Toolchains);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static void WriteTool(Utf8JsonWriter writer, string tazelVersion)
    {
        writer.WritePropertyName("tools");
        writer.WriteStartObject();
        writer.WritePropertyName("components");
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("type", "application");
        writer.WriteString("group", "Progmasoft");
        writer.WriteString("name", "tazel");
        writer.WriteString("version", tazelVersion);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteMainComponent(Utf8JsonWriter writer, DistSbomInput input)
    {
        writer.WritePropertyName("component");
        writer.WriteStartObject();
        writer.WriteString("type", "application");
        writer.WriteString("group", input.Group);
        writer.WriteString("name", input.ArtifactName);
        writer.WriteString("version", input.Version);
        writer.WriteString("purl", $"pkg:generic/{input.Group}/{input.ArtifactName}@{input.Version}");
        WriteHash(writer, input.ArchiveSha256);
        WriteLicense(writer, input.License);

        writer.WritePropertyName("properties");
        writer.WriteStartArray();
        WriteProperty(writer, "tazel:archive", input.ArchiveFileName);
        WriteProperty(writer, "tazel:platform", input.Platform);
        WriteProperty(writer, "tazel:mode", input.Mode);
        if (input.MissingLicenseTextAllowed)
        {
            WriteProperty(writer, "tazel:missing-license-text", "true");
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteComponent(Utf8JsonWriter writer, DistSbomComponent component)
    {
        writer.WriteStartObject();
        writer.WriteString("type", component.Type);
        if (!string.IsNullOrEmpty(component.Group))
        {
            writer.WriteString("group", component.Group);
        }

        writer.WriteString("name", component.Name);
        writer.WriteString("version", component.Version);
        if (!string.IsNullOrEmpty(component.Purl))
        {
            writer.WriteString("purl", component.Purl);
        }

        if (!string.IsNullOrEmpty(component.Sha256))
        {
            WriteHash(writer, component.Sha256);
        }

        WriteLicense(writer, component.License);
        writer.WriteEndObject();
    }

    private static void WriteFormulation(Utf8JsonWriter writer, IReadOnlyList<DistSbomToolchain> toolchains)
    {
        writer.WritePropertyName("formulation");
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("bom-ref", "tazel-toolchains");
        writer.WritePropertyName("components");
        writer.WriteStartArray();
        foreach (var toolchain in toolchains)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "application");
            writer.WriteString("name", toolchain.Name);
            writer.WriteString("version", toolchain.Version);
            if (!string.IsNullOrEmpty(toolchain.Path))
            {
                writer.WritePropertyName("properties");
                writer.WriteStartArray();
                WriteProperty(writer, "tazel:tool-path", toolchain.Path);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    private static void WriteHash(Utf8JsonWriter writer, string sha256)
    {
        writer.WritePropertyName("hashes");
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("alg", "SHA-256");
        writer.WriteString("content", sha256);
        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    private static void WriteLicense(Utf8JsonWriter writer, string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return;
        }

        writer.WritePropertyName("licenses");
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("expression", expression);
        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    private static void WriteProperty(Utf8JsonWriter writer, string name, string value)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("value", value);
        writer.WriteEndObject();
    }
}
