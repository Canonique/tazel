// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using NuGet.Versioning;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;
using Spectre.Console;

namespace Canonique.Tazel.Cli;

/// <summary>Implements <c>tazel new</c> and <c>tazel init</c>: interactive module creation and local Git setup.</summary>
internal sealed class NewInitCommands(
    Reporter reporter,
    string workingDirectory,
    Func<string, string?, string>? prompter = null,
    bool? interactiveOverride = null)
{
    private const string IgnoreEntry = "/.tazel";

    /// <summary>Creates a new module in a new directory <paramref name="name"/>.</summary>
    public int New(string name, bool force)
    {
        var safeName = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(name) || safeName != name || safeName is "." or "..")
        {
            throw new CommandLineException($"'{name}' is not a valid directory name for tazel new");
        }

        var directory = Path.GetFullPath(Path.Combine(workingDirectory, safeName));
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any() && !force)
        {
            reporter.Error(ErrorCodes.Project,
                $"directory '{safeName}' already exists and is not empty; pass --force to overwrite MODULE.csx");
            return 1;
        }

        return CreateModule(directory, safeName, force);
    }

    /// <summary>Initializes a module in the current working directory.</summary>
    public int Init(bool force)
    {
        var directory = Path.GetFullPath(workingDirectory);
        var manifest = Path.Combine(directory, ModuleFiles.ModuleFile);
        if (File.Exists(manifest) && !force)
        {
            reporter.Error(ErrorCodes.Project,
                $"{ModuleFiles.ModuleFile} already exists in {directory}; pass --force to replace it");
            return 1;
        }

        var defaultName = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return CreateModule(directory, string.IsNullOrWhiteSpace(defaultName) ? "module" : defaultName, force);
    }

    private int CreateModule(string directory, string defaultName, bool force)
    {
        var interactive = interactiveOverride ?? !Console.IsInputRedirected;
        if (!interactive)
        {
            reporter.Error(ErrorCodes.Project,
                "tazel new and tazel init require an interactive terminal on standard input");
            return 1;
        }

        var group = AskValidated("Group", "com.example", ValidateGroup);
        var name = AskValidated("Name", defaultName, ValidateName);
        var version = AskValidated("Version", "0.1.0", ValidateVersion);
        var description = AskOptional("Description");
        var authorsRaw = AskOptional("Authors (comma-separated)");
        var license = AskValidated("License (SPDX expression)", "MIT", ValidateLicense);
        var readme = AskOptional("Readme (optional, e.g. README.md)");

        Directory.CreateDirectory(directory);
        var manifestPath = Path.Combine(directory, ModuleFiles.ModuleFile);
        File.WriteAllText(manifestPath, RenderModule(group, name, version, description, authorsRaw, license, readme), new UTF8Encoding(false));

        WriteGitIgnore(Path.Combine(directory, ".gitignore"), force);

        if (!Directory.Exists(Path.Combine(directory, ".git")))
        {
            if (!RunGitInit(directory))
            {
                return 1;
            }
        }

        reporter.Success($"initialized Tazel module {group}:{name} {version} in {directory}");
        return 0;
    }

    private string AskValidated(string label, string defaultValue, Func<string, string?> validate)
    {
        while (true)
        {
            var answer = Prompt(label, defaultValue).Trim();
            var error = validate(answer);
            if (error is null)
            {
                return answer;
            }

            reporter.Warning(error);
        }
    }

    private string AskOptional(string label) => Prompt(label, "").Trim();

    private string Prompt(string label, string? defaultValue)
    {
        if (prompter is not null)
        {
            return prompter(label, defaultValue);
        }

        var prompt = new TextPrompt<string>(Markup.Escape(label) + ":").AllowEmpty();
        if (!string.IsNullOrEmpty(defaultValue))
        {
            prompt.DefaultValue(defaultValue);
        }

        return reporter.Console.Prompt(prompt);
    }

    private static void WriteGitIgnore(string path, bool force)
    {
        if (force && File.Exists(path))
        {
            var lines = File.ReadAllLines(path);
            if (!lines.Any(line => line.Trim() == IgnoreEntry))
            {
                var existing = File.ReadAllText(path);
                var prefix = existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : "";
                File.AppendAllText(path, prefix + IgnoreEntry + "\n", new UTF8Encoding(false));
            }

            return;
        }

        File.WriteAllText(path, IgnoreEntry + "\n", new UTF8Encoding(false));
    }

    private bool RunGitInit(string directory)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", "init")
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (process is null)
            {
                reporter.Error(ErrorCodes.Project, "failed to start git init");
                return false;
            }

            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                reporter.Error(ErrorCodes.Project, $"git init failed (exit {process.ExitCode}): {stderr.Trim()}");
                return false;
            }

            return true;
        }
        catch (Win32Exception)
        {
            reporter.Error(ErrorCodes.Project, "git was not found on PATH; install git to run tazel new/init");
            return false;
        }
    }

    private static string? ValidateGroup(string value) =>
        string.IsNullOrWhiteSpace(value) || value.StartsWith('.') || value.EndsWith('.') || value.Contains("..", StringComparison.Ordinal) ||
        !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            ? "group must contain ASCII letters, digits, '.', '-' or '_' with no leading/trailing dots"
            : null;

    private static string? ValidateName(string value) =>
        string.IsNullOrWhiteSpace(value) || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? "name must contain ASCII letters, digits, '-', '_' or '.'"
            : null;

    private static string? ValidateVersion(string value) =>
        NuGetVersion.TryParse(value, out _) ? null : $"'{value}' is not a valid semantic version (e.g. 0.1.0)";

    private static string? ValidateLicense(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "license must be a valid SPDX license expression (e.g. MIT)";
        }

        try
        {
            SpdxLicenses.Check(value, ModuleFiles.ModuleFile);
            return null;
        }
        catch (Project.LicenseException error)
        {
            return error.Message;
        }
        catch (ProjectException error)
        {
            return error.Message;
        }
    }

    private static string RenderModule(
        string group, string name, string version, string description, string authorsRaw, string license, string readme)
    {
        var sb = new StringBuilder();
        sb.AppendLine("using Canonique.Tazel.Dsl.Module.Prelude;");
        sb.AppendLine();
        sb.AppendLine("module = Module.Define(new()");
        sb.AppendLine("{");
        sb.Append("    Group = ").Append(Quote(group)).AppendLine(",");
        sb.Append("    Name = ").Append(Quote(name)).AppendLine(",");
        sb.Append("    Version = ").Append(Quote(version)).AppendLine(",");
        if (!string.IsNullOrWhiteSpace(description))
        {
            sb.Append("    Description = ").Append(Quote(description)).AppendLine(",");
        }

        var authors = authorsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (authors.Length > 0)
        {
            sb.Append("    Authors = [").Append(string.Join(", ", authors.Select(Quote))).AppendLine("],");
        }

        sb.Append("    License = ").Append(Quote(license)).AppendLine(",");
        if (!string.IsNullOrWhiteSpace(readme))
        {
            sb.Append("    Readme = ").Append(Quote(readme)).AppendLine(",");
        }

        sb.AppendLine("});");
        return sb.ToString();
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
