// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Cli;

/// <summary>
/// <c>tazel ferme</c>: reads the settings and starts <c>tazel-ferme</c>, which does the work in a program of its own, since
/// it needs the ASP.NET Core runtime and Tazel does not.
/// </summary>
internal sealed class FermeCommands(Reporter reporter, string workingDirectory)
{
    /// <summary>The program beside Tazel.</summary>
    public const string ProgramFile = "tazel-ferme.dll";

    // How long a server that was asked to stop may finish its calls.
    private static readonly TimeSpan StopTime = TimeSpan.FromSeconds(30);

    /// <summary>Runs <paramref name="command"/> and returns the exit code of <c>tazel-ferme</c>.</summary>
    public async Task<int> RunAsync(FermeCommand command, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        var program = Path.Combine(AppContext.BaseDirectory, ProgramFile);
        if (!File.Exists(program) || DotnetHost.Find() is not { } dotnet)
        {
            reporter.Error(ErrorCodes.Tool, $"{program}, which comes with Tazel, or the .NET that runs it is not there");
            return 1;
        }

        var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardInput = true, WorkingDirectory = workingDirectory };
        foreach (var argument in new[] { "exec", program }.Concat(Arguments(command)))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new IOException($"{program} did not start");
        try
        {
            await process.WaitForExitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The end of its input tells the server to stop, on every system alike.
            process.StandardInput.Close();
            using var patience = new CancellationTokenSource(StopTime);
            try
            {
                await process.WaitForExitAsync(patience.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
        }

        return process.ExitCode;
    }

    /// <summary>What <c>tazel-ferme</c> is given: the action, then every setting; the command line's win over the file's.</summary>
    internal IReadOnlyList<string> Arguments(FermeCommand command)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["directory"] = Path.Combine(TazelHome.Directory(), "Ferme"),
        };
        var file = command.OptionsFile is { } named
            ? Path.GetFullPath(named, workingDirectory)
            : Path.Combine(TazelHome.Directory(), "User", FermeOptionsFile.FileName);
        // Only a file somebody named has to be there. One in the current directory is not looked for: a project does not
        // decide how this machine serves.
        if (command.OptionsFile is not null || File.Exists(file))
        {
            foreach (var (name, value) in FermeOptionsFile.Read(file))
            {
                settings[name] = value;
            }
        }

        foreach (var (name, value) in command.Settings)
        {
            settings[name] = FermeOptionsFile.Paths.Contains(name, StringComparer.Ordinal) ? Path.GetFullPath(value, workingDirectory) : value;
        }

        return [command.Action, .. settings.Select(setting => $"{setting.Key}={setting.Value}")];
    }
}

/// <summary>The program that runs .NET assemblies.</summary>
internal static class DotnetHost
{
    /// <summary>The <c>dotnet</c> of the runtime Tazel runs on, or null when it is not where runtimes have it.</summary>
    public static string? Find()
    {
        var beside = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        return File.Exists(beside) ? beside
            : Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self) == "dotnet" ? self
            : null;
    }
}
