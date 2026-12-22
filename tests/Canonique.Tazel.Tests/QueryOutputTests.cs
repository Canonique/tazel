// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class QueryOutputTests
{
    [Theory]
    [InlineData("label", nameof(QueryFormat.Label))]
    [InlineData("labelkind", nameof(QueryFormat.LabelKind))]
    [InlineData("build", nameof(QueryFormat.Build))]
    [InlineData("package", nameof(QueryFormat.Package))]
    [InlineData("location", nameof(QueryFormat.Location))]
    [InlineData("graph", nameof(QueryFormat.Graph))]
    [InlineData("xml", nameof(QueryFormat.Xml))]
    [InlineData("proto", nameof(QueryFormat.Proto))]
    [InlineData("streamedproto", nameof(QueryFormat.StreamedProto))]
    [InlineData("streamed-jsonproto", nameof(QueryFormat.StreamedJsonProto))]
    [InlineData("csx", nameof(QueryFormat.Csx))]
    [InlineData("C#", nameof(QueryFormat.CSharp))]
    [InlineData("minrank", nameof(QueryFormat.MinRank))]
    [InlineData("maxrank", nameof(QueryFormat.MaxRank))]
    public void CommandLineAcceptsAllQueryOutputFormats(string format, string expectedName)
    {
        var cmd = Assert.IsType<QueryCommand>(CommandLine.Parse(["query", "//...", "--output", format]));
        Assert.Equal(Enum.Parse<QueryFormat>(expectedName), cmd.Format);
    }

    [Theory]
    [InlineData("label_kind", "labelkind")]
    [InlineData("streamed_proto", "streamedproto")]
    [InlineData("streamed_jsonproto", "streamed-jsonproto")]
    [InlineData("starlark", "csx")]
    public void CommandLineRejectsBazelUnderscoreOrStarlarkNamesWithHints(string written, string expectedHint)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["query", "//...", "--output", written]));
        Assert.Contains($"did you mean --output {expectedHint}?", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryRendersAllNewOutputFormats()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tazel-query-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "MODULE.csx"),
                "using Canonique.Tazel.Dsl.Module.Prelude;\nmodule = Module.Define(new() { Group = \"com.example\", Name = \"qdemo\", Version = \"0.1.0\", License = \"MIT\" });\n",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "BUILD.csx"), """
                using Canonique.Tazel.Dsl.Build.Prelude;
                CC.StaticLibrary("core", new() { Sources = ["core.c"] });
                CC.Executable("app", new() { Sources = ["main.c"], Depends = ["//:core"] });
                """, TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "core.c"), "int x = 1;\n", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(dir, "main.c"), "int main(void) { return 0; }\n", TestContext.Current.CancellationToken);

            var graph = await RunAsync(["--color", "never", "query", "//...", "--output", "graph", "--quiet"], dir);
            Assert.Contains("digraph mygraph", graph, StringComparison.Ordinal);
            Assert.Contains("\"//:app\" -> \"//:core\"", graph, StringComparison.Ordinal);

            var xml = await RunAsync(["--color", "never", "query", "//...", "--output", "xml", "--quiet"], dir);
            Assert.Contains("<query version=\"2\">", xml, StringComparison.Ordinal);
            Assert.Contains("name=\"//:app\"", xml, StringComparison.Ordinal);

            var jsonl = await RunAsync(["--color", "never", "query", "//...", "--output", "streamed-jsonproto", "--quiet"], dir);
            Assert.Contains("\"label\":\"//:app\"", jsonl, StringComparison.Ordinal);

            var csx = await RunAsync(["--color", "never", "query", "//...", "--output", "C#", "--quiet"], dir);
            Assert.Contains("CC.Executable(\"app\"", csx, StringComparison.Ordinal);

            var pkg = await RunAsync(["--color", "never", "query", "//...", "--output", "package", "--quiet"], dir);
            Assert.Contains("//", pkg, StringComparison.Ordinal);

            var loc = await RunAsync(["--color", "never", "query", "//...", "--output", "location", "--quiet"], dir);
            Assert.Contains("BUILD.csx", loc, StringComparison.Ordinal);

            var minrank = await RunAsync(["--color", "never", "query", "//...", "--output", "minrank", "--quiet"], dir);
            Assert.Contains("0 //:core", minrank, StringComparison.Ordinal);
            Assert.Contains("1 //:app", minrank, StringComparison.Ordinal);

            var maxrank = await RunAsync(["--color", "never", "query", "//...", "--output", "maxrank", "--quiet"], dir);
            Assert.Contains("1 //:app", maxrank, StringComparison.Ordinal);

            var aquery = await RunAsync(["--color", "never", "aquery", "//:app", "--output", "streamed-jsonproto", "--quiet"], dir);
            Assert.Contains("\"target\":\"//:app\"", aquery, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<string> RunAsync(string[] args, string directory)
    {
        using var output = new StringWriter();
        var status = await Program.RunAsync(args, directory, output, TestContext.Current.CancellationToken);
        Assert.Equal(0, status);
        return output.ToString();
    }
}
