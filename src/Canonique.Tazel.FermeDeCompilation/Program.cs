// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary><c>tazel-ferme</c>.</summary>
internal static class Program
{
    private static int Main()
    {
        Console.Error.WriteLine("tazel starts this program: tazel ferme serve");
        return 2;
    }
}
