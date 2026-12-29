// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Canonique.Tazel.Output;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Portal.RegistryProtocol;
using Spectre.Console;

namespace Canonique.Tazel.Cli;

/// <summary>
/// Implements <c>tazel login</c> and <c>tazel logout</c> for Tazel Portal Personal Access Tokens.
/// Reads tokens from a masked Spectre.Console prompt (<c>*</c> per character) or piped stdin, never CLI arguments.
/// </summary>
internal sealed class AuthCommands(Reporter reporter, TextReader? pipedInput = null)
{
    /// <summary>Runs <c>tazel login</c>.</summary>
    public int Login(LoginCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var api = command.ApiAddress ?? RegistryProtocolConstants.DefaultApiAddress;
        var token = ReadToken();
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

    /// <summary>Runs <c>tazel logout</c>.</summary>
    public int Logout(LogoutCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var api = command.ApiAddress ?? RegistryProtocolConstants.DefaultApiAddress;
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

    private string? ReadToken()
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
}
