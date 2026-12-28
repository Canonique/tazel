// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Canonique.Tazel.Project;

/// <summary>
/// Whether the command that runs may use a network. <c>--offline</c> and <c>--frozen</c> forbid it, and every place that opens
/// a connection asks here before it does, so a new one cannot be left out by not being told.
/// </summary>
/// <remarks>It goes with the command through its tasks and threads; the commands of a daemon do not see each other's.</remarks>
internal static class Network
{
    private static readonly AsyncLocal<bool> Forbidden = new();

    /// <summary>Whether the command may not use a network.</summary>
    public static bool IsForbidden
    {
        get => Forbidden.Value;
        set => Forbidden.Value = value;
    }

    /// <summary>Refuses what needs a network when the command may not use one; <paramref name="what"/> says what that is.</summary>
    public static void Check(string what)
    {
        if (IsForbidden)
        {
            throw new ProjectException($"{what} is needed, and this command is offline; run it once without --offline or --frozen");
        }
    }
}
