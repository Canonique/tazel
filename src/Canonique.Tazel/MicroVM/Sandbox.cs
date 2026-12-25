// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.PluginHost;

namespace Canonique.Tazel.MicroVM;

/// <summary>A directory of the host the MicroVM sees.</summary>
/// <param name="Path">The directory.</param>
/// <param name="ReadOnly">Whether the guest may only read it.</param>
internal sealed record SharedDirectory(string Path, bool ReadOnly)
{
    /// <summary>Where the guest has it: at the same path, unless something else is said.</summary>
    public string GuestPath { get; init; } = Path;
}

/// <summary>How big a MicroVM is.</summary>
/// <param name="MemoryMiB">Its memory.</param>
/// <param name="Processors">Its processors.</param>
internal sealed record MicroVMSize(int MemoryMiB, int Processors);

/// <summary>
/// One MicroVM: Cloud Hypervisor and a virtiofsd per shared directory, each a process of its own, so the death of any
/// of them ends the commands inside with an error and never Tazel. Commands reach the agent over vsock: Tazel connects
/// to the Unix socket of the monitor and asks for the agent's port.
/// </summary>
/// <summary>What the guest gives every command, whatever host runs the MicroVM: the guest is always Linux.</summary>
internal static class GuestDefaults
{
    /// <summary>The environment every command inside gets, and nothing of the host's.</summary>
    public static readonly IReadOnlyDictionary<string, string> Environment = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PATH"] = MicroVMProtocol.DefaultPath,
        ["HOME"] = "/root",
        ["TMPDIR"] = "/tmp",
        ["LANG"] = "C.UTF-8",
    };
}

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class Sandbox : IAsyncDisposable
{
    /// <summary>The environment every command inside gets, and nothing of the host's.</summary>
    public static IReadOnlyDictionary<string, string> Environment => GuestDefaults.Environment;

    private const int MaxMonitorErrorChars = 16 * 1024;

    private readonly string _runtime;
    private readonly List<Process> _daemons = [];
    private readonly Process _monitor;
    private readonly string _vsock;
    private readonly string _console;
    private readonly System.Threading.Lock _monitorErrorsLock = new();
    private readonly StringBuilder _monitorErrors = new();
    private int _protocol = 1;

    private Sandbox(string runtime, Process monitor, string vsock, string console)
    {
        _runtime = runtime;
        _monitor = monitor;
        _vsock = vsock;
        _console = console;
    }

    /// <summary>Starts a MicroVM that sees <paramref name="shares"/> and waits until its agent answers.</summary>
    public static async Task<Sandbox> StartAsync(
        MicroVMFiles files, IReadOnlyList<SharedDirectory> shares, MicroVMSize size, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(shares);
        ArgumentNullException.ThrowIfNull(size);
        var runtime = Directory.CreateTempSubdirectory("tazel-microvm-").FullName;
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var daemons = new List<Process>();
        Process? started = null;
        try
        {
            // The guest's /usr is the host's, read-only, and its /etc a few files of Tazel's.
            var all = new List<SharedDirectory>(shares) { new("/usr", ReadOnly: true), new(WriteEtc(runtime), ReadOnly: true) { GuestPath = "/etc" } };
            var command = new StringBuilder("console=hvc0 quiet panic=0 rdinit=/tazel/agent/ld-musl-x86_64.so.1");
            var arguments = new List<string>();
            for (var i = 0; i < all.Count; i++)
            {
                var tag = $"s{i}";
                var socket = Path.Combine(runtime, $"{tag}.sock");
                daemons.Add(StartVirtiofsd(files.Virtiofsd, all[i], socket));
                arguments.AddRange(["--fs", $"tag={tag},socket={socket},num_queues=1,queue_size=512"]);
                command.Append(CultureInfo.InvariantCulture,
                    $" tazel.share={tag},{(all[i].ReadOnly ? "ro" : "rw")},{MicroVMProtocol.EncodePath(all[i].GuestPath)}");
            }

            command.Append(" -- --library-path /tazel/lib /tazel/agent/tazel-guest");
            foreach (var share in all.Select((share, i) => (share, i)))
            {
                await WaitForAsync(Path.Combine(runtime, $"s{share.i}.sock"), daemons[share.i], "virtiofsd", cancel).ConfigureAwait(false);
            }

            var vsock = Path.Combine(runtime, "vsock.sock");
            var console = Path.Combine(runtime, "console.log");
            var start = new ProcessStartInfo(files.Monitor)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[]
            {
                "--kernel", files.Kernel, "--initramfs", files.Initramfs, "--cmdline", command.ToString(),
                "--cpus", $"boot={size.Processors}", "--memory", $"size={size.MemoryMiB}M,shared=on",
                "--vsock", $"cid=3,socket={vsock}", "--console", $"file={console}", "--serial", "off",
            }.Concat(arguments))
            {
                start.ArgumentList.Add(argument);
            }

            var monitor = Process.Start(start) ?? throw new MicroVMException($"{files.Monitor} could not be started");
            started = monitor;
            monitor.StandardInput.Close();
            var sandbox = new Sandbox(runtime, monitor, vsock, console);
            monitor.OutputDataReceived += static (_, _) => { };
            monitor.ErrorDataReceived += (_, e) => sandbox.RecordMonitorError(e.Data);
            monitor.BeginOutputReadLine();
            monitor.BeginErrorReadLine();
            sandbox._daemons.AddRange(daemons);
            await sandbox.WaitUntilReadyAsync(cancel).ConfigureAwait(false);
            return sandbox;
        }
        catch
        {
            CleanupFailedStart(started, daemons, runtime);
            throw;
        }
    }

    private static void CleanupFailedStart(Process? started, List<Process> daemons, string runtime)
    {
        // A machine that did not become ready is stopped too, not only what shares its directories.
        if (started is not null)
        {
            Kill(started);
            started.Dispose();
        }

        foreach (var daemon in daemons)
        {
            Kill(daemon);
        }

        Directory.Delete(runtime, recursive: true);
    }

    /// <summary>
    /// Runs <paramref name="arguments"/> in <paramref name="directory"/> inside, with <see cref="Environment"/>; what it
    /// prints goes to <paramref name="output"/> and <paramref name="errors"/>. Returns its exit status.
    /// </summary>
    public Task<int> RunAsync(
        IReadOnlyList<string> arguments, string directory, Stream output, Stream errors, CancellationToken cancel) =>
        RunAsync(arguments, Environment, directory, output, errors, cancel);

    /// <summary>
    /// Runs <paramref name="arguments"/> in <paramref name="directory"/> inside, with exactly <paramref name="environment"/>;
    /// what it prints goes to <paramref name="output"/> and <paramref name="errors"/>. Returns its exit status.
    /// </summary>
    public async Task<int> RunAsync(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, Stream output, Stream errors,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(errors);
        using var connection = await ConnectAsync(cancel).ConfigureAwait(false);
        var stream = new NetworkStream(connection, ownsSocket: false);
        await using (stream.ConfigureAwait(false))
        {
            await MicroVMProtocol.WriteAsync(stream, MessageKind.Run,
                MicroVMProtocol.Encode(new RunRequest(arguments, environment, directory)), cancel).ConfigureAwait(false);
            using var stop = cancel.Register(() => connection.Shutdown(SocketShutdown.Both));
            while (true)
            {
                var message = await MicroVMProtocol.ReadAsync(stream, CancellationToken.None).ConfigureAwait(false);
                switch (message?.Kind)
                {
                    case MessageKind.Output:
                        if (message.Value.Payload.Length == 0)
                        {
                            throw new MicroVMException("the agent sent an empty output message");
                        }

                        var target = message.Value.Payload[0] == 2 ? errors : output;
                        await target.WriteAsync(message.Value.Payload.AsMemory(1), CancellationToken.None).ConfigureAwait(false);
                        await target.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                        break;
                    case MessageKind.Exit:
                        return MicroVMProtocol.DecodeStatus(message.Value.Payload);
                    case MessageKind.Error:
                        throw new MicroVMException(Encoding.UTF8.GetString(message.Value.Payload));
                    case null:
                        cancel.ThrowIfCancellationRequested();
                        throw new MicroVMException($"the MicroVM stopped answering while {arguments[0]} ran{ConsoleTail()}");
                    default:
                        throw new MicroVMException($"the agent sent a message of the kind {message.Value.Kind}");
                }
            }
        }
    }

    /// <summary>
    /// Starts <paramref name="arguments"/> inside with its standard input open, for the plugin host: what the session's
    /// input stream is given goes to the command, its standard output comes out of the session's output stream, and its
    /// standard error is kept as diagnostics. The agent must speak protocol 2.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "GuestSession takes ownership of NetworkStream and disposes it asynchronously on error or close.")]
    public async Task<IGuestSession> OpenAsync(
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, CancellationToken cancel)
    {
        if (_protocol < 2)
        {
            throw new MicroVMException("the guest image is older than this Tazel and cannot keep a command's input open; fetch or build the image again");
        }

        var connection = await ConnectAsync(cancel).ConfigureAwait(false);
        NetworkStream? stream = null;
        try
        {
            stream = new NetworkStream(connection, ownsSocket: true);
            connection = null;
            await MicroVMProtocol.WriteAsync(stream, MessageKind.Open,
                MicroVMProtocol.Encode(new RunRequest(arguments, environment, directory)), cancel).ConfigureAwait(false);
            var session = new GuestSession(stream, arguments[0], ConsoleTail);
            stream = null;
            return session;
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            connection?.Dispose();
        }
    }

    /// <summary>Asks the guest to power off, then stops whatever is left.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_monitor.HasExited)
            {
                using var connection = await ConnectAsync(CancellationToken.None, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                var stream = new NetworkStream(connection, ownsSocket: false);
                await using (stream.ConfigureAwait(false))
                {
                    await MicroVMProtocol.WriteAsync(stream, MessageKind.PowerOff, ReadOnlyMemory<byte>.Empty, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _monitor.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is MicroVMException or IOException or SocketException or OperationCanceledException)
        {
            // It does not answer; it is stopped below.
        }
        finally
        {
            Kill(_monitor);
            foreach (var daemon in _daemons)
            {
                Kill(daemon);
            }

            _monitor.Dispose();
            Directory.Delete(_runtime, recursive: true);
        }
    }

    private static string WriteEtc(string runtime)
    {
        var etc = Path.Combine(runtime, "etc");
        Directory.CreateDirectory(etc);
        File.WriteAllText(Path.Combine(etc, "passwd"), "root:x:0:0:root:/root:/bin/sh\nnobody:x:65534:65534:nobody:/:/bin/false\n");
        File.WriteAllText(Path.Combine(etc, "group"), "root:x:0:\ntty:x:5:\nnobody:x:65534:\n");
        File.WriteAllText(Path.Combine(etc, "hosts"), "127.0.0.1 localhost tazel\n::1 localhost tazel\n");
        File.WriteAllText(Path.Combine(etc, "hostname"), "tazel\n");
        // The host's tools look for their libraries through the cache of the host's loader.
        foreach (var name in new[] { "ld.so.cache", "ld.so.conf" })
        {
            if (File.Exists(Path.Combine("/etc", name)))
            {
                File.Copy(Path.Combine("/etc", name), Path.Combine(etc, name));
            }
        }

        return etc;
    }

    private static Process StartVirtiofsd(string program, SharedDirectory share, string socket)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { $"--socket-path={socket}", $"--shared-dir={share.Path}", "--sandbox=namespace", "--cache=auto" }
                     .Concat(share.ReadOnly ? ["--readonly"] : Array.Empty<string>()))
        {
            start.ArgumentList.Add(argument);
        }

        var process = Process.Start(start) ?? throw new MicroVMException($"{program} could not be started");
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task WaitForAsync(string socket, Process daemon, string what, CancellationToken cancel)
    {
        // Thirty seconds: a loaded machine, such as one running a test suite, may be slow to start it.
        for (var i = 0; i < 600 && !File.Exists(socket); i++)
        {
            if (daemon.HasExited)
            {
                throw new MicroVMException($"{what} ended with {daemon.ExitCode} before it was ready");
            }

            await Task.Delay(50, cancel).ConfigureAwait(false);
        }

        if (!File.Exists(socket))
        {
            throw new MicroVMException($"{what} did not open {socket} within thirty seconds");
        }
    }

    private void RecordMonitorError(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_monitorErrorsLock)
        {
            if (_monitorErrors.Length >= MaxMonitorErrorChars)
            {
                return;
            }

            if (_monitorErrors.Length > 0)
            {
                _monitorErrors.Append('\n');
            }

            var remaining = MaxMonitorErrorChars - _monitorErrors.Length;
            _monitorErrors.Append(line.Length <= remaining ? line : line[..remaining]);
        }
    }

    private string ReadMonitorErrors()
    {
        lock (_monitorErrorsLock)
        {
            return _monitorErrors.ToString();
        }
    }

    private async Task WaitUntilReadyAsync(CancellationToken cancel)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (_monitor.HasExited)
            {
                await _monitor.WaitForExitAsync(cancel).ConfigureAwait(false);
                var errors = ReadMonitorErrors();
                throw new MicroVMException(
                    $"Cloud Hypervisor ended with {_monitor.ExitCode} while the MicroVM started: {errors.Trim()}{ConsoleTail()}");
            }

            try
            {
                using var connection = await ConnectAsync(cancel, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                var stream = new NetworkStream(connection, ownsSocket: false);
                await using (stream.ConfigureAwait(false))
                {
                    await MicroVMProtocol.WriteAsync(stream, MessageKind.Hello, ReadOnlyMemory<byte>.Empty, cancel).ConfigureAwait(false);
                    if (await MicroVMProtocol.ReadAsync(stream, cancel).ConfigureAwait(false) is { Kind: MessageKind.Ready } ready)
                    {
                        _protocol = MicroVMProtocol.ProtocolOf(Encoding.UTF8.GetString(ready.Payload));
                        return;
                    }
                }
            }
            catch (Exception error) when (error is MicroVMException or IOException or SocketException ||
                (error is OperationCanceledException && !cancel.IsCancellationRequested))
            {
                // The agent is not listening yet, or one try took longer than its second; a slow start is not a stop.
            }

            await Task.Delay(100, cancel).ConfigureAwait(false);
        }

        throw new MicroVMException($"the agent of the MicroVM did not answer within a minute{ConsoleTail()}");
    }

    /// <summary>A connection to the agent: Cloud Hypervisor's hybrid vsock takes "CONNECT port" and answers "OK".</summary>
    private async Task<Socket> ConnectAsync(CancellationToken cancel, TimeSpan? timeout = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(_vsock), limit.Token).ConfigureAwait(false);
            await socket.SendAsync(Encoding.ASCII.GetBytes($"CONNECT {MicroVMProtocol.Port}\n"), limit.Token).ConfigureAwait(false);
            var line = new List<byte>();
            var one = new byte[1];
            while (line.Count < 64)
            {
                if (await socket.ReceiveAsync(one, limit.Token).ConfigureAwait(false) == 0)
                {
                    throw new MicroVMException("the monitor closed the vsock connection");
                }

                if (one[0] == '\n')
                {
                    break;
                }

                line.Add(one[0]);
            }

            if (!Encoding.ASCII.GetString(line.ToArray()).StartsWith("OK ", StringComparison.Ordinal))
            {
                throw new MicroVMException("the agent is not listening");
            }

            var connected = socket;
            socket = null;
            return connected;
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private string ConsoleTail()
    {
        try
        {
            var lines = File.Exists(_console) ? File.ReadAllLines(_console) : [];
            return lines.Length == 0 ? "" : "; the console of the MicroVM ends with:\n  " + string.Join("\n  ", lines.TakeLast(8));
        }
        catch (IOException)
        {
            return "";
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                ProcessTree.Kill(process);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // It ended by itself.
        }
    }
}

/// <summary>One open command inside: the vsock connection of its session, read and written as streams.</summary>
internal sealed class GuestSession : IGuestSession
{
    private readonly NetworkStream _stream;
    private readonly string _program;
    private readonly Func<string> _console;
    private readonly ChunkReadStream _output = new();
    private readonly PluginHost.BoundedTail _errors = new(64 * 1024);
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly StringBuilder _partial = new();

    public GuestSession(NetworkStream stream, string program, Func<string> console)
    {
        _stream = stream;
        _program = program;
        _console = console;
        Input = new MessageWriteStream(SendInputAsync);
        Exited = ReadAsync();
    }

    public Stream Input { get; }

    public Stream Output => _output;

    public Task<int> Exited { get; }

    public string Diagnostics => _errors.ToString();

    public void Kill()
    {
        try
        {
            _stream.Socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            // Gone already.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await SendAsync(MessageKind.CloseInput, ReadOnlyMemory<byte>.Empty, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            // Gone already.
        }

        if (await Task.WhenAny(Exited, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != Exited)
        {
            Kill();
        }

        try
        {
            await Exited.ConfigureAwait(false);
        }
        catch (MicroVMException)
        {
            // It was stopped.
        }

        await _stream.DisposeAsync().ConfigureAwait(false);
        await _output.DisposeAsync().ConfigureAwait(false);
        _write.Dispose();
    }

    private Task SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken cancel) => SendAsync(MessageKind.Input, data, cancel);

    private async Task SendAsync(MessageKind kind, ReadOnlyMemory<byte> data, CancellationToken cancel)
    {
        await _write.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            // A large write goes out in pieces, each within the agent's limit.
            var offset = 0;
            do
            {
                var count = Math.Min(data.Length - offset, MicroVMProtocol.MaxPayload);
                await MicroVMProtocol.WriteAsync(_stream, kind, data.Slice(offset, count), cancel).ConfigureAwait(false);
                offset += count;
            }
            while (offset < data.Length);
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task<int> ReadAsync()
    {
        try
        {
            while (true)
            {
                var message = await MicroVMProtocol.ReadAsync(_stream, CancellationToken.None).ConfigureAwait(false);
                switch (message?.Kind)
                {
                    case MessageKind.Output when message.Value.Payload.Length > 0 && message.Value.Payload[0] == 1:
                        _output.Add(message.Value.Payload.AsMemory(1));
                        break;
                    case MessageKind.Output when message.Value.Payload.Length > 0 && message.Value.Payload[0] == 2:
                        Errors(message.Value.Payload.AsSpan(1));
                        break;
                    case MessageKind.Exit:
                        return MicroVMProtocol.DecodeStatus(message.Value.Payload);
                    case MessageKind.Error:
                        throw new MicroVMException(Encoding.UTF8.GetString(message.Value.Payload));
                    case null:
                        throw new MicroVMException($"the MicroVM stopped answering while {_program} ran{_console()}");
                    default:
                        throw new MicroVMException($"the agent sent a message of the kind {message.Value.Kind}");
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidDataException or EndOfStreamException or ObjectDisposedException)
        {
            throw new MicroVMException($"the connection to {_program} inside the MicroVM broke: {error.Message}", error);
        }
        finally
        {
            _output.Complete();
        }
    }

    private const int MaxPartialErrorChars = 64 * 1024;

    private void Errors(ReadOnlySpan<byte> bytes)
    {
        _partial.Append(Encoding.UTF8.GetString(bytes));
        var text = _partial.ToString();
        var end = text.LastIndexOf('\n');
        if (end < 0)
        {
            if (_partial.Length > MaxPartialErrorChars)
            {
                _partial.Remove(0, _partial.Length - MaxPartialErrorChars);
            }

            return;
        }

        foreach (var line in text[..end].Split('\n'))
        {
            _errors.Add(line);
        }

        _partial.Clear().Append(text[(end + 1)..]);
        if (_partial.Length > MaxPartialErrorChars)
        {
            _partial.Remove(0, _partial.Length - MaxPartialErrorChars);
        }
    }
}
