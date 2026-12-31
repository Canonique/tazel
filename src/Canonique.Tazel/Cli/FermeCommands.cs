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

        var iniDoc = TryLoadFermeSettings(command);
        var startInternalWorker = command.Action == "serve" && iniDoc is { StartsInternalWorker: true };
        string? internalSocket = null;
        string? internalTokenFile = null;
        var extraServerOverrides = new Dictionary<string, string>(StringComparer.Ordinal);

        if (startInternalWorker)
        {
            (internalSocket, internalTokenFile) = await PrepareInternalWorkerAsync(
                dotnet, program, command, iniDoc!, extraServerOverrides, cancel).ConfigureAwait(false);
        }

        var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardInput = true, WorkingDirectory = workingDirectory };
        foreach (var argument in new[] { "exec", program }.Concat(Arguments(command, iniDoc, extraServerOverrides)))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new IOException($"{program} did not start");
        Task<int>? workerTask = null;
        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        try
        {
            if (startInternalWorker && iniDoc is not null && internalSocket is not null && internalTokenFile is not null)
            {
                workerTask = StartInternalWorkerTask(iniDoc, internalSocket, internalTokenFile, workerCts.Token);
            }

            await process.WaitForExitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await workerCts.CancelAsync().ConfigureAwait(false);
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
        finally
        {
            await CleanupInternalWorkerAsync(workerCts, workerTask, internalTokenFile).ConfigureAwait(false);
        }

        return process.ExitCode;
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Spawns live tazel-ferme token-create process for combined serve+worker mode.")]
    private async Task<(string SocketPath, string TokenFile)> PrepareInternalWorkerAsync(
        string dotnet,
        string program,
        FermeCommand command,
        FermeSettingsDocument iniDoc,
        Dictionary<string, string> extraServerOverrides,
        CancellationToken cancel)
    {
        var serverSettings = EffectiveServerSettings(command, iniDoc);
        var fermeDir = serverSettings.GetValueOrDefault("directory") ?? Path.Combine(TazelHome.Directory(), "Ferme");
        Directory.CreateDirectory(fermeDir);
        var internalSocket = Path.Combine(fermeDir, $"internal-worker-{Environment.ProcessId}.sock");
        var internalTokenFile = Path.Combine(fermeDir, $"internal-worker-{Environment.ProcessId}.token");

        // Create a dedicated worker-scoped token via tazel-ferme token-create.
        var tokenStart = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        tokenStart.ArgumentList.Add("exec");
        tokenStart.ArgumentList.Add(program);
        tokenStart.ArgumentList.Add("token-create");
        tokenStart.ArgumentList.Add($"directory={fermeDir}");
        tokenStart.ArgumentList.Add($"name=internal-worker-{Environment.ProcessId}");
        tokenStart.ArgumentList.Add("scopes=worker");
        using (var tokenProc = Process.Start(tokenStart) ?? throw new IOException($"{program} did not start"))
        {
            var token = (await tokenProc.StandardOutput.ReadToEndAsync(cancel).ConfigureAwait(false)).Trim();
            await tokenProc.WaitForExitAsync(cancel).ConfigureAwait(false);
            if (tokenProc.ExitCode != 0 || token.Length == 0)
            {
                var err = await tokenProc.StandardError.ReadToEndAsync(cancel).ConfigureAwait(false);
                throw new IOException($"could not create internal worker token: {err.Trim()}");
            }

            var tokenOptions = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                tokenOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            var tokenStream = new FileStream(internalTokenFile, tokenOptions);
            await using (tokenStream.ConfigureAwait(false))
            {
                await tokenStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(token + "\n"), cancel).ConfigureAwait(false);
            }
        }

        var existingListen = serverSettings.GetValueOrDefault("listen", "");
        var internalUri = $"grpc+unix://{internalSocket}";
        extraServerOverrides["listen"] = string.IsNullOrEmpty(existingListen)
            ? internalUri
            : $"{existingListen}\n{internalUri}";
        extraServerOverrides["execution"] = "true";
        return (internalSocket, internalTokenFile);
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Runs live internal Ferme worker loop requiring MicroVM image.")]
    private Task<int> StartInternalWorkerTask(
        FermeSettingsDocument iniDoc,
        string internalSocket,
        string internalTokenFile,
        CancellationToken cancel)
    {
        var workerValues = iniDoc.Worker.ToCommandSettings(iniDoc.Server.Instance);
        workerValues["server"] = $"grpc+unix://{internalSocket}";
        workerValues["token-file"] = internalTokenFile;
        return Task.Run(async () =>
        {
            for (var i = 0; i < 100 && !File.Exists(internalSocket) && !cancel.IsCancellationRequested; i++)
            {
                await Task.Delay(50, cancel).ConfigureAwait(false);
            }

            return await new FermeWorkerCommand(reporter, tazelVersion).RunAsync(workerValues, cancel).ConfigureAwait(false);
        }, cancel);
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Cleans up live internal Ferme worker task and ephemeral token file.")]
    private static async Task CleanupInternalWorkerAsync(
        CancellationTokenSource workerCts,
        Task<int>? workerTask,
        string? internalTokenFile)
    {
        await workerCts.CancelAsync().ConfigureAwait(false);
        if (workerTask is not null)
        {
            try
            {
                await workerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        if (internalTokenFile is not null && File.Exists(internalTokenFile))
        {
            try
            {
                File.Delete(internalTokenFile);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    /// <summary>What <c>tazel-ferme</c> is given: the action, then every setting; the command line's win over the file's.</summary>
    internal IReadOnlyList<string> Arguments(FermeCommand command) => Arguments(command, TryLoadFermeSettings(command), null);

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
        var iniDoc = TryLoadFermeSettings(command);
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

    internal FermeSettingsDocument? TryLoadFermeSettings(FermeCommand command)
    {
        if (command.OptionsFile is { } explicitFile)
        {
            var full = Path.GetFullPath(explicitFile, workingDirectory);
            if (IsIniSettingsFile(full))
            {
                return FermeSettingsFile.Read(full);
            }

            return null;
        }

        var defaultIni = FermeSettingsFile.UserFilePath();
        return File.Exists(defaultIni) ? FermeSettingsFile.Read(defaultIni) : null;
    }

    internal static bool IsIniSettingsFile(string fullPath)
    {
        if (Path.GetFileName(fullPath).Equals(FermeSettingsFile.FileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!File.Exists(fullPath))
        {
            return false;
        }

        foreach (var line in File.ReadLines(fullPath))
        {
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            return trimmed[0] == '[';
        }

        return false;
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
