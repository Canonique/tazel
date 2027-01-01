// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Build.Prelude;

namespace Canonique.Tazel.PluginHost;

/// <summary>
/// The kinds of message between Tazel and <c>tazel-plugin-host</c>. Below 64 Tazel sends; from 64 the worker sends.
/// A message of any other kind, or of a kind the receiver does not expect in its state, ends the connection.
/// </summary>
internal enum PluginHostMessageKind : byte
{
    /// <summary>Tazel: the protocols it speaks and its plugin API; <see cref="HelloMessage"/>.</summary>
    Hello = 1,

    /// <summary>Tazel: load a plugin; <see cref="LoadPluginRequest"/>.</summary>
    LoadPlugin = 2,

    /// <summary>Tazel: apply a loaded plugin; <see cref="ApplyPluginRequest"/>.</summary>
    ApplyPlugin = 3,

    /// <summary>Tazel: run a compiled project file; <see cref="EvaluateRequest"/>.</summary>
    Evaluate = 4,

    /// <summary>Tazel: run a build step a project file declared; <see cref="RunStepRequest"/>.</summary>
    RunStep = 5,

    /// <summary>Tazel: what a program a step asked for did; <see cref="ProgramReply"/>.</summary>
    ProgramResult = 6,

    /// <summary>Tazel: where a program a step looked for is; <see cref="FindProgramReply"/>.</summary>
    FindProgramResult = 7,

    /// <summary>Tazel: a value of tazel_envs.txt a project file asked for; <see cref="EnvironmentValueReply"/>.</summary>
    EnvironmentValueResult = 8,

    /// <summary>Tazel: stop the request whose id the message carries.</summary>
    Cancel = 9,

    /// <summary>Tazel: unload everything and end.</summary>
    Shutdown = 10,

    /// <summary>Worker: the protocol it chose; <see cref="WelcomeMessage"/>.</summary>
    Welcome = 64,

    /// <summary>Worker: the plugin is loaded.</summary>
    Loaded = 65,

    /// <summary>Worker: the plugin was applied; <see cref="AppliedReply"/>.</summary>
    Applied = 66,

    /// <summary>Worker: what a project file declared; <see cref="EvaluatedReply"/>.</summary>
    Evaluated = 67,

    /// <summary>Worker: a step ended; <see cref="StepDoneReply"/>.</summary>
    StepDone = 68,

    /// <summary>Worker: a status line of a plugin being applied.</summary>
    Status = 69,

    /// <summary>Worker: a line a step logged.</summary>
    Log = 70,

    /// <summary>Worker: a step asks Tazel to run a program; <see cref="ProgramRequest"/>.</summary>
    RunProgram = 71,

    /// <summary>Worker: a step asks Tazel where a program is; <see cref="FindProgramRequest"/>.</summary>
    FindProgram = 72,

    /// <summary>Worker: a project file asks for a value of tazel_envs.txt; <see cref="EnvironmentValueRequest"/>.</summary>
    GetEnvironmentValue = 73,

    /// <summary>Worker: a request failed; <see cref="FailedReply"/>.</summary>
    Failed = 74,
}

/// <summary>Which project file a compiled image is.</summary>
internal enum ScriptKind
{
    /// <summary>A MODULE.csx; its result is the module's globals.</summary>
    Module = 0,

    /// <summary>A BUILD.csx; its result is what it declared.</summary>
    Build = 1,
}

/// <summary>Why a request failed.</summary>
internal enum FailureKind
{
    /// <summary>The plugin or project file said what is wrong (PluginException, DslException).</summary>
    Reported = 0,

    /// <summary>The code threw something else.</summary>
    Threw = 1,

    /// <summary>The request cannot be carried out, such as a plugin whose files do not match.</summary>
    Refused = 2,

    /// <summary>The request was canceled.</summary>
    Canceled = 3,

    /// <summary>The command line gives a build setting a value it does not take (BuildSettingCliException).</summary>
    CommandLine = 4,
}

/// <summary>How a step ended.</summary>
internal enum StepOutcome
{
    /// <summary>It did its work.</summary>
    Succeeded = 0,

    /// <summary>It reported a failure with a PluginException.</summary>
    Reported = 1,

    /// <summary>It threw something else.</summary>
    Threw = 2,

    /// <summary>It was canceled.</summary>
    Canceled = 3,
}

/// <summary>A message: its kind, the request it belongs to, and the rest of its payload.</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Id">The request: Tazel numbers its requests from 1; a request of the worker has the top bit set.</param>
/// <param name="Body">The payload after the id.</param>
internal readonly record struct PluginHostMessage(PluginHostMessageKind Kind, uint Id, byte[] Body);

/// <summary>Tazel's first message.</summary>
internal sealed record HelloMessage(int MinProtocol, int MaxProtocol, string PluginApi, string Schema);

/// <summary>The worker's answer to <see cref="HelloMessage"/>.</summary>
internal sealed record WelcomeMessage(int Protocol, string PluginApi, string Schema, string WorkerVersion);

/// <summary>A file of a plugin and its SHA-256, which the worker checks before it loads anything.</summary>
internal sealed record PluginFile(string Path, string Sha256);

/// <summary>Loads a plugin from its unpacked directory.</summary>
internal sealed record LoadPluginRequest(
    string PluginId, string Group, string Name, string Version, string Directory, string EntryAssembly, IReadOnlyList<PluginFile> Files);

/// <summary>Applies a loaded plugin for one build of a module.</summary>
internal sealed record ApplyPluginRequest(string PluginId, string Platform, int Mode, string ModuleRoot);

/// <summary>The imports a plugin asked for when it was applied.</summary>
internal sealed record AppliedReply(IReadOnlyList<string> Imports);

/// <summary>
/// A build setting Tazel knows when it sends a project file, with its value as
/// <see cref="BuildSettingsRegistry.ToTexts"/> writes it.
/// </summary>
internal sealed record KnownSetting(string Label, BuildSettingKind Kind, IReadOnlyList<string> Value, string Place);

/// <summary>
/// Runs a project file Tazel compiled, against the plugins named, with the build settings of the command line and those
/// declared so far.
/// </summary>
internal sealed record EvaluateRequest(
    ScriptKind Kind, string ShownPath, string PackagePath, byte[] Image, string Platform, int Mode,
    IReadOnlyList<string> PluginIds, IReadOnlyList<BuildSettingOverride>? Overrides = null,
    IReadOnlyList<KnownSetting>? Known = null, string? Repository = null);

/// <summary>A target a project file declared; <see cref="StepHandle"/> is non-zero for a step whose work stays in the worker.</summary>
internal sealed record DeclaredTarget(int Family, int Kind, string Name, int Line, uint StepHandle, byte[] Settings);

/// <summary>A toolchain a project file declared.</summary>
internal sealed record DeclaredToolchain(int Family, string Name, int Line, byte[] Settings);

/// <summary>A platform, CPU, constraint setting or constraint value a project file declared.</summary>
internal sealed record DeclaredDefinition(string Name, int Line, byte[] Value);

/// <summary>
/// A build setting a project file declared: what it wrote, never its value, which Tazel works out from its own command
/// line.
/// </summary>
internal sealed record DeclaredSetting(
    string Name, int Line, BuildSettingKind Kind, IReadOnlyList<string> Default, IReadOnlyList<string>? Allowed, int? Min, int? Max);

/// <summary>
/// What a project file declared, or the globals a MODULE.csx set; and the build settings it read that nobody has declared,
/// when it went on without them.
/// </summary>
internal sealed record EvaluatedReply(IReadOnlyList<DeclaredTarget> Targets, IReadOnlyList<DeclaredToolchain> Toolchains, byte[] ModuleGlobals,
    IReadOnlyList<DeclaredDefinition>? Definitions = null, IReadOnlyList<DeclaredSetting>? Settings = null,
    IReadOnlyCollection<string>? MissingSettings = null);

/// <summary>Runs a step whose work stays in the worker.</summary>
internal sealed record RunStepRequest(
    uint StepHandle, string Label, string ModuleRoot, string PackageDirectory, string OutputDirectory,
    IReadOnlyList<string> Inputs, IReadOnlyDictionary<string, string> Dependencies, string Platform, int Mode,
    IReadOnlyList<string>? Settings = null);

/// <summary>How a step ended, and what to say when it failed.</summary>
internal sealed record StepDoneReply(StepOutcome Outcome, string Message);

/// <summary>A step asks Tazel to run a program, directly, with an argument list.</summary>
internal sealed record ProgramRequest(uint StepId, string Program, IReadOnlyList<string> Arguments, string? WorkingDirectory);

/// <summary>What the program did; <see cref="Refusal"/> says why it did not run.</summary>
internal sealed record ProgramReply(int ExitCode, string Output, string? Refusal);

/// <summary>A step asks Tazel where a program is.</summary>
internal sealed record FindProgramRequest(uint StepId, string Name);

/// <summary>Where the program is, or null.</summary>
internal sealed record FindProgramReply(string? Path);

/// <summary>A project file asks for a value of tazel_envs.txt.</summary>
internal sealed record EnvironmentValueRequest(uint EvaluateId, string Name);

/// <summary>The value, null when there is none, or why it could not be had.</summary>
internal sealed record EnvironmentValueReply(string? Value, string? Error);

/// <summary>Why a request failed.</summary>
/// <param name="Kind">The kind of the failure.</param>
/// <param name="Message">What to say.</param>
/// <param name="MissingSettings">The labels of the build settings that the project file read and nobody has declared.</param>
internal sealed record FailedReply(FailureKind Kind, string Message, IReadOnlyCollection<string>? MissingSettings = null);

/// <summary>A message that breaks the protocol; the connection ends.</summary>
internal sealed class PluginHostProtocolException : Exception
{
    /// <summary>What is wrong.</summary>
    public PluginHostProtocolException(string message)
        : base(message)
    {
    }

    /// <summary>Nothing to say.</summary>
    public PluginHostProtocolException()
    {
    }

    /// <summary>What is wrong, and why.</summary>
    public PluginHostProtocolException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// The protocol between Tazel and <c>tazel-plugin-host</c>: a kind byte, a little-endian 32-bit length and the payload,
/// whose first four bytes are the request id. Strings are a length and strict UTF-8; nothing is a JSON document, and
/// every length is checked against what is left before anything is allocated. The same file is compiled into Tazel
/// and the worker.
/// </summary>
internal static class PluginHostProtocol
{
    /// <summary>The oldest protocol this side speaks.</summary>
    public const int MinProtocol = 1;

    /// <summary>The newest protocol this side speaks.</summary>
    public const int MaxProtocol = 1;

    /// <summary>The most a payload may hold: the IPC limit of Tazel, 16 MiB.</summary>
    public const int MaxPayload = 16 * 1024 * 1024;

    /// <summary>The top bit marks the ids of the worker's own requests.</summary>
    public const uint WorkerRequest = 0x8000_0000u;

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Writes one message.</summary>
    public static async Task WriteAsync(Stream stream, PluginHostMessageKind kind, uint id, ReadOnlyMemory<byte> body, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (body.Length > MaxPayload - 4)
        {
            throw new PluginHostProtocolException($"a message of {body.Length} bytes is over the limit of {MaxPayload}");
        }

        var header = new byte[9];
        header[0] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), body.Length + 4);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(5), id);
        await stream.WriteAsync(header, cancel).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, cancel).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    /// <summary>Reads one message, or null at the end of the stream; a broken frame throws.</summary>
    public static async Task<PluginHostMessage?> ReadAsync(Stream stream, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[5];
        if (!await ReadExactlyAsync(stream, header, cancel).ConfigureAwait(false))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length < 4 || length > MaxPayload)
        {
            throw new PluginHostProtocolException($"a message says it holds {length} bytes");
        }

        var kind = (PluginHostMessageKind)header[0];
        if (!Enum.IsDefined(kind))
        {
            throw new PluginHostProtocolException($"a message has the unknown kind {header[0]}");
        }

        var payload = new byte[length];
        if (!await ReadExactlyAsync(stream, payload, cancel).ConfigureAwait(false))
        {
            throw new PluginHostProtocolException("the connection ended inside a message");
        }

        return new PluginHostMessage(kind, BinaryPrimitives.ReadUInt32LittleEndian(payload), payload[4..]);
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.Hello"/>.</summary>
    public static byte[] Encode(HelloMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var writer = new PayloadWriter();
        writer.Int(message.MinProtocol);
        writer.Int(message.MaxProtocol);
        writer.String(message.PluginApi);
        writer.String(message.Schema);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.Hello"/>.</summary>
    public static HelloMessage DecodeHello(byte[] body)
    {
        var reader = new PayloadReader(body);
        var message = new HelloMessage(reader.Int(), reader.Int(), reader.String(), reader.String());
        reader.End();
        return message;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.Welcome"/>.</summary>
    public static byte[] Encode(WelcomeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var writer = new PayloadWriter();
        writer.Int(message.Protocol);
        writer.String(message.PluginApi);
        writer.String(message.Schema);
        writer.String(message.WorkerVersion);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.Welcome"/>.</summary>
    public static WelcomeMessage DecodeWelcome(byte[] body)
    {
        var reader = new PayloadReader(body);
        var message = new WelcomeMessage(reader.Int(), reader.String(), reader.String(), reader.String());
        reader.End();
        return message;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.LoadPlugin"/>.</summary>
    public static byte[] Encode(LoadPluginRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var writer = new PayloadWriter();
        writer.String(request.PluginId);
        writer.String(request.Group);
        writer.String(request.Name);
        writer.String(request.Version);
        writer.String(request.Directory);
        writer.String(request.EntryAssembly);
        writer.Int(request.Files.Count);
        foreach (var file in request.Files)
        {
            writer.String(file.Path);
            writer.String(file.Sha256);
        }

        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.LoadPlugin"/>.</summary>
    public static LoadPluginRequest DecodeLoadPlugin(byte[] body)
    {
        var reader = new PayloadReader(body);
        var (id, group, name, version, directory, entry) =
            (reader.String(), reader.String(), reader.String(), reader.String(), reader.String(), reader.String());
        var count = reader.Count(8);
        var files = new List<PluginFile>(count);
        for (var i = 0; i < count; i++)
        {
            files.Add(new PluginFile(reader.String(), reader.String()));
        }

        reader.End();
        return new LoadPluginRequest(id, group, name, version, directory, entry, files);
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.ApplyPlugin"/>.</summary>
    public static byte[] Encode(ApplyPluginRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var writer = new PayloadWriter();
        writer.String(request.PluginId);
        writer.String(request.Platform);
        writer.Int(request.Mode);
        writer.String(request.ModuleRoot);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.ApplyPlugin"/>.</summary>
    public static ApplyPluginRequest DecodeApplyPlugin(byte[] body)
    {
        var reader = new PayloadReader(body);
        var request = new ApplyPluginRequest(reader.String(), reader.String(), reader.Int(), reader.String());
        reader.End();
        return request;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.Applied"/>.</summary>
    public static byte[] Encode(AppliedReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var writer = new PayloadWriter();
        writer.Strings(reply.Imports);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.Applied"/>.</summary>
    public static AppliedReply DecodeApplied(byte[] body)
    {
        var reader = new PayloadReader(body);
        var reply = new AppliedReply(reader.Strings());
        reader.End();
        return reply;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.Evaluate"/>.</summary>
    public static byte[] Encode(EvaluateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var writer = new PayloadWriter();
        writer.Int((int)request.Kind);
        writer.String(request.ShownPath);
        writer.String(request.PackagePath);
        writer.Bytes(request.Image);
        writer.String(request.Platform);
        writer.Int(request.Mode);
        writer.Strings(request.PluginIds);
        var overrides = request.Overrides ?? [];
        writer.Int(overrides.Count);
        foreach (var given in overrides)
        {
            writer.String(given.Label);
            writer.OptionalString(given.RawValue);
            writer.Byte(given.IsNegated ? (byte)1 : (byte)0);
            writer.String(given.Written);
        }

        var known = request.Known ?? [];
        writer.Int(known.Count);
        foreach (var setting in known)
        {
            writer.String(setting.Label);
            writer.Int((int)setting.Kind);
            writer.Strings(setting.Value);
            writer.String(setting.Place);
        }

        writer.String(request.Repository ?? "");
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.Evaluate"/>.</summary>
    public static EvaluateRequest DecodeEvaluate(byte[] body)
    {
        var reader = new PayloadReader(body);
        var kind = reader.Int();
        if (kind is not ((int)ScriptKind.Module or (int)ScriptKind.Build))
        {
            throw new PluginHostProtocolException($"an evaluate message has the kind {kind}");
        }

        var (shown, package, image, platform, mode, plugins) =
            (reader.String(), reader.String(), reader.Bytes(), reader.String(), reader.Int(), reader.Strings());
        var count = reader.Count(10);
        var overrides = new List<BuildSettingOverride>(count);
        for (var i = 0; i < count; i++)
        {
            var (label, value, negated) = (reader.String(), reader.OptionalString(), reader.Byte() != 0);
            overrides.Add(new BuildSettingOverride(label, value, negated, reader.String()));
        }

        count = reader.Count(16);
        var known = new List<KnownSetting>(count);
        for (var i = 0; i < count; i++)
        {
            known.Add(new KnownSetting(reader.String(), SettingKind(reader), reader.Strings(), reader.String()));
        }

        var request = new EvaluateRequest((ScriptKind)kind, shown, package, image, platform, mode, plugins, overrides, known,
            reader.String() is { Length: > 0 } repository ? repository : null);
        reader.End();
        return request;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.Evaluated"/>.</summary>
    public static byte[] Encode(EvaluatedReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var writer = new PayloadWriter();
        writer.Int(reply.Targets.Count);
        foreach (var target in reply.Targets)
        {
            writer.Int(target.Family);
            writer.Int(target.Kind);
            writer.String(target.Name);
            writer.Int(target.Line);
            writer.UInt(target.StepHandle);
            writer.Bytes(target.Settings);
        }

        writer.Int(reply.Toolchains.Count);
        foreach (var toolchain in reply.Toolchains)
        {
            writer.Int(toolchain.Family);
            writer.String(toolchain.Name);
            writer.Int(toolchain.Line);
            writer.Bytes(toolchain.Settings);
        }

        writer.Bytes(reply.ModuleGlobals);
        var definitions = reply.Definitions ?? [];
        writer.Int(definitions.Count);
        foreach (var definition in definitions)
        {
            writer.String(definition.Name);
            writer.Int(definition.Line);
            writer.Bytes(definition.Value);
        }

        var settings = reply.Settings ?? [];
        writer.Int(settings.Count);
        foreach (var setting in settings)
        {
            writer.String(setting.Name);
            writer.Int(setting.Line);
            writer.Int((int)setting.Kind);
            writer.Strings(setting.Default);
            writer.Byte(setting.Allowed is null ? (byte)0 : (byte)1);
            if (setting.Allowed is { } allowed)
            {
                writer.Strings(allowed);
            }

            writer.OptionalInt(setting.Min);
            writer.OptionalInt(setting.Max);
        }

        writer.Strings([.. reply.MissingSettings ?? []]);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.Evaluated"/>.</summary>
    public static EvaluatedReply DecodeEvaluated(byte[] body)
    {
        var reader = new PayloadReader(body);
        var count = reader.Count(24);
        var targets = new List<DeclaredTarget>(count);
        for (var i = 0; i < count; i++)
        {
            targets.Add(new DeclaredTarget(reader.Int(), reader.Int(), reader.String(), reader.Int(), reader.UInt(), reader.Bytes()));
        }

        count = reader.Count(16);
        var toolchains = new List<DeclaredToolchain>(count);
        for (var i = 0; i < count; i++)
        {
            toolchains.Add(new DeclaredToolchain(reader.Int(), reader.String(), reader.Int(), reader.Bytes()));
        }

        var globals = reader.Bytes();
        count = reader.Count(12);
        var definitions = new List<DeclaredDefinition>(count);
        for (var i = 0; i < count; i++)
        {
            definitions.Add(new DeclaredDefinition(reader.String(), reader.Int(), reader.Bytes()));
        }

        count = reader.Count(19);
        var settings = new List<DeclaredSetting>(count);
        for (var i = 0; i < count; i++)
        {
            var (name, line, kind, byDefault) = (reader.String(), reader.Int(), SettingKind(reader), reader.Strings());
            var allowed = reader.Byte() switch
            {
                0 => null,
                1 => reader.Strings(),
                var other => throw new PluginHostProtocolException($"a message marks an optional list with {other}"),
            };
            settings.Add(new DeclaredSetting(name, line, kind, byDefault, allowed, reader.OptionalInt(), reader.OptionalInt()));
        }

        var missing = reader.Strings();
        reader.End();
        return new EvaluatedReply(targets, toolchains, globals, definitions, settings, missing);
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.RunStep"/>.</summary>
    public static byte[] Encode(RunStepRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var writer = new PayloadWriter();
        writer.UInt(request.StepHandle);
        writer.String(request.Label);
        writer.String(request.ModuleRoot);
        writer.String(request.PackageDirectory);
        writer.String(request.OutputDirectory);
        writer.Strings(request.Inputs);
        writer.Map(request.Dependencies);
        writer.String(request.Platform);
        writer.Int(request.Mode);
        writer.Strings(request.Settings ?? []);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.RunStep"/>.</summary>
    public static RunStepRequest DecodeRunStep(byte[] body)
    {
        var reader = new PayloadReader(body);
        var request = new RunStepRequest(reader.UInt(), reader.String(), reader.String(), reader.String(), reader.String(),
            reader.Strings(), reader.Map(), reader.String(), reader.Int(), reader.Strings());
        reader.End();
        return request;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.StepDone"/>.</summary>
    public static byte[] Encode(StepDoneReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var writer = new PayloadWriter();
        writer.Int((int)reply.Outcome);
        writer.String(reply.Message);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.StepDone"/>.</summary>
    public static StepDoneReply DecodeStepDone(byte[] body)
    {
        var reader = new PayloadReader(body);
        var outcome = reader.Int();
        if (outcome is < (int)StepOutcome.Succeeded or > (int)StepOutcome.Canceled)
        {
            throw new PluginHostProtocolException($"a step ended with the outcome {outcome}");
        }

        var reply = new StepDoneReply((StepOutcome)outcome, reader.String());
        reader.End();
        return reply;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.Status"/> and <see cref="PluginHostMessageKind.Log"/>.</summary>
    public static byte[] EncodeText(string text)
    {
        var writer = new PayloadWriter();
        writer.String(text);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.Status"/> and <see cref="PluginHostMessageKind.Log"/>.</summary>
    public static string DecodeText(byte[] body)
    {
        var reader = new PayloadReader(body);
        var text = reader.String();
        reader.End();
        return text;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.RunProgram"/>.</summary>
    public static byte[] Encode(ProgramRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var writer = new PayloadWriter();
        writer.UInt(request.StepId);
        writer.String(request.Program);
        writer.Strings(request.Arguments);
        writer.OptionalString(request.WorkingDirectory);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.RunProgram"/>.</summary>
    public static ProgramRequest DecodeProgramRequest(byte[] body)
    {
        var reader = new PayloadReader(body);
        var request = new ProgramRequest(reader.UInt(), reader.String(), reader.Strings(), reader.OptionalString());
        reader.End();
        return request;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.ProgramResult"/>.</summary>
    public static byte[] Encode(ProgramReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var writer = new PayloadWriter();
        writer.Int(reply.ExitCode);
        writer.String(reply.Output);
        writer.OptionalString(reply.Refusal);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.ProgramResult"/>.</summary>
    public static ProgramReply DecodeProgramReply(byte[] body)
    {
        var reader = new PayloadReader(body);
        var reply = new ProgramReply(reader.Int(), reader.String(), reader.OptionalString());
        reader.End();
        return reply;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.FindProgram"/>.</summary>
    public static byte[] Encode(FindProgramRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var writer = new PayloadWriter();
        writer.UInt(request.StepId);
        writer.String(request.Name);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.FindProgram"/>.</summary>
    public static FindProgramRequest DecodeFindProgramRequest(byte[] body)
    {
        var reader = new PayloadReader(body);
        var request = new FindProgramRequest(reader.UInt(), reader.String());
        reader.End();
        return request;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.FindProgramResult"/>.</summary>
    public static byte[] Encode(FindProgramReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var writer = new PayloadWriter();
        writer.OptionalString(reply.Path);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.FindProgramResult"/>.</summary>
    public static FindProgramReply DecodeFindProgramReply(byte[] body)
    {
        var reader = new PayloadReader(body);
        var reply = new FindProgramReply(reader.OptionalString());
        reader.End();
        return reply;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.GetEnvironmentValue"/>.</summary>
    public static byte[] Encode(EnvironmentValueRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var writer = new PayloadWriter();
        writer.UInt(request.EvaluateId);
        writer.String(request.Name);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.GetEnvironmentValue"/>.</summary>
    public static EnvironmentValueRequest DecodeEnvironmentValueRequest(byte[] body)
    {
        var reader = new PayloadReader(body);
        var request = new EnvironmentValueRequest(reader.UInt(), reader.String());
        reader.End();
        return request;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.EnvironmentValueResult"/>.</summary>
    public static byte[] Encode(EnvironmentValueReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var writer = new PayloadWriter();
        writer.OptionalString(reply.Value);
        writer.OptionalString(reply.Error);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.EnvironmentValueResult"/>.</summary>
    public static EnvironmentValueReply DecodeEnvironmentValueReply(byte[] body)
    {
        var reader = new PayloadReader(body);
        var reply = new EnvironmentValueReply(reader.OptionalString(), reader.OptionalString());
        reader.End();
        return reply;
    }

    /// <summary>The body of <see cref="PluginHostMessageKind.Failed"/>.</summary>
    public static byte[] Encode(FailedReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var writer = new PayloadWriter();
        writer.Int((int)reply.Kind);
        writer.String(reply.Message);
        writer.Strings([.. reply.MissingSettings ?? []]);
        return writer.ToArray();
    }

    /// <summary>Reads the body of <see cref="PluginHostMessageKind.Failed"/>.</summary>
    public static FailedReply DecodeFailed(byte[] body)
    {
        var reader = new PayloadReader(body);
        var kind = reader.Int();
        if (kind is < (int)FailureKind.Reported or > (int)FailureKind.CommandLine)
        {
            throw new PluginHostProtocolException($"a failure has the kind {kind}");
        }

        var reply = new FailedReply((FailureKind)kind, reader.String(), reader.Strings());
        reader.End();
        return reply;
    }

    /// <summary>
    /// The members of every message and of what they hold: part of <see cref="DslValueCodec.Schema"/>, so that a worker
    /// that lays a message out otherwise is refused at the handshake.
    /// </summary>
    public static string Layout()
    {
        var layout = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var next = new Queue<Type>(typeof(PluginHostProtocol).GetMethods()
            .Where(method => method.Name == nameof(Encode))
            .Select(method => method.GetParameters()[0].ParameterType)
            .Append(typeof(PluginHostMessageKind)));
        while (next.TryDequeue(out var type))
        {
            if (type.Namespace?.StartsWith("Canonique.Tazel.", StringComparison.Ordinal) != true || layout.ContainsKey(type.Name))
            {
                continue;
            }

            if (type.IsEnum)
            {
                layout[type.Name] = string.Join(", ", Enum.GetNames(type).Zip(Enum.GetValuesAsUnderlyingType(type).Cast<object>(),
                    (name, value) => $"{name}={value}"));
                continue;
            }

            var members = type.GetConstructors().Single().GetParameters();
            layout[type.Name] = string.Join(", ", members.Select(member => $"{member.ParameterType} {member.Name}"));
            foreach (var member in members)
            {
                foreach (var held in member.ParameterType.GenericTypeArguments.Append(member.ParameterType))
                {
                    next.Enqueue(held);
                }
            }
        }

        return string.Concat(layout.Select(entry => $"{entry.Key}({entry.Value})\n"));
    }

    /// <summary>A body that must be empty, such as that of <see cref="PluginHostMessageKind.Loaded"/>.</summary>
    public static void DecodeEmpty(byte[] body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.Length != 0)
        {
            throw new PluginHostProtocolException($"a message that holds nothing holds {body.Length} bytes");
        }
    }

    private static BuildSettingKind SettingKind(PayloadReader reader)
    {
        var kind = reader.Int();
        return Enum.IsDefined((BuildSettingKind)kind)
            ? (BuildSettingKind)kind
            : throw new PluginHostProtocolException($"a build setting has the kind {kind}");
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancel)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read), cancel).ConfigureAwait(false);
            if (count == 0)
            {
                return read == 0 ? false : throw new PluginHostProtocolException("the connection ended inside a message");
            }

            read += count;
        }

        return true;
    }

    /// <summary>Writes the parts of a payload.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "MemoryStream wraps only managed byte buffers with no unmanaged resources.")]
    internal sealed class PayloadWriter
    {
        private readonly MemoryStream _buffer = new();

        public void Int(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            _buffer.Write(bytes);
        }

        public void UInt(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            _buffer.Write(bytes);
        }

        public void Long(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            _buffer.Write(bytes);
        }

        public void Byte(byte value) => _buffer.WriteByte(value);

        public void OptionalInt(int? value)
        {
            Byte(value is null ? (byte)0 : (byte)1);
            if (value is { } number)
            {
                Int(number);
            }
        }

        public void String(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            Bytes(Strict.GetBytes(value));
        }

        public void OptionalString(string? value)
        {
            Byte(value is null ? (byte)0 : (byte)1);
            if (value is not null)
            {
                String(value);
            }
        }

        public void Bytes(byte[] value)
        {
            ArgumentNullException.ThrowIfNull(value);
            Int(value.Length);
            _buffer.Write(value);
        }

        public void Strings(IReadOnlyList<string> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            Int(values.Count);
            foreach (var value in values)
            {
                String(value);
            }
        }

        public void Map(IReadOnlyDictionary<string, string> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            Int(values.Count);
            foreach (var (name, value) in values)
            {
                String(name);
                String(value);
            }
        }

        public byte[] ToArray() => _buffer.ToArray();
    }

    /// <summary>Reads the parts of a payload, checking every length against what is left.</summary>
    internal sealed class PayloadReader(byte[] payload)
    {
        private readonly byte[] _payload = payload ?? throw new ArgumentNullException(nameof(payload));
        private int _position;

        public int Int()
        {
            Need(4);
            var value = BinaryPrimitives.ReadInt32LittleEndian(_payload.AsSpan(_position));
            _position += 4;
            return value;
        }

        public uint UInt()
        {
            Need(4);
            var value = BinaryPrimitives.ReadUInt32LittleEndian(_payload.AsSpan(_position));
            _position += 4;
            return value;
        }

        public long Long()
        {
            Need(8);
            var value = BinaryPrimitives.ReadInt64LittleEndian(_payload.AsSpan(_position));
            _position += 8;
            return value;
        }

        public byte Byte()
        {
            Need(1);
            return _payload[_position++];
        }

        /// <summary>A count of items that each take at least <paramref name="smallest"/> bytes.</summary>
        public int Count(int smallest)
        {
            var count = Int();
            if (count < 0 || (long)count * Math.Max(smallest, 1) > _payload.Length - _position)
            {
                throw new PluginHostProtocolException($"a message holds the count {count}");
            }

            return count;
        }

        public byte[] Bytes()
        {
            var length = Count(1);
            var value = _payload.AsSpan(_position, length).ToArray();
            _position += length;
            return value;
        }

        public string String()
        {
            var length = Count(1);
            try
            {
                var value = Strict.GetString(_payload, _position, length);
                _position += length;
                return value;
            }
            catch (DecoderFallbackException error)
            {
                throw new PluginHostProtocolException("a message holds a string that is not UTF-8", error);
            }
        }

        public int? OptionalInt() => Byte() switch
        {
            0 => null,
            1 => Int(),
            var other => throw new PluginHostProtocolException($"a message marks an optional number with {other}"),
        };

        public string? OptionalString() => Byte() switch
        {
            0 => null,
            1 => String(),
            var other => throw new PluginHostProtocolException($"a message marks an optional string with {other}"),
        };

        public IReadOnlyList<string> Strings()
        {
            var count = Count(4);
            var values = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                values.Add(String());
            }

            return values;
        }

        public IReadOnlyDictionary<string, string> Map()
        {
            var count = Count(8);
            var values = new Dictionary<string, string>(count, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                var name = String();
                if (!values.TryAdd(name, String()))
                {
                    throw new PluginHostProtocolException($"a message names '{name}' twice");
                }
            }

            return values;
        }

        public bool AtEnd => _position == _payload.Length;

        public void End()
        {
            if (_position != _payload.Length)
            {
                throw new PluginHostProtocolException($"a message has {_payload.Length - _position} bytes after its end");
            }
        }

        private void Need(int count)
        {
            if (_payload.Length - _position < count)
            {
                throw new PluginHostProtocolException("a message ends inside a value");
            }
        }
    }
}
