// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Driver;

namespace Progmasoft.Tazel.PluginHost;

/// <summary>The plugin host could not be started, broke the protocol or ended; nothing it said is taken.</summary>
internal sealed class PluginHostException : Exception
{
    /// <summary>What went wrong.</summary>
    public PluginHostException(string message)
        : base(message)
    {
    }

    /// <summary>Nothing to say.</summary>
    public PluginHostException()
    {
    }

    /// <summary>What went wrong, and why.</summary>
    public PluginHostException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// A running <c>tazel-plugin-host</c>: the stream to its input, the stream of its output, its end, and the last of what
/// it wrote as diagnostics. A process on this machine, or a process inside a MicroVM.
/// </summary>
internal interface IPluginHostTransport : IAsyncDisposable
{
    /// <summary>What Tazel writes to the worker.</summary>
    Stream Input { get; }

    /// <summary>What the worker writes to Tazel.</summary>
    Stream Output { get; }

    /// <summary>Completes with the exit status of the worker when it ends.</summary>
    Task<int> Exited { get; }

    /// <summary>The end of what the worker wrote to its standard error, at most 64 KiB.</summary>
    string Diagnostics { get; }

    /// <summary>Stops the worker and whatever it started, now.</summary>
    void Kill();
}

/// <summary>The last bytes of a stream, kept while the stream is drained to its end, so a writer never blocks on it.</summary>
internal sealed class BoundedTail(int limit)
{
    private readonly System.Threading.Lock _gate = new();
    private readonly Queue<string> _lines = new();
    private int _length;
    private bool _dropped;

    public void Add(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        lock (_gate)
        {
            _lines.Enqueue(line);
            _length += line.Length + 1;
            while (_length > limit && _lines.Count > 1)
            {
                _length -= _lines.Dequeue().Length + 1;
                _dropped = true;
            }
        }
    }

    public override string ToString()
    {
        lock (_gate)
        {
            return (_dropped ? "...\n" : "") + string.Join('\n', _lines);
        }
    }
}

/// <summary>
/// <c>tazel-plugin-host</c> as a process of this machine. It is started directly with an argument list, never through
/// a shell; its standard input, output and error are pipes of Tazel's, never Tazel's terminal; and it gets a small
/// environment of its own, with a private temporary directory, and nothing of the user's environment (no tokens, no
/// credentials, no PATH). A process is not a sandbox: with <c>sandboxing-with-microvm</c> the worker runs inside the
/// MicroVM instead (<see cref="MicroVM.GuestPluginHostTransport"/>).
/// </summary>
internal sealed class ProcessPluginHostTransport : IPluginHostTransport
{
    /// <summary>The file name of the worker beside Tazel.</summary>
    public const string WorkerFile = "tazel-plugin-host.dll";

    private readonly Process _process;
    private readonly string _temporary;
    private readonly BoundedTail _errors = new(64 * 1024);

    private ProcessPluginHostTransport(Process process, string temporary)
    {
        _process = process;
        _temporary = temporary;
        Exited = WaitAsync(process);
    }

    public Stream Input => _process.StandardInput.BaseStream;

    public Stream Output => _process.StandardOutput.BaseStream;

    public Task<int> Exited { get; }

    public string Diagnostics => _errors.ToString();

    /// <summary>The command that starts the worker: the .NET host of this runtime and the worker's assembly.</summary>
    public static IReadOnlyList<string> Command()
    {
        var worker = System.IO.Path.Combine(AppContext.BaseDirectory, WorkerFile);
        if (!File.Exists(worker))
        {
            throw new PluginHostException($"{worker} is not there; Tazel runs plugins in tazel-plugin-host, which comes with it");
        }

        var muxer = System.IO.Path.GetFullPath(System.IO.Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        if (!File.Exists(muxer))
        {
            muxer = Environment.ProcessPath is { } self && System.IO.Path.GetFileNameWithoutExtension(self) == "dotnet"
                ? self
                : throw new PluginHostException($"the .NET host is not at {muxer}, so tazel-plugin-host cannot be started");
        }

        return [muxer, "exec", worker];
    }

    /// <summary>Starts the worker.</summary>
    public static ProcessPluginHostTransport Start() => Start(Command());

    /// <summary>Starts <paramref name="command"/> as the worker.</summary>
    public static ProcessPluginHostTransport Start(IReadOnlyList<string> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var temporary = Directory.CreateTempSubdirectory("tazel-plugin-host-").FullName;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var start = new ProcessStartInfo(command[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = temporary,
        };
        for (var i = 1; i < command.Count; i++)
        {
            start.ArgumentList.Add(command[i]);
        }

        start.Environment.Clear();
        foreach (var (name, value) in EnvironmentFor(temporary))
        {
            start.Environment[name] = value;
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new PluginHostException($"{command[0]} did not start");
        }
        catch (Win32Exception error)
        {
            Directory.Delete(temporary, recursive: true);
            throw new PluginHostException($"tazel-plugin-host could not be started: {error.Message}", error);
        }

        var transport = new ProcessPluginHostTransport(process, temporary);
        process.ErrorDataReceived += (_, line) =>
        {
            if (line.Data is { } text)
            {
                transport._errors.Add(text);
            }
        };
        process.BeginErrorReadLine();
        return transport;
    }

    /// <summary>The whole environment of the worker: what the .NET runtime needs, and a temporary directory of its own.</summary>
    public static IReadOnlyDictionary<string, string> EnvironmentFor(string temporary)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = temporary,
            ["TMPDIR"] = temporary,
            ["TMP"] = temporary,
            ["TEMP"] = temporary,
            ["LANG"] = "C.UTF-8",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_gcServer"] = "0",
        };
        foreach (var name in new[] { "SYSTEMROOT", "SystemRoot", "WINDIR" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    public void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                ProcessTree.Kill(_process);
            }
        }
        catch (InvalidOperationException)
        {
            // It ended by itself.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It is gone already.
        }

        if (await Task.WhenAny(Exited, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != Exited)
        {
            Kill();
        }

        await Exited.ConfigureAwait(false);
        _process.Dispose();
        try
        {
            Directory.Delete(_temporary, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // What the worker left is the system's temporary directory's to clean.
        }
    }

    private static async Task<int> WaitAsync(Process process)
    {
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        return process.ExitCode;
    }
}
