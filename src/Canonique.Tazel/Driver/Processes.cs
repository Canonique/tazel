// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Driver;

/// <summary>What a process did: its exit status, and its output and errors together, in the order they came.</summary>
/// <param name="ExitCode">The exit status; -1 when it could not start or ran out of time.</param>
/// <param name="Output">What it printed.</param>
/// <param name="TimedOut">Whether it was stopped because it ran out of time.</param>
/// <param name="Canceled">Whether it was stopped because the command stopped, such as after another action failed.</param>
internal sealed record ProcessResult(int ExitCode, string Output, bool TimedOut = false, bool Canceled = false);

/// <summary>Starts programs directly, with an argument list and no shell between.</summary>
internal static class Processes
{
    /// <summary>
    /// Runs <paramref name="command"/> in <paramref name="directory"/> with exactly <paramref name="environment"/>, and
    /// keeps what it prints. It is stopped, with what it started, after <paramref name="timeout"/>.
    /// </summary>
    public static async Task<ProcessResult> RunAsync(
        IReadOnlyList<string> command,
        string directory,
        IReadOnlyDictionary<string, string> environment,
        TimeSpan? timeout,
        CancellationToken cancel,
        Action<string>? line = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(environment);
        var start = new ProcessStartInfo(command[0])
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        AddArguments(start, command);

        start.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        var output = new StringBuilder();
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, received) => Append(output, received.Data, line);
        process.ErrorDataReceived += (_, received) => Append(output, received.Data, line);
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            return new ProcessResult(-1, $"{command[0]} could not be started: {error.Message}");
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        if (timeout is { } span)
        {
            limit.CancelAfter(span);
        }

        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ProcessTree.Kill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            var canceled = cancel.IsCancellationRequested;
            return new ProcessResult(-1, Text(output), TimedOut: !canceled, Canceled: canceled);
        }

        // WaitForExitAsync returns once the output has been read to its end as well.
        return new ProcessResult(process.ExitCode, Text(output));
    }

    /// <summary>
    /// Gives <paramref name="start"/> the arguments of <paramref name="command"/>. A line for cmd.exe, as
    /// <c>cmd.exe /d /s /c "line"</c>, is passed as written: cmd.exe does not read the escapes other programs read, so
    /// the line reaches it unchanged.
    /// </summary>
    public static void AddArguments(ProcessStartInfo start, IReadOnlyList<string> command)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(command);
        if (OperatingSystem.IsWindows() && command.Count == 5 &&
            string.Equals(Path.GetFileName(command[0]), "cmd.exe", StringComparison.OrdinalIgnoreCase) &&
            command[1] == "/d" && command[2] == "/s" && command[3] == "/c")
        {
            start.Arguments = $"/d /s /c {command[4]}";
            return;
        }

        for (var i = 1; i < command.Count; i++)
        {
            start.ArgumentList.Add(command[i]);
        }
    }

    /// <summary>Runs <paramref name="command"/> and keeps what it prints apart from its errors.</summary>
    public static async Task<(int ExitCode, string Output, string Errors)> CaptureAsync(
        IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(environment);
        var start = new ProcessStartInfo(command[0])
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        AddArguments(start, command);

        start.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            return (-1, "", $"{command[0]} could not be started: {error.Message}");
        }

        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(cancel);
        var errors = process.StandardError.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel).ConfigureAwait(false);
        return (process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
    }

    /// <summary>Runs <paramref name="command"/> with the terminal of Tazel, as <c>tazel run</c> does.</summary>
    public static int RunAttached(IReadOnlyList<string> command, string directory, IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(environment);
        var start = new ProcessStartInfo(command[0]) { WorkingDirectory = directory, UseShellExecute = false };
        AddArguments(start, command);

        start.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{command[0]} did not start");
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>Tazel's own environment, for what runs as the user would run it.</summary>
    public static Dictionary<string, string> Inherited()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value)
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    // Clang asks the installer of Visual Studio where its headers and libraries are, and that keeps its list in ProgramData.
    // Without it only a developer prompt would do, which has INCLUDE and LIB.
    private static readonly string[] PassedOn =
    [
        "PATH", "TMPDIR", "TMP", "TEMP", "SYSTEMROOT", "SystemRoot", "WINDIR", "HOME", "DEVELOPER_DIR", "SDKROOT", "INCLUDE", "LIB", "LIBPATH",
        .. OperatingSystem.IsWindows() ? (string[])["ProgramData", "SystemDrive"] : [],
    ];

    /// <summary>
    /// The small environment the actions of a build run with: the programs on PATH find their own files, and nothing
    /// else of the user's environment changes what they make.
    /// </summary>
    public static Dictionary<string, string> ForActions()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal) { ["LC_ALL"] = "C" };
        foreach (var name in PassedOn)
        {
            if (System.Environment.GetEnvironmentVariable(name) is { } value)
            {
                environment[name] = value;
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            environment["ZERO_AR_DATE"] = "1";
        }

        // Compilers, assemblers and linkers that would stamp the time into an output (GCC's __DATE__, binutils' PE and
        // COFF headers) take it from here instead, so that the same inputs give the same bytes. A value the user set is
        // kept: it is how a reproducible release names its own date.
        environment["SOURCE_DATE_EPOCH"] = System.Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH") ?? "0";
        return environment;
    }

    private static void Append(StringBuilder output, string? line, Action<string>? stream = null)
    {
        if (line is null)
        {
            return;
        }

        lock (output)
        {
            output.Append(line).Append('\n');
            stream?.Invoke(line);
        }
    }

    private static string Text(StringBuilder output)
    {
        lock (output)
        {
            return output.ToString();
        }
    }
}
