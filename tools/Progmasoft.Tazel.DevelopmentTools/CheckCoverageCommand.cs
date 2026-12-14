// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Progmasoft.Tazel.DevelopmentTools;

/// <summary>Merges Cobertura XML reports and enforces minimum line and branch coverage thresholds.</summary>
internal static class CheckCoverageCommand
{
    private static readonly Regex ConditionPattern = new(@"\((?<covered>\d+)/(?<total>\d+)\)", RegexOptions.Compiled | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));

    /// <summary>Builds the <c>check-coverage</c> subcommand.</summary>
    public static Command Create()
    {
        var directoryArgument = new Argument<DirectoryInfo>("directory")
        {
            Description = "Directory containing Cobertura XML coverage reports.",
        };
        var minLineOption = new Option<double>("--min-line")
        {
            Description = "Minimum required overall line coverage percentage.",
            Required = true,
        };
        var minBranchOption = new Option<double>("--min-branch")
        {
            Description = "Minimum required overall branch coverage percentage.",
            Required = true,
        };
        var requireLineGteBranchOption = new Option<bool>("--require-line-gte-branch")
        {
            Description = "Fail when overall line coverage is lower than overall branch coverage.",
        };

        var command = new Command("check-coverage", "Verify merged Cobertura line and branch coverage against CI thresholds.")
        {
            directoryArgument,
            minLineOption,
            minBranchOption,
            requireLineGteBranchOption,
        };

        command.SetAction(parseResult => Execute(
            parseResult.GetValue(directoryArgument)!,
            parseResult.GetValue(minLineOption),
            parseResult.GetValue(minBranchOption),
            parseResult.GetValue(requireLineGteBranchOption)));

        return command;
    }

    private static int Execute(DirectoryInfo directory, double minLine, double minBranch, bool requireLineGteBranch)
    {
        if (!directory.Exists)
        {
            Console.Error.WriteLine($"ERROR: Coverage directory '{directory.FullName}' does not exist.");
            return 1;
        }

        var xmlFiles = FindCoberturaFiles(directory.FullName);
        if (xmlFiles.Count == 0)
        {
            Console.Error.WriteLine($"ERROR: No Cobertura XML files found under '{directory.FullName}'.");
            return 1;
        }

        var (linesByPkg, branchesByPkg) = MergeReports(xmlFiles);
        var (coveredLines, totalLines, coveredBranches, totalBranches) = Summarize(linesByPkg, branchesByPkg);
        if (totalLines == 0 || totalBranches == 0)
        {
            Console.Error.WriteLine("ERROR: Coverage files contained zero measurable lines or branches.");
            return 1;
        }

        var linePct = 100.0 * coveredLines / totalLines;
        var branchPct = 100.0 * coveredBranches / totalBranches;
        Console.WriteLine(FormattableString.Invariant(
            $"OVERALL LINE:   {linePct:F2}% ({coveredLines}/{totalLines}) [min {minLine:F2}%]"));
        Console.WriteLine(FormattableString.Invariant(
            $"OVERALL BRANCH: {branchPct:F2}% ({coveredBranches}/{totalBranches}) [min {minBranch:F2}%]"));

        return EvaluateThresholds(linePct, branchPct, minLine, minBranch, requireLineGteBranch);
    }

    private static List<string> FindCoberturaFiles(string directory)
    {
        var files = Directory.EnumerateFiles(directory, "*.cobertura.xml", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToList();
        return files.Count > 0
            ? files
            : Directory.EnumerateFiles(directory, "*.xml", SearchOption.AllDirectories)
                .OrderBy(static p => p, StringComparer.Ordinal)
                .ToList();
    }

    private static (
        Dictionary<string, Dictionary<(string File, string Line), int>> Lines,
        Dictionary<string, Dictionary<(string File, string Line), (int Covered, int Total)>> Branches)
        MergeReports(IEnumerable<string> xmlFiles)
    {
        var linesByPkg = new Dictionary<string, Dictionary<(string File, string Line), int>>(StringComparer.Ordinal);
        var branchesByPkg = new Dictionary<string, Dictionary<(string File, string Line), (int Covered, int Total)>>(StringComparer.Ordinal);
        var xmlSettings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

        foreach (var xmlFile in xmlFiles)
        {
            using var reader = XmlReader.Create(xmlFile, xmlSettings);
            var doc = XDocument.Load(reader);
            var packages = doc.Root?.Element("packages")?.Elements("package") ?? [];
            foreach (var package in packages)
            {
                MergePackage(package, linesByPkg, branchesByPkg);
            }
        }

        return (linesByPkg, branchesByPkg);
    }

    private static TValue GetOrAdd<TValue>(Dictionary<string, TValue> map, string key) where TValue : new()
    {
        if (!map.TryGetValue(key, out var existing))
        {
            existing = new TValue();
            map[key] = existing;
        }

        return existing;
    }

    private static void MergePackage(
        XElement package,
        Dictionary<string, Dictionary<(string File, string Line), int>> linesByPkg,
        Dictionary<string, Dictionary<(string File, string Line), (int Covered, int Total)>> branchesByPkg)
    {
        var pkgName = (string?)package.Attribute("name") ?? "unknown";
        var pkgLines = GetOrAdd(linesByPkg, pkgName);
        var pkgBranches = GetOrAdd(branchesByPkg, pkgName);

        foreach (var cls in package.Element("classes")?.Elements("class") ?? [])
        {
            var filename = (string?)cls.Attribute("filename") ?? string.Empty;
            foreach (var line in cls.Element("lines")?.Elements("line") ?? [])
            {
                MergeLine(filename, line, pkgLines, pkgBranches);
            }
        }
    }

    private static void MergeLine(
        string filename,
        XElement line,
        Dictionary<(string File, string Line), int> pkgLines,
        Dictionary<(string File, string Line), (int Covered, int Total)> pkgBranches)
    {
        var key = (filename, (string?)line.Attribute("number") ?? string.Empty);
        var hits = int.Parse((string?)line.Attribute("hits") ?? "0", CultureInfo.InvariantCulture);
        if (!pkgLines.TryGetValue(key, out var prevHits) || hits > prevHits)
        {
            pkgLines[key] = hits;
        }

        MergeBranch(key, line, pkgBranches);
    }

    private static void MergeBranch(
        (string File, string Line) key,
        XElement line,
        Dictionary<(string File, string Line), (int Covered, int Total)> pkgBranches)
    {
        if (!string.Equals((string?)line.Attribute("branch"), "True", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var match = ConditionPattern.Match((string?)line.Attribute("condition-coverage") ?? string.Empty);
        if (!match.Success)
        {
            return;
        }

        var covered = int.Parse(match.Groups["covered"].Value, CultureInfo.InvariantCulture);
        var total = int.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
        pkgBranches[key] = pkgBranches.TryGetValue(key, out var prev)
            ? (Math.Max(prev.Covered, covered), Math.Max(prev.Total, total))
            : (covered, total);
    }

    private static (int CoveredLines, int TotalLines, int CoveredBranches, int TotalBranches) Summarize(
        Dictionary<string, Dictionary<(string File, string Line), int>> linesByPkg,
        Dictionary<string, Dictionary<(string File, string Line), (int Covered, int Total)>> branchesByPkg)
    {
        var totalLines = 0;
        var coveredLines = 0;
        var totalBranches = 0;
        var coveredBranches = 0;

        foreach (var pkg in linesByPkg.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            var pkgLines = linesByPkg[pkg];
            var pkgBranches = branchesByPkg[pkg];
            var plTot = pkgLines.Count;
            var plCov = pkgLines.Values.Count(static h => h > 0);
            var pbTot = pkgBranches.Values.Sum(static b => b.Total);
            var pbCov = pkgBranches.Values.Sum(static b => b.Covered);
            totalLines += plTot;
            coveredLines += plCov;
            totalBranches += pbTot;
            coveredBranches += pbCov;
            var lPct = plTot > 0 ? 100.0 * plCov / plTot : 100.0;
            var bPct = pbTot > 0 ? 100.0 * pbCov / pbTot : 100.0;
            Console.WriteLine(FormattableString.Invariant(
                $"  {pkg}: line {lPct:F2}% ({plCov}/{plTot}), branch {bPct:F2}% ({pbCov}/{pbTot})"));
        }

        return (coveredLines, totalLines, coveredBranches, totalBranches);
    }

    private static int EvaluateThresholds(double linePct, double branchPct, double minLine, double minBranch, bool requireLineGteBranch)
    {
        var failed = false;
        if (linePct < minLine)
        {
            Console.Error.WriteLine(FormattableString.Invariant(
                $"ERROR: Overall line coverage {linePct:F2}% is below minimum {minLine:F2}%."));
            failed = true;
        }

        if (branchPct < minBranch)
        {
            Console.Error.WriteLine(FormattableString.Invariant(
                $"ERROR: Overall branch coverage {branchPct:F2}% is below minimum {minBranch:F2}%."));
            failed = true;
        }

        if (requireLineGteBranch && linePct < branchPct)
        {
            Console.Error.WriteLine(FormattableString.Invariant(
                $"ERROR: Overall line coverage {linePct:F2}% is below overall branch coverage {branchPct:F2}%."));
            failed = true;
        }

        return failed ? 1 : 0;
    }
}
