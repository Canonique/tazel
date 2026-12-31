// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;

namespace Canonique.Tazel.Runtime;

/// <summary>The names of environment variables, which Windows takes without regard to case.</summary>
internal static class EnvironmentNames
{
    /// <summary>Tells whether two names stand for one variable on this system.</summary>
    public static StringComparer Comparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
