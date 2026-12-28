// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;

namespace Canonique.Tazel.INI;

/// <summary>An error reported while parsing or validating a file written in Tazel's settings syntax.</summary>
public sealed class IniException : Exception
{
    /// <summary>Creates an empty INI error.</summary>
    public IniException()
    {
        File = "";
        Reason = "";
    }

    /// <summary>Creates an INI error with a message.</summary>
    public IniException(string message)
        : base(message)
    {
        File = "";
        Reason = message ?? "";
    }

    /// <summary>Creates an INI error with a message and an inner exception.</summary>
    public IniException(string message, Exception innerException)
        : base(message, innerException)
    {
        File = "";
        Reason = message ?? "";
    }

    /// <summary>Creates a structured syntax or value error with 1-based source location.</summary>
    public IniException(string file, int line, int column, int length, string reason, string? help = null)
        : base(FormatMessage(file, line, column, reason))
    {
        File = file;
        Line = line;
        Column = column;
        Length = Math.Max(1, length);
        Reason = reason;
        Help = help;
    }

    /// <summary>The path or display name of the file being parsed.</summary>
    public string File { get; }

    /// <summary>1-based line number of the fault.</summary>
    public int Line { get; }

    /// <summary>1-based column number of the fault.</summary>
    public int Column { get; }

    /// <summary>Highlight span length in characters (at least 1).</summary>
    public int Length { get; }

    /// <summary>The concise explanation without file/line prefix.</summary>
    public string Reason { get; }

    /// <summary>Optional guidance on how to fix the line.</summary>
    public string? Help { get; }

    private static string FormatMessage(string file, int line, int column, string reason) =>
        string.Create(CultureInfo.InvariantCulture, $"{file}:{line}:{column}: {reason}");
}
