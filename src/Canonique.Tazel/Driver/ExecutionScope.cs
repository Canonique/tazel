// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.PluginHost;

namespace Canonique.Tazel.Driver;

/// <summary>Runs programs for the build: on this machine, or inside the MicroVM.</summary>
internal interface ICommandRunner
{
    /// <summary>Whether what runs is inside the MicroVM.</summary>
    bool Isolated { get; }

    /// <summary>
    /// Runs <paramref name="command"/> in <paramref name="directory"/> with <paramref name="environment"/>, keeping what it
    /// prints, stopped after <paramref name="timeout"/>.
    /// </summary>
    Task<ProcessResult> RunAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, TimeSpan? timeout, CancellationToken cancel);

    /// <summary>Runs <paramref name="command"/> and keeps its output apart from its errors.</summary>
    Task<(int ExitCode, string Output, string Errors)> CaptureAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancel);

    /// <summary>Runs <paramref name="command"/> with its output going to Tazel's, as <c>tazel run</c> does; its exit status.</summary>
    Task<int> RunAttachedAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancel);

    /// <summary>The full path of a program where commands run, or null.</summary>
    string? Which(string name);
}

/// <summary>Programs on this machine, as Tazel ran them before the MicroVM.</summary>
internal sealed class HostCommandRunner : ICommandRunner
{
    public static HostCommandRunner Instance { get; } = new();

    public bool Isolated => false;

    public Task<ProcessResult> RunAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, TimeSpan? timeout, CancellationToken cancel) =>
        Processes.RunAsync(command, directory, environment, timeout, cancel);

    public Task<(int ExitCode, string Output, string Errors)> CaptureAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancel) =>
        Processes.CaptureAsync(command, directory, environment, cancel);

    public Task<int> RunAttachedAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancel) =>
        Task.FromResult(Processes.RunAttached(command, directory, environment));

    public string? Which(string name) => Host.Which(name);
}

/// <summary>
/// Programs inside the MicroVM: directly, with an argument list, with the guest's environment and nothing of the host's
/// beyond the variables of the action, in a directory the guest may write. What a command prints is kept up to the
/// limit of a captured action output (16 MiB) and the rest is drained and dropped, so a command never blocks on it.
/// </summary>
internal sealed class GuestCommandRunner(MicroVmInstance instance, Stream? terminalOutput = null, Stream? terminalErrors = null) : ICommandRunner
{
    /// <summary>The most of a command's output kept.</summary>
    public const int MaxOutput = 16 * 1024 * 1024;

    // The variables of the host the guest replaces with its own.
    private static readonly string[] HostOnly =
        ["PATH", "HOME", "TMPDIR", "TMP", "TEMP", "LANG", "SYSTEMROOT", "SystemRoot", "WINDIR", "DEVELOPER_DIR", "SDKROOT", "INCLUDE", "LIB", "LIBPATH",
            "ProgramData", "SystemDrive"];

    public bool Isolated => true;

    /// <summary>The environment of a command inside: the guest's own, with the action's variables that are not the host's.</summary>
    public static Dictionary<string, string> GuestEnvironment(IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var guest = new Dictionary<string, string>(MicroVM.GuestDefaults.Environment, StringComparer.Ordinal);
        foreach (var (name, value) in environment)
        {
            if (!HostOnly.Contains(name, StringComparer.Ordinal))
            {
                guest[name] = value;
            }
        }

        return guest;
    }

    public async Task<ProcessResult> RunAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, TimeSpan? timeout, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        if (timeout is { } span)
        {
            limit.CancelAfter(span);
        }

        using var output = new BoundedOutput(MaxOutput);
        try
        {
            var status = await instance.RunAsync(command, GuestEnvironment(environment), directory, output, output, limit.Token).ConfigureAwait(false);
            return new ProcessResult(status, output.Text);
        }
        catch (OperationCanceledException)
        {
            return new ProcessResult(-1, output.Text, TimedOut: !cancel.IsCancellationRequested, Canceled: cancel.IsCancellationRequested);
        }
        catch (MicroVMException error)
        {
            return new ProcessResult(-1, output.Text + $"{command[0]} could not run in the MicroVM: {error.Message}\n");
        }
    }

    public async Task<(int ExitCode, string Output, string Errors)> CaptureAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var output = new BoundedOutput(MaxOutput);
        using var errors = new BoundedOutput(MaxOutput);
        try
        {
            var status = await instance.RunAsync(command, GuestEnvironment(environment), directory, output, errors, cancel).ConfigureAwait(false);
            return (status, output.Text, errors.Text);
        }
        catch (MicroVMException error)
        {
            return (-1, output.Text, errors.Text + $"{command[0]} could not run in the MicroVM: {error.Message}");
        }
    }

    public async Task<int> RunAttachedAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancel)
    {
        using var ownedOutput = terminalOutput is null ? Console.OpenStandardOutput() : null;
        using var ownedErrors = terminalErrors is null ? Console.OpenStandardError() : null;
        return await instance.RunAsync(
            command,
            GuestEnvironment(environment),
            directory,
            terminalOutput ?? ownedOutput!,
            terminalErrors ?? ownedErrors!,
            cancel).ConfigureAwait(false);
    }

    /// <summary>A program by its absolute path, as the guest sees the host's <c>/usr</c> and the shared directories; a name is searched on the guest's PATH.</summary>
    public string? Which(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Contains('/', StringComparison.Ordinal))
        {
            return Path.IsPathFullyQualified(name) && File.Exists(name) ? name : null;
        }

        return MicroVMProtocol.DefaultPath.Split(':').Select(directory => Path.Combine(directory, name))
            .FirstOrDefault(candidate => candidate.StartsWith("/usr/", StringComparison.Ordinal) && File.Exists(candidate) &&
                (OperatingSystem.IsWindows() || (File.GetUnixFileMode(candidate) & UnixFileMode.UserExecute) != UnixFileMode.None));
    }

    /// <summary>A stream that keeps the first bytes written to it, then drops the rest and says so.</summary>
    private sealed class BoundedOutput(int limit) : Stream
    {
        private readonly System.Threading.Lock _gate = new();
        private readonly MemoryStream _kept = new();
        private bool _truncated;

        public string Text
        {
            get
            {
                lock (_gate)
                {
                    return Encoding.UTF8.GetString(_kept.GetBuffer(), 0, (int)_kept.Length) +
                        (_truncated ? $"\n[the output was cut at {limit} bytes]\n" : "");
                }
            }
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                var room = (int)Math.Max(0, limit - _kept.Length);
                _kept.Write(buffer, offset, Math.Min(room, count));
                _truncated |= count > room;
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.ToArray(), 0, buffer.Length);
            return ValueTask.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_gate)
                {
                    _kept.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Where one command of Tazel runs what a project brings: on this machine, or, when <c>sandboxing-with-microvm</c> holds,
/// inside one MicroVM shared by the whole command, started on first need. With a sandbox, MODULE.csx and BUILD.csx run
/// in <c>tazel-plugin-host</c> inside it, and so do plugins, the build's actions and tests, the steps' programs, the
/// programs of tazel_envs.txt, <c>tazel run</c> and <c>tazel tool launch</c>; Tazel itself resolves, schedules, checks
/// and reports. A MicroVM that cannot start fails the command; nothing falls back to the host.
/// </summary>
internal sealed class ExecutionScope : IAsyncDisposable
{
    private static readonly AsyncLocal<ExecutionScope?> CurrentScope = new();
    private static readonly ExecutionScope HostScope = new(null, new TazelOptions(), "", _ => { });

    private readonly SemaphoreSlim _machine = new(1, 1);
    private readonly SemaphoreSlim _scripts = new(1, 1);
    private readonly List<IAsyncDisposable> _owned = [];
    private readonly string _shared;
    private readonly Action<string> _status;
    private IMicroVmBackend? _backend;
    private MicroVmInstance? _instance;
    private PluginHostSession? _plain;
    private bool _disposed;

    private ExecutionScope(string? sandboxFile, TazelOptions options, string shared, Action<string> status)
    {
        SandboxFile = sandboxFile;
        Options = options;
        _shared = shared;
        _status = status;
    }

    /// <summary>The scope of the command that is running; outside a command, this machine.</summary>
    public static ExecutionScope Current => CurrentScope.Value ?? HostScope;

    /// <summary>The file that asks for the sandbox, or null when there is none.</summary>
    public string? SandboxFile { get; }

    /// <summary>Whether what a project brings runs inside the MicroVM.</summary>
    public bool Sandboxed => SandboxFile is not null;

    /// <summary>The effective options of the command.</summary>
    public TazelOptions Options { get; }

    /// <summary>
    /// The scope of a command run in <paramref name="workingDirectory"/>: its options decide; the MicroVM, when one is
    /// needed, sees the module the directory is in, or the directory itself outside a module.
    /// </summary>
    public static ExecutionScope For(string workingDirectory, Action<string> status)
    {
        var (options, file) = TazelOptionsFile.Effective(workingDirectory);
        string shared;
        try
        {
            shared = Project.ModuleFiles.FindRoot(workingDirectory);
        }
        catch (Project.ProjectException)
        {
            shared = Path.GetFullPath(workingDirectory);
        }

        return new ExecutionScope(file, options, shared, status);
    }

    /// <summary>A scope with a sandbox asked for by <paramref name="sandboxFile"/>, seeing <paramref name="shared"/>; for tests.</summary>
    public static ExecutionScope Sandbox(string sandboxFile, TazelOptions options, string shared, Action<string> status) =>
        new(sandboxFile, options, shared, status);

    /// <summary>Makes <paramref name="scope"/> the current one until the result is disposed.</summary>
    public static IDisposable Enter(ExecutionScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var previous = CurrentScope.Value;
        CurrentScope.Value = scope;
        return new Restore(() => CurrentScope.Value = previous);
    }

    /// <summary>Where the build's programs run: this machine, or the MicroVM, started now if it is not yet.</summary>
    public async Task<ICommandRunner> RunnerAsync(CancellationToken cancel) =>
        Sandboxed ? new GuestCommandRunner(await InstanceAsync(cancel).ConfigureAwait(false)) : HostCommandRunner.Instance;

    /// <summary>
    /// The environment the build's actions run with. Inside the MicroVM it is the guest's, with the guest image's
    /// identity, so an action's fingerprint changes with the guest it runs in.
    /// </summary>
    public async Task<Dictionary<string, string>> ActionEnvironmentAsync(CancellationToken cancel)
    {
        var host = Processes.ForActions();
        if (!Sandboxed)
        {
            return host;
        }

        var guest = GuestCommandRunner.GuestEnvironment(host);
        guest["TAZEL_GUEST_IMAGE"] = await GuestIdentityAsync(cancel).ConfigureAwait(false);
        return guest;
    }

    /// <summary>The identity of the guest image the MicroVM boots, checked without booting it.</summary>
    public async Task<string> GuestIdentityAsync(CancellationToken cancel) =>
        _instance?.GuestIdentity ?? await Backend().GuestIdentityAsync(cancel).ConfigureAwait(false);

    /// <summary>Starts a <c>tazel-plugin-host</c>: a process of this machine, or a process inside the MicroVM.</summary>
    public async Task<IPluginHostTransport> StartWorkerAsync(CancellationToken cancel)
    {
        if (!Sandboxed)
        {
            return ProcessPluginHostTransport.Start();
        }

        var instance = await InstanceAsync(cancel).ConfigureAwait(false);
        return await GuestPluginHostTransport.StartAsync(instance, _shared, cancel).ConfigureAwait(false);
    }

    /// <summary>A started session for <paramref name="plugins"/> of the module at <paramref name="moduleRoot"/>, closed with the scope.</summary>
    public async Task<PluginHostSession> SessionAsync(
        IReadOnlyList<PreparedPlugin> plugins, string moduleRoot, BuildContext build, Action<string> status, CancellationToken cancel)
    {
        var session = new PluginHostSession(plugins, StartWorkerAsync, moduleRoot, build);
        Own(session);
        await session.StartAsync(status, cancel).ConfigureAwait(false);
        return session;
    }

    /// <summary>
    /// With a sandbox, the worker that runs project files of modules without plugins inside the MicroVM; null without
    /// a sandbox, where they run in Tazel as the user's own code.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "PluginHostSession is owned by _plain and disposed asynchronously on error or in ExecutionScope.DisposeAsync.")]
    public async Task<IScriptWorker?> ScriptWorkerAsync(BuildContext build, CancellationToken cancel)
    {
        if (!Sandboxed)
        {
            return null;
        }

        await _scripts.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_plain is null)
            {
                var session = new PluginHostSession([], StartWorkerAsync, _shared, build);
                try
                {
                    await session.StartAsync(_status, cancel).ConfigureAwait(false);
                    _plain = session;
                    session = null;
                }
                finally
                {
                    if (session is not null)
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            return _plain;
        }
        finally
        {
            _scripts.Release();
        }
    }

    /// <summary>Closes the sessions and powers the MicroVM off.</summary>
    public async ValueTask DisposeAsync()
    {
        List<IAsyncDisposable> owned;
        lock (_owned)
        {
            _disposed = true;
            owned = [.. _owned];
            _owned.Clear();
        }

        foreach (var item in Enumerable.Reverse(owned))
        {
            await item.DisposeAsync().ConfigureAwait(false);
        }

        if (_plain is not null)
        {
            await _plain.DisposeAsync().ConfigureAwait(false);
            _plain = null;
        }

        if (_instance is not null)
        {
            await _instance.DisposeAsync().ConfigureAwait(false);
            _instance = null;
        }

        _machine.Dispose();
        _scripts.Dispose();
    }

    private void Own(IAsyncDisposable item)
    {
        lock (_owned)
        {
            ObjectDisposedException.ThrowIf(_disposed && this != HostScope, this);
            _owned.Add(item);
        }
    }

    private IMicroVmBackend Backend()
    {
        if (!Sandboxed)
        {
            throw new InvalidOperationException("this command runs without a MicroVM");
        }

        return _backend ??= MicroVmBackends.Select();
    }

    private async Task<MicroVmInstance> InstanceAsync(CancellationToken cancel)
    {
        if (_instance is { } running)
        {
            return running;
        }

        await _machine.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_instance is null)
            {
                var backend = Backend();
                var size = new MicroVMSize(Options.MicroVMMemory.Amount ?? 1024,
                    Options.MicroVMCpus.Amount ?? Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
                var settings = new MicroVmSettings([new SharedDirectory(_shared, ReadOnly: false)], size, Options.MicroVMNetwork);
                MicroVmBackends.Check(backend, settings, SandboxFile!);
                _status($"starting the MicroVM ({size.MemoryMiB} MiB, {size.Processors} processor{(size.Processors == 1 ? "" : "s")})");
                _instance = await backend.CreateAsync(settings, cancel).ConfigureAwait(false);
            }

            return _instance;
        }
        finally
        {
            _machine.Release();
        }
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
