// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.IO;
using System.Linq;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary><c>tazel trace</c>: the critical path of the last build, and its timeline for Perfetto.</summary>
internal sealed class TraceCommands(Reporter reporter, string workingDirectory)
{
    public int Run(TraceCommand command)
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        var state = Path.Combine(root, ModuleFiles.StateDirectory);
        var spans = BuildTrace.Read(state);
        if (spans is null)
        {
            reporter.Status("no build has been traced here yet; build first, then trace");
            return 0;
        }

        if (command.OutputFile is { } output)
        {
            var target = Path.GetFullPath(Path.Combine(workingDirectory, output));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(state, BuildTrace.RelativePath), target, overwrite: true);
            reporter.Success($"wrote the timeline to {target}; open it in ui.perfetto.dev or chrome://tracing");
        }

        if (spans.Count == 0)
        {
            reporter.Status("the last build ran no actions: everything was current");
            return 0;
        }

        var path = BuildTrace.CriticalPath(spans);
        var wall = spans.Max(span => span.End) - spans.Min(span => span.Start);
        var onPath = path.Sum(span => span.Duration);
        foreach (var span in path)
        {
            reporter.Plain($"{Milliseconds(span.Duration),10}  {span.Description}{(span.Ok ? "" : "  (failed)")}");
        }

        var share = wall == 0 ? 100 : onPath * 100 / wall;
        reporter.Status($"critical path: {path.Count} of {spans.Count} actions, {Milliseconds(onPath)} of " +
            $"{Milliseconds(wall)} wall time ({share.ToString(CultureInfo.InvariantCulture)}%)");
        return 0;
    }

    private static string Milliseconds(long microseconds) =>
        (microseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " ms";
}
