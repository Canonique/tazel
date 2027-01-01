// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Build.Toolchain.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Environment;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.Packaging;
using Canonique.Tazel.PluginApi;
using Canonique.Tazel.PluginApi.Steps;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.PluginHost;

/// <summary>A plugin ready for the worker: checked, admitted by the trust policy and unpacked.</summary>
/// <param name="Manifest">Its manifest.</param>
/// <param name="Shown">How messages name its archive.</param>
/// <param name="Sha256">The full SHA-256 of its archive: its implementation identity.</param>
/// <param name="Directory">Where it is unpacked.</param>
/// <param name="Files">Every file of the unpacked directory and its SHA-256.</param>
/// <param name="Capabilities">What the trust policy lets it ask of Tazel.</param>
internal sealed record PreparedPlugin(
    TazelPluginManifest Manifest, string Shown, string Sha256, string Directory, IReadOnlyList<PluginFile> Files,
    PluginCapabilities Capabilities)
{
    /// <summary>The group and name, as <c>com.example.greeter</c>.</summary>
    public string Id => $"{Manifest.Group}.{Manifest.Name}";

    /// <summary>The plugin's managed assemblies, which project files are compiled against (Tazel reads, never loads, them).</summary>
    public IReadOnlyList<string> References => Files
        .Where(file => !file.Path.Contains('/', StringComparison.Ordinal) && file.Path.EndsWith(".dll", StringComparison.Ordinal) &&
            !PluginPackages.SharedAssemblies.Contains(System.IO.Path.GetFileNameWithoutExtension(file.Path), StringComparer.Ordinal))
        .Select(file => System.IO.Path.Combine(Directory, file.Path))
        .ToList();
}

/// <summary>Runs project files somewhere other than in Tazel: in <c>tazel-plugin-host</c>, beside Tazel or inside the MicroVM.</summary>
internal interface IScriptWorker
{
    /// <summary>What the worker's results depend on beyond the project files: the plugins' digests and the protocol.</summary>
    string Identity { get; }

    /// <summary>The assemblies project files are compiled against beyond the DSL.</summary>
    IReadOnlyList<string> References { get; }

    /// <summary>The namespaces project files see without a <c>using</c>.</summary>
    IReadOnlyList<string> Imports { get; }

    /// <summary>Runs a compiled MODULE.csx; the globals it set, checked.</summary>
    Task<ModuleGlobals> RunModuleAsync(string shown, byte[] image, IEnvironmentValues? environment, CancellationToken cancel);

    /// <summary>Runs a compiled BUILD.csx; what it declared is added to <paramref name="scope"/>, checked.</summary>
    Task RunBuildAsync(
        string shown, DeclarationScope scope, byte[] image, BuildContext build, IEnvironmentValues? environment, CancellationToken cancel);
}

/// <summary>
/// One worker for one module: it loads and applies the module's plugins, runs the module's project files and the steps
/// they declare. The work of a step stays in the worker; Tazel's target holds a proxy that asks the worker to run it,
/// and answers the step's questions under the trust policy. When the worker dies, a running request fails and nothing
/// it made is taken; the next request starts a new worker, which loads and applies the plugins again and runs again
/// every BUILD.csx that declared steps, and must declare the same steps, or the session stops.
/// </summary>
internal sealed class PluginHostSession : IScriptWorker, IAsyncDisposable
{
    /// <summary>How many times a session starts a new worker after one died.</summary>
    public const int MaxRestarts = 3;

    /// <summary>How long loading, applying or running one project file may take.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(5);

    private static readonly Dictionary<(Family, TargetKind), Type> SettingsTypes = new()
    {
        [(Family.CC, TargetKind.StaticLibrary)] = typeof(CCStaticLibrarySettings),
        [(Family.CC, TargetKind.SharedLibrary)] = typeof(CCSharedLibrarySettings),
        [(Family.CC, TargetKind.Executable)] = typeof(CCExecutableSettings),
        [(Family.CC, TargetKind.Test)] = typeof(CCTestSettings),
        [(Family.ObjectiveC, TargetKind.StaticLibrary)] = typeof(ObjectiveCStaticLibrarySettings),
        [(Family.ObjectiveC, TargetKind.SharedLibrary)] = typeof(ObjectiveCSharedLibrarySettings),
        [(Family.ObjectiveC, TargetKind.Executable)] = typeof(ObjectiveCExecutableSettings),
        [(Family.ObjectiveC, TargetKind.Test)] = typeof(ObjectiveCTestSettings),
        [(Family.Zig, TargetKind.StaticLibrary)] = typeof(ZigStaticLibrarySettings),
        [(Family.Zig, TargetKind.SharedLibrary)] = typeof(ZigSharedLibrarySettings),
        [(Family.Zig, TargetKind.Executable)] = typeof(ZigExecutableSettings),
        [(Family.Zig, TargetKind.Test)] = typeof(ZigTestSettings),
        [(Family.Zig, TargetKind.Module)] = typeof(ZigModuleSettings),
        [(Family.Plugin, TargetKind.Step)] = typeof(StepSettings),
    };

    private static readonly Dictionary<Family, Type> ToolchainTypes = new()
    {
        [Family.CC] = typeof(CCToolchainSettings),
        [Family.ObjectiveC] = typeof(CCToolchainSettings),
        [Family.Zig] = typeof(ZigToolchainSettings),
    };

    private readonly Func<CancellationToken, Task<IPluginHostTransport>> _start;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Evaluation> _journal = [];
    private readonly string _moduleRoot;
    private readonly BuildContext _build;
    private PluginHostConnection? _connection;
    private int _restarts;
    private int _disposed;
    private bool _started;
    private string? _stopped;

    /// <summary>A session for the plugins of the module at <paramref name="moduleRoot"/>; <paramref name="start"/> starts a worker.</summary>
    public PluginHostSession(
        IReadOnlyList<PreparedPlugin> plugins, Func<CancellationToken, Task<IPluginHostTransport>> start, string moduleRoot, BuildContext build)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        ArgumentNullException.ThrowIfNull(build);
        Plugins = plugins;
        _start = start ?? throw new ArgumentNullException(nameof(start));
        _moduleRoot = moduleRoot;
        _build = build;
        Identity = string.Join(';', [$"tazel-plugin-host/{PluginHostProtocol.MaxProtocol}", $"api/{PluginApiVersion}",
            .. plugins.Select(plugin => $"{plugin.Id}@{plugin.Manifest.Version}#{plugin.Sha256}")]);
    }

    /// <summary>The version of the plugin API of this Tazel.</summary>
    public static string PluginApiVersion { get; } = PluginPackages.ApiVersion.ToString(3);

    /// <summary>The plugins of the session.</summary>
    public IReadOnlyList<PreparedPlugin> Plugins { get; }

    public string Identity { get; }

    public IReadOnlyList<string> References => Plugins.SelectMany(plugin => plugin.References).ToList();

    public IReadOnlyList<string> Imports { get; private set; } = [];

    /// <summary>
    /// Whether the steps of this module may run programs: a module's own project code may (it runs as the user, or in the
    /// MicroVM), a module with plugins only when every one of its plugins is trusted to.
    /// </summary>
    public bool MayRunPrograms => Plugins.All(plugin => plugin.Capabilities.HasFlag(PluginCapabilities.RunPrograms));

    /// <summary>The worker's version, once it answered.</summary>
    public string? WorkerVersion => _connection?.Welcome.WorkerVersion;

    /// <summary>Starts the worker, loads and applies every plugin; the plugins' status lines go to <paramref name="status"/>.</summary>
    public async Task StartAsync(Action<string> status, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(status);
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            _connection = await ConnectAsync(status, cancel).ConfigureAwait(false);
            _started = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ModuleGlobals> RunModuleAsync(string shown, byte[] image, IEnvironmentValues? environment, CancellationToken cancel)
    {
        var request = new EvaluateRequest(ScriptKind.Module, shown, "", image, PlatformWire.Encode(_build.Platform), (int)_build.Mode, []);
        var reply = await EvaluateAsync(request, environment, cancel).ConfigureAwait(false);
        if (reply.Targets.Count != 0 || reply.Toolchains.Count != 0)
        {
            throw new PluginHostException($"{shown}: tazel-plugin-host says a MODULE.csx declared targets");
        }

        return Decode<ModuleGlobals>(reply.ModuleGlobals, shown, null);
    }

    public async Task RunBuildAsync(
        string shown, DeclarationScope scope, byte[] image, BuildContext build, IEnvironmentValues? environment, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(build);
        var request = new EvaluateRequest(ScriptKind.Build, shown, scope.PackagePath, image, PlatformWire.Encode(build.Platform), (int)build.Mode,
            Plugins.Select(plugin => plugin.Id).ToList(), build.SettingsRegistry.Overrides,
            build.SettingsRegistry.Declared.Values.Select(setting => new KnownSetting(setting.Label, setting.Kind,
                BuildSettingsRegistry.ToTexts(setting.Kind, setting.EffectiveValue), setting.Place)).ToList(),
            scope.Repository);
        EvaluatedReply reply;
        try
        {
            reply = await EvaluateAsync(request, environment, cancel).ConfigureAwait(false);
        }
        catch (ProjectException error) when (error.InnerException is PluginHostFailure failure)
        {
            Miss(failure.MissingSettings);
            throw;
        }

        Miss(reply.MissingSettings ?? []);

        void Miss(IEnumerable<string> settings)
        {
            foreach (var setting in settings)
            {
                build.SettingsRegistry.Miss(setting);
            }
        }

        if (reply.ModuleGlobals.Length != 0)
        {
            throw new PluginHostException($"{shown}: tazel-plugin-host says a BUILD.csx set module globals");
        }

        var evaluation = new Evaluation(request, environment);
        foreach (var target in reply.Targets)
        {
            var (family, kind) = ((Family)target.Family, (TargetKind)target.Kind);
            if (!Enum.IsDefined(family) || !Enum.IsDefined(kind) || !SettingsTypes.TryGetValue((family, kind), out var expected))
            {
                throw new PluginHostException($"{shown}: tazel-plugin-host declared a target of the family {target.Family} and kind {target.Kind}");
            }

            var step = kind == TargetKind.Step;
            if (step != (target.StepHandle != 0))
            {
                throw new PluginHostException($"{shown}: tazel-plugin-host declared {target.Name} with a step handle that does not fit it");
            }

            var name = target.Name;
            var settings = (TargetSettings)Decode(target.Settings, expected, shown,
                step ? (_, property) => property.Name == nameof(StepSettings.Run) ? Proxy(evaluation, name) : null : null);
            if (step && ((StepSettings)settings).Run is null)
            {
                throw new PluginHostException($"{shown}: the step {name} has no work");
            }

            if (step && !evaluation.Steps.TryAdd(name, (target.Settings, target.StepHandle)))
            {
                throw new PluginHostException($"{shown}: tazel-plugin-host declared the step {name} twice");
            }

            var label = scope.Claim(name, target.Line);
            scope.Targets.Add(new TargetDeclaration(family, kind, name, label, settings, scope.File, target.Line));
        }

        foreach (var toolchain in reply.Toolchains)
        {
            var family = (Family)toolchain.Family;
            if (!ToolchainTypes.TryGetValue(family, out var expected))
            {
                throw new PluginHostException($"{shown}: tazel-plugin-host declared a toolchain of the family {toolchain.Family}");
            }

            var settings = Decode(toolchain.Settings, expected, shown, null);
            var label = scope.Claim(toolchain.Name, toolchain.Line);
            scope.Toolchains.Add(new ToolchainDeclaration(family, toolchain.Name, label, settings, scope.File, toolchain.Line));
            _ = label;
        }

        foreach (var definition in reply.Definitions ?? [])
        {
            var value = Decode(definition.Value, typeof(object), shown, null);
            if (value is not (Platform or ConstraintSetting or ConstraintValue))
            {
                throw new PluginHostException($"{shown}: tazel-plugin-host declared {definition.Name} as a {value.GetType().Name}");
            }

            scope.Claim(definition.Name, definition.Line);
            scope.Definitions.Add(new DefinitionDeclaration(definition.Name, value, scope.File, definition.Line));
        }

        foreach (var setting in reply.Settings ?? [])
        {
            Declare(setting, shown, scope, build.SettingsRegistry);
        }

        if (evaluation.Steps.Count > 0)
        {
            lock (_journal)
            {
                _journal.Add(evaluation);
            }
        }
    }

    // What the worker says a file declared is taken as a declaration of that file: a setting of its package, with a
    // default that fits, and its value worked out here from the command line of this Tazel.
    private static void Declare(DeclaredSetting setting, string shown, DeclarationScope scope, BuildSettingsRegistry registry)
    {
        var (name, kind) = (setting.Name, setting.Kind);
        var value = BuildSettingsRegistry.FromTexts(kind, setting.Default);
        if (!BuildSettingsRegistry.IsValidSettingName(name) || value is null ||
            (setting.Allowed is not null && kind != BuildSettingKind.String) ||
            ((setting.Min ?? setting.Max) is not null && kind != BuildSettingKind.Int))
        {
            throw new PluginHostException($"{shown}: tazel-plugin-host declared the build setting '{name}', which Tazel does not take");
        }

        try
        {
            var (label, place) = (scope.CanonicalLabelOf(name), scope.Place(setting.Line));
            scope.ClaimSetting(name, setting.Line);
            BuildSettingsRegistry.ValidateDefault(label, kind, value, setting.Allowed, setting.Min, setting.Max, place);
            registry.Declare(label, kind, value, setting.Allowed, setting.Min, setting.Max, place);
        }
        catch (DslException error)
        {
            throw new PluginHostException($"{shown}: tazel-plugin-host declared a build setting Tazel does not take: {error.Message}", error);
        }
    }

    /// <summary>Asks the worker to end; a worker that does not end is stopped.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _stopped ??= "the session of tazel-plugin-host is closed";
            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
                _connection = null;
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    /// <summary>Runs the step <paramref name="name"/> of <paramref name="evaluation"/> with Tazel's context of it.</summary>
    private async Task RunStepAsync(Evaluation evaluation, string name, IStepContext context, CancellationToken cancel)
    {
        var connection = await CurrentAsync(cancel).ConfigureAwait(false);
        var handle = evaluation.Steps[name].Handle;
        var request = new RunStepRequest(handle, context.Label, context.ModuleRoot, context.PackageDirectory, context.OutputDirectory,
            context.Inputs, context.Dependencies, PlatformWire.Encode(context.Platform), (int)context.Mode);
        byte[] body;
        try
        {
            body = await connection.RequestAsync(PluginHostMessageKind.RunStep, PluginHostProtocol.Encode(request),
                PluginHostMessageKind.StepDone, new StepObserver(context, MayRunPrograms, Plugins), null, cancel).ConfigureAwait(false);
        }
        catch (PluginHostException error)
        {
            throw new PluginException($"tazel-plugin-host ended while {context.Label} ran, so nothing it made is taken: {error.Message}", error);
        }
        catch (PluginHostFailure error)
        {
            throw new PluginException($"tazel-plugin-host refused to run {context.Label}: {error.Message}", error);
        }

        var done = PluginHostProtocol.DecodeStepDone(body);
        switch (done.Outcome)
        {
            case StepOutcome.Succeeded:
                return;
            case StepOutcome.Reported:
                throw new PluginException(done.Message);
            case StepOutcome.Canceled:
                throw new OperationCanceledException(cancel);
            default:
                throw new PluginException($"{context.Label}: the step threw {done.Message}");
        }
    }

    private Func<IStepContext, CancellationToken, Task> Proxy(Evaluation evaluation, string name) =>
        (context, cancel) => RunStepAsync(evaluation, name, context, cancel);

    private async Task<EvaluatedReply> EvaluateAsync(EvaluateRequest request, IEnvironmentValues? environment, CancellationToken cancel)
    {
        var connection = await CurrentAsync(cancel).ConfigureAwait(false);
        try
        {
            var body = await connection.RequestAsync(PluginHostMessageKind.Evaluate, PluginHostProtocol.Encode(request),
                PluginHostMessageKind.Evaluated, new EvaluateObserver(environment), RequestTimeout, cancel).ConfigureAwait(false);
            return PluginHostProtocol.DecodeEvaluated(body);
        }
        catch (PluginHostFailure error) when (error.Kind == FailureKind.CommandLine)
        {
            throw new BuildSettingCliException(error.Message, error);
        }
        catch (PluginHostFailure error)
        {
            throw new ProjectException(error.Message, error);
        }
        catch (PluginHostProtocolException error)
        {
            connection.Break($"tazel-plugin-host answered with a broken message: {error.Message}");
            throw new PluginHostException($"{request.ShownPath}: tazel-plugin-host answered with a broken message: {error.Message}", error);
        }
    }

    /// <summary>The connection, a new worker when the last one died, with its plugins and steps as they were.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Owned by _connection on success; disposed asynchronously in finally on failure.")]
    private async Task<PluginHostConnection> CurrentAsync(CancellationToken cancel)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new PluginHostException(_stopped ?? "the session of tazel-plugin-host is closed");
        }

        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_stopped is { } stopped)
            {
                throw new PluginHostException(stopped);
            }

            if (!_started)
            {
                throw new InvalidOperationException("the session was not started");
            }

            if (_connection is { Broken: null } current)
            {
                return current;
            }

            var why = _connection?.Broken;
            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
                _connection = null;
            }

            if (++_restarts > MaxRestarts)
            {
                _stopped = $"tazel-plugin-host died {MaxRestarts + 1} times, so no more of this module's plugin work runs: {why}";
                throw new PluginHostException(_stopped);
            }

            var connection = await ConnectAsync(_ => { }, cancel).ConfigureAwait(false);
            try
            {
                await ReplayAsync(connection, cancel).ConfigureAwait(false);
                _connection = connection;
                connection = null;
                return _connection;
            }
            finally
            {
                if (connection is not null)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PluginHostConnection> ConnectAsync(Action<string> status, CancellationToken cancel)
    {
        var transport = await _start(cancel).ConfigureAwait(false);
        PluginHostConnection connection;
        try
        {
            connection = await PluginHostConnection.OpenAsync(transport, PluginApiVersion, cancel).ConfigureAwait(false);
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        try
        {
            var imports = new List<string>();
            foreach (var plugin in Plugins)
            {
                var manifest = plugin.Manifest;
                await Ask(connection, PluginHostMessageKind.LoadPlugin, PluginHostProtocol.Encode(new LoadPluginRequest(
                    plugin.Id, manifest.Group, manifest.Name, manifest.Version, plugin.Directory, manifest.EntryAssembly, plugin.Files)),
                    PluginHostMessageKind.Loaded, PluginHostObserver.None, plugin.Shown, cancel).ConfigureAwait(false);
            }

            foreach (var plugin in Plugins)
            {
                var body = await Ask(connection, PluginHostMessageKind.ApplyPlugin, PluginHostProtocol.Encode(new ApplyPluginRequest(
                    plugin.Id, PlatformWire.Encode(_build.Platform), (int)_build.Mode, _moduleRoot)), PluginHostMessageKind.Applied,
                    new ApplyObserver(plugin.Id, status), plugin.Shown, cancel).ConfigureAwait(false);
                foreach (var import in PluginHostProtocol.DecodeApplied(body).Imports)
                {
                    if (import.Length == 0 || import.Split('.').Any(part => part.Length == 0 || !part.All(c => char.IsLetterOrDigit(c) || c == '_')))
                    {
                        throw new PluginHostException($"{plugin.Shown}: '{import}' is not a namespace");
                    }

                    if (!imports.Contains(import, StringComparer.Ordinal))
                    {
                        imports.Add(import);
                    }
                }
            }

            if (_started && !imports.SequenceEqual(Imports, StringComparer.Ordinal))
            {
                throw new PluginHostException("the plugins asked for other imports after tazel-plugin-host started again");
            }

            Imports = imports;
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<byte[]> Ask(
        PluginHostConnection connection, PluginHostMessageKind kind, byte[] body, PluginHostMessageKind answer, PluginHostObserver observer,
        string shown, CancellationToken cancel)
    {
        try
        {
            return await connection.RequestAsync(kind, body, answer, observer, RequestTimeout, cancel).ConfigureAwait(false);
        }
        catch (PluginHostFailure error) when (kind == PluginHostMessageKind.ApplyPlugin && error.Kind != FailureKind.Refused)
        {
            throw new ProjectException($"{shown}: the plugin failed when it was applied: {error.Message}", error);
        }
        catch (PluginHostFailure error)
        {
            throw new ProjectException($"{shown}: {error.Message}", error);
        }
    }

    /// <summary>Runs again every BUILD.csx that declared steps, which must declare the same steps as before.</summary>
    private async Task ReplayAsync(PluginHostConnection connection, CancellationToken cancel)
    {
        List<Evaluation> journal;
        lock (_journal)
        {
            journal = [.. _journal];
        }

        foreach (var evaluation in journal)
        {
            var body = await connection.RequestAsync(PluginHostMessageKind.Evaluate, PluginHostProtocol.Encode(evaluation.Request),
                PluginHostMessageKind.Evaluated, new EvaluateObserver(evaluation.Environment), RequestTimeout, cancel).ConfigureAwait(false);
            var steps = PluginHostProtocol.DecodeEvaluated(body).Targets.Where(target => target.StepHandle != 0).ToList();
            if (steps.Count != evaluation.Steps.Count || steps.Any(step =>
                    !evaluation.Steps.TryGetValue(step.Name, out var before) || !before.Settings.AsSpan().SequenceEqual(step.Settings)))
            {
                throw new PluginHostException(
                    $"{evaluation.Request.ShownPath} declared other steps after tazel-plugin-host started again, so its steps do not run");
            }

            foreach (var step in steps)
            {
                evaluation.Steps[step.Name] = (step.Settings, step.StepHandle);
            }
        }
    }

    private static T Decode<T>(byte[] bytes, string shown, Func<Type, PropertyInfo, object?>? delegates)
        where T : class => (T)Decode(bytes, typeof(T), shown, delegates);

    private static object Decode(byte[] bytes, Type type, string shown, Func<Type, PropertyInfo, object?>? delegates)
    {
        try
        {
            return DslValueCodec.Decode(bytes, type, delegates)
                ?? throw new PluginHostException($"{shown}: tazel-plugin-host sent no {type.Name}");
        }
        catch (PluginHostProtocolException error)
        {
            throw new PluginHostException($"{shown}: tazel-plugin-host sent a {type.Name} Tazel does not take: {error.Message}", error);
        }
    }

    /// <summary>A BUILD.csx that declared steps, kept so that a new worker can declare them again.</summary>
    private sealed class Evaluation(EvaluateRequest request, IEnvironmentValues? environment)
    {
        public EvaluateRequest Request { get; } = request;

        public IEnvironmentValues? Environment { get; } = environment;

        /// <summary>The steps by name: their settings as the worker encoded them, and their handle in the current worker.</summary>
        public Dictionary<string, (byte[] Settings, uint Handle)> Steps { get; } = new(StringComparer.Ordinal);
    }

    private sealed class ApplyObserver(string plugin, Action<string> status) : PluginHostObserver
    {
        public override void Status(string text) => status($"{plugin}: {text}");
    }

    /// <summary>A project file may ask for the values of its module's tazel_envs.txt, and nothing else.</summary>
    private sealed class EvaluateObserver(IEnvironmentValues? environment) : PluginHostObserver
    {
        public override Task<EnvironmentValueReply> EnvironmentValueAsync(EnvironmentValueRequest request, CancellationToken cancel) =>
            Task.Run(() =>
            {
                try
                {
                    return new EnvironmentValueReply(environment?.Get(request.Name), null);
                }
                catch (DslException error)
                {
                    return new EnvironmentValueReply(null, error.Message);
                }
            }, cancel);
    }

    /// <summary>
    /// What a step may ask: its log, and, when its plugins are trusted to, programs Tazel runs for it through the
    /// execution of the build (inside the MicroVM when a sandbox is asked for), directly, with an argument list, in its
    /// module or output directory.
    /// </summary>
    internal sealed class StepObserver(IStepContext context, bool mayRunPrograms, IReadOnlyList<PreparedPlugin> plugins) : PluginHostObserver
    {
        /// <summary>The most arguments a program a step runs may have.</summary>
        public const int MaxArguments = 4096;

        public override void Log(string text) => context.Log(text);

        public override async Task<ProgramReply> RunProgramAsync(ProgramRequest request, CancellationToken cancel)
        {
            if (!mayRunPrograms)
            {
                return new ProgramReply(-1, "", Untrusted(request.Program));
            }

            if (request.Program.Length == 0 || request.Arguments.Count > MaxArguments ||
                request.Arguments.Prepend(request.Program).Any(argument => argument.Contains('\0', StringComparison.Ordinal)))
            {
                return new ProgramReply(-1, "", $"{context.Label}: a step asked to run a program with an empty name, a NUL or over {MaxArguments} arguments");
            }

            if (request.WorkingDirectory is { } directory && !Inside(directory, context.ModuleRoot) && !Inside(directory, context.OutputDirectory))
            {
                return new ProgramReply(-1, "", $"{context.Label}: {directory} is outside the module and the step's output directory");
            }

            try
            {
                var run = await context.RunAsync(request.Program, request.Arguments, request.WorkingDirectory, cancel).ConfigureAwait(false);
                return new ProgramReply(run.ExitCode, run.Output, null);
            }
            catch (PluginException error)
            {
                return new ProgramReply(-1, "", error.Message);
            }
        }

        public override Task<FindProgramReply> FindProgramAsync(FindProgramRequest request, CancellationToken cancel) =>
            Task.FromResult(new FindProgramReply(mayRunPrograms ? context.FindProgram(request.Name) : null));

        private string Untrusted(string program)
        {
            var untrusted = plugins.Where(plugin => !plugin.Capabilities.HasFlag(PluginCapabilities.RunPrograms)).ToList();
            return $"{context.Label} asked to run {program}, and {string.Join(", ", untrusted.Select(plugin => plugin.Id))} " +
                $"{(untrusted.Count == 1 ? "is" : "are")} not trusted to run programs; if you trust " +
                $"{(untrusted.Count == 1 ? "it" : "them")} to: tazel plugins trust --allow-programs " +
                string.Join(' ', untrusted.Select(plugin => plugin.Shown));
        }

        internal static bool Inside(string path, string root)
        {
            if (!Path.IsPathFullyQualified(path))
            {
                return false;
            }

            var full = Dsl.Configuration.ConfigurationResolver.Canonical(path).TrimEnd(Path.DirectorySeparatorChar);
            var top = Dsl.Configuration.ConfigurationResolver.Canonical(root).TrimEnd(Path.DirectorySeparatorChar);
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(full, top, comparison) ||
                full.StartsWith(top + Path.DirectorySeparatorChar, comparison);
        }
    }
}
