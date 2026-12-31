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
using Canonique.Tazel.Dsl.Settings;
using Canonique.Tazel.Output;

namespace Canonique.Tazel.Cli;

/// <summary>
/// <c>tazel ferme</c>: reads <c>ferme_settings.txt</c> (or legacy <c>ferme_options.txt</c>/<c>ferme_worker_options.txt</c>)
/// and starts <c>tazel-ferme</c>, which does the work in a program of its own, since it needs the ASP.NET Core runtime
/// and Tazel does not. A worker needs none of that and runs here. When <c>ferme_settings.txt</c> defines both
/// <c>[Ferme]</c> and <c>[Worker]</c> without <c>Worker.Ferme</c> or <c>Worker.TokenFile</c>, <c>tazel ferme serve</c>
/// also starts an internal worker connected to the Ferme.
/// </summary>
internal sealed class FermeCommands(Reporter reporter, string workingDirectory, Version tazelVersion)
{
    /// <summary>The program beside Tazel.</summary>
    public const string ProgramFile = "tazel-ferme.dll";

    // How long a server that was asked to stop may finish its calls.
    private static readonly TimeSpan StopTime = TimeSpan.FromSeconds(30);

    /// <summary>What runs the worker of the server in the place of <see cref="FermeWorkerCommand"/>, for tests.</summary>
    internal Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<int>>? RunWorker { get; init; }

    /// <summary>Runs <paramref name="command"/> and returns the exit code of <c>tazel-ferme</c>.</summary>
    public async Task<int> RunAsync(FermeCommand command, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Action == "worker")
        {
            var workerSettings = EffectiveWorkerSettings(command);
            return await new FermeWorkerCommand(reporter, tazelVersion).RunAsync(workerSettings, cancel).ConfigureAwait(false);
        }

        var program = Path.Combine(AppContext.BaseDirectory, ProgramFile);
        if (!File.Exists(program) || DotnetHost.Find() is not { } dotnet)
        {
            reporter.Error(ErrorCodes.Tool, $"{program}, which comes with Tazel, or the .NET that runs it is not there");
            return 1;
        }

        var iniDoc = TryLoadFermeSettings();
        if (command.Action != "serve" || iniDoc is not { StartsInternalWorker: true })
        {
            return await RunProgramAsync(dotnet, program, Arguments(command, iniDoc, null), cancel).ConfigureAwait(false);
        }

        var server = EffectiveServerSettings(command, iniDoc);
        if (server.GetValueOrDefault("execution") == "false")
        {
            reporter.Warning("the [Worker] of ferme_settings.txt is not started, since the server runs no actions (Execution=False)");
            return await RunProgramAsync(dotnet, program, Arguments(command, iniDoc, null), cancel).ConfigureAwait(false);
        }

        // A name of its own for every start: the number of the process is the same each time in a container.
        var name = $"internal-worker-{Guid.NewGuid().ToString("N")[..8]}";
        var directory = server.GetValueOrDefault("directory") ?? Path.Combine(TazelHome.Directory(), "Ferme");
        var tokenFile = Path.Combine(directory, name + ".token");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task<int>? worker = null;
        try
        {
            await MakeInternalTokenAsync(dotnet, program, directory, name, tokenFile, cancel).ConfigureAwait(false);
            var socket = Path.Combine(directory, name + ".sock");
            var listen = server.GetValueOrDefault("listen", "");
            var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["listen"] = listen.Length == 0 ? $"grpc+unix://{socket}" : $"{listen}\ngrpc+unix://{socket}",
                ["execution"] = "true",
            };
            worker = RunInternalWorkerAsync(iniDoc.Worker.ToCommandSettings(server.GetValueOrDefault("instance")), socket, tokenFile, stop.Token);
            var serving = RunProgramAsync(dotnet, program, Arguments(command, iniDoc, overrides), stop.Token);
            if (await Task.WhenAny(serving, worker).ConfigureAwait(false) == serving || cancel.IsCancellationRequested)
            {
                return await serving.ConfigureAwait(false);
            }

            // Without its worker the server would take actions that nobody runs, so it stops, and the worker says why.
            await stop.CancelAsync().ConfigureAwait(false);
            await serving.ConfigureAwait(false);
            return await worker.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            // How it ended was said above, or does not matter once the server has ended.
            await ((Task?)worker ?? Task.CompletedTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // Not with the caller's token: it is cancelled when the server was asked to stop.
            await RunTokenCommandAsync(dotnet, program, ["token-revoke", $"directory={directory}", $"name={name}"], CancellationToken.None).ConfigureAwait(false);
            if (File.Exists(tokenFile))
            {
                File.Delete(tokenFile);
            }
        }
    }

    // Runs tazel-ferme until it ends, or asks it to stop.
    private async Task<int> RunProgramAsync(string dotnet, string program, IEnumerable<string> arguments, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardInput = true, WorkingDirectory = workingDirectory };
        foreach (var argument in new[] { "exec", program }.Concat(arguments))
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

    // Makes a token that may only run actions and leaves it in a file that only this user reads.
    private async Task MakeInternalTokenAsync(string dotnet, string program, string directory, string name, string file, CancellationToken cancel)
    {
        var (code, token, errors) = await RunTokenCommandAsync(
            dotnet, program, ["token-create", $"directory={directory}", $"name={name}", "scopes=worker"], cancel).ConfigureAwait(false);
        if (code != 0 || token.Length == 0)
        {
            throw new IOException($"the token of the internal worker could not be made: {errors}");
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(file, options);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(token + "\n"), cancel).ConfigureAwait(false);
        }
    }

    private async Task<(int Code, string Output, string Errors)> RunTokenCommandAsync(
        string dotnet, string program, string[] arguments, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in new[] { "exec", program }.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new IOException($"{program} did not start");
        // Both at once: a full pipe that nobody reads would stop the program.
        var output = process.StandardOutput.ReadToEndAsync(cancel);
        var errors = process.StandardError.ReadToEndAsync(cancel);
        await process.WaitForExitAsync(cancel).ConfigureAwait(false);
        return (process.ExitCode, (await output.ConfigureAwait(false)).Trim(), (await errors.ConfigureAwait(false)).Trim());
    }

    private async Task<int> RunInternalWorkerAsync(Dictionary<string, string> settings, string socket, string tokenFile, CancellationToken cancel)
    {
        settings["server"] = $"grpc+unix://{socket}";
        settings["token-file"] = tokenFile;
        while (!File.Exists(socket))
        {
            await Task.Delay(50, cancel).ConfigureAwait(false);
        }

        return await (RunWorker ?? new FermeWorkerCommand(reporter, tazelVersion).RunAsync)(settings, cancel).ConfigureAwait(false);
    }

    /// <summary>What <c>tazel-ferme</c> is given: the action, then every setting; the command line's win over the file's.</summary>
    internal IReadOnlyList<string> Arguments(FermeCommand command) => Arguments(command, TryLoadFermeSettings(), null);

    internal IReadOnlyList<string> Arguments(
        FermeCommand command,
        FermeSettingsDocument? iniDoc,
        IReadOnlyDictionary<string, string>? extraOverrides)
    {
        var settings = EffectiveServerSettings(command, iniDoc);
        if (extraOverrides is not null)
        {
            foreach (var (key, value) in extraOverrides)
            {
                settings[key] = value;
            }
        }

        settings.TryAdd("directory", Path.Combine(TazelHome.Directory(), "Ferme"));
        return [command.Action, .. settings.Select(setting => $"{setting.Key}={setting.Value}")];
    }

    internal Dictionary<string, string> EffectiveServerSettings(FermeCommand command, FermeSettingsDocument? iniDoc)
    {
        if (iniDoc is null)
        {
            return FermeOptionsFile.Server.Effective(command, workingDirectory);
        }

        var settings = iniDoc.Server.ToCommandSettings();
        foreach (var (name, value) in command.Settings)
        {
            settings[name] = FermeOptionsFile.Server.Paths.Contains(name, StringComparer.Ordinal)
                ? Path.GetFullPath(value, workingDirectory)
                : value;
        }

        return settings;
    }

    internal Dictionary<string, string> EffectiveWorkerSettings(FermeCommand command)
    {
        var iniDoc = TryLoadFermeSettings();
        if (iniDoc is null)
        {
            return FermeOptionsFile.Worker.Effective(command, workingDirectory);
        }

        var settings = iniDoc.Worker.ToCommandSettings(iniDoc.Server.Instance);
        foreach (var (name, value) in command.Settings)
        {
            settings[name] = FermeOptionsFile.Worker.Paths.Contains(name, StringComparer.Ordinal)
                ? Path.GetFullPath(value, workingDirectory)
                : value;
        }

        return settings;
    }

    // There is one ferme_settings.txt, and no other file takes its place.
    internal static FermeSettingsDocument? TryLoadFermeSettings()
    {
        var file = FermeSettingsFile.UserFilePath();
        return File.Exists(file) ? FermeSettingsFile.Read(file) : null;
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
