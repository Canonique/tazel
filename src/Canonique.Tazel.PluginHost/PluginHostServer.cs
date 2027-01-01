// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Environment;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.PluginApi;
using Canonique.Tazel.PluginApi.Steps;

namespace Canonique.Tazel.PluginHost;

/// <summary>
/// The worker's side of the protocol: it answers Tazel's handshake, then loads and applies plugins, runs the project
/// files Tazel compiled and the steps they declared, each request on a task of its own. A step reaches nothing of
/// Tazel but its narrow context: its log, and programs Tazel runs for it under its trust policy. A message that breaks
/// the protocol ends the worker; so does the end of its input.
/// </summary>
internal sealed class PluginHostServer(Stream input, Stream output, TextWriter diagnostics) : IDisposable
{
    // The class and the method Roslyn compiles the first submission of a script to.
    private const string SubmissionType = "Submission#0";
    private const string FactoryMethod = "<Factory>";

    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<string, LoadedPlugin> _plugins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, Func<IStepContext, CancellationToken, Task>> _steps = new();
    private readonly ConcurrentDictionary<uint, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<PluginHostMessage>> _callbacks = new();
    private readonly ConcurrentDictionary<uint, byte> _seen = new();
    private readonly List<Task> _tasks = [];
    private int _nextStep;
    private int _nextCallback;

    /// <summary>The version of the plugin API this worker has.</summary>
    public static string PluginApi { get; } = typeof(ITazelPlugin).Assembly.GetName().Version!.ToString(3);

    /// <summary>The version of the worker.</summary>
    public static string WorkerVersion { get; } =
        typeof(PluginHostServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    /// <summary>Serves until Tazel asks the worker to end or goes away; the result is the exit status of the worker.</summary>
    public async Task<int> RunAsync(CancellationToken cancel)
    {
        try
        {
            if (!await HandshakeAsync(cancel).ConfigureAwait(false))
            {
                return Program.Refused;
            }

            while (true)
            {
                var message = await PluginHostProtocol.ReadAsync(input, cancel).ConfigureAwait(false);
                if (message is null)
                {
                    return 0;
                }

                if (!Dispatch(message.Value))
                {
                    return 0;
                }
            }
        }
        catch (PluginHostProtocolException error)
        {
            await diagnostics.WriteLineAsync($"tazel-plugin-host: {error.Message}").ConfigureAwait(false);
            return Program.ProtocolError;
        }
        catch (IOException error)
        {
            await diagnostics.WriteLineAsync($"tazel-plugin-host: the connection to Tazel broke: {error.Message}").ConfigureAwait(false);
            return Program.ProtocolError;
        }
        finally
        {
            await StopAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> HandshakeAsync(CancellationToken cancel)
    {
        var first = await PluginHostProtocol.ReadAsync(input, cancel).ConfigureAwait(false);
        if (first is null)
        {
            return false;
        }

        if (first.Value.Kind != PluginHostMessageKind.Hello || first.Value.Id != 0)
        {
            throw new PluginHostProtocolException($"the first message is {first.Value.Kind}, not Hello");
        }

        var hello = PluginHostProtocol.DecodeHello(first.Value.Body);
        var protocol = Math.Min(PluginHostProtocol.MaxProtocol, hello.MaxProtocol);
        string? refusal = null;
        if (protocol < Math.Max(PluginHostProtocol.MinProtocol, hello.MinProtocol))
        {
            refusal = $"this tazel-plugin-host speaks protocols {PluginHostProtocol.MinProtocol} to {PluginHostProtocol.MaxProtocol}, " +
                $"and Tazel {hello.MinProtocol} to {hello.MaxProtocol}";
        }
        else if (!string.Equals(hello.PluginApi, PluginApi, StringComparison.Ordinal))
        {
            refusal = $"this tazel-plugin-host has Canonique.Tazel.PluginApi {PluginApi}, and Tazel {hello.PluginApi}";
        }
        else if (!string.Equals(hello.Schema, DslValueCodec.Schema, StringComparison.Ordinal))
        {
            refusal = "this tazel-plugin-host was built with other DSL types than Tazel; use the one that came with Tazel";
        }

        if (refusal is not null)
        {
            await SendAsync(PluginHostMessageKind.Failed, 0, PluginHostProtocol.Encode(new FailedReply(FailureKind.Refused, refusal)))
                .ConfigureAwait(false);
            return false;
        }

        await SendAsync(PluginHostMessageKind.Welcome, 0,
            PluginHostProtocol.Encode(new WelcomeMessage(protocol, PluginApi, DslValueCodec.Schema, WorkerVersion))).ConfigureAwait(false);
        return true;
    }

    /// <summary>Acts on one message; false when it asks the worker to end.</summary>
    private bool Dispatch(PluginHostMessage message)
    {
        switch (message.Kind)
        {
            case PluginHostMessageKind.LoadPlugin:
                Start(message, () => LoadAsync(message.Id, PluginHostProtocol.DecodeLoadPlugin(message.Body)));
                return true;
            case PluginHostMessageKind.ApplyPlugin:
                Start(message, () => ApplyAsync(message.Id, PluginHostProtocol.DecodeApplyPlugin(message.Body)));
                return true;
            case PluginHostMessageKind.Evaluate:
                Start(message, () => EvaluateAsync(message.Id, PluginHostProtocol.DecodeEvaluate(message.Body)));
                return true;
            case PluginHostMessageKind.RunStep:
                Start(message, () => RunStepAsync(message.Id, PluginHostProtocol.DecodeRunStep(message.Body)));
                return true;
            case PluginHostMessageKind.ProgramResult or PluginHostMessageKind.FindProgramResult or PluginHostMessageKind.EnvironmentValueResult:
                if (!_callbacks.TryRemove(message.Id, out var callback))
                {
                    throw new PluginHostProtocolException($"Tazel answered {message.Kind} to {message.Id:x8}, which the worker did not ask");
                }

                callback.TrySetResult(message);
                return true;
            case PluginHostMessageKind.Cancel:
                PluginHostProtocol.DecodeEmpty(message.Body);
                if (_running.TryGetValue(message.Id, out var running))
                {
                    running.Cancel();
                }

                return true;
            case PluginHostMessageKind.Shutdown:
                PluginHostProtocol.DecodeEmpty(message.Body);
                return false;
            default:
                throw new PluginHostProtocolException($"Tazel sent {message.Kind}, which only the worker sends");
        }
    }

    /// <summary>Starts a request on a task of its own; its id must be new and Tazel's.</summary>
    private void Start(PluginHostMessage message, Func<Task> work)
    {
        if (message.Id == 0 || (message.Id & PluginHostProtocol.WorkerRequest) != 0 || !_seen.TryAdd(message.Id, 0))
        {
            throw new PluginHostProtocolException($"Tazel sent the request id {message.Id:x8} again, or one that is not its own");
        }

        var cancel = new CancellationTokenSource();
        _running[message.Id] = cancel;
        var task = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (PluginHostProtocolException error)
            {
                await FailAsync(message.Id, FailureKind.Refused, error.Message).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Tazel went away; the read loop ends the worker.
            }
            finally
            {
                _running.TryRemove(message.Id, out _);
                cancel.Dispose();
            }
        });
        lock (_tasks)
        {
            _tasks.Add(task);
        }
    }

    private async Task LoadAsync(uint id, LoadPluginRequest request)
    {
        if (_plugins.ContainsKey(request.PluginId))
        {
            await FailAsync(id, FailureKind.Refused, $"the plugin {request.PluginId} is loaded already").ConfigureAwait(false);
            return;
        }

        LoadedPlugin plugin;
        try
        {
            plugin = PluginLoading.Load(request);
        }
        catch (PluginRefusedException error)
        {
            await FailAsync(id, FailureKind.Refused, error.Message).ConfigureAwait(false);
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await FailAsync(id, FailureKind.Refused, $"{request.PluginId} cannot be read: {error.Message}").ConfigureAwait(false);
            return;
        }

        if (!_plugins.TryAdd(request.PluginId, plugin))
        {
            plugin.Context.Unload();
            await FailAsync(id, FailureKind.Refused, $"the plugin {request.PluginId} is loaded already").ConfigureAwait(false);
            return;
        }

        await SendAsync(PluginHostMessageKind.Loaded, id, []).ConfigureAwait(false);
    }

    private async Task ApplyAsync(uint id, ApplyPluginRequest request)
    {
        if (!_plugins.TryGetValue(request.PluginId, out var plugin))
        {
            await FailAsync(id, FailureKind.Refused, $"the plugin {request.PluginId} is not loaded").ConfigureAwait(false);
            return;
        }

        var (platform, mode) = BuildOf(request.Platform, request.Mode);
        var context = new ApplyContext(this, id, plugin.Request, platform, mode, request.ModuleRoot);
        try
        {
            var instance = (ITazelPlugin)Activator.CreateInstance(plugin.Entry)!;
            instance.Apply(context);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await FailAsync(id, error).ConfigureAwait(false);
            return;
        }

        await SendAsync(PluginHostMessageKind.Applied, id, PluginHostProtocol.Encode(new AppliedReply(context.Imports))).ConfigureAwait(false);
    }

    private async Task EvaluateAsync(uint id, EvaluateRequest request)
    {
        var plugins = new List<LoadedPlugin>();
        foreach (var name in request.PluginIds)
        {
            if (!_plugins.TryGetValue(name, out var plugin))
            {
                await FailAsync(id, FailureKind.Refused, $"the plugin {name} is not loaded").ConfigureAwait(false);
                return;
            }

            plugins.Add(plugin);
        }

        var (platform, mode) = BuildOf(request.Platform, request.Mode);
        var scope = new DeclarationScope(request.PackagePath, request.ShownPath, request.Repository);
        var module = new ModuleGlobals();
        var settingsRegistry = SettingsOf(request);
        try
        {
            var entry = Entry(request.Image, plugins);
            using (Declarations.Enter(scope))
            using (settingsRegistry.Enter())
            using (EnvironmentValues.Enter(new RemoteEnvironment(this, id)))
            {
                object globals = request.Kind == ScriptKind.Module ? module : new BuildGlobals(new BuildContext(mode, platform, settingsRegistry));
                await entry([globals, null]).ConfigureAwait(false);
            }
        }
        catch (BuildSettingCliException error)
        {
            await FailAsync(id, FailureKind.CommandLine, error.Message).ConfigureAwait(false);
            return;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await FailAsync(id, error is DslException or PluginException
                ? FailureKind.Reported
                : error is BadImageFormatException ? FailureKind.Refused : FailureKind.Threw,
                error is DslException or PluginException or BadImageFormatException
                    ? error.Message
                    : $"{request.ShownPath}: {Where(error, request.ShownPath)}{error.GetType().Name}: {error.Message}",
                settingsRegistry.Missing).ConfigureAwait(false);
            return;
        }

        EvaluatedReply reply;
        try
        {
            reply = request.Kind == ScriptKind.Module
                ? new EvaluatedReply([], [], DslValueCodec.Encode(module, typeof(ModuleGlobals)))
                : new EvaluatedReply(
                    scope.Targets.Select(target => new DeclaredTarget((int)target.Family, (int)target.Kind, target.Name, target.Line,
                        target.Settings is StepSettings { Run: { } run } ? Keep(run) : 0, DslValueCodec.Encode(target.Settings, typeof(object))))
                        .ToList(),
                    scope.Toolchains.Select(toolchain => new DeclaredToolchain((int)toolchain.Family, toolchain.Name, toolchain.Line,
                        DslValueCodec.Encode(toolchain.Settings, typeof(object)))).ToList(),
                    [],
                    scope.Definitions.Select(definition => new DeclaredDefinition(definition.Name, definition.Line,
                        DslValueCodec.Encode(definition.Value, typeof(object)))).ToList(),
                    scope.Settings.Select(setting => new DeclaredSetting(setting.Name, setting.Line, setting.Kind,
                        BuildSettingsRegistry.ToTexts(setting.Kind, setting.Default),
                        setting.Allowed?.Select(value => value ?? "").ToList(), setting.Min, setting.Max)).ToList(),
                    settingsRegistry.Missing);
        }
        catch (NotSupportedException error)
        {
            await FailAsync(id, FailureKind.Refused, $"{request.ShownPath}: {error.Message}").ConfigureAwait(false);
            return;
        }

        await SendAsync(PluginHostMessageKind.Evaluated, id, PluginHostProtocol.Encode(reply)).ConfigureAwait(false);
    }

    // The command line and the settings declared so far, as Tazel has them when it runs a project file itself.
    private static BuildSettingsRegistry SettingsOf(EvaluateRequest request)
    {
        var registry = new BuildSettingsRegistry(request.Overrides);
        foreach (var known in request.Known ?? [])
        {
            registry.Know(known.Label, known.Kind, BuildSettingsRegistry.FromTexts(known.Kind, known.Value)
                ?? throw new PluginHostProtocolException($"the build setting {known.Label} has a value that does not fit it"), known.Place);
        }

        return registry;
    }

    private async Task RunStepAsync(uint id, RunStepRequest request)
    {
        if (!_steps.TryGetValue(request.StepHandle, out var run))
        {
            await FailAsync(id, FailureKind.Refused, $"{request.Label} is not a step this worker declared").ConfigureAwait(false);
            return;
        }

        var (platform, mode) = BuildOf(request.Platform, request.Mode);
        var cancel = _running.TryGetValue(id, out var source) ? source.Token : CancellationToken.None;
        var context = new RemoteStepContext(this, id, request, platform, mode);
        StepDoneReply done;
        try
        {
            await run(context, cancel).ConfigureAwait(false);
            done = new StepDoneReply(StepOutcome.Succeeded, "");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            done = new StepDoneReply(StepOutcome.Canceled, "");
        }
        catch (PluginException error)
        {
            done = new StepDoneReply(StepOutcome.Reported, error.Message);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            done = new StepDoneReply(StepOutcome.Threw, $"{error.GetType().Name}: {error.Message}");
        }

        await SendAsync(PluginHostMessageKind.StepDone, id, PluginHostProtocol.Encode(done)).ConfigureAwait(false);
    }

    /// <summary>Asks Tazel something for a request and waits for its answer, or for the request to be canceled.</summary>
    internal async Task<PluginHostMessage> CallAsync(PluginHostMessageKind kind, byte[] body, PluginHostMessageKind answer, CancellationToken cancel)
    {
        var id = PluginHostProtocol.WorkerRequest | ((uint)Interlocked.Increment(ref _nextCallback) & ~PluginHostProtocol.WorkerRequest);
        var reply = new TaskCompletionSource<PluginHostMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _callbacks[id] = reply;
        await using (cancel.Register(() => reply.TrySetCanceled(cancel)).ConfigureAwait(false))
        {
            await SendAsync(kind, id, body).ConfigureAwait(false);
            var message = await reply.Task.ConfigureAwait(false);
            return message.Kind == answer
                ? message
                : throw new PluginHostProtocolException($"Tazel answered {kind} with {message.Kind}");
        }
    }

    internal async Task SendAsync(PluginHostMessageKind kind, uint id, byte[] body)
    {
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            await PluginHostProtocol.WriteAsync(output, kind, id, body, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private Task FailAsync(uint id, FailureKind kind, string message, IReadOnlyCollection<string>? missingSettings = null) =>
        SendAsync(PluginHostMessageKind.Failed, id, PluginHostProtocol.Encode(new FailedReply(kind, message, missingSettings)));

    private Task FailAsync(uint id, Exception error) => error switch
    {
        PluginException => FailAsync(id, FailureKind.Reported, error.Message),
        TargetInvocationException { InnerException: { } inner } => FailAsync(id, inner),
        _ => FailAsync(id, FailureKind.Threw, $"{error.GetType().Name}: {error.Message}"),
    };

    private uint Keep(Func<IStepContext, CancellationToken, Task> run)
    {
        var handle = (uint)Interlocked.Increment(ref _nextStep);
        _steps[handle] = run;
        return handle;
    }

    /// <summary>The platform and mode of a request, which must be ones Tazel has.</summary>
    private static (Platform Platform, BuildMode Mode) BuildOf(string platform, int mode)
    {
        if (!Enum.IsDefined((BuildMode)mode))
        {
            throw new PluginHostProtocolException($"a request names the mode {mode}");
        }

        try
        {
            return (PlatformWire.Decode(platform), (BuildMode)mode);
        }
        catch (FormatException error)
        {
            throw new PluginHostProtocolException($"a request names a platform that does not parse: {error.Message}", error);
        }
    }

    /// <summary>
    /// The entry of a compiled project file, loaded into a context of its own whose references to plugins resolve to
    /// the plugins named.
    /// </summary>
    private static Func<object?[], Task<object>> Entry(byte[] image, IReadOnlyList<LoadedPlugin> plugins)
    {
        if (image.Length == 0)
        {
            return _ => Task.FromResult<object>(null!);
        }

        var context = new ScriptContext(plugins);
        using var stream = new MemoryStream(image, writable: false);
        var assembly = context.LoadFromStream(stream);
        var factory = assembly.GetType(SubmissionType, throwOnError: false)?
            .GetMethod(FactoryMethod, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidDataException($"a compiled project file has no {FactoryMethod}");
        return factory.CreateDelegate<Func<object?[], Task<object>>>();
    }

    // The line of the script an exception came from, when its stack trace has one.
    private static string Where(Exception error, string shownPath)
    {
        var trace = new System.Diagnostics.StackTrace(error, fNeedFileInfo: true);
        foreach (var frame in trace.GetFrames())
        {
            if (frame.GetFileName() == shownPath && frame.GetFileLineNumber() > 0)
            {
                return $"{frame.GetFileLineNumber()}: ";
            }
        }

        return "";
    }

    public void Dispose() => _write.Dispose();

    private async Task StopAsync()
    {
        foreach (var running in _running.Values)
        {
            try
            {
                await running.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // It ended meanwhile.
            }
        }

        foreach (var callback in _callbacks.Values)
        {
            callback.TrySetException(new IOException("Tazel went away"));
        }

        Task[] tasks;
        lock (_tasks)
        {
            tasks = [.. _tasks];
        }

        // A plugin that does not stop is left to the end of the process.
        await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        _steps.Clear();
        foreach (var plugin in _plugins.Values)
        {
            plugin.Context.Unload();
        }

        _plugins.Clear();
    }

    /// <summary>Where compiled project files load: a reference to a plugin's assembly resolves to the loaded one.</summary>
    // Collectible like the plugins' own contexts: a non-collectible assembly may not reference a collectible one.
    private sealed class ScriptContext(IReadOnlyList<LoadedPlugin> plugins) : AssemblyLoadContext("tazel-project-file", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) =>
            plugins.SelectMany(plugin => plugin.Assemblies)
                .FirstOrDefault(assembly => string.Equals(assembly.GetName().Name, assemblyName.Name, StringComparison.Ordinal));
    }

    /// <summary>A value of tazel_envs.txt, which Tazel works out on its side.</summary>
    private sealed class RemoteEnvironment(PluginHostServer server, uint evaluate) : IEnvironmentValues
    {
        public string? Get(string name)
        {
            var message = server.CallAsync(PluginHostMessageKind.GetEnvironmentValue,
                PluginHostProtocol.Encode(new EnvironmentValueRequest(evaluate, name)), PluginHostMessageKind.EnvironmentValueResult,
                CancellationToken.None).GetAwaiter().GetResult();
            var reply = PluginHostProtocol.DecodeEnvironmentValueReply(message.Body);
            return reply.Error is { } error ? throw new DslException(error) : reply.Value;
        }
    }

    /// <summary>What a plugin sees when it is applied.</summary>
    private sealed class ApplyContext(
        PluginHostServer server, uint id, LoadPluginRequest plugin, Platform platform, BuildMode mode, string moduleRoot) : IPluginContext
    {
        public List<string> Imports { get; } = [];

        public string Group => plugin.Group;

        public string Name => plugin.Name;

        public string Version => plugin.Version;

        public Platform Platform => platform;

        public BuildMode Mode => mode;

        public string ModuleRoot => moduleRoot;

        public void Import(string @namespace)
        {
            if (string.IsNullOrWhiteSpace(@namespace) || @namespace.Split('.').Any(part => part.Length == 0))
            {
                throw new PluginException($"'{@namespace}' is not a namespace");
            }

            if (!Imports.Contains(@namespace, StringComparer.Ordinal))
            {
                Imports.Add(@namespace);
            }
        }

        public void Status(string message)
        {
            ArgumentNullException.ThrowIfNull(message);
            server.SendAsync(PluginHostMessageKind.Status, id, PluginHostProtocol.EncodeText(message)).GetAwaiter().GetResult();
        }
    }

    /// <summary>What a step sees: its files, and Tazel for its log and the programs it runs.</summary>
    private sealed class RemoteStepContext(
        PluginHostServer server, uint id, RunStepRequest request, Platform platform, BuildMode mode) : IStepContext
    {
        public string Label => request.Label;

        public string ModuleRoot => request.ModuleRoot;

        public string PackageDirectory => request.PackageDirectory;

        public string OutputDirectory => request.OutputDirectory;

        public IReadOnlyList<string> Inputs => request.Inputs;

        public IReadOnlyDictionary<string, string> Dependencies => request.Dependencies;

        public Platform Platform => platform;

        public BuildMode Mode => mode;

        public string? FindProgram(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            var message = server.CallAsync(PluginHostMessageKind.FindProgram, PluginHostProtocol.Encode(new FindProgramRequest(id, name)),
                PluginHostMessageKind.FindProgramResult, CancellationToken.None).GetAwaiter().GetResult();
            return PluginHostProtocol.DecodeFindProgramReply(message.Body).Path;
        }

        public async Task<StepRun> RunAsync(
            string program, IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(program);
            ArgumentNullException.ThrowIfNull(arguments);
            var message = await server.CallAsync(PluginHostMessageKind.RunProgram,
                PluginHostProtocol.Encode(new ProgramRequest(id, program, arguments, workingDirectory)), PluginHostMessageKind.ProgramResult,
                cancellationToken).ConfigureAwait(false);
            var reply = PluginHostProtocol.DecodeProgramReply(message.Body);
            return reply.Refusal is { } refusal ? throw new PluginException(refusal) : new StepRun(reply.ExitCode, reply.Output);
        }

        public void Log(string message)
        {
            ArgumentNullException.ThrowIfNull(message);
            server.SendAsync(PluginHostMessageKind.Log, id, PluginHostProtocol.EncodeText(message)).GetAwaiter().GetResult();
        }
    }
}
