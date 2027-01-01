// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;
using Canonique.Tazel.Portal.RegistryProtocol;
using NuGet.Versioning;

namespace Canonique.Tazel.Cli;

/// <content>The commands that sign in to a registry, publish to it and trust plugins.</content>
internal static partial class CommandMakers
{
    private static readonly string[] PluginsActions = ["trust", "untrust", "trusted", "push", "yank", "unyank"];

    private static LoginCommand MakeLogin(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count > 0)
        {
            throw new CommandLineException(
                "tazel login never accepts a token on the command line (it would stay in shell history); " +
                "run `tazel login` interactively or pipe the token on standard input");
        }

        var api = ParseOptionalApiUri(scanned.Last("api"));
        var registry = scanned.Last("registry");
        if (api is not null && registry is not null)
        {
            throw new CommandLineException("tazel login cannot combine --registry with --api");
        }

        return new LoginCommand(output, api, registry);
    }

    private static LogoutCommand MakeLogout(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count > 0)
        {
            throw new CommandLineException("tazel logout takes no positional arguments");
        }

        var api = ParseOptionalApiUri(scanned.Last("api"));
        var registry = scanned.Last("registry");
        if (api is not null && registry is not null)
        {
            throw new CommandLineException("tazel logout cannot combine --registry with --api");
        }

        return new LogoutCommand(output, api, registry);
    }

    private static Uri? ParseOptionalApiUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            throw new CommandLineException($"--api '{raw}' is not a valid absolute URL");
        }

        return uri;
    }

    private static PluginsCommand MakePlugins(ScannedCommand scanned, OutputOptions output)
    {
        var word = scanned.Positional.Count > 0 ? scanned.Positional[0] : null;
        if (word is null || !PluginsActions.Contains(word, StringComparer.Ordinal))
        {
            throw new CommandLineException(
                $"tazel plugins takes {string.Join(", ", PluginsActions)}" +
                (word is not null && Suggestions.Nearest(word, PluginsActions) is { } near ? $"; did you mean {near}?" : ""));
        }

        return word switch
        {
            "push" => MakePluginsPush(scanned, output),
            "yank" => MakePluginsYank(scanned, output, isYank: true),
            "unyank" => MakePluginsYank(scanned, output, isYank: false),
            _ => MakePluginsTrustAction(scanned, output, word),
        };
    }

    private static PluginsCommand MakePluginsTrustAction(ScannedCommand scanned, OutputOptions output, string word)
    {
        var wanted = word == "trusted" ? 1 : 2;
        if (scanned.Positional.Count != wanted)
        {
            throw new CommandLineException(word switch
            {
                "trust" => "tazel plugins trust takes the path of one plugin archive",
                "untrust" => "tazel plugins untrust takes the id (group.name) or the SHA-256 of one trusted plugin",
                _ => "tazel plugins trusted takes nothing",
            });
        }

        if (word != "trust" && scanned.Has("allow-programs"))
        {
            throw new CommandLineException("--allow-programs belongs to tazel plugins trust");
        }

        RejectPublishOptions(scanned, word);
        var action = word switch
        {
            "trust" => PluginsAction.Trust,
            "untrust" => PluginsAction.Untrust,
            _ => PluginsAction.Trusted,
        };
        return new PluginsCommand(output, action, wanted == 2 ? scanned.Positional[1] : null, scanned.Has("allow-programs"));
    }

    private static PluginsCommand MakePluginsPush(ScannedCommand scanned, OutputOptions output)
    {
        var archive = (scanned.Positional.Count, scanned.AfterDashes.Count) switch
        {
            (2, 0) => scanned.Positional[1],
            (1, 1) => scanned.AfterDashes[0],
            _ => throw new CommandLineException("tazel plugins push takes the path of one plugin archive (.tazel.tar.xz)"),
        };

        if (scanned.Has("allow-programs") || scanned.Has("reason"))
        {
            throw new CommandLineException("--allow-programs and --reason do not apply to tazel plugins push");
        }

        return new PluginsCommand(
            output,
            PluginsAction.Push,
            archive,
            AllowPrograms: false,
            ApiAddress: ParseOptionalApiUri(scanned.Last("api")),
            ManifestPath: scanned.Last("manifest"),
            SbomPath: scanned.Last("sbom"));
    }

    private static YankCommand MakeYank(ScannedCommand scanned, OutputOptions output)
    {
        var undo = scanned.Has("undo");
        var reason = scanned.Last("reason");
        if (scanned.Positional is not [var spec] || spec.Split('@') is not [var module, var version] || module.Split(':') is not [var group, var name])
        {
            throw new CommandLineException("tazel yank takes one version of a module: <group>:<name>@<version>, such as com.example:json@1.4.2");
        }

        if (!NuGetVersion.TryParseStrict(version, out var parsed))
        {
            throw new CommandLineException($"'{version}' is no version such as 1.4.2");
        }

        try
        {
            // They become directories of the registry.
            RegistryProtocolValidation.ValidateGroup(group);
            RegistryProtocolValidation.ValidateName(name);
        }
        catch (RegistryProtocolException error)
        {
            throw new CommandLineException(error.Message, error);
        }

        return undo == string.IsNullOrWhiteSpace(reason)
            ? new YankCommand(output, scanned.Last("registry"), group, name, parsed, undo ? null : reason!.Trim())
            : throw new CommandLineException(undo ? "--undo takes no --reason" : "tazel yank needs --reason <text>, which everybody can read who has the version");
    }

    private static PluginsCommand MakePluginsYank(ScannedCommand scanned, OutputOptions output, bool isYank)
    {
        var actionWord = isYank ? "yank" : "unyank";
        if (scanned.Positional.Count != 2)
        {
            throw new CommandLineException($"tazel plugins {actionWord} takes <group>.<name>@<version>");
        }

        if (scanned.Has("allow-programs") || scanned.Has("manifest") || scanned.Has("sbom"))
        {
            throw new CommandLineException($"--allow-programs, --manifest, and --sbom do not apply to tazel plugins {actionWord}");
        }

        var reason = ValidateYankReason(scanned, isYank);
        return new PluginsCommand(
            output,
            isYank ? PluginsAction.Yank : PluginsAction.Unyank,
            scanned.Positional[1],
            AllowPrograms: false,
            Reason: reason,
            ApiAddress: ParseOptionalApiUri(scanned.Last("api")));
    }

    private static string? ValidateYankReason(ScannedCommand scanned, bool isYank)
    {
        var reason = scanned.Last("reason");
        if (isYank && string.IsNullOrWhiteSpace(reason))
        {
            throw new CommandLineException("tazel plugins yank requires --reason <text>");
        }

        if (!isYank && scanned.Has("reason"))
        {
            throw new CommandLineException("--reason belongs to tazel plugins yank");
        }

        return reason;
    }

    private static void RejectPublishOptions(ScannedCommand scanned, string word)
    {
        if (scanned.Has("api") || scanned.Has("reason") || scanned.Has("manifest") || scanned.Has("sbom"))
        {
            throw new CommandLineException($"--api, --reason, --manifest, and --sbom do not apply to tazel plugins {word}");
        }
    }
}
