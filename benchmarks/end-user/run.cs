// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

// Runs the end-user benchmarks on a workload made by generate.cs: for Tazel, Bazel, Gradle and Cargo, the wall time of
// five scenarios with hyperfine, and the peak memory of a clean build with the tool's daemon cold, read from the
// cgroup of a user scope, so the processes the build starts (a daemon or server too) count.
//
// Usage: dotnet run benchmarks/end-user/run.cs -- <workload directory> <results directory> [--runs <n>] [--tools a,b]
// Needs hyperfine, systemd's user manager (cgroup v2), GCC, and each tool on PATH; TAZEL names the tazel to measure.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: dotnet run benchmarks/end-user/run.cs -- <workload directory> <results directory> [--runs <n>] [--tools tazel,bazel,gradle,cargo]");
    return 2;
}

var workload = Path.GetFullPath(args[0]);
var results = Path.GetFullPath(args[1]);
var runs = 5;
string[] chosen = ["tazel", "bazel", "gradle", "cargo"];
for (var i = 2; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--runs":
            runs = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            break;
        case "--tools":
            chosen = args[i + 1].Split(',');
            break;
        default:
            Console.Error.WriteLine($"unknown option {args[i]}");
            return 2;
    }
}

Directory.CreateDirectory(results);
var tazel = Environment.GetEnvironmentVariable("TAZEL") is { Length: > 0 } path ? path : "tazel";
// The same compiler for all four: Gradle takes GCC, Tazel's workload registers it, Bazel and cc read CC and CXX.
const string Gcc = "CC=gcc CXX=g++";
var last = Directory.GetDirectories(Path.Combine(workload, "tazel", "libs")).Length - 1;

// For each tool: how to build, clean, and stop its daemon or server (nothing when it has none).
var tools = new Dictionary<string, (string Build, string Clean, string Stop)>
{
    ["tazel"] = ($"{tazel} --color never build //app:app --mode release", $"{tazel} clean --expunge", "true"),
    ["bazel"] = ($"{Gcc} bazelisk build -c opt //app", $"{Gcc} bazelisk clean", "bazelisk shutdown"),
    ["gradle"] = ("gradle --console=plain -q assembleRelease", "gradle --console=plain -q clean", "gradle --stop -q"),
    ["cargo"] = ($"{Gcc} cargo build --release -q", "cargo clean -q", "true"),
};

// Edits append a comment that differs every time: Tazel and Bazel judge files by their content, not their time.
string Edit(string file) => $"echo \"// $(date +%s%N)\" >> {file}";
string LeafSource(string tool) => tool == "cargo" ? "crates/lib0/src/f0.cpp" : "libs/lib0/src/f0.cpp";
const string Header = "common/include/common/config.hpp";

var report = new StringBuilder();
report.AppendLine("| Tool | Scenario | Wall mean (s) | ± σ (s) | Min (s) | Max (s) | CPU mean (s) |")
    .AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: |");
var memory = new StringBuilder("| Tool | Peak memory of a clean build, daemon cold (MiB) |\n| --- | ---: |\n");

foreach (var name in chosen)
{
    var (build, clean, stop) = tools[name];
    var directory = Path.Combine(workload, name);
    // Fetch what the build needs (rules_cc, the cc crate, Gradle's plugins) once, before anything is measured.
    Shell(directory, $"{build}");

    (string Scenario, string Prepare, int Warmup)[] scenarios =
    [
        // Cleaning starts Bazel's server and Gradle's daemon, so they are stopped after it.
        ("clean build, daemon cold", $"{clean}; {stop}", 0),
        ("clean build, daemon warm", $"{clean}; {build}; {clean}", 0),
        ("no-op build", "true", 1),
        ("one source edited", Edit(LeafSource(name)), 1),
        ("common header edited", Edit(Header), 1),
    ];
    foreach (var (scenario, prepare, warmup) in scenarios)
    {
        var json = Path.Combine(results, $"{name}-{Slug(scenario)}.json");
        Shell(directory, $"hyperfine --shell bash --style basic --runs {runs} --warmup {warmup} " +
            $"--prepare {ShellQuote(prepare)} --export-json {ShellQuote(json)} {ShellQuote(build)}");
        using var document = JsonDocument.Parse(File.ReadAllText(json));
        // hyperfine 2 keeps the statistics of each metric under summary.
        var summary = document.RootElement.GetProperty("results")[0].GetProperty("summary");
        var wall = summary.GetProperty("time_wall_clock");
        double Of(JsonElement metric, string key) => metric.GetProperty(key).GetDouble();
        report.AppendLine(CultureInfo.InvariantCulture,
            $"| {name} | {scenario} | {Of(wall, "mean"):F2} | {Of(wall, "stddev"):F2} | {Of(wall, "min"):F2} | " +
            $"{Of(wall, "max"):F2} | {Of(summary.GetProperty("time_cpu"), "mean"):F2} |");
    }

    Shell(directory, $"{clean}; {stop}");
    var peak = Shell(directory, $"systemd-run --user --scope --quiet bash -c {ShellQuote($"{build} >/dev/null; cat /sys/fs/cgroup$(cut -d: -f3 /proc/self/cgroup)/memory.peak")}")
        .Trim().Split('\n')[^1];
    memory.AppendLine(CultureInfo.InvariantCulture, $"| {name} | {long.Parse(peak, CultureInfo.InvariantCulture) / 1024.0 / 1024.0:F0} |");
    Shell(directory, stop);
}

var machine = Shell(workload, "export LC_ALL=C; echo \"$(lscpu | sed -n 's/^Model name: *//p'), $(nproc) logical cores, " +
    "$(free -g | awk '/^Mem:/ {print $2}') GiB, $(uname -sr)\"").Trim();
var versions = Shell(workload, $"{tazel} version; bazelisk version 2>/dev/null | grep 'Build label'; " +
    "gradle --version | grep '^Gradle'; cargo --version; g++ --version | head -1; hyperfine --version").Trim();
File.WriteAllText(Path.Combine(results, "results.md"), $"""
    Workload: {last + 1} libraries (`{workload}`), GCC, `-std=c++17 -O2`, each tool's release mode, {runs} runs.

    Machine: {machine}

    ```text
    {versions}
    ```

    {report}
    Bazel and Gradle do the work in their server and daemon, so their CPU column is the client's alone; Tazel and Cargo
    have none, and theirs is the whole build.

    {memory}
    """.ReplaceLineEndings("\n"));
Console.WriteLine(File.ReadAllText(Path.Combine(results, "results.md")));
return 0;

static string Slug(string text) => string.Concat(text.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));

static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

static string Shell(string directory, string command)
{
    var start = new ProcessStartInfo("bash", ["-c", command])
    {
        WorkingDirectory = directory,
        RedirectStandardOutput = true,
    };
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0)
    {
        throw new InvalidOperationException($"'{command}' in {directory} exited with {process.ExitCode}");
    }

    return output;
}
