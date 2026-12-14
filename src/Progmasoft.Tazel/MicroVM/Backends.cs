// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Progmasoft.Tazel.PluginHost;

namespace Progmasoft.Tazel.MicroVM;

/// <summary>What a backend can give a MicroVM, as probed on this machine.</summary>
/// <param name="Network">Whether it can give the guest a network.</param>
/// <param name="MaxMemoryMiB">The most memory a guest may have.</param>
/// <param name="MaxProcessors">The most processors a guest may have.</param>
/// <param name="Sessions">Whether a command inside can keep its standard input open (what the plugin host needs).</param>
/// <param name="Guest">The operating system and architecture of the guest, such as <c>linux-x86_64</c>.</param>
internal sealed record MicroVmCapabilities(bool Network, int MaxMemoryMiB, int MaxProcessors, bool Sessions, string Guest);

/// <summary>What a MicroVM is asked for: the host directories it sees, its size, and whether it reaches the network.</summary>
internal sealed record MicroVmSettings(IReadOnlyList<SharedDirectory> Shares, MicroVMSize Size, bool Network);

/// <summary>A command inside a MicroVM whose standard input stays open: the plugin host runs as one.</summary>
internal interface IGuestSession : IAsyncDisposable
{
    /// <summary>What the host writes to the command's standard input.</summary>
    Stream Input { get; }

    /// <summary>What the command writes to its standard output.</summary>
    Stream Output { get; }

    /// <summary>Completes with the command's exit status; a broken connection throws <see cref="MicroVMException"/>.</summary>
    Task<int> Exited { get; }

    /// <summary>The end of what the command wrote to its standard error.</summary>
    string Diagnostics { get; }

    /// <summary>Stops the command and what it started.</summary>
    void Kill();
}

/// <summary>A running MicroVM: commands run inside it, with only what it was given to see.</summary>
internal abstract class MicroVmInstance : IAsyncDisposable
{
    /// <summary>The SHA-256 identity of the guest image, which the fingerprints of actions run inside include.</summary>
    public abstract string GuestIdentity { get; }

    /// <summary>Runs a command inside; its output and errors go to the streams. Returns its exit status.</summary>
    public abstract Task<int> RunAsync(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, Stream output, Stream errors,
        CancellationToken cancel);

    /// <summary>Starts a command inside whose standard input stays open.</summary>
    public abstract Task<IGuestSession> OpenAsync(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, CancellationToken cancel);

    /// <summary>Powers the MicroVM off and stops what is left of it.</summary>
    public abstract ValueTask DisposeAsync();
}

/// <summary>A way of running MicroVMs on a kind of host.</summary>
internal interface IMicroVmBackend
{
    /// <summary>The name, such as <c>cloud-hypervisor</c>.</summary>
    string Name { get; }

    /// <summary>Why the backend cannot run here, from a real probe of this machine (privileges, hardware); null when it can.</summary>
    string? Unavailable();

    /// <summary>What it can give a guest here.</summary>
    MicroVmCapabilities GetCapabilities();

    /// <summary>The identity of the guest image it would boot, checked, without booting it.</summary>
    Task<string> GuestIdentityAsync(CancellationToken cancel);

    /// <summary>Boots a MicroVM with <paramref name="settings"/>, which must fit the capabilities.</summary>
    Task<MicroVmInstance> CreateAsync(MicroVmSettings settings, CancellationToken cancel);
}

/// <summary>
/// The backends of this host and the choice among them. A backend is chosen only when its probe passes; when none
/// does, or the settings ask for more than the chosen one gives (a network, more memory or processors), the command
/// fails before anything runs. There is no fallback to the host, to a weaker isolation or to another guest.
/// </summary>
internal static class MicroVmBackends
{
    private static readonly AsyncLocal<IMicroVmBackend?> Override = new();

    /// <summary>The candidate backends of this host, in the order they are tried.</summary>
    public static IReadOnlyList<IMicroVmBackend> ForHost()
    {
        if (Override.Value is { } chosen)
        {
            return [chosen];
        }

        if (OperatingSystem.IsLinux())
        {
            return [new CloudHypervisorBackend()];
        }

        var (name, reason) = OperatingSystem.IsMacOS()
            ? ("virtualization-framework", "Tazel's MicroVM on macOS (Virtualization.framework) is not built yet")
            : OperatingSystem.IsWindows()
                ? ("host-compute-service", "Tazel's MicroVM on Windows (the Host Compute Service of Hyper-V) is not built yet")
                : OperatingSystem.IsFreeBSD()
                    ? ("bhyve", "Tazel's MicroVM on FreeBSD (bhyve) is not built yet")
                    : ("none", $"Tazel has no MicroVM for {RuntimeInformation.OSDescription}");
        return [new UnsupportedBackend(name, reason)];
    }

    /// <summary>Makes <paramref name="backend"/> the only backend for this flow of work until the result is disposed; for tests.</summary>
    public static IDisposable Use(IMicroVmBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        var previous = Override.Value;
        Override.Value = backend;
        return new Restore(() => Override.Value = previous);
    }

    /// <summary>The first backend whose probe passes; none is an error that names why each failed.</summary>
    public static IMicroVmBackend Select()
    {
        var reasons = new List<string>();
        foreach (var backend in ForHost())
        {
            if (backend.Unavailable() is { } why)
            {
                reasons.Add($"{backend.Name}: {why}");
                continue;
            }

            return backend;
        }

        throw new MicroVMException($"no MicroVM can run on this machine, so nothing ran ({string.Join("; ", reasons)})");
    }

    /// <summary>Checks <paramref name="settings"/> against what <paramref name="backend"/> gives, before anything starts.</summary>
    public static void Check(IMicroVmBackend backend, MicroVmSettings settings, string asker)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(settings);
        var capabilities = backend.GetCapabilities();
        if (settings.Network && !capabilities.Network)
        {
            throw new MicroVMException(
                $"{asker} asks for microvm-network, and the MicroVM of {backend.Name} has no network, so nothing ran; set microvm-network: false;");
        }

        if (settings.Size.MemoryMiB < 256 || settings.Size.MemoryMiB > capabilities.MaxMemoryMiB)
        {
            throw new MicroVMException(
                $"{asker} asks for a MicroVM of {settings.Size.MemoryMiB} MiB, and {backend.Name} gives 256 to {capabilities.MaxMemoryMiB} MiB here");
        }

        if (settings.Size.Processors < 1 || settings.Size.Processors > capabilities.MaxProcessors)
        {
            throw new MicroVMException(
                $"{asker} asks for a MicroVM of {settings.Size.Processors} processors, and {backend.Name} gives 1 to {capabilities.MaxProcessors} here");
        }

        foreach (var share in settings.Shares)
        {
            if (!Path.IsPathFullyQualified(share.Path) || share.Path == "/" || !Directory.Exists(share.Path))
            {
                throw new MicroVMException($"{share.Path} cannot be shared with the MicroVM: only existing directories below the root are");
            }
        }
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

/// <summary>A backend of a host Tazel has no MicroVM for yet: it is never available, and says why.</summary>
internal sealed class UnsupportedBackend(string name, string reason) : IMicroVmBackend
{
    public string Name { get; } = name;

    public string? Unavailable() => reason;

    public MicroVmCapabilities GetCapabilities() => new(false, 0, 0, false, "none");

    public Task<string> GuestIdentityAsync(CancellationToken cancel) => throw new MicroVMException(reason);

    public Task<MicroVmInstance> CreateAsync(MicroVmSettings settings, CancellationToken cancel) => throw new MicroVMException(reason);
}

/// <summary>
/// The Linux backend: Cloud Hypervisor on KVM with virtiofsd, and Tazel's Linux guest. It is available only on x86_64
/// Linux where this user can open <c>/dev/kvm</c> for reading and writing, which is what booting needs, not merely
/// where the device exists.
/// </summary>
internal sealed class CloudHypervisorBackend : IMicroVmBackend
{
    private MicroVMFiles? _files;

    public string Name => "cloud-hypervisor";

    /// <summary>The Tazel whose guest image is booted.</summary>
    public static Version TazelVersion { get; set; } = typeof(CloudHypervisorBackend).Assembly.GetName().Version ?? new Version(0, 1, 0);

    /// <summary>Where status lines about fetching go.</summary>
    public Action<string> Status { get; init; } = _ => { };

    public string? Unavailable()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.OSArchitecture != Architecture.X64)
        {
            return $"it runs on x86_64 Linux, and this machine is {RuntimeInformation.RuntimeIdentifier}";
        }

        try
        {
            using var kvm = new FileStream("/dev/kvm", FileMode.Open, FileAccess.ReadWrite);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"/dev/kvm cannot be opened for reading and writing ({error.Message}); turn on virtualization and join the kvm group";
        }
    }

    public MicroVmCapabilities GetCapabilities()
    {
        var memory = (int)Math.Min(1_048_576, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024));
        return new MicroVmCapabilities(Network: false, MaxMemoryMiB: Math.Max(256, memory), MaxProcessors: Environment.ProcessorCount,
            Sessions: true, Guest: "linux-x86_64");
    }

    public async Task<string> GuestIdentityAsync(CancellationToken cancel) => (await FilesAsync(cancel).ConfigureAwait(false)).Identity;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "CloudHypervisorInstance takes ownership of Sandbox and disposes it asynchronously.")]
    public async Task<MicroVmInstance> CreateAsync(MicroVmSettings settings, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!OperatingSystem.IsLinux())
        {
            throw new MicroVMException("Cloud Hypervisor runs on Linux only");
        }

        var files = await FilesAsync(cancel).ConfigureAwait(false);
        var sandbox = await Sandbox.StartAsync(files, settings.Shares, settings.Size, cancel).ConfigureAwait(false);
        return new CloudHypervisorInstance(sandbox, files.Identity);
    }

    private async Task<MicroVMFiles> FilesAsync(CancellationToken cancel) =>
        _files ??= await MicroVMFiles.FindAsync(TazelVersion, Status, cancel).ConfigureAwait(false);

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private sealed class CloudHypervisorInstance(Sandbox sandbox, string identity) : MicroVmInstance
    {
        public override string GuestIdentity => identity;

        public override Task<int> RunAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, Stream output, Stream errors,
            CancellationToken cancel) => sandbox.RunAsync(arguments, environment, directory, output, errors, cancel);

        public override Task<IGuestSession> OpenAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, CancellationToken cancel) =>
            sandbox.OpenAsync(arguments, environment, directory, cancel);

        public override ValueTask DisposeAsync() => sandbox.DisposeAsync();
    }
}

/// <summary>
/// The standard output of a command inside, as a stream: the chunks the agent sends, read in order. Writing is the
/// agent connection's; reading is the plugin host connection's.
/// </summary>
internal sealed class ChunkReadStream : Stream
{
    private readonly Channel<ReadOnlyMemory<byte>> _chunks = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private ReadOnlyMemory<byte> _current;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>Adds bytes the command wrote.</summary>
    public void Add(ReadOnlyMemory<byte> chunk) => _chunks.Writer.TryWrite(chunk);

    /// <summary>The end of the command's output.</summary>
    public void Complete() => _chunks.Writer.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_current.IsEmpty)
        {
            if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }

            _chunks.Reader.TryRead(out _current);
        }

        var count = Math.Min(buffer.Length, _current.Length);
        _current[..count].CopyTo(buffer);
        _current = _current[count..];
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A stream whose writes go out as messages: the standard input of a command inside.</summary>
internal sealed class MessageWriteStream(Func<ReadOnlyMemory<byte>, CancellationToken, Task> send) : Stream
{
    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        buffer.IsEmpty ? ValueTask.CompletedTask : new ValueTask(send(buffer.ToArray(), cancellationToken));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary><c>tazel-plugin-host</c> inside the MicroVM, as the plugin host connection sees a worker.</summary>
internal sealed class GuestPluginHostTransport(IGuestSession session) : IPluginHostTransport
{
    /// <summary>Where the guest image keeps the worker, published self-contained for linux-musl.</summary>
    public const string GuestWorker = "/tazel/plugin-host/tazel-plugin-host";

    /// <summary>The environment of the worker inside: the guest's own few variables.</summary>
    public static IReadOnlyDictionary<string, string> Environment { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PATH"] = MicroVMProtocol.DefaultPath,
        ["HOME"] = "/tmp",
        ["TMPDIR"] = "/tmp",
        ["LANG"] = "C.UTF-8",
        ["DOTNET_gcServer"] = "0",
    };

    public Stream Input => session.Input;

    public Stream Output => session.Output;

    public Task<int> Exited { get; } = WaitAsync(session);

    public string Diagnostics => session.Diagnostics;

    /// <summary>Starts the worker inside <paramref name="instance"/>, in <paramref name="directory"/> (a writable share).</summary>
    public static async Task<GuestPluginHostTransport> StartAsync(MicroVmInstance instance, string directory, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var session = await instance.OpenAsync([GuestWorker], Environment, directory, cancel).ConfigureAwait(false);
        return new GuestPluginHostTransport(session);
    }

    public void Kill() => session.Kill();

    public ValueTask DisposeAsync() => session.DisposeAsync();

    private static async Task<int> WaitAsync(IGuestSession session)
    {
        try
        {
            return await session.Exited.ConfigureAwait(false);
        }
        catch (MicroVMException)
        {
            return -1;
        }
    }
}
