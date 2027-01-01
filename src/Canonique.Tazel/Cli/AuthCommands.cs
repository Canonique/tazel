// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Output;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Portal.RegistryProtocol;
using Canonique.Tazel.Project;
using Spectre.Console;

namespace Canonique.Tazel.Cli;

/// <summary>
/// Implements <c>tazel login</c> and <c>tazel logout</c> for module registries (stored in the system keyring, keyed
/// by registry name and canonical mirror set) and Tazel Portal Personal Access Tokens (<c>--api</c>).
/// Reads tokens from a masked Spectre.Console prompt (<c>*</c> per character) or piped stdin, never CLI arguments.
/// </summary>
internal sealed class AuthCommands(Reporter reporter, TextReader? pipedInput = null, string? workingDirectory = null)
{
    private string ActiveDirectory => workingDirectory ?? Directory.GetCurrentDirectory();

    /// <summary>Runs <c>tazel login</c>.</summary>
    public int Login(LoginCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.ApiAddress is not null)
        {
            return LoginPortalApi(command.ApiAddress);
        }

        RegistryEntry entry;
        try
        {
            entry = TazelRegistriesFile.Load(ActiveDirectory).ResolveTarget(command.RegistryName);
        }
        catch (ProjectException error)
        {
            reporter.Error(ErrorCodes.CommandLine, error.Message);
            return 1;
        }

        if (entry.IsDirectoryOnly)
        {
            reporter.Status($"the registry '{entry.Name}' is a local directory ({entry.Address.LocalPath}) and needs no token");
            return 0;
        }

        var token = ReadRegistryToken(entry.Name);
        if (string.IsNullOrWhiteSpace(token))
        {
            reporter.Error(ErrorCodes.CommandLine, "no token provided on standard input");
            return 2;
        }

        // Before registries had tokens, "tazel login" kept the one of Tazel Portal. It must not go to another registry.
        if (command.RegistryName is null && token.StartsWith(PortalToken.Prefix, StringComparison.Ordinal))
        {
            reporter.Error(ErrorCodes.CommandLine,
                $"this is an access token of Tazel Portal, and '{entry.Name}' is a module registry; " +
                $"run `tazel login --api {RegistryProtocolConstants.DefaultApiAddress.ToString().TrimEnd('/')}`, or name the registry with --registry");
            return 2;
        }

        try
        {
            RegistryCredentials.SaveToken(entry, token);
        }
        catch (KeyringUnavailableException error)
        {
            reporter.Error(ErrorCodes.CommandLine, error.Message);
            return 1;
        }

        var envNote = RegistryCredentials.FromEnvironment(entry) is not null
            ? $" (note: {entry.TokenEnvironmentVariable} is set and takes precedence while defined)"
            : "";
        reporter.Success(
            $"signed in to registry '{entry.Name}' ({entry.Address.ToString().TrimEnd('/')}){envNote}");
        return 0;
    }

    /// <summary>Runs <c>tazel logout</c>.</summary>
    public int Logout(LogoutCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.ApiAddress is not null)
        {
            return LogoutPortalApi(command.ApiAddress);
        }

        RegistryEntry entry;
        try
        {
            entry = TazelRegistriesFile.Load(ActiveDirectory).ResolveTarget(command.RegistryName);
        }
        catch (ProjectException error)
        {
            reporter.Error(ErrorCodes.CommandLine, error.Message);
            return 1;
        }

        if (entry.IsDirectoryOnly)
        {
            reporter.Status($"the registry '{entry.Name}' is a local directory ({entry.Address.LocalPath}) and has no stored token");
            return 0;
        }

        bool removed;
        try
        {
            removed = RegistryCredentials.RemoveToken(entry);
        }
        catch (KeyringUnavailableException error)
        {
            reporter.Error(ErrorCodes.CommandLine, error.Message);
            return 1;
        }

        var display = $"{entry.Name} ({entry.Address.ToString().TrimEnd('/')})";
        if (removed)
        {
            reporter.Success($"signed out of registry {display}");
        }
        else
        {
            reporter.Status($"not signed in to registry {display}");
        }

        if (RegistryCredentials.FromEnvironment(entry) is not null)
        {
            reporter.Warning($"{entry.TokenEnvironmentVariable} is still set, and Tazel goes on sending the token it has");
        }

        return 0;
    }

    private int LoginPortalApi(Uri api)
    {
        var token = ReadPortalToken();
        if (token is null)
        {
            reporter.Error(ErrorCodes.CommandLine, "no token provided on standard input");
            return 2;
        }

        if (!PortalToken.TryValidate(token, out var reason))
        {
            reporter.Error(
                ErrorCodes.CommandLine,
                $"invalid Tazel PAT ({PortalToken.Redact(token)}): {reason}");
            return 2;
        }

        PortalCredentials.Save(api, token);
        reporter.Success($"signed in to {api.GetLeftPart(UriPartial.Path).TrimEnd('/')} ({PortalToken.Redact(token)})");
        return 0;
    }

    private int LogoutPortalApi(Uri api)
    {
        var displayApi = api.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (PortalCredentials.Remove(api))
        {
            reporter.Success($"signed out of {displayApi}; revoke the token on dash.tazel.net to invalidate it");
        }
        else
        {
            reporter.Status($"not signed in to {displayApi}");
        }

        return 0;
    }

    private string? ReadPortalToken()
    {
        if (pipedInput is not null)
        {
            return pipedInput.ReadLine()?.Trim();
        }

        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine()?.Trim();
        }

        var prompt = new TextPrompt<string>("Personal Access Token:")
            .Secret('*')
            .Validate(value => PortalToken.TryValidate(value, out var reason)
                ? ValidationResult.Success()
                : ValidationResult.Error($"[red]Invalid Tazel PAT:[/] {Markup.Escape(reason)}"));
        return AnsiConsole.Prompt(prompt).Trim();
    }

    private string? ReadRegistryToken(string registryName)
    {
        if (pipedInput is not null)
        {
            return pipedInput.ReadLine()?.Trim();
        }

        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine()?.Trim();
        }

        var prompt = new TextPrompt<string>($"Token for registry '{Markup.Escape(registryName)}':")
            .Secret('*')
            .Validate(value => !string.IsNullOrWhiteSpace(value)
                ? ValidationResult.Success()
                : ValidationResult.Error("[red]Token cannot be empty.[/]"));
        return AnsiConsole.Prompt(prompt).Trim();
    }
}
