// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;

namespace Canonique.Tazel.Prompt;

/// <summary>Where standard output or standard error of a command ends up: in a file, or where one of the prompt's own goes.</summary>
/// <param name="File">The full path of the file, or null.</param>
/// <param name="IsErrors">Without a file, whether it is standard error of the prompt and not its standard output.</param>
internal readonly record struct PromptSink(string? File, bool IsErrors);

/// <summary>Where the output of a command goes after its redirections, read from the left.</summary>
internal readonly record struct PromptOutput(PromptSink Output, PromptSink Errors)
{
    /// <summary>Where it goes without a redirection.</summary>
    public static PromptOutput Plain { get; } = new(new PromptSink(null, IsErrors: false), new PromptSink(null, IsErrors: true));

    /// <summary>Whether some of it goes where that of the prompt goes.</summary>
    public bool IsSeen => Output.File is null || Errors.File is null;

    /// <summary>
    /// Follows <paramref name="redirections"/> and makes their files, as a shell does before it starts the command: a file
    /// that cannot be opened is an <see cref="IOException"/> or an <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    public static PromptOutput Open(IReadOnlyList<PromptRedirection> redirections, string directory)
    {
        ArgumentNullException.ThrowIfNull(redirections);
        var (output, errors) = Plain;
        foreach (var redirection in redirections)
        {
            var sink = redirection.To switch
            {
                PromptTarget.Output => output,
                PromptTarget.Errors => errors,
                _ => Made(Path.GetFullPath(redirection.File, directory), redirection.To == PromptTarget.File),
            };
            output = redirection.OfOutput ? sink : output;
            errors = redirection.OfErrors ? sink : errors;
        }

        return new PromptOutput(output, errors);
    }

    private static PromptSink Made(string file, bool isNew)
    {
        using var made = new FileStream(file, isNew ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        return new PromptSink(file, IsErrors: false);
    }
}
