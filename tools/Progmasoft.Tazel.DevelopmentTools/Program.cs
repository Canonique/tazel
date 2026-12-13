// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System.CommandLine;

namespace Progmasoft.Tazel.DevelopmentTools;

internal static class Program
{
    public static int Main(string[] args)
    {
        var root = new RootCommand("Development and CI automation tools for Progmasoft Tazel.")
        {
            CheckCoverageCommand.Create(),
        };
        return root.Parse(args).Invoke();
    }
}
