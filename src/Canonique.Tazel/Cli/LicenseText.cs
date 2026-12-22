// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Canonique.Tazel.Cli;

/// <summary>What <c>tazel license</c> writes to standard output: Tazel's MIT license and shipped third-party libraries.</summary>
internal static class LicenseText
{
    private sealed record Library(string Name, string License, string Source);

    private static readonly IReadOnlyList<Library> ShippedLibraries =
    [
        new("Spectre.Console", "MIT", "https://github.com/spectreconsole/spectre.console"),
        new("Microsoft.CodeAnalysis.CSharp.Scripting (Roslyn)", "MIT", "https://github.com/dotnet/roslyn"),
        new("NuGet.Versioning", "Apache-2.0", "https://github.com/NuGet/NuGet.Client"),
        new("Lzma.Net", "0BSD", "https://github.com/zcsizmadia/Lzma.Net"),
        new("BouncyCastle.Cryptography", "MIT", "https://github.com/bcgit/bc-csharp"),
        new("Microsoft.Data.Sqlite", "MIT", "https://github.com/dotnet/efcore"),
        new("SQLitePCLRaw (with SQLite, public domain)", "Apache-2.0", "https://github.com/ericsink/SQLitePCL.raw"),
        new("Microsoft.Z3", "MIT", "https://github.com/Z3Prover/z3"),
        new("Google.Protobuf", "BSD-3-Clause", "https://github.com/protocolbuffers/protobuf"),
        new("Grpc.Net.Client, Grpc.AspNetCore.Server, Grpc.Net.Common and Grpc.Core.Api", "Apache-2.0", "https://github.com/grpc/grpc-dotnet"),
        new("AWSSDK.S3 and AWSSDK.Core", "Apache-2.0", "https://github.com/aws/aws-sdk-net"),
        new("StackExchange.Redis and RESPite", "MIT", "https://github.com/StackExchange/StackExchange.Redis"),
        new("Progmasoft.LibZstd.NET and Progmasoft.InvokeLibZstd.NET", "BSD-3-Clause", "https://github.com/Canonique/libzstd.net"),
        new("Zstandard (libzstd), used under BSD-3-Clause only", "BSD-3-Clause", "https://github.com/facebook/zstd"),
    ];

    /// <summary>Formats Tazel's license and shipped third-party notices in <paramref name="kind"/>.</summary>
    public static string Format(LicenseFormat kind) => kind switch
    {
        LicenseFormat.Text => PlainText(),
        LicenseFormat.Markdown => Markdown(),
        LicenseFormat.RestructuredText => RestructuredText(),
        _ => PlainText(),
    };

    private static string PlainText()
    {
        var libraries = string.Join('\n', ShippedLibraries.Select(
            lib => $"  - {lib.Name}: {lib.License} ({lib.Source})"));
        return $"""
            Tazel
            License: MIT (https://github.com/Canonique/tazel/blob/main/LICENSE.txt)
            Patent grants: Progmasoft Patent Grant 1.1 and Canonique Patent Grant 1.0 (https://github.com/Canonique/tazel/blob/main/PATENTS.md)
            Copyright (c) 2026 Progmasoft <support@progmasoft.com>
            Copyright (c) 2026 Canonique <contact@canonique.co>

            Shipped third-party libraries:
            {libraries}
            """;
    }

    private static string Markdown()
    {
        var rows = string.Join('\n', ShippedLibraries.Select(
            lib => $"| {lib.Name} | `{lib.License}` | {lib.Source} |"));
        return $"""
            # Tazel License

            - **License:** MIT ([LICENSE.txt](https://github.com/Canonique/tazel/blob/main/LICENSE.txt))
            - **Patent grants:** Progmasoft Patent Grant 1.1 and Canonique Patent Grant 1.0 ([PATENTS.md](https://github.com/Canonique/tazel/blob/main/PATENTS.md))
            - **Copyright:** 2026 Progmasoft `<support@progmasoft.com>`, 2026 Canonique `<contact@canonique.co>`

            ## Shipped third-party libraries

            | Library | License | Source |
            | --- | --- | --- |
            {rows}
            """;
    }

    private static string RestructuredText()
    {
        var builder = new StringBuilder();
        builder.AppendLine("Tazel License");
        builder.AppendLine("=============");
        builder.AppendLine();
        builder.AppendLine(":License: MIT (https://github.com/Canonique/tazel/blob/main/LICENSE.txt)");
        builder.AppendLine(":Patent grants: Progmasoft Patent Grant 1.1 and Canonique Patent Grant 1.0 (https://github.com/Canonique/tazel/blob/main/PATENTS.md)");
        builder.AppendLine(":Copyright: 2026 Progmasoft <support@progmasoft.com>, 2026 Canonique <contact@canonique.co>");
        builder.AppendLine();
        builder.AppendLine("Shipped third-party libraries");
        builder.AppendLine("-----------------------------");
        builder.AppendLine();
        foreach (var lib in ShippedLibraries)
        {
            builder.Append("- ``").Append(lib.Name).Append("`` — ").Append(lib.License).Append(" (").Append(lib.Source).AppendLine(")");
        }

        return builder.ToString().TrimEnd();
    }
}
