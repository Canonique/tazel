// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Google.Protobuf;

namespace Canonique.Tazel.Cli;

/// <summary>
/// <c>tazel machine-readable cli</c>: every command, option and value of the command line, from the model that
/// <c>tazel help</c> and the parser use, as the message <c>tazel.cli.v1.Cli</c> of <c>Protos/tazel/cli/v1/cli.proto</c>,
/// in protobuf or in its JSON mapping.
/// </summary>
internal static class MachineReadable
{
    /// <summary>The <c>schema</c> field: 1 for this version of <c>cli.proto</c>.</summary>
    public const uint Schema = 1;

    /// <summary>One command of the description.</summary>
    internal sealed record CommandEntry(string Name, string Summary, IReadOnlyList<string> Options);

    /// <summary>One option of the description.</summary>
    internal sealed record OptionEntry(
        string Name, OptionKind Kind, IReadOnlyList<string> Values, IReadOnlyList<string> Commands, IReadOnlyList<string> DeprecatedNames);

    /// <summary>The commands, as <c>tazel help</c> lists them, each with the options it takes.</summary>
    public static IReadOnlyList<CommandEntry> CommandEntries() =>
        CommandLine.Commands.Select(command => new CommandEntry(
                command,
                Help.SummaryOf(command) ?? "",
                CommandLine.OptionSpecs.Where(option => option.Scope.Length == 0 || option.Scope.Contains(command, StringComparer.Ordinal))
                    .Select(option => option.Long).ToList()))
            .ToList();

    /// <summary>Every option of the command line.</summary>
    public static IReadOnlyList<OptionEntry> OptionEntries() =>
        CommandLine.OptionSpecs.Select(option => new OptionEntry(
                option.Long,
                option.Kind,
                option.Values ?? [],
                option.Scope,
                CommandLine.RenamedOptions.Where(entry => entry.Value == option.Long).Select(entry => entry.Key).Order(StringComparer.Ordinal).ToList()))
            .ToList();

    private static string KindName(OptionKind kind) => kind switch
    {
        OptionKind.Flag => "KIND_FLAG",
        OptionKind.Value => "KIND_VALUE",
        OptionKind.List => "KIND_LIST",
        _ => "KIND_LIST_ALWAYS",
    };

    private static int KindNumber(OptionKind kind) => kind switch
    {
        OptionKind.Flag => 1,
        OptionKind.Value => 2,
        OptionKind.List => 3,
        _ => 4,
    };

    /// <summary>The description as the JSON mapping of proto3: lowerCamelCase names, enums by name, empty fields left out.</summary>
    public static string Json(string tazelVersion)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteNumber("schema", Schema);
            json.WriteString("tazelVersion", tazelVersion);
            json.WriteStartArray("commands");
            foreach (var command in CommandEntries())
            {
                json.WriteStartObject();
                json.WriteString("name", command.Name);
                if (command.Summary.Length > 0)
                {
                    json.WriteString("summary", command.Summary);
                }

                Strings(json, "options", command.Options);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("options");
            foreach (var option in OptionEntries())
            {
                json.WriteStartObject();
                json.WriteString("name", option.Name);
                json.WriteString("kind", KindName(option.Kind));
                Strings(json, "values", option.Values);
                Strings(json, "commands", option.Commands);
                Strings(json, "deprecatedNames", option.DeprecatedNames);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static void Strings(Utf8JsonWriter json, string name, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        json.WriteStartArray(name);
        foreach (var value in values)
        {
            json.WriteStringValue(value);
        }

        json.WriteEndArray();
    }

    /// <summary>The description as one binary <c>tazel.cli.v1.Cli</c> message.</summary>
    public static byte[] Proto(string tazelVersion)
    {
        using var cli = new MemoryStream();
        using var output = new CodedOutputStream(cli, leaveOpen: true);
        output.WriteTag(1, WireFormat.WireType.Varint);
        output.WriteUInt32(Schema);
        WriteString(output, 2, tazelVersion);
        foreach (var command in CommandEntries())
        {
            WriteMessage(output, 3, message =>
            {
                WriteString(message, 1, command.Name);
                WriteString(message, 2, command.Summary);
                foreach (var option in command.Options)
                {
                    WriteString(message, 3, option);
                }
            });
        }

        foreach (var option in OptionEntries())
        {
            WriteMessage(output, 4, message =>
            {
                WriteString(message, 1, option.Name);
                message.WriteTag(2, WireFormat.WireType.Varint);
                message.WriteEnum(KindNumber(option.Kind));
                foreach (var value in option.Values)
                {
                    WriteString(message, 3, value);
                }

                foreach (var command in option.Commands)
                {
                    WriteString(message, 4, command);
                }

                foreach (var name in option.DeprecatedNames)
                {
                    WriteString(message, 5, name);
                }
            });
        }

        output.Flush();
        return cli.ToArray();
    }

    // proto3 leaves an empty string out.
    private static void WriteString(CodedOutputStream output, int field, string value)
    {
        if (value.Length == 0)
        {
            return;
        }

        output.WriteTag(field, WireFormat.WireType.LengthDelimited);
        output.WriteString(value);
    }

    private static void WriteMessage(CodedOutputStream output, int field, Action<CodedOutputStream> write)
    {
        using var body = new MemoryStream();
        using var message = new CodedOutputStream(body, leaveOpen: true);
        write(message);
        message.Flush();
        output.WriteTag(field, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(ByteString.CopyFrom(body.ToArray()));
    }
}
