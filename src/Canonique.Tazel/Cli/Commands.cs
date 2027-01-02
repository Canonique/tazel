// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Custom.Parser;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Canonique.Tazel.Prompt;
using Canonique.Tazel.Reapi;

namespace Canonique.Tazel.Cli;

/// <summary>Carries out a command line read by <see cref="CommandLine"/>.</summary>
internal sealed partial class Commands(Reporter reporter, string workingDirectory)
{
    /// <summary>The version of this Tazel.</summary>
    public static Version TazelVersion { get; } =
        typeof(Commands).Assembly.GetName().Version is { } version ? new Version(version.Major, version.Minor, version.Build) : new Version(0, 1, 0);

    /// <summary>Runs <paramref name="command"/>; the result is the exit status of tazel.</summary>
    public Task<int> RunAsync(Command command, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(command);
        Network.IsForbidden = command switch
        {
            BuildCommand build => build.Flags.Offline,
            TestCommand test => test.Flags.Offline,
            CoverageCommand coverage => coverage.Flags.Offline,
            DistCommand dist => dist.Flags.Offline,
            RunCommand run => run.Flags.Offline,
            FetchCommand fetch => fetch.Offline,
            ModulesCommand modules => modules.Offline,
            UpdateCommand update => update.Offline,
            _ => false,
        };
        return command switch
        {
            BuildCommand build => ThenCollectTrash(BuildAsync(build.Labels, build.Flags, BuildKind.Build, null, cancel)),
            TestCommand test => ThenCollectTrash(BuildAsync(test.Labels, test.Flags, BuildKind.Test, null, cancel)),
            CoverageCommand coverage => ThenCollectTrash(BuildAsync(coverage.Labels, coverage.Flags, BuildKind.Coverage, null, cancel)),
            DistCommand dist => ThenCollectTrash(WithStateLockAsync("dist", () => DistAsync(dist, cancel), cancel)),
            RunCommand run => ThenCollectTrash(BuildAsync(run.Label is null ? [] : [run.Label], run.Flags, BuildKind.Run, run, cancel)),
            QueryCommand query => QueryAsync(query, cancel),
            FetchCommand fetch => ThenCollectTrash(WithStateLockAsync("fetch", () => FetchAsync(fetch), cancel)),
            ModulesCommand modules => new ModulesCommands(reporter, workingDirectory, TazelVersion).RunAsync(modules, cancel),
            UpdateCommand update => new ModulesCommands(reporter, workingDirectory, TazelVersion).UpdateAsync(update, cancel),
            VendorCommand => ThenCollectTrash(WithStateLockAsync("vendor", () => VendorAsync(cancel), cancel)),
            PackageCommand package => WithStateLockAsync("package", () => PackageAsync(package, cancel), cancel),
            PushCommand push => PushAsync(push, cancel),
            YankCommand yank => YankAsync(yank, cancel),
            GitAddCommand => new GitCommands(reporter, workingDirectory).AddAsync(TazelVersion),
            NewCommand create => Task.FromResult(new NewInitCommands(reporter, workingDirectory).New(create.Name, create.Force)),
            InitCommand init => Task.FromResult(new NewInitCommands(reporter, workingDirectory).Init(init.Force)),
            LogCommand log => Task.FromResult(new LogCommands(reporter, workingDirectory, TazelVersion).Run(log.Action, log.Argument)),
            TrashCommand trash => Task.FromResult(new TrashCommands(reporter).Run(trash)),
            TraceCommand trace => Task.FromResult(new TraceCommands(reporter, workingDirectory).Run(trace)),
            DoctorCommand => new DoctorCommands(reporter, TazelVersion).RunAsync(cancel),
            DumpCommand dump => new DumpCommands(reporter, workingDirectory).RunAsync(dump, cancel),
            IdeCompdbCommand compdb => new IdeCommands(reporter, workingDirectory, TazelVersion).CompdbAsync(compdb),
            IdeWorkspaceCommand ide => new IdeCommands(reporter, workingDirectory, TazelVersion).WorkspaceAsync(ide),
            IdeScriptOptionsCommand script => new IdeCommands(reporter, workingDirectory, TazelVersion).ScriptOptionsAsync(script, cancel),
            DaemonCommand daemon => DaemonAsync(daemon, cancel),
            CustomCommandLine custom => CustomAsync(custom, cancel),
            ExecCommand exec => ExecAsync(exec, cancel),
            PromptCommand prompt => PromptAsync(prompt, cancel),
            CacheCheckCommand check => check.Repair
                ? WithStateLockAsync("cache repair", () => CacheCheckAsync(check, cancel), cancel)
                : CacheCheckAsync(check, cancel),
            ToolLaunchCommand tool => Task.FromResult(LaunchTool(tool)),
            ToolchainCommand toolchain => new ToolchainCommands(reporter, workingDirectory, TazelVersion).RunAsync(toolchain, cancel),
            FermeCommand ferme => new FermeCommands(reporter, workingDirectory, TazelVersion).RunAsync(ferme, cancel),
            FermeSettingsCommand fermeSettings => Task.FromResult(new SettingsCommands(reporter, workingDirectory).RunFerme(fermeSettings)),
            SettingsCommand settings => Task.FromResult(new SettingsCommands(reporter, workingDirectory).Run(settings)),
            PluginsCommand plugins => new PluginsCommands(reporter, workingDirectory, TazelVersion.ToString(3)).RunAsync(plugins, cancel),
            LoginCommand login => Task.FromResult(new AuthCommands(reporter, workingDirectory: workingDirectory).Login(login)),
            LogoutCommand logout => Task.FromResult(new AuthCommands(reporter, workingDirectory: workingDirectory).Logout(logout)),
            IgnoreCommand ignore => Task.FromResult(new IgnoreCommands(reporter, workingDirectory).Run(ignore)),
            RegistriesCommand registries => Task.FromResult(new RegistriesCommands(reporter, workingDirectory).Run(registries)),
            ToolWrapperCommand wrapper => Task.FromResult(CreateWrapper(wrapper)),
            OptionsCommand options => Task.FromResult(new ConfigurationCommands(reporter, workingDirectory).Options(options)),
            ValidateCommand validate => Task.FromResult(new ConfigurationCommands(reporter, workingDirectory).Validate(validate.Kind, validate.Scope)),
            CleanCommand clean => Task.FromResult(CleanLocked(clean, cancel)),
            _ => Task.FromResult(RunAtOnce(command)),
        };
    }

    private async Task<int> PromptAsync(PromptCommand command, CancellationToken cancel)
    {
        if (command.Output.Format is MessageFormat.Jsonl or MessageFormat.Xml)
        {
            throw new CommandLineException("tazel prompt has no messages of its own; give --message-format to the commands in it");
        }

        var tazel = PromptProcess.Itself(Environment.ProcessPath ?? "", AppContext.BaseDirectory);
        var isInteractive = !Console.IsInputRedirected;
        // The editor needs a terminal that moves its cursor, which has nothing to do with --color.
        var terminal = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings { Interactive = Spectre.Console.InteractionSupport.Yes });
        try
        {
            if (isInteractive && !Console.IsOutputRedirected && terminal.Profile.Capabilities.Ansi)
            {
                var screen = new PromptScreen(Console.Out);
                var jobs = new PromptJobs(tazel, screen, Daemon.DaemonTerminal.Current, ReporterFor);
                using var conversation = new PromptConversation(terminal.Input, screen, () => (Console.WindowWidth, Console.WindowHeight),
                    new PromptHistory(PromptHistory.UserFilePath()), isEditing => Console.TreatControlCAsInput = isEditing, jobs, workingDirectory)
                { HidesPath = command.HidesPath };
                Program.InterruptsGoTo(conversation.Interrupt);
                return await conversation.RunAsync(TazelVersion, cancel).ConfigureAwait(false);
            }

            var session = new PromptSession(reporter, new PromptLines(Console.In, isInteractive ? Console.Out : null), Console.Out, workingDirectory,
                new PromptProcess(tazel, isInteractive).RunAsync)
            { HidesPath = command.HidesPath };
            Program.InterruptsGoTo(session.Interrupt);
            return await (isInteractive ? session.ConverseAsync(TazelVersion, cancel) : session.ReadAsync(cancel)).ConfigureAwait(false);
        }
        finally
        {
            Program.InterruptsGoTo(null);
        }

        Reporter ReporterFor(TextWriter? writer) => new(command.Output.Format, writer, command.Output.Color ?? When.Auto, command.Output.Quiet,
            When.Never, reporter.Language, writer is null ? null : Daemon.DaemonTerminal.Current());
    }

    /// <summary>The commands that only print or remove, and need nothing to wait for.</summary>
    private int RunAtOnce(Command command)
    {
        switch (command)
        {
            case VersionCommand version:
                return PrintVersion(version);
            case HelpCommand help:
                reporter.Plain(Help.Text(help.Topic, help.Length));
                return 0;
            case DocCommand doc:
                // Pure Markdown on standard output whatever --color and --message-format say; those apply to
                // diagnostics, which go to standard error.
                Console.Out.Write(Documentation.Render(doc.Subject, doc.Path, doc.Length));
                return 0;
            case MachineReadableCliCommand machine:
                return WriteMachineReadable(machine);
            case LicenseCommand license:
                reporter.Plain(LicenseText.Format(license.Format));
                return 0;
            case ShellCompletionCommand completion:
                reporter.Plain(ShellCompletion.Generate(completion.Shell));
                return 0;
            case ExplainCommand explain:
                Explain(explain);
                return 0;
            case MigrateCommand:
                return Migrate();
            case DotnetGetCommand get:
                foreach (var line in Runtime.DotnetSettings.Get(get.Setting))
                {
                    reporter.Plain(line);
                }

                return 0;
            case DotnetWhatIsCommand whatIs:
                return WhatIs(whatIs.Term);
            case CacheKeygenCommand keygen:
                {
                    if (keygen.Encryption)
                    {
                        var (encryptionKey, decryptionKey) = Cache.CacheEncryptionKey.Generate();
                        reporter.Plain($"EncryptionKey: {encryptionKey}");
                        reporter.Plain($"DecryptionKey: {decryptionKey}");
                        reporter.Status("give the EncryptionKey to the machines that write; keep the DecryptionKey secret, for the machines that read");
                        return 0;
                    }

                    var (publicKey, signingKey) = Cache.CacheKey.Generate(keygen.Algorithm);
                    reporter.Plain($"PublicKey:  {publicKey}");
                    reporter.Plain($"SigningKey: {signingKey}");
                    reporter.Status("give the PublicKey to every machine that reads; keep the SigningKey secret, for the machines that write");
                    return 0;
                }

            default:
                throw new InvalidOperationException($"no handler for {command.GetType().Name}");
        }
    }

    private async Task<int> DaemonAsync(DaemonCommand command, CancellationToken cancel)
    {
        var config = Daemon.DaemonConfig.FromEnvironment();
        var result = command.Action switch
        {
            DaemonAction.Start => await Daemon.DaemonClient.StartAsync(config, cancel).ConfigureAwait(false),
            DaemonAction.Restart => await Daemon.DaemonClient.RestartAsync(config, cancel).ConfigureAwait(false),
            DaemonAction.Terminate => await Daemon.DaemonClient.TerminateAsync(config, cancel).ConfigureAwait(false),
            DaemonAction.Kill => await Daemon.DaemonClient.KillAsync(config, cancel).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"unknown daemon action {command.Action}"),
        };
        if (!result.Ok)
        {
            reporter.Error(ErrorCodes.Project, result.Message, null, null);
            return 1;
        }

        reporter.Success(result.Message);
        return 0;
    }

    private enum BuildKind
    {
        Build,
        Test,
        Coverage,
        Run,
    }

    /// <summary>
    /// Stops a command that would run what a project brings when a sandbox is asked for: this Tazel runs tazel custom
    /// inside its MicroVM, and builds, tests and plugins not, so nothing runs rather than run on the host.
    /// </summary>
    private void RefuseWithoutSandbox()
    {
        var (_, file) = TazelOptionsFile.Effective(workingDirectory);
        if (file is not null)
        {
            throw new ProjectException(
                $"{file} asks for sandboxing-with-microvm; this Tazel runs tazel custom inside its MicroVM, and not " +
                "builds, tests, plugins or tools, so nothing ran; set it to false to run them without the sandbox");
        }
    }

    /// <summary>tazel tool launch: the tool as a process of its own, attached to this terminal; its status is ours.</summary>
    private int LaunchTool(ToolLaunchCommand command)
    {
        RefuseWithoutSandbox();
        var file = Tools.Find(command.Name, workingDirectory);
        return Processes.RunAttached(Tools.Command(file, command.Arguments), workingDirectory, Processes.Inherited());
    }

    /// <summary>tazel tool create-wrapper: writes the wrapper, runs nothing and changes no PATH.</summary>
    private int CreateWrapper(ToolWrapperCommand command)
    {
        var file = Tools.CreateWrapper(command.Name, command.OutputDirectory ?? workingDirectory, OperatingSystem.IsWindows());
        reporter.Success($"wrote {file}; it runs {command.Name}, and tazel tool launch {command.Name} finds it once its directory is on PATH");
        return 0;
    }

    private void WarnAboutYanked(IEnumerable<string> modules)
    {
        foreach (var module in modules)
        {
            reporter.Warning(module);
        }
    }

    /// <summary>
    /// Says which settings of MODULE.csx this Tazel reads but does not act on, so none is taken for granted, and which
    /// project files use names that go away.
    /// </summary>
    private void WarnAboutProjectFiles(Workspace workspace)
    {
        if (workspace.FilesWithOldNames is { Count: > 0 } files)
        {
            var more = files.Count > 3 ? $" and {files.Count - 3} more" : "";
            reporter.Warning($"{string.Join(", ", files.Order(StringComparer.Ordinal).Take(3))}{more}: Progmasoft.Tazel is Canonique.Tazel " +
                "since Tazel 0.8.0, and the old name is removed in 1.0.0; tazel limited-time C# rewrites it");
        }

        WarnAboutYanked(workspace.YankedModules);
        if (workspace.Main.Globals.execution?.Settings.Memory is not null)
        {
            reporter.Warning("MODULE.csx sets Execution.Memory; this Tazel limits the actions by Jobs only");
        }
    }

    /// <summary>
    /// tazel limited-time C#: renames the project files of earlier names below the working directory to BUILD.csx and
    /// writes the targets Depends names by their variables as labels and Progmasoft.Tazel as Canonique.Tazel; nothing is written when anything is wrong.
    /// </summary>
    private int Migrate()
    {
        var result = Project.CsxMigration.Run(workingDirectory);
        if (result.Problems.Count > 0)
        {
            reporter.Error(ErrorCodes.Project, $"nothing was changed:\n{string.Join('\n', result.Problems)}",
                "fix these and run tazel limited-time C# again", "Measure twice, cut once; Tazel measured and put the saw down.");
            return 1;
        }

        foreach (var renamed in result.Renamed)
        {
            reporter.Plain($"renamed {renamed}");
        }

        foreach (var rewritten in result.Rewritten)
        {
            reporter.Plain($"rewrote {rewritten}");
        }

        reporter.Success(result.Renamed.Count + result.Rewritten.Count == 0
            ? "nothing to change: every project file is BUILD.csx, names its dependencies by label and uses Canonique.Tazel"
            : $"changed {result.Renamed.Count + result.Rewritten.Count} project file{(result.Renamed.Count + result.Rewritten.Count == 1 ? "" : "s")}");
        return 0;
    }

    /// <summary>
    /// The custom commands that hold here: those of every layer of tazel_custom.txt, a command of a higher layer
    /// replacing the one of the same name below it. Their conditions see the platform tazel_options.txt chooses.
    /// </summary>
    private IReadOnlyList<CustomCommand> CustomCommandsHere()
    {
        var (options, _) = TazelOptionsFile.Effective(workingDirectory);
        var context = Dsl.Configuration.ConfigurationContext.ForThisMachine() with
        {
            Target = Dsl.Configuration.SystemFacts.Of(options.Platform ?? Driver.Host.Platform),
        };
        var merged = new List<CustomCommand>();
        foreach (var layer in CustomLayers())
        {
            foreach (var command in CustomParser.Parse(File.ReadAllText(layer.File), Shown(layer.File), layer.File, context))
            {
                merged.RemoveAll(other => other.Name == command.Name);
                merged.Add(command);
            }
        }

        return merged;
    }

    private IReadOnlyList<Dsl.Configuration.Layer> CustomLayers()
    {
        try
        {
            return Dsl.Configuration.ConfigurationLayers.For(CustomCommandFiles.FileName, workingDirectory);
        }
        catch (Dsl.Configuration.ConfigurationHomeException error)
        {
            throw new CustomCommandsException(error.Message, error);
        }
    }

    // A file of a layer as messages show it: from the working directory when it is below it.
    private string Shown(string file) => ConfigurationCommands.ShownFrom(workingDirectory, file);

    /// <summary>tazel dotnet what-is: a term of .NET explained, offline.</summary>
    private int WhatIs(string term)
    {
        if (Runtime.DotnetGlossary.Find(term) is not { } entry)
        {
            var near = Runtime.DotnetGlossary.Nearest(term);
            throw new CommandLineException(
                $"'{term}' is not a term tazel dotnet what-is knows{(near is null ? "" : $"; did you mean {near}?")}");
        }

        reporter.Strong(entry.Title is null ? entry.Term : $"{entry.Term} — {entry.Title}");
        reporter.Plain(entry.Text);
        return 0;
    }

    // JSON and protobuf go to standard output as they are, whatever --color and --message-format say, or to a file.
    // Binary protobuf is never written to a terminal.
    private int WriteMachineReadable(MachineReadableCliCommand machine)
    {
        var version = TazelVersion.ToString(3);
        if (machine.File is { } file)
        {
            var path = Path.GetFullPath(Path.Combine(workingDirectory, file));
            if (machine.Json)
            {
                File.WriteAllText(path, MachineReadable.Json(version));
            }
            else
            {
                File.WriteAllBytes(path, MachineReadable.Proto(version));
            }

            return 0;
        }

        if (machine.Json)
        {
            Console.Out.Write(MachineReadable.Json(version));
            return 0;
        }

        if (!Console.IsOutputRedirected)
        {
            throw new CommandLineException(
                "tazel machine-readable cli does not write binary protobuf to a terminal; redirect standard output, give --output <file>, or use --format json");
        }

        using var stdout = Console.OpenStandardOutput();
        stdout.Write(MachineReadable.Proto(version));
        return 0;
    }

    private int PrintVersion(VersionCommand version)
    {
        var ver = TazelVersion.ToString(3);
        var dotnet = Environment.Version.ToString();
        var platform = Host.Platform.Name();
        var info = typeof(Commands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var plus = info?.IndexOf('+', StringComparison.Ordinal) ?? -1;
        var commit = plus >= 0 && plus + 1 < info!.Length ? info[(plus + 1)..] : "unknown";
        const string releaseKind = "Rolling";

        if (version.Json)
        {
            var payload = version.Verbose
                ? (object)new { version = ver, commit, dotnet, platform, releaseKind }
                : new { version = ver, dotnet, platform };
            reporter.Json(JsonSerializer.Serialize(payload));
            return 0;
        }

        if (!version.Verbose)
        {
            reporter.Plain($"tazel {ver} (.NET {dotnet}, {platform})");
            return 0;
        }

        reporter.Plain($"tazel {ver}");
        reporter.Plain($"commit:       {commit}");
        reporter.Plain($"dotnet:       .NET {dotnet}");
        reporter.Plain($"platform:     {platform}");
        reporter.Plain($"release-kind: {releaseKind}");
        return 0;
    }

    /// <summary>
    /// After a successful build, run, test, coverage, fetch or vendor: the automatic Trash GC, at most once a day, by the
    /// user's <c>trash-max-age</c> and <c>trash-max-size</c>. It never changes the command's result.
    /// </summary>
    private async Task<int> ThenCollectTrash(Task<int> command)
    {
        var status = await command.ConfigureAwait(false);
        if (status != 0)
        {
            return status;
        }

        try
        {
            var options = Dsl.Options.TazelOptionsFile.Effective(workingDirectory).Options;
            var removed = Project.Trash.Collect(
                TimeSpan.FromDays(options.TrashMaxAgeDays), (long)options.TrashMaxSizeMiB * 1024 * 1024, TimeSpan.FromDays(1));
            if (removed.Count > 0)
            {
                reporter.Status($"removed {removed.Count} old entries from the Trash ({removed.Sum(entry => entry.Bytes)} bytes)");
            }
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or Project.TrashException or
            Dsl.Options.TazelOptionsException or Dsl.Configuration.ConfigurationHomeException)
        {
            reporter.Warning($"the automatic Trash GC did not run: {problem.Message}");
        }

        return status;
    }

    private int Clean(bool expunge, bool dryRun)
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        var state = Path.Combine(root, ModuleFiles.StateDirectory);
        var targets = expunge
            ? [state]
            // testlogs and coverage at the top are where Tazel 0.5.0 and earlier kept them; they now live in out/.
            : new[] { "out", "build", "graph", "testlogs", "coverage", "zig-cache", "package", "downloads", Project.ScriptCache.Directory }.Select(name => Path.Combine(state, name)).ToArray();
        var existing = targets.Where(Directory.Exists).ToList();
        if (dryRun)
        {
            long total = 0;
            foreach (var directory in existing)
            {
                var bytes = DirectorySize(directory);
                total += bytes;
                reporter.Plain($"{FileSets.ToRoot(directory, root)} ({bytes} bytes)");
            }

            reporter.Status(existing.Count == 0
                ? "nothing to remove (dry run)"
                : expunge
                    ? $"would move {state} to the Trash ({total} bytes)"
                    : $"would remove {existing.Count} directories ({total} bytes)");
            return 0;
        }

        if (expunge && existing.Count > 0)
        {
            // USER, 2026-11-29: --expunge moves .tazel/ to the Trash instead of deleting it; tazel trash brings it back.
            var entry = Project.Trash.MoveIn(root, state);
            reporter.Success($"moved {state} to the Trash as {entry.Fingerprint[..12]} ({entry.Bytes} bytes); " +
                $"tazel trash restore {entry.Fingerprint[..12]} brings it back");
            return 0;
        }

        foreach (var directory in existing)
        {
            FileTree.DeleteDirectory(directory);
        }

        // The action records describe the outputs just removed; none may stay as a valid result (Next.md §15).
        if (!expunge)
        {
            ActionStore.Remove(Path.Combine(state, ActionStore.FileName));
        }

        reporter.Success(expunge ? $"{state} does not exist; nothing to move" : "removed the outputs");
        return 0;
    }

    private static long DirectorySize(string directory) =>
        FileTree.Files(directory).Sum(file => new FileInfo(file).Length);

    private async Task<int> PackageAsync(PackageCommand command, CancellationToken cancel)
    {
        RefuseWithoutSandbox();
        var module = await Workspace.LoadMainModuleAsync(workingDirectory, TazelVersion).ConfigureAwait(false);
        var files = ModuleArchive.Files(module);
        if (command.List)
        {
            long total = 0;
            foreach (var relative in files)
            {
                var length = new FileInfo(Path.Combine(module.Root, relative)).Length;
                total += length;
                reporter.Plain($"{relative}\t{length}");
            }

            reporter.Status($"{files.Count} files ({total} bytes)");
            return 0;
        }

        RefuseCompiled(module, files);
        _ = await RefuseUncommittedAsync(module, files, command.AllowDirty, cancel).ConfigureAwait(false);
        var info = module.Info;
        var baseName = ModuleArchive.BaseName(info.Group, info.Name, info.Version.ToNormalizedString());
        var targetDir = command.OutputDir is null
            ? Path.Combine(module.Root, ModuleFiles.StateDirectory, "package")
            : Path.GetFullPath(command.OutputDir, workingDirectory);
        Directory.CreateDirectory(targetDir);
        var archive = Path.Combine(targetDir, baseName + ModuleArchive.Extension);
        ModuleArchive.Write(module.Root, baseName, archive, files);
        await File.WriteAllTextAsync(archive + ".sha256sums", Sha256Sums.SumsLine(archive), cancel).ConfigureAwait(false);
        var shown = targetDir.StartsWith(module.Root, StringComparison.Ordinal)
            ? FileSets.ToRoot(archive, module.Root)
            : archive;
        reporter.Success($"wrote {shown} ({files.Count} files) and its .sha256sums");
        return 0;
    }

    private async Task<int> CustomAsync(CustomCommandLine custom, CancellationToken cancel)
    {
        var (options, sandboxFile) = TazelOptionsFile.Effective(workingDirectory);
        var (command, arguments) = FindCustom(custom.Words);
        return sandboxFile is null
            ? CustomOnHost(command, arguments)
            : await CustomInMicroVMAsync(command, arguments, options, sandboxFile, cancel).ConfigureAwait(false);
    }

    private async Task<int> ExecAsync(ExecCommand exec, CancellationToken cancel)
    {
        var (options, sandboxFile) = TazelOptionsFile.Effective(workingDirectory);
        var windows = sandboxFile is null && OperatingSystem.IsWindows();
        var line = exec.Line ?? CustomStep.Shell.QuoteArguments(exec.Arguments, windows);
        var step = new CustomStep.Shell(line);
        return sandboxFile is null
            ? Processes.RunAttached(step.Started(OperatingSystem.IsWindows()), workingDirectory, Processes.Inherited())
            : await CustomInMicroVMAsync(new CustomCommand("exec", [step]), [], options, sandboxFile, cancel).ConfigureAwait(false);
    }

    /// <summary>The command of tazel_custom.txt the words name, and its arguments, which must fit what it takes.</summary>
    private (CustomCommand Command, IReadOnlyList<string> Arguments) FindCustom(IReadOnlyList<string> words)
    {
        var commands = CustomCommandsHere();
        if (commands.Count == 0)
        {
            throw new CustomCommandsException(
                $"there is no {CustomCommandFiles.FileName} in {workingDirectory}, above it, or in the user's or the project's settings");
        }

        if (words.Count > CustomCommandFiles.MaxArguments)
        {
            throw new CommandLineException($"tazel custom takes at most {CustomCommandFiles.MaxArguments} words");
        }

        var (command, arguments) = commands.Matching(words) ?? throw new CustomCommandsException(
            $"{CustomCommandFiles.FileName} has no command '{string.Join(' ', words.TakeWhile(w => w != CustomCommandFiles.NameEnd))}'" +
            (Suggestions.Nearest(string.Join(' ', words), commands.Select(c => c.Name)) is { } near ? $"; did you mean '{near}'?" : ""));
        var fits = arguments.Count == command.Required || (arguments.Count > command.Required && command.TakesAll);
        return fits
            ? (command, arguments)
            : throw new CommandLineException(
                $"'{command.Name}' {(arguments.Count < command.Required ? "needs" : "takes")} {command.Required} arguments, and {arguments.Count} were given");
    }

    /// <summary>Runs the steps on this machine, in order, until one fails.</summary>
    private int CustomOnHost(CustomCommand command, IReadOnlyList<string> arguments)
    {
        var environment = Processes.Inherited();
        foreach (var step in command.Steps)
        {
            IReadOnlyList<string> invocation;
            switch (step)
            {
                case CustomStep.Program program:
                    var expanded = program.Expanded(arguments);
                    var found = Host.Which(expanded[0]) ?? throw new CustomCommandsException(
                        $"'{command.Name}': the program '{expanded[0]}' is not found");
                    invocation = [found, .. expanded.Skip(1)];
                    break;
                case CustomStep.Shell shell:
                    invocation = shell.Started(OperatingSystem.IsWindows());
                    break;
                default:
                    throw new InvalidOperationException("a step of no kind");
            }

            var status = Processes.RunAttached(invocation, workingDirectory, environment);
            if (status != 0)
            {
                return status;
            }
        }

        return 0;
    }

    /// <summary>What a build command works on: its options, its targets, and the planner that planned them.</summary>
    private sealed record Built(
        BuildOptions Options, Planner Planner, ToolchainChooser Chooser, Executor Executor, bool Succeeded,
        List<(ProjectTarget Target, TargetProducts Products)> Planned);

    private async Task<int> BuildAsync(
        IReadOnlyList<string> labels, BuildFlags flags, BuildKind kind, RunCommand? run,
        CancellationToken cancel)
    {
        RefuseWithoutSandbox();
        // Set before anything starts, so every compiler, linker and test inherits it.
        if (flags.IoPriority != IoPriorityLevel.Normal && IoPriority.Apply(flags.IoPriority) is { } notSet)
        {
            reporter.Warning($"--io-priority={flags.IoPriority.ToString().ToLowerInvariant()} is not set: {notSet}");
        }

        var held = LockState(kind.ToString().ToLowerInvariant(), cancel);
        try
        {
            return await LockedBuildAsync(labels, flags, kind, run, () => { held?.Dispose(); held = null; }, cancel)
                .ConfigureAwait(false);
        }
        finally
        {
            held?.Dispose();
        }
    }

    /// <summary>
    /// The module's state lock, held while a command writes <c>.tazel/</c>; null outside a module, where the command
    /// fails on its own.
    /// </summary>
    private Project.StateLock? LockState(string command, CancellationToken cancel) =>
        ModuleFiles.RootOf(workingDirectory) is { } root ? Project.StateLock.Acquire(root, command, reporter.Status, cancel) : null;

    // clean holds the state lock unless it only lists; Ctrl+C stops the wait for it as for the other commands.
    private int CleanLocked(CleanCommand clean, CancellationToken cancel)
    {
        using var held = clean.DryRun ? null : LockState("clean", cancel);
        return Clean(clean.Expunge, clean.DryRun);
    }

    private async Task<int> WithStateLockAsync(string command, Func<Task<int>> work, CancellationToken cancel)
    {
        using var held = LockState(command, cancel);
        return await work().ConfigureAwait(false);
    }

    private async Task<int> LockedBuildAsync(
        IReadOnlyList<string> labels, BuildFlags flags, BuildKind kind, RunCommand? run,
        Action release, CancellationToken cancel)
    {
        if (flags.Locked || flags.Frozen)
        {
            var lockErrors = await ModulesCommands.CheckLockedAsync(workingDirectory, TazelVersion).ConfigureAwait(false);
            if (lockErrors.Count > 0)
            {
                foreach (var problem in lockErrors)
                {
                    reporter.Error(ErrorCodes.Project, problem);
                }

                return 1;
            }
        }

        var (options, _) = TazelOptionsFile.Effective(workingDirectory);
        var matrix = await PlatformChoice.ResolveMatrixAsync(flags, options.Platform, workingDirectory, TazelVersion)
            .ConfigureAwait(false);
        if (matrix.Count > 1)
        {
            return await RunMatrixBuildAsync(labels, flags, kind, matrix, cancel).ConfigureAwait(false);
        }

        var (platform, mode) = matrix[0];
        reporter.Status($"loading the module for {platform.Name()}, {mode.ToString().ToLowerInvariant()}");
        var settingsRegistry = new BuildSettingsRegistry(flags.BuildSettings);
        var workspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(mode, platform, settingsRegistry), TazelVersion,
            reporter.Status, labels).ConfigureAwait(false);
        WarnAboutProjectFiles(workspace);
        var buildOptions = OptionsOf(flags, workspace.Main.Globals.execution?.Settings, kind, platform, mode, workspace.NonDefaultBuildSettings,
            ResourcesOf(flags), SourceDigestsOf(flags, workingDirectory, platform));
        var selected = Select(new Selector(workspace, platform), labels, kind, platform);
        if (flags.Since is not null)
        {
            selected = OnlyAffected(workspace, selected, flags.Since, await GitChanges.SinceAsync(workspace.Main.Root, flags.Since, cancel).ConfigureAwait(false));
            if (selected.Count == 0)
            {
                return 0;
            }
        }

        CheckResources(selected, buildOptions);
        var built = await RunBuildAsync(workspace, buildOptions, flags, selected, kind, cancel).ConfigureAwait(false);
        return kind switch
        {
            BuildKind.Test or BuildKind.Coverage => await FinishTestsAsync(built, kind, cancel).ConfigureAwait(false),
            // The program is the user's, not a writer of .tazel/: another command may build while it runs.
            BuildKind.Run => built.Succeeded ? RunAfter(release, built, run) : 1,
            _ => FinishBuild(built, selected.Count),
        };
    }

    internal sealed record MatrixSlice(
        Platform Platform,
        BuildMode Mode,
        Workspace Workspace,
        BuildOptions Options,
        ToolchainChooser Chooser,
        Planner Planner,
        List<(ProjectTarget Target, TargetProducts Products)> Planned);

    private async Task<(List<MatrixSlice> Slices, List<BuildAction> Goals, Digests Digests, ActionGraph? Graph)> PlanMatrixSlicesAsync(
        IReadOnlyList<string> labels,
        BuildFlags flags,
        BuildKind kind,
        IReadOnlyList<(Platform Platform, BuildMode Mode)> matrix,
        CancellationToken cancel)
    {
        var slices = new List<MatrixSlice>();
        var allGoals = new List<BuildAction>();
        var digests = new Digests();
        ActionGraph? graph = null;
        var graphOpened = false;
        var warned = false;
        GitChanges? changes = null;
        foreach (var (platform, mode) in matrix)
        {
            reporter.Status($"loading the module for {platform.Name()}, {mode.ToString().ToLowerInvariant()}");
            var settingsRegistry = new BuildSettingsRegistry(flags.BuildSettings);
            var workspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(mode, platform, settingsRegistry), TazelVersion,
                reporter.Status, labels).ConfigureAwait(false);
            if (!warned)
            {
                WarnAboutProjectFiles(workspace);
                warned = true;
            }

            var buildOptions = OptionsOf(flags, workspace.Main.Globals.execution?.Settings, kind, platform, mode, workspace.NonDefaultBuildSettings,
            ResourcesOf(flags), SourceDigestsOf(flags, workingDirectory, platform));
            var selected = Select(new Selector(workspace, platform), labels, kind, platform);
            if (flags.Since is not null)
            {
                changes ??= await GitChanges.SinceAsync(workspace.Main.Root, flags.Since, cancel).ConfigureAwait(false);
                selected = OnlyAffected(workspace, selected, flags.Since, changes);
            }

            CheckResources(selected, buildOptions);
            var chooser = new ToolchainChooser(workspace, platform);
            var planner = new Planner(workspace, buildOptions, chooser);
            if (!graphOpened)
            {
                graphOpened = true;
                var localCache = workspace.Main.Globals.cache?.Settings.Local ?? true;
                if (localCache && buildOptions.CachePolicy != CachePolicy.NoCache)
                {
                    graph = ActionGraph.Open(planner.Layout.Full(ModuleFiles.StateDirectory), digests, reporter.Status);
                }
            }

            var planned = graph is not null
                ? await graph.PlanAsync(planner, selected, cancel).ConfigureAwait(false)
                : selected.Select(target => (Target: target, Products: planner.Plan(target))).ToList();
            planner.CheckCommandLineFeatures(planner.AllUsedCCToolchains);
            var sliceGoals = planned.Select(entry => entry.Products.Main).OfType<BuildAction>().Distinct().ToList();
            if ((graph?.OutputProblems(sliceGoals, planner.Layout) ?? OutputChecks.Problems(sliceGoals, planner.Layout)) is { Count: > 0 } collisions)
            {
                throw new ProjectException("the outputs of the build collide, so nothing ran:\n  " + string.Join("\n  ", collisions));
            }

            allGoals.AddRange(sliceGoals);
            slices.Add(new MatrixSlice(platform, mode, workspace, buildOptions, chooser, planner, planned));
        }

        return (slices, allGoals.Distinct().ToList(), digests, graph);
    }

    private async Task<int> RunMatrixBuildAsync(
        IReadOnlyList<string> labels,
        BuildFlags flags,
        BuildKind kind,
        IReadOnlyList<(Platform Platform, BuildMode Mode)> matrix,
        CancellationToken cancel)
    {
        var (slices, distinctGoals, digests, graph) = await PlanMatrixSlicesAsync(labels, flags, kind, matrix, cancel).ConfigureAwait(false);
        CheckWorkingSet(flags, slices.SelectMany(slice => slice.Planned.Select(entry => entry.Target)));
        var totalTargets = slices.Sum(slice => slice.Planned.Count);
        if (totalTargets == 0 && flags.Since is not null)
        {
            return 0;
        }

        reporter.Status($"building {totalTargets} target{(totalTargets == 1 ? "" : "s")} across {matrix.Count} configurations");
        var first = slices[0];
        var cacheSettings = first.Workspace.Main.Globals.cache?.Settings;
        var cacheRemote = RemoteOf(flags.NoRemote, flags.RemoteCache, cacheSettings?.Remote, "--remote-cache", flags.Remote);
        var executorRemote = RemoteOf(flags.NoRemote, flags.RemoteExecutor, first.Workspace.Main.Globals.execution?.Settings.Remote,
            "--remote-executor", flags.Remote);
        using var remoteCache = cacheRemote is null ? null : Cache.RemoteServices.OpenStore(cacheRemote, flags.Remote, reporter.Warning);
        var remoteActions = remoteCache is null ? null : RemoteActionsOf(remoteCache, cacheRemote!.Settings, digests);
        using var executorClient = executorRemote is null
            ? null
            : Cache.RemoteServices.OpenReapi(executorRemote, flags.Remote.ExecHeaders, flags.Remote.Timeout, flags.Remote);
        var execution = executorClient is null
            ? null
            : new Cache.RemoteExecution(executorClient, digests, reporter.Warning, flags.RemoteRequired, Host.Platform, flags.Remote,
                reporter.Status);
        var reasons = new RebuildReasonLog();
        var timeline = new BuildTimeline();
        using var store = ActionStore.Open(first.Planner.Layout.Full(ModuleFiles.StateDirectory), reporter.Status);
        var localCache = cacheSettings?.Local ?? true;
        var actionCache = new ActionCache(digests, store, enabled: localCache);
        if (flags.RemoteRequired)
        {
            CheckRemoteRequired(distinctGoals, execution, actionCache);
        }

        using var load = LoadMonitorOf(flags);
        var executor = new Executor(first.Options.Jobs, first.Options.KeepGoing || kind is BuildKind.Test or BuildKind.Coverage,
            actionCache, reporter, remoteActions, first.Options.CachePolicy,
            first.Planner.Layout.Full($"{ModuleFiles.StateDirectory}/forced"), reasons, timeline, graph, execution,
            flags.RemoteJobs ?? 64, LoadGateOf(flags, first.Options, load));
        bool succeeded;
        try
        {
            succeeded = await executor.RunAsync(distinctGoals, cancel).ConfigureAwait(false);
        }
        finally
        {
            WriteReasons(first.Planner.Layout.Full(ModuleFiles.StateDirectory), reasons, timeline);
            SaveGraph(graph);
        }

        ThrowIfStopped(succeeded, cancel);
        if (kind is BuildKind.Test or BuildKind.Coverage)
        {
            return await FinishMatrixTestsAsync(slices, executor, kind, cancel).ConfigureAwait(false);
        }

        return FinishMatrixBuild(executor, succeeded, totalTargets, matrix.Count);
    }

    private int FinishMatrixBuild(Executor executor, bool succeeded, int totalTargets, int configurationCount)
    {
        if (!succeeded)
        {
            var failed = executor.Failed;
            reporter.Error(ErrorCodes.ActionsFailed, $"{failed} action{(failed == 1 ? "" : "s")} failed",
                "the FAILED lines above say what each one printed; --keep-going shows every failure at once",
                Dsl.Custom.Jokes.ForProject($"{failed}"));
            return 1;
        }

        reporter.Success($"built {totalTargets} target{(totalTargets == 1 ? "" : "s")} across {configurationCount} configurations");
        return 0;
    }

    private async Task<int> FinishMatrixTestsAsync(
        IReadOnlyList<MatrixSlice> slices,
        Executor executor,
        BuildKind kind,
        CancellationToken cancel)
    {
        var allOutcomes = new List<TestOutcome>();
        var allReported = true;
        foreach (var slice in slices)
        {
            var suffix = $"{slice.Platform.Name()}, {slice.Mode.ToString().ToLowerInvariant()}";
            var tests = slice.Planned.Select(entry => (entry.Target, entry.Products,
                Built: entry.Products.Main is { } main && executor.Succeeded(main))).ToList();
            var outcomes = await new TestRunner(slice.Planner.Layout, slice.Options.Jobs, reporter, slice.Options.Coverage,
                    slice.Options.CachePolicy == CachePolicy.NoCache, slice.Platform, suffix, slice.Options.Test, slice.Options.Resources)
                .RunAsync(tests, cancel).ConfigureAwait(false);
            allOutcomes.AddRange(outcomes);
            if (kind == BuildKind.Coverage && TestRunner.CanRunOnHost(slice.Platform))
            {
                allReported &= await CoverageReport.WriteAsync(slice.Planner, tests, reporter, cancel)
                    .ConfigureAwait(false);
            }
        }

        // Tests that were stopped did not fail either; what ended before has its line above.
        cancel.ThrowIfCancellationRequested();
        reporter.TestSummary(allOutcomes, slices.Count > 0 ? slices[0].Options.Test.Summary : TestSummaryMode.Short);
        return TestStatusOf(allOutcomes, allReported);
    }

    /// <summary>
    /// The exit status of <c>tazel test</c> and <c>tazel coverage</c>: 1 when something was not built or not written, and 3, as
    /// Bazel has it, when everything was built and a test failed.
    /// </summary>
    private static int TestStatusOf(IReadOnlyList<TestOutcome> outcomes, bool reported) =>
        !reported || outcomes.Any(outcome => outcome.Status == TestStatus.NotBuilt) ? 1
        : outcomes.All(outcome => outcome.Status is TestStatus.Passed or TestStatus.Cached or TestStatus.Flaky or TestStatus.NotTested) ? 0
        : 3;

    // The monitor of the machine's load under --cpu-load-scheduling or --memory-load-scheduling; null without them, or
    // where the load is not measured, which is said.
    private MachineLoad? LoadMonitorOf(BuildFlags flags)
    {
        if (!flags.CpuLoadScheduling && !flags.MemoryLoadScheduling)
        {
            return null;
        }

        if (!MachineLoad.Measurable)
        {
            reporter.Warning("this system's load is not measured, so --cpu-load-scheduling and --memory-load-scheduling do nothing here");
        }

        return MachineLoad.Start();
    }

    private static LoadGate? LoadGateOf(BuildFlags flags, BuildOptions options, MachineLoad? load) =>
        load is null
            ? null
            : new LoadGate(load, flags.CpuLoadScheduling, options.Resources.FirstOrDefault(limit => limit.Name == "CPU")?.Amount ?? Environment.ProcessorCount,
                flags.MemoryLoadScheduling, options.Resources.FirstOrDefault(limit => limit.Name == "Memory")?.Amount ?? long.MaxValue);

    /// <summary>
    /// The limits of <c>--local-resources</c>: the defaults, then <c>tazel_options.txt</c>, then the command line,
    /// evaluated on this machine.
    /// </summary>
    private IReadOnlyList<ResourceLimit> ResourcesOf(BuildFlags flags)
    {
        try
        {
            return LocalResources.Resolve(TazelOptionsFile.Effective(workingDirectory).Options.LocalResources, flags.LocalResources,
                HostResources.Current);
        }
        catch (FormatException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    /// <summary>
    /// Resolves the effective Focus Celeste <see cref="CadreCeleste.FocusCeleste.WorkingSet"/> from merged
    /// <c>tazel_options.txt</c> and CLI flags, rejecting <c>--working-set-strict</c> when the merged working set is empty. A
    /// <c>working-set-strict</c> of <c>tazel_options.txt</c> goes with the entries <c>--working-set=</c> takes back.
    /// </summary>
    internal static CadreCeleste.FocusCeleste.WorkingSet ResolveWorkingSet(
        TazelOptions options, BuildFlags flags, IReadOnlyList<string> targetLabels)
    {
        IReadOnlyList<string> mergedEntries = flags.WorkingSetDisabled ? flags.WorkingSet : [.. options.WorkingSet, .. flags.WorkingSet];
        var takenBack = flags.WorkingSetDisabled && mergedEntries.Count == 0;
        var strict = flags.WorkingSetStrict || (options.WorkingSetStrict && !takenBack);
        try
        {
            return CadreCeleste.FocusCeleste.WorkingSet.Parse(mergedEntries, targetLabels, strict);
        }
        catch (ArgumentException error)
        {
            throw new CommandLineException(error.Message, error);
        }
    }

    // Checks the working set of a build and says what it does. Focus Celeste prunes a graph that stays in memory, and every
    // command, the daemon's too, opens the graph from its file and drops it at the end: until the daemon keeps it there is
    // nothing to prune, nor an edit behind a pruned part for --working-set-strict to refuse.
    private void CheckWorkingSet(BuildFlags flags, IEnumerable<ProjectTarget> targets)
    {
        var (options, _) = TazelOptionsFile.Effective(workingDirectory);
        if (ResolveWorkingSet(options, flags, [.. targets.Select(target => target.Label.ToString())]).IsActive)
        {
            reporter.Status("--working-set changes nothing yet: no graph is kept in memory between commands");
        }
    }

    /// <summary>Whether a build for <paramref name="platform"/> has digests of its sources: a condition of the file may ask for the platform.</summary>
    internal static bool SourceDigestsOf(BuildFlags flags, string directory, Platform platform) =>
        flags.SourceDigests ?? TazelOptionsFile.Effective(directory, platform).Options.SourceDigests;

    private static BuildOptions OptionsOf(
        BuildFlags flags,
        Dsl.Module.Prelude.ExecutionSettings? execution,
        BuildKind kind,
        Platform platform,
        BuildMode mode,
        IReadOnlyList<string> buildSettings,
        IReadOnlyList<ResourceLimit> resources,
        bool sourceDigests) => new()
        {
            Mode = mode,
            Platform = platform,
            // --jobs still caps the number of actions; each local action takes one CPU until targets declare more.
            Jobs = (int)Math.Min(flags.Jobs ?? execution?.Jobs ?? Environment.ProcessorCount,
                resources.FirstOrDefault(limit => limit.Name == "CPU")?.Amount ?? long.MaxValue),
            Resources = resources,
            KeepGoing = flags.KeepGoing || (execution?.KeepGoing ?? false),
            FeaturesOn = flags.FeaturesOn,
            FeaturesOff = flags.FeaturesOff,
            CompilerOptions = flags.CompilerOptions,
            CCompilerOptions = flags.CCompilerOptions,
            CppCompilerOptions = flags.CppCompilerOptions,
            LinkerOptions = flags.LinkerOptions,
            ZigCompilerOptions = flags.ZigCompilerOptions,
            BuildSettings = buildSettings,
            Coverage = kind == BuildKind.Coverage,
            SourceDigests = sourceDigests,
            CachePolicy = flags.NoCache ? CachePolicy.NoCache : flags.Recompile ? CachePolicy.Recompile : CachePolicy.Normal,
            Test = flags.Test,
        };

    /// <summary>The targets of a command: tests for test and coverage, one program for run, anything for build.</summary>
    // A test that needs more than the whole limit would wait forever: it is an error before anything is built.
    private static void CheckResources(List<ProjectTarget> selected, BuildOptions options)
    {
        var pool = new ResourcePool(options.Resources);
        foreach (var target in selected)
        {
            if (target.Settings is ITestSettings test && pool.TooMuch(test.Resources) is { } tooMuch)
            {
                throw new CommandLineException(
                    $"{target.Label} needs {tooMuch}; raise the limit with --local-resources or tazel_options.txt, or lower the test's Resources");
            }
        }
    }

    private List<ProjectTarget> Select(Selector selector, IReadOnlyList<string> labels, BuildKind kind, Platform platform)
    {
        var selected = kind switch
        {
            BuildKind.Test or BuildKind.Coverage =>
                selector.Select(labels, workingDirectory, target => target.Kind == TargetKind.Test, "a test"),
            BuildKind.Run => selector.Select(labels, workingDirectory, target => target.IsRunnable, "an executable or a test"),
            _ => selector.Select(labels, workingDirectory, _ => true, "a target"),
        };
        if (kind == BuildKind.Run && selected.Count != 1)
        {
            throw new ProjectException(selected.Count == 0
                ? "tazel run found no executable to run; name one: tazel run //dir:name"
                : $"tazel run runs one program, and these are {selected.Count}: {string.Join(", ", selected.Select(t => t.Label))}");
        }

        if (selector.Skipped > 0)
        {
            reporter.Status($"left out {selector.Skipped} target{(selector.Skipped == 1 ? "" : "s")} that do not build for {platform.Name()}");
        }

        return selected;
    }

    /// <summary>Those of <paramref name="selected"/> that <paramref name="changes"/> can affect, and says how many they are.</summary>
    private List<ProjectTarget> OnlyAffected(Workspace workspace, IReadOnlyList<ProjectTarget> selected, string since, GitChanges changes)
    {
        var affected = new AffectedTargets(workspace, changes);
        var kept = selected.Where(affected.Contains).ToList();
        reporter.Status($"--since {since}: " + (affected.Everything is { } why
            ? $"{why}, so all {selected.Count} targets count as affected"
            : $"{kept.Count} of {selected.Count} targets can be affected"));
        return kept;
    }

    private async Task<Built> RunBuildAsync(
        Workspace workspace, BuildOptions buildOptions, BuildFlags flags, List<ProjectTarget> selected, BuildKind kind,
        CancellationToken cancel)
    {
        CheckWorkingSet(flags, selected);
        var chooser = new ToolchainChooser(workspace, buildOptions.Platform);
        var planner = new Planner(workspace, buildOptions, chooser);
        var cacheSettings = workspace.Main.Globals.cache?.Settings;
        var digests = new Digests();
        // The Cadre Celeste graph is a cache too: --nocache and a module without a local cache neither read nor write it.
        var localCache = cacheSettings?.Local ?? true;
        var graph = localCache && buildOptions.CachePolicy != CachePolicy.NoCache
            ? ActionGraph.Open(planner.Layout.Full(ModuleFiles.StateDirectory), digests, reporter.Status)
            : null;
        var planned = graph is not null
            ? await graph.PlanAsync(planner, selected, cancel).ConfigureAwait(false)
            : selected.Select(target => (Target: target, Products: planner.Plan(target))).ToList();
        planner.CheckCommandLineFeatures(planner.AllUsedCCToolchains);
        var goals = planned.Select(entry => entry.Products.Main).OfType<BuildAction>().Distinct().ToList();
        if ((graph?.OutputProblems(goals, planner.Layout) ?? OutputChecks.Problems(goals, planner.Layout)) is { Count: > 0 } collisions)
        {
            throw new ProjectException("the outputs of the build collide, so nothing ran:\n  " + string.Join("\n  ", collisions));
        }

        reporter.Status($"building {selected.Count} target{(selected.Count == 1 ? "" : "s")}");
        var cacheRemote = RemoteOf(flags.NoRemote, flags.RemoteCache, cacheSettings?.Remote, "--remote-cache", flags.Remote);
        var executorRemote = RemoteOf(flags.NoRemote, flags.RemoteExecutor, workspace.Main.Globals.execution?.Settings.Remote,
            "--remote-executor", flags.Remote);
        using var remoteCache = cacheRemote is null ? null : Cache.RemoteServices.OpenStore(cacheRemote, flags.Remote, reporter.Warning);
        var remoteActions = remoteCache is null ? null : RemoteActionsOf(remoteCache, cacheRemote!.Settings, digests);
        using var executorClient = executorRemote is null
            ? null
            : Cache.RemoteServices.OpenReapi(executorRemote, flags.Remote.ExecHeaders, flags.Remote.Timeout, flags.Remote);
        var execution = executorClient is null
            ? null
            : new Cache.RemoteExecution(executorClient, digests, reporter.Warning, flags.RemoteRequired, Host.Platform, flags.Remote,
                reporter.Status);
        var reasons = new RebuildReasonLog();
        var timeline = new BuildTimeline();
        using var store = ActionStore.Open(planner.Layout.Full(ModuleFiles.StateDirectory), reporter.Status);
        var actionCache = new ActionCache(digests, store, enabled: localCache);
        if (flags.RemoteRequired)
        {
            CheckRemoteRequired(goals, execution, actionCache);
        }

        using var load = LoadMonitorOf(flags);
        var executor = new Executor(buildOptions.Jobs, buildOptions.KeepGoing || kind is BuildKind.Test or BuildKind.Coverage,
            actionCache, reporter, remoteActions, buildOptions.CachePolicy,
            planner.Layout.Full($"{ModuleFiles.StateDirectory}/forced"), reasons, timeline, graph, execution,
            flags.RemoteJobs ?? 64, LoadGateOf(flags, buildOptions, load));
        bool succeeded;
        try
        {
            succeeded = await executor.RunAsync(goals, cancel).ConfigureAwait(false);
        }
        finally
        {
            // What ran is worth explaining whether the build passed, failed or was stopped.
            WriteReasons(planner.Layout.Full(ModuleFiles.StateDirectory), reasons, timeline);
            SaveGraph(graph);
        }

        ThrowIfStopped(succeeded, cancel);
        if (executor.RanRemotely > 0)
        {
            reporter.Status($"{executor.RanRemotely} action{(executor.RanRemotely == 1 ? "" : "s")} ran on the executor at {execution!.Host}");
        }

        if (executor.GraphGreen > 0)
        {
            reporter.Status($"{executor.GraphGreen} action{(executor.GraphGreen == 1 ? " was" : "s were")} current by the Cadre Celeste graph");
        }

        if (succeeded && ConfigurationAlias.Point(planner.Layout) is { } notLinked)
        {
            reporter.Status($"the outputs are in {planner.Layout.OutRoot}; {planner.Layout.Alias} does not point there: {notLinked}");
        }

        return new Built(buildOptions, planner, chooser, executor, succeeded, planned);
    }

    // A build that Ctrl+C stopped did not fail: Program says that it was stopped, and with which status that ends. One that
    // was finished before the key was pressed is as good as any other.
    private static void ThrowIfStopped(bool succeeded, CancellationToken cancel)
    {
        if (!succeeded)
        {
            cancel.ThrowIfCancellationRequested();
        }
    }

    // Only actions that were made or found current are in the graph, so it is worth keeping after a failed build too.
    private void SaveGraph(ActionGraph? graph)
    {
        try
        {
            graph?.Save();
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            reporter.Warning($"the Cadre Celeste graph was not saved, so the next build checks every file: {problem.Message}");
        }
    }

    private void WriteReasons(string state, RebuildReasonLog reasons, BuildTimeline timeline)
    {
        try
        {
            RebuildReasons.Write(state, reasons.All);
            BuildTrace.Write(state, timeline.Spans(), timeline.Started);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            reporter.Warning($"tazel log why, tazel log what-ran and tazel trace will not know this build: {problem.Message}");
        }
    }

    /// <summary>
    /// The remote of a build: none with --noremote, the address of <paramref name="option"/> when it is given, with the
    /// keys of MODULE.csx's remote, else MODULE.csx's own.
    /// </summary>
    private static Dsl.Module.Prelude.Remote? RemoteOf(
        bool none, Uri? given, Dsl.Module.Prelude.Remote? module, string option, Cache.RemoteOptions options)
    {
        if (none)
        {
            return null;
        }

        if (given is null)
        {
            return module is null ? null : options.Apply(module);
        }

        try
        {
            return options.Apply(Dsl.Module.Prelude.Remote.From(given.OriginalString, Cache.RemoteServices.Retarget(given, module)));
        }
        catch (DslException error)
        {
            throw new CommandLineException($"{option}: {error.Message}", error);
        }
    }

    /// <summary>
    /// Under --remote-required, refuses a build that would run an action on this machine (Remote.md §14): there is no
    /// executor, or an action that is not current here cannot run remotely. Every such action is named.
    /// </summary>
    private static void CheckRemoteRequired(IEnumerable<BuildAction> goals, Cache.RemoteExecution? execution, ActionCache actionCache)
    {
        if (execution is null)
        {
            throw new Cache.RemoteRequiredException(
                "--remote-required needs a remote executor: Execution.Remote in MODULE.csx, or --remote-executor");
        }

        var all = new HashSet<BuildAction>();
        foreach (var goal in goals)
        {
            Collect(goal, all);
        }

        var local = all.Where(action => actionCache.Why(action) is not null)
            .Select(action => (action.Description, Why: execution.WhyLocal(action)))
            .Where(entry => entry.Why is not null)
            .OrderBy(entry => entry.Description, StringComparer.Ordinal)
            .ToList();
        if (local.Count > 0)
        {
            throw new Cache.RemoteRequiredException(
                $"{local.Count} action{(local.Count == 1 ? "" : "s")} would run on this machine under --remote-required:\n  " +
                string.Join("\n  ", local.Select(entry => $"{entry.Description}: {entry.Why}")));
        }
    }

    /// <summary>The remote cache as MODULE.csx sets it up, with its keys read.</summary>
    private Cache.RemoteActions RemoteActionsOf(Cache.IRemoteStore cache, Dsl.Module.Prelude.RemoteSettings settings, Digests digests)
    {
        List<Cache.CacheKey> trusted;
        List<Cache.CacheEncryptionKey> decrypting;
        Cache.CacheKey? signing;
        Cache.CacheEncryptionKey? encrypting;
        try
        {
            trusted = [.. settings.PublicKey.Items.Select(text => Cache.CacheKey.ParsePublic(text, "the PublicKey of the remote cache"))];
            signing = settings.SigningKey is { Length: > 0 } secret
                ? Cache.CacheKey.ParseSigning(secret, "the SigningKey of the remote cache")
                : null;
            encrypting = settings.EncryptionKey is { Length: > 0 } sealing
                ? Cache.CacheEncryptionKey.ParseEncryption(sealing, "the EncryptionKey of the remote cache")
                : null;
            decrypting = [.. settings.DecryptionKey.Items.Select(text => Cache.CacheEncryptionKey.ParseDecryption(text, "the DecryptionKey of the remote cache"))];
        }
        catch (FormatException error)
        {
            throw new Cache.CacheKeyException(error.Message);
        }

        if (settings.Write && trusted.Count > 0 && signing is null)
        {
            reporter.Warning("MODULE.csx trusts a PublicKey for the remote cache and writes to it without a SigningKey; " +
                "no one who trusts that key takes what this build writes");
        }

        if (settings.Write && decrypting.Count > 0 && encrypting is null)
        {
            reporter.Warning("MODULE.csx opens the remote cache with a DecryptionKey and writes to it without an EncryptionKey; " +
                "no one who holds that key takes what this build writes");
        }

        return new Cache.RemoteActions(cache, settings.Read, settings.Write, digests, reporter.Warning, trusted, signing,
            encrypting, decrypting);
    }

    private async Task<int> FinishTestsAsync(Built built, BuildKind kind, CancellationToken cancel)
    {
        var tests = built.Planned.Select(entry => (entry.Target, entry.Products,
            Built: entry.Products.Main is { } main && built.Executor.Succeeded(main))).ToList();
        var outcomes = await new TestRunner(built.Planner.Layout, built.Options.Jobs, reporter, built.Options.Coverage,
                built.Options.CachePolicy == CachePolicy.NoCache, built.Options.Platform, test: built.Options.Test,
                resources: built.Options.Resources)
            .RunAsync(tests, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        reporter.TestSummary(outcomes, built.Options.Test.Summary);
        var reported = kind != BuildKind.Coverage ||
            await CoverageReport.WriteAsync(built.Planner, tests, reporter, cancel).ConfigureAwait(false);
        return TestStatusOf(outcomes, reported);
    }

    private int RunAfter(Action release, Built built, RunCommand? run)
    {
        release();
        return RunProgram(built, run);
    }

    private int RunProgram(Built built, RunCommand? run)
    {
        var (target, products) = built.Planned[0];
        var layout = built.Planner.Layout;
        var runfiles = Runfiles.Prepare(target, products, layout);
        var environment = Processes.Inherited();
        var settings = (IRunSettings)target.Settings;
        foreach (var (name, value) in settings.EnvironmentVariables)
        {
            environment[name] = value;
        }

        Runfiles.AddLibraryPath(environment, products, layout);
        List<string> command = [layout.Full(products.Executable!), .. settings.Arguments, .. run?.Arguments ?? []];
        if (run is not { PrintCommand: true })
        {
            return Processes.RunAttached(command, runfiles, environment);
        }

        // Only what the program gets besides the environment of whoever starts it: the rest may hold secrets, and the reader has it.
        var inherited = Processes.Inherited();
        reporter.Program(target.Label.ToString(), command,
            [.. environment.Where(variable => inherited.GetValueOrDefault(variable.Key) != variable.Value)
                .OrderBy(variable => variable.Key, StringComparer.Ordinal).Select(variable => $"{variable.Key}={variable.Value}")], runfiles);
        return 0;
    }

    private async Task<int> DistAsync(DistCommand command, CancellationToken cancel)
    {
        RefuseWithoutSandbox();
        if (!await CheckDistLockAsync(command.Flags).ConfigureAwait(false))
        {
            return 1;
        }

        var mainModule = await Workspace.LoadMainModuleAsync(workingDirectory, TazelVersion).ConfigureAwait(false);
        var releaseSettings = mainModule.Globals.release?.Settings;
        var labels = DistPackager.ResolveLabels(command, releaseSettings);
        var signingKey = await DistPackager.LoadSigningKeyAsync(command.SignKey, cancel).ConfigureAwait(false);
        var effectiveFlags = DistPackager.ResolveFlags(command.Flags, releaseSettings);
        var (options, _) = TazelOptionsFile.Effective(workingDirectory);
        var matrix = await PlatformChoice.ResolveMatrixAsync(effectiveFlags, options.Platform, workingDirectory, TazelVersion)
            .ConfigureAwait(false);

        var (slices, distinctGoals, _, _) = await PlanMatrixSlicesAsync(labels, effectiveFlags, BuildKind.Build, matrix, cancel)
            .ConfigureAwait(false);
        var buildFlags = command.AllowPartial ? effectiveFlags with { KeepGoing = true } : effectiveFlags;
        var executor = await RunDistBuildAsync(slices, distinctGoals, buildFlags, cancel).ConfigureAwait(false);
        var (succeededSlices, failedSlices) = DistPackager.PartitionSlices(slices, executor);

        if (failedSlices.Count > 0 && !command.AllowPartial)
        {
            reporter.Error(ErrorCodes.ActionsFailed,
                $"tazel dist stopped because {failedSlices.Count} configuration{(failedSlices.Count == 1 ? "" : "s")} failed ({DistPackager.FormatSliceList(failedSlices)}); no archives were written (pass --allow-partial to emit successful configurations)");
            return 1;
        }

        var outputDir = command.OutputDir is null
            ? Path.Combine(mainModule.Root, ModuleFiles.StateDirectory, "dist")
            : Path.GetFullPath(command.OutputDir, workingDirectory);
        Directory.CreateDirectory(outputDir);
        var timestamp = DistArchive.ResolveTimestamp();
        var written = 0;
        foreach (var slice in succeededSlices)
        {
            written += await DistPackager.WriteSliceArchivesAsync(
                slice, outputDir, command, signingKey, timestamp, reporter, TazelVersion, cancel).ConfigureAwait(false);
        }

        return FinishDist(written, failedSlices, outputDir, mainModule.Root);
    }

    private async Task<bool> CheckDistLockAsync(BuildFlags flags)
    {
        if (!flags.Locked && !flags.Frozen)
        {
            return true;
        }

        var lockErrors = await ModulesCommands.CheckLockedAsync(workingDirectory, TazelVersion).ConfigureAwait(false);
        foreach (var problem in lockErrors)
        {
            reporter.Error(ErrorCodes.Project, problem);
        }

        return lockErrors.Count == 0;
    }

    private int FinishDist(int written, List<MatrixSlice> failedSlices, string outputDir, string moduleRoot)
    {
        if (failedSlices.Count > 0)
        {
            reporter.Warning($"wrote {written} archive{(written == 1 ? "" : "s")} with --allow-partial; missing configurations: {DistPackager.FormatSliceList(failedSlices)}");
            return 1;
        }

        reporter.Success($"wrote {written} distribution archive{(written == 1 ? "" : "s")} to {DistPackager.DisplayPath(outputDir, moduleRoot)}");
        return 0;
    }

    private async Task<Executor> RunDistBuildAsync(
        List<MatrixSlice> slices,
        List<BuildAction> distinctGoals,
        BuildFlags flags,
        CancellationToken cancel)
    {
        var first = slices[0];
        var cacheSettings = first.Workspace.Main.Globals.cache?.Settings;
        var digests = new Digests();
        var (remoteCache, remoteActions) = OpenDistRemoteCache(flags, cacheSettings?.Remote, digests);
        using var ownedRemoteCache = remoteCache;
        using var executorClient = OpenDistReapiClient(flags, first.Workspace.Main.Globals.execution?.Settings.Remote);
        var execution = CreateDistRemoteExecution(executorClient, digests, flags);
        var reasons = new RebuildReasonLog();
        var timeline = new BuildTimeline();
        var stateDir = first.Planner.Layout.Full(ModuleFiles.StateDirectory);
        using var store = ActionStore.Open(stateDir, reporter.Status);
        var localCache = cacheSettings?.Local ?? true;
        var graph = OpenDistGraph(localCache, first.Options.CachePolicy, stateDir, digests);
        var actionCache = new ActionCache(digests, store, enabled: localCache);
        if (flags.RemoteRequired)
        {
            CheckRemoteRequired(distinctGoals, execution, actionCache);
        }

        using var load = LoadMonitorOf(flags);
        // The slices are planned before --allow-partial turns --keep-going on, so the flags say it too.
        var executor = new Executor(first.Options.Jobs, first.Options.KeepGoing || flags.KeepGoing,
            actionCache, reporter, remoteActions, first.Options.CachePolicy,
            first.Planner.Layout.Full($"{ModuleFiles.StateDirectory}/forced"), reasons, timeline, graph, execution,
            flags.RemoteJobs ?? 64, LoadGateOf(flags, first.Options, load));
        try
        {
            await executor.RunAsync(distinctGoals, cancel).ConfigureAwait(false);
        }
        finally
        {
            WriteReasons(stateDir, reasons, timeline);
            SaveGraph(graph);
        }

        cancel.ThrowIfCancellationRequested();
        return executor;
    }

    private (IRemoteStore? Store, RemoteActions? Actions) OpenDistRemoteCache(
        BuildFlags flags, Dsl.Module.Prelude.Remote? settings, Digests digests)
    {
        var remote = RemoteOf(flags.NoRemote, flags.RemoteCache, settings, "--remote-cache", flags.Remote);
        if (remote is null)
        {
            return (null, null);
        }

        var store = RemoteServices.OpenStore(remote, flags.Remote, reporter.Warning);
        return (store, RemoteActionsOf(store, remote.Settings, digests));
    }

    private static ReapiClient? OpenDistReapiClient(BuildFlags flags, Dsl.Module.Prelude.Remote? settings)
    {
        var remote = RemoteOf(flags.NoRemote, flags.RemoteExecutor, settings, "--remote-executor", flags.Remote);
        return remote is null
            ? null
            : RemoteServices.OpenReapi(remote, flags.Remote.ExecHeaders, flags.Remote.Timeout, flags.Remote);
    }

    private RemoteExecution? CreateDistRemoteExecution(ReapiClient? executorClient, Digests digests, BuildFlags flags) =>
        executorClient is null
            ? null
            : new RemoteExecution(executorClient, digests, reporter.Warning, flags.RemoteRequired, Host.Platform, flags.Remote,
                reporter.Status);

    private ActionGraph? OpenDistGraph(bool localCache, CachePolicy policy, string stateDir, Digests digests) =>
        localCache && policy != CachePolicy.NoCache
            ? ActionGraph.Open(stateDir, digests, reporter.Status)
            : null;

    private int FinishBuild(Built built, int targets)
    {
        if (!built.Succeeded)
        {
            var failed = built.Executor.Failed;
            reporter.Error(ErrorCodes.ActionsFailed, $"{failed} action{(failed == 1 ? "" : "s")} failed",
                "the FAILED lines above say what each one printed; --keep-going shows every failure at once",
                Dsl.Custom.Jokes.ForProject($"{failed}"));
            return 1;
        }

        reporter.Success($"built {targets} target{(targets == 1 ? "" : "s")}");
        return 0;
    }
}
