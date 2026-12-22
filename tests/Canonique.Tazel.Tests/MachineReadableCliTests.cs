// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Google.Protobuf;
using Canonique.Tazel.Cli;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel machine-readable cli</c>.</summary>
public sealed class MachineReadableCliTests
{
    [Fact]
    public void TheCommandLineIsRead()
    {
        var proto = Assert.IsType<MachineReadableCliCommand>(CommandLine.Parse(["machine-readable", "cli"]));
        Assert.False(proto.Json);
        Assert.Null(proto.File);
        var json = Assert.IsType<MachineReadableCliCommand>(CommandLine.Parse(["machine-readable", "cli", "--format=json", "--output", "cli.json"]));
        Assert.True(json.Json);
        Assert.Equal("cli.json", json.File);

        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["machine-readable"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["machine-readable", "workspace"]));
        Assert.Contains("--format proto or json", Assert.Throws<CommandLineException>(() =>
            CommandLine.Parse(["machine-readable", "cli", "--format=markdown"])).Message, StringComparison.Ordinal);
        Assert.Contains("--format text or markdown", Assert.Throws<CommandLineException>(() =>
            CommandLine.Parse(["modules", "graph", "--format=json"])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheJsonDescribesEveryCommandAndOption()
    {
        using var module = new TemporaryModule();
        var (status, output) = await module.TazelAsync(".", "machine-readable", "cli", "--format=json", "--output=cli.json");
        Assert.True(status == 0, output);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(module.Root, "cli.json")));
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        Assert.Equal(Commands.TazelVersion.ToString(3), root.GetProperty("tazelVersion").GetString());

        var commands = root.GetProperty("commands").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);
        Assert.Equal(CommandLine.Commands.Count, commands.Count);
        Assert.Equal("builds the targets of the labels", commands["build"].GetProperty("summary").GetString());
        var testOptions = commands["test"].GetProperty("options").EnumerateArray().Select(o => o.GetString()).ToList();
        Assert.Contains("runs-per-test", testOptions);
        Assert.Contains("color", testOptions);
        Assert.DoesNotContain("expunge", testOptions);

        var options = root.GetProperty("options").EnumerateArray().ToDictionary(o => o.GetProperty("name").GetString()!);
        Assert.Equal("KIND_FLAG", options["keep-going"].GetProperty("kind").GetString());
        Assert.Equal("KIND_LIST_ALWAYS", options["dotnet-settings"].GetProperty("kind").GetString());
        Assert.Equal(["always", "auto", "never"], options["color"].GetProperty("values").EnumerateArray().Select(v => v.GetString()));
        Assert.False(options["color"].TryGetProperty("commands", out _));
        Assert.Equal(["no-cache"], options["nocache"].GetProperty("deprecatedNames").EnumerateArray().Select(v => v.GetString()));
    }

    [Fact]
    public async Task TheProtobufIsTheSameMessage()
    {
        using var module = new TemporaryModule();
        var (status, output) = await module.TazelAsync(".", "machine-readable", "cli", "--output", "cli.pb");
        Assert.True(status == 0, output);
        var bytes = File.ReadAllBytes(Path.Combine(module.Root, "cli.pb"));

        // Read it field by field, as any proto3 reader of cli.proto would.
        var input = new CodedInputStream(bytes);
        uint schema = 0;
        string? version = null;
        var commands = new List<(string Name, List<string> Options)>();
        var options = new Dictionary<string, (int Kind, List<string> Deprecated)>();
        for (var tag = input.ReadTag(); tag != 0; tag = input.ReadTag())
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1:
                    schema = input.ReadUInt32();
                    break;
                case 2:
                    version = input.ReadString();
                    break;
                case 3:
                    commands.Add(ReadCommand(new CodedInputStream(input.ReadBytes().ToByteArray())));
                    break;
                default:
                    var (name, kind, deprecated) = ReadOption(new CodedInputStream(input.ReadBytes().ToByteArray()));
                    options[name] = (kind, deprecated);
                    break;
            }
        }

        Assert.Equal(1u, schema);
        Assert.Equal(Commands.TazelVersion.ToString(3), version);
        Assert.Equal(CommandLine.Commands, commands.Select(c => c.Name));
        Assert.Contains("nooptions", commands.Single(c => c.Name == "clean").Options);
        Assert.Equal(1, options["keep-going"].Kind);
        Assert.Equal(2, options["jobs"].Kind);
        Assert.Equal(["remote-download"], options["remote-download-outputs"].Deprecated);
    }

    private static (string Name, List<string> Options) ReadCommand(CodedInputStream input)
    {
        var (name, options) = ("", new List<string>());
        for (var tag = input.ReadTag(); tag != 0; tag = input.ReadTag())
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1:
                    name = input.ReadString();
                    break;
                case 3:
                    options.Add(input.ReadString());
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        return (name, options);
    }

    private static (string Name, int Kind, List<string> Deprecated) ReadOption(CodedInputStream input)
    {
        var (name, kind, deprecated) = ("", 0, new List<string>());
        for (var tag = input.ReadTag(); tag != 0; tag = input.ReadTag())
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1:
                    name = input.ReadString();
                    break;
                case 2:
                    kind = input.ReadEnum();
                    break;
                case 5:
                    deprecated.Add(input.ReadString());
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        return (name, kind, deprecated);
    }
}
