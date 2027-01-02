// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Label;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]

namespace Canonique.Tazel;

/// <summary>The tazel command.</summary>
internal static class Program
{
    /// <summary>Exit status of a command line Tazel cannot take.</summary>
    public const int UsageError = 2;

    // Who gets Ctrl+C instead of the command that runs.
    private static volatile Action? _interrupted;

    /// <summary>
    /// Hands Ctrl+C to <paramref name="interrupted"/>, or back to the command that runs when it is null: the prompt goes on
    /// after it, and the commands it started get it from the terminal themselves.
    /// </summary>
    internal static void InterruptsGoTo(Action? interrupted) => _interrupted = interrupted;

    private static async Task<int> Main(string[] arguments)
    {
        var serves = arguments is ["--internal-daemon-serve", _];
        if (serves)
        {
            // Before anything touches the console and learns of streams that are about to go.
            Daemon.DaemonDetach.FromStarter();
        }

        using var cancel = new CancellationTokenSource();
        var presses = 0;
        Console.CancelKeyPress += (_, press) => press.Cancel = Interrupt(cancel, ref presses);
        if (serves)
        {
            var socketPath = arguments[1];
            var config = Daemon.DaemonConfig.FromEnvironment() with
            {
                SocketPath = socketPath,
                DirectoryPath = Path.GetDirectoryName(socketPath) ?? Daemon.DaemonConfig.FromEnvironment().DirectoryPath,
                MetadataPath = Path.ChangeExtension(socketPath, ".json"),
            };
            Driver.WarmGraphs.Turn(on: true);
            using var server = new Daemon.DaemonServer(config, Commands.TazelVersion, RunForClientAsync);
            return await server.RunAsync(cancel.Token).ConfigureAwait(false);
        }

        var directory = Directory.GetCurrentDirectory();
        if (await RunInDaemonAsync(arguments, directory, cancel.Token).ConfigureAwait(false) is { } status)
        {
            return status;
        }

        var terminal = Daemon.DaemonTerminal.OfPrompt();
        // It is about the output of this command, and not about what the command starts.
        Environment.SetEnvironmentVariable(Daemon.DaemonTerminal.Variable, null);
        return await RunAsync(arguments, directory, terminal is null ? null : Console.Out, cancel.Token, shownOn: terminal).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels the command. Returns false at the third Ctrl+C, which ends the process at once: something that hangs, such as
    /// the daemon, may never answer the cancellation.
    /// </summary>
    internal static bool Interrupt(CancellationTokenSource cancel, ref int presses)
    {
        if (_interrupted is { } other)
        {
            other();
            return true;
        }

        // Counted first: what the cancellation calls may hang as well, and the next press comes on another thread.
        if (Interlocked.Increment(ref presses) >= 3)
        {
            return false;
        }

        cancel.Cancel();
        return true;
    }

    private static async Task<int?> RunInDaemonAsync(string[] arguments, string directory, CancellationToken cancel)
    {
        if (!Daemon.DaemonRunner.IsForDaemon(arguments))
        {
            return null;
        }

        var output = Console.OpenStandardOutput();
        var errors = Console.OpenStandardError();
        await using (output.ConfigureAwait(false))
        await using (errors.ConfigureAwait(false))
        {
            return await Daemon.DaemonRunner.TryRunAsync(arguments, directory, Daemon.DaemonConfig.FromEnvironment(), output, errors, cancel,
                () => WishOf(arguments, directory)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a command line may start the daemon: not in CI, not when the user's own options say no, and not for a command
    /// that the daemon would not run or that fails before it does anything.
    /// </summary>
    internal static Daemon.DaemonWish WishOf(string[] arguments, string directory)
    {
        if (Daemon.DaemonStart.IsInCI() || ModuleFiles.RootOf(directory) is null)
        {
            return Daemon.DaemonWish.No;
        }

        try
        {
            var command = CommandLine.Parse(arguments);
            DeclineForDaemon(command, directory);
            var options = TazelOptionsFile.Effective(directory).Options;
            return !options.StartDaemon ? Daemon.DaemonWish.No
                : command.Output.Quiet || options.Customize.Quiet || command.Output.Format is not (MessageFormat.RichStdio or MessageFormat.ScriptFriendlyStdio) ? Daemon.DaemonWish.Quietly
                : Daemon.DaemonWish.Aloud;
        }
        catch (Exception error) when (error is CommandLineException or Daemon.DaemonDeclinedException or TazelOptionsException
            or Dsl.Settings.TazelSettingsException or Dsl.Configuration.ConfigurationHomeException or IOException or UnauthorizedAccessException)
        {
            // The command itself says what is wrong.
            return Daemon.DaemonWish.No;
        }
    }

    /// <summary>Runs a command line of a client in the daemon; <see cref="Daemon.DaemonCommandRunner"/>.</summary>
    internal static Task<int> RunForClientAsync(
        string[] arguments, string directory, TextWriter output, Daemon.DaemonTerminal terminal, CancellationToken cancel) =>
        RunAsync(arguments, directory, output, cancel, terminal);

    /// <summary>Runs one command line in <paramref name="directory"/>; tests give <paramref name="output"/>.</summary>
    public static async Task<int> RunAsync(
        string[] arguments, string directory, TextWriter? output, CancellationToken cancel, Daemon.DaemonTerminal? client = null,
        Daemon.DaemonTerminal? shownOn = null)
    {
        Command command;
        try
        {
            command = CommandLine.Parse(arguments);
        }
        catch (CommandLineException error)
        {
            var earlyFormat = CommandLine.FormatOf(arguments);
            var earlyLanguage = MessageLanguages.ResolveEffective(CommandLine.LanguageOf(arguments), null, earlyFormat);
            using var early = new Reporter(earlyFormat, output, When.Auto, quiet: false, When.Never, earlyLanguage, client ?? shownOn);
            early.Error(ErrorCodes.CommandLine, error.Message, HelpFor(arguments), Jokes.ForCommandLine(error.Message));
            return UsageError;
        }

        // Before anything reads tazel_options.txt, message-language and dotnet-settings included.
        Dsl.Options.TazelOptionsFile.Skipped = command.SkippedOptions;
        if (client is not null)
        {
            DeclineForDaemon(command, directory);
            Daemon.DaemonServer.NotifyAccepted();
        }

        var configured = TryReadOptions(directory);
        var effectiveLanguage = MessageLanguages.ResolveEffective(command.Output.Language, configured.MessageLanguage, command.Output.Format);
        using var reporter = new Reporter(command.Output.Format, output, command.Output.Color ?? configured.Customize.Color,
            command.Output.Quiet || configured.Customize.Quiet, command.Output.Progress ?? configured.Customize.Progress, effectiveLanguage, client ?? shownOn);
        if (command is VersionCommand version && configured.Customize.Verbose)
        {
            command = version with { Verbose = true };
        }

        foreach (var warning in command.Warnings)
        {
            reporter.Warning(warning);
        }

        try
        {
            ApplyDotnetSettings(command, directory);
            return await new Commands(reporter, directory).RunAsync(command, cancel).ConfigureAwait(false);
        }
        catch (Runtime.DotnetSettingsException error)
        {
            reporter.Error(ErrorCodes.DotnetSettingRefused, error.Message, "tazel help dotnet --long says what each setting takes",
                "The runtime had the last word, and the word was no.");
            return 1;
        }
        catch (CommandLineException error)
        {
            reporter.Error(ErrorCodes.CommandLine, error.Message, HelpFor(arguments), Jokes.ForCommandLine(error.Message));
            return UsageError;
        }
        catch (Exception error) when (Placed(error) is { } diagnostic)
        {
            reporter.Diagnostic(diagnostic);
            return 1;
        }
        catch (Cache.CacheKeyException error)
        {
            reporter.Error(ErrorCodes.CacheKey, error.Message, "make a key pair with tazel cache keygen",
                "A key with no name on it opens nothing, least of all a cache.");
            return 1;
        }
        catch (Cache.RemoteRequiredException error)
        {
            reporter.Error(ErrorCodes.RemoteRequired, error.Message,
                "tazel explain E0512 says what may run remotely; without --remote-required these actions run here",
                "Tazel was told to keep its hands off this machine, and did.");
            return 1;
        }
        catch (LicenseException error)
        {
            reporter.Error(ErrorCodes.License, error.Message, "tazel explain E0509 says what an SPDX expression may hold",
                "Even a license needs a license plate that the list recognises.");
            return 1;
        }
        catch (Project.Ignore.IgnoreException error)
        {
            reporter.Error(ErrorCodes.IgnoreInvalid, error.Message, "tazel explain E0013 says what a .tazelignore takes",
                "Tazel ignores many things, but not a file it cannot read.");
            return 1;
        }
        catch (Project.TrashException error)
        {
            reporter.Error(ErrorCodes.Trash, error.Message, "tazel explain E0511 says how the Trash works",
                "Nothing was thrown away, not even the error.");
            return 1;
        }
        catch (ToolException error)
        {
            reporter.Error(ErrorCodes.Tool, error.Message, "tazel explain E0507 says where Tazel looks for tools",
                "Tazel looked everywhere it promised to, and nowhere else.");
            return 1;
        }
        catch (MicroVM.MicroVMException error)
        {
            reporter.Error(ErrorCodes.MicroVM, error.Message, null,
                "The sandbox stayed shut, and so did the door to your machine.");
            return 1;
        }
        catch (Exception error) when (error is ProjectException or LabelException or TazelOptionsException or
            Dsl.Settings.TazelSettingsException or CustomCommandsException)
        {
            var code = error switch
            {
                LabelException => ErrorCodes.Label,
                TazelOptionsException or Dsl.Settings.TazelSettingsException => ErrorCodes.OptionsUnreadable,
                _ => ErrorCodes.Project,
            };
            reporter.ProjectError(code, error.Message, Jokes.ForProject(error.Message));
            return 1;
        }
        catch (OperationCanceledException)
        {
            reporter.Error(ErrorCodes.Stopped, "stopped", null, "Tazel put its tools down mid-sentence.");
            return 130;
        }
    }

    /// <summary>Leaves to the client what must not run in the daemon, before anything is done or said.</summary>
    private static void DeclineForDaemon(Command command, string directory)
    {
        if (command is not (BuildCommand or TestCommand or QueryCommand))
        {
            throw new Daemon.DaemonDeclinedException("the command needs the client's own streams");
        }

        if (command is BuildCommand { Flags.IoPriority: not Driver.IoPriorityLevel.Normal } or TestCommand { Flags.IoPriority: not Driver.IoPriorityLevel.Normal })
        {
            throw new Daemon.DaemonDeclinedException("--io-priority holds for a process, and would stay for the next commands");
        }

        if (command.DotnetSettings.Count > 0 || HasRuntimeSettings(directory))
        {
            throw new Daemon.DaemonDeclinedException("settings of the runtime hold for one process and one command");
        }
    }

    private static bool HasRuntimeSettings(string directory)
    {
        try
        {
            return TazelOptionsFile.Effective(directory).Options.DotnetSettings.Count > 0;
        }
        catch (TazelOptionsException)
        {
            // The command itself reports it, as it does without the daemon.
            return false;
        }
    }

    /// <summary>
    /// Applies the .NET settings of tazel_options.txt and of --dotnet-settings to this process, before the command:
    /// the file's first, the command line's after, the whole set checked before any is applied. Help, explain,
    /// version and dotnet what-is read no file and change nothing.
    /// </summary>
    private static void ApplyDotnetSettings(Command command, string directory)
    {
        if (command is HelpCommand or ExplainCommand or VersionCommand or LicenseCommand or ShellCompletionCommand or DotnetWhatIsCommand or DaemonCommand or DoctorCommand or PromptCommand or DumpCommand or NewCommand or InitCommand or SettingsCommand or FermeSettingsCommand ||
            command is LogCommand { Action: LogAction.Daemon or LogAction.Registries or LogAction.WhatUp or LogAction.Snoop })
        {
            return;
        }

        var fromFile = TazelOptionsFile.Effective(directory).Options.DotnetSettings;
        if (fromFile.Count + command.DotnetSettings.Count > 0)
        {
            Runtime.DotnetSettings.Apply(Runtime.DotnetSettings.Effective(fromFile, command.DotnetSettings));
        }
    }

    /// <summary>The diagnostic of a problem with a place in a file, found through the causes too.</summary>
    private static Diagnostic? Placed(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is CustomCommandsException { Diagnostic: { } custom })
            {
                return custom;
            }

            if (error is TazelOptionsException { Diagnostic: { } options })
            {
                return options;
            }

            if (error is Project.Ignore.IgnoreException { Diagnostic: { } ignore })
            {
                return ignore;
            }
        }

        return null;
    }

    // The options for how Tazel prints; the defaults when a file is wrong, which the command itself reports.
    private static TazelOptions TryReadOptions(string directory)
    {
        try
        {
            return TazelOptionsFile.Effective(directory).Options;
        }
        catch (TazelOptionsException)
        {
            return new TazelOptions();
        }
    }

    /// <summary>Where to read about the command that was typed.</summary>
    private static string HelpFor(string[] arguments)
    {
        var command = arguments.FirstOrDefault(argument => CommandLine.Commands.Contains(argument, StringComparer.Ordinal));
        return command is null ? "tazel help lists the commands" : $"tazel help {command} --long says what {command} takes";
    }
}
