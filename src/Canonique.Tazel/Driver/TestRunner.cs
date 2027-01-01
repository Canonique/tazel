// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Driver;

/// <summary>The files a program reads, in the directory it runs in, as Bazel's runfiles.</summary>
internal static class Runfiles
{
    /// <summary>
    /// Makes the runfiles directory of <paramref name="target"/> beside its program, with each file of RuntimeData at its
    /// path in the module, and returns it.
    /// </summary>
    public static string Prepare(ProjectTarget target, TargetProducts products, OutputLayout layout)
    {
        var directory = layout.Full(products.Executable! + ".runfiles");
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        Directory.CreateDirectory(directory);
        var data = ((IRunSettings)target.Settings).RuntimeData;
        foreach (var file in FileSets.Resolve(data, target.PackageDirectory, target.Module.Root, target.Place))
        {
            var destination = Path.Combine(directory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Project.FileClone.Copy(Path.Combine(target.Module.Root, file), destination);
        }

        return directory;
    }

    /// <summary>The environment variable that finds shared libraries on Windows, with the directories prepended.</summary>
    public static void AddLibraryPath(Dictionary<string, string> environment, TargetProducts products, OutputLayout layout)
    {
        if (!OperatingSystem.IsWindows() || products.SharedLibraryDirectories.Count == 0)
        {
            return;
        }

        var directories = products.SharedLibraryDirectories.Select(layout.Full);
        environment.TryGetValue("PATH", out var path);
        environment["PATH"] = string.Join(Path.PathSeparator, directories.Append(path ?? ""));
    }
}

/// <summary>Runs tests: each with a small environment, its own temporary directory, a timeout, and retries when flaky.</summary>
internal sealed class TestRunner(
    OutputLayout layout,
    int jobs,
    Reporter reporter,
    bool coverage = false,
    bool noCache = false,
    Platform? targetPlatform = null,
    string? labelSuffix = null,
    TestOptions? test = null,
    IReadOnlyList<ResourceLimit>? resources = null)
{
    private readonly TestOptions test = test ?? TestOptions.None;

    /// <summary>Whether <paramref name="platform"/> binaries can run natively on this host.</summary>
    public static bool CanRunOnHost(Platform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        return platform.Os == Host.Platform.Os && platform.Cpu == Host.Platform.Cpu;
    }

    /// <summary>The timeout of a size, as in Bazel.</summary>
    public static TimeSpan TimeoutOf(TestSize size) => size switch
    {
        TestSize.Small => TimeSpan.FromMinutes(1),
        TestSize.Medium => TimeSpan.FromMinutes(5),
        TestSize.Large => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromMinutes(60),
    };

    /// <summary>Runs each test that was built and reports every one.</summary>
    public async Task<IReadOnlyList<TestOutcome>> RunAsync(
        IReadOnlyList<(ProjectTarget Target, TargetProducts Products, bool Built)> tests, CancellationToken cancel)
    {
        // Recorded passes and failures live in the module's state.sqlite3, keyed by configuration and label.
        using var store = ActionStore.Open(layout.Full(ModuleFiles.StateDirectory));
        state = store;
        tests = Choose(tests);

        // Streamed output comes from one test at a time, so the lines of two tests never mix.
        var capacity = this.test.Output == TestOutputMode.Streamed ? 1 : Math.Max(1, this.test.LocalJobs ?? jobs);
        using var slots = new SemaphoreSlim(capacity);
        var pool = new ResourcePool(resources ?? []);
        var stopped = false;
        var canRun = targetPlatform is null || CanRunOnHost(targetPlatform);
        reporter.TestPlan(tests.Count);
        var outcomes = await Task.WhenAll(tests.Select(async test =>
        {
            var outcome = await EndAsync(test).ConfigureAwait(false);
            reporter.TestEnded(outcome);
            return outcome;
        })).ConfigureAwait(false);
        foreach (var outcome in outcomes.Where(Printed))
        {
            reporter.TestLog(outcome.Label, outcome.Log);
        }

        return outcomes.OrderBy(o => o.Label, StringComparer.Ordinal).ToList();

        async Task<TestOutcome> EndAsync((ProjectTarget Target, TargetProducts Products, bool Built) test)
        {
            var displayLabel = labelSuffix is null ? test.Target.Label.ToString() : $"{test.Target.Label} ({labelSuffix})";
            if (!test.Built)
            {
                return new TestOutcome(displayLabel, TestStatus.NotBuilt, TimeSpan.Zero, "");
            }

            if (!canRun)
            {
                return new TestOutcome(
                    displayLabel,
                    TestStatus.NotTested,
                    TimeSpan.Zero,
                    $"built for {targetPlatform!.Name()}, not tested on {Host.Platform.Name()}");
            }

            // The build refuses this before it starts; a runner given other limits still never waits for it forever.
            var needs = ((ITestSettings)test.Target.Settings).Resources;
            if (pool.TooMuch(needs) is { } tooMuch)
            {
                return new TestOutcome(displayLabel, TestStatus.Failed, TimeSpan.Zero, $"not run: it needs {tooMuch} of --local-resources");
            }

            var exclusive = test.Target.Settings.Tags.Contains("exclusive", StringComparer.Ordinal);
            var held = exclusive ? capacity : 1;
            var waiting = Stopwatch.StartNew();
            var taken = TakeAsync(held, needs);
            // Free at once is no wait, whatever the calls themselves took.
            var waits = !taken.IsCompletedSuccessfully;
            await taken.ConfigureAwait(false);
            var waited = waits ? waiting.Elapsed : TimeSpan.Zero;
            try
            {
                // Under --notest-keep-going, no test starts once one has failed.
                if (Volatile.Read(ref stopped))
                {
                    return new TestOutcome(displayLabel, TestStatus.NotRun, TimeSpan.Zero, "not run: an earlier test failed under --notest-keep-going");
                }

                var outcome = await RunOneAsync(test.Target, test.Products, displayLabel, waited, cancel).ConfigureAwait(false);
                Remember(test.Target, outcome.Status);
                if (!this.test.KeepGoing && outcome.Status is TestStatus.Failed or TestStatus.TimedOut or TestStatus.Inconsistent)
                {
                    Volatile.Write(ref stopped, true);
                }

                return labelSuffix is null ? outcome : outcome with { Label = displayLabel };
            }
            finally
            {
                pool.Release(needs);
                slots.Release(held);
            }
        }

        async Task TakeAsync(int jobs, ResourceNeeds needs)
        {
            for (var i = 0; i < jobs; i++)
            {
                await slots.WaitAsync(cancel).ConfigureAwait(false);
            }

            await pool.AcquireAsync(needs, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>The tests the filters choose, and among them the ones the test history chooses, in its order.</summary>
    private List<(ProjectTarget Target, TargetProducts Products, bool Built)> Choose(
        IReadOnlyList<(ProjectTarget Target, TargetProducts Products, bool Built)> tests)
    {
        var chosen = tests.Where(t => test.Selects((ITestSettings)t.Target.Settings, t.Target.Settings.Tags)).ToList();
        if (test.OnlyFailed)
        {
            chosen = chosen.Where(t => FailedLast(t.Target)).ToList();
            if (chosen.Count == 0)
            {
                reporter.Status("no test of these labels failed in its last run");
            }
        }
        else if (test.FailedFirst)
        {
            chosen = [.. chosen.OrderBy(t => FailedLast(t.Target) ? 0 : 1)];
        }

        return chosen;
    }

    /// <summary>The store of recorded passes and failures, open while <see cref="RunAsync"/> runs.</summary>
    private ActionStore? state;

    /// <summary>The configuration of the tests in the store: <c>&lt;platform&gt;-&lt;mode&gt;[-coverage]/&lt;fingerprint&gt;</c>.</summary>
    private string Configuration => $"{layout.ConfigurationName}/{layout.Fingerprint}";

    /// <summary>Whether the last run of <paramref name="target"/> in this configuration failed.</summary>
    private bool FailedLast(ProjectTarget target) => state!.ReadTest(Configuration, target.Label.ToString())?.Failed == true;

    /// <summary>Records how the run of a test ended: a failure is kept until it passes again.</summary>
    private void Remember(ProjectTarget target, TestStatus status) =>
        state!.WriteFailed(Configuration, target.Label.ToString(), status is TestStatus.Failed or TestStatus.TimedOut or TestStatus.Inconsistent);

    /// <summary>Whether the log of <paramref name="outcome"/> is printed after the tests, by <c>--test-output</c>.</summary>
    private bool Printed(TestOutcome outcome) => test.Output switch
    {
        TestOutputMode.Errors => outcome.Status is TestStatus.Failed or TestStatus.TimedOut or TestStatus.Inconsistent,
        TestOutputMode.All => outcome.Status is not (TestStatus.NotBuilt or TestStatus.NotTested or TestStatus.NotRun) && outcome.Log.Length > 0,
        _ => false,
    };

    /// <summary>Where a test's runs go: its runfiles and its log directory; and the key its pass is recorded under.</summary>
    private sealed record TestRun(
        ProjectTarget Target, ITestSettings Settings, TargetProducts Products, string Runfiles, string Logs, string? Key, string DisplayLabel)
    {
        /// <summary>The label under which the run is recorded; <see cref="DisplayLabel"/> has the platform too, when there are several.</summary>
        public string Label => Target.Label.ToString();

        public string LogFile => Path.Combine(Logs, "test.log");
    }

    private async Task<TestOutcome> RunOneAsync(
        ProjectTarget target, TargetProducts products, string displayLabel, TimeSpan waited, CancellationToken cancel)
    {
        var settings = (ITestSettings)target.Settings;
        var runfiles = Runfiles.Prepare(target, products, layout);
        // Keyed by the canonical label within the configuration (Next.md §14.1.1), never by a lossy file name.
        var name = OutputLayout.TestKey(target.Label.ToString());
        // Coverage needs the run itself, a test tagged no-cache runs every time, and so does every test of --nocache,
        // of --cache-test-results=no, and of --runs-per-test, which asks for the runs, unless --cache-test-results=yes.
        var key = coverage || noCache || test.CacheResults == TestCacheResults.No ||
                  (test.RunsPerTest > 1 && test.CacheResults != TestCacheResults.Yes) ||
                  target.Settings.Tags.Contains("no-cache", StringComparer.Ordinal)
            ? null
            : CacheKey(target, settings, products, runfiles);
        var run = new TestRun(target, settings, products, runfiles, layout.Full($"{layout.TestLogs}/{name}"), key, displayLabel);
        if (await CachedAsync(run, cancel).ConfigureAwait(false) is { } cached)
        {
            return cached;
        }

        reporter.TestStarted(displayLabel);
        // --nocache and --cache-test-results=no never write or delete the recorded pass.
        Forget(run, keepPass: noCache || test.CacheResults == TestCacheResults.No);
        await File.WriteAllTextAsync(Path.Combine(run.Logs, WaitFile),
            ((long)waited.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + "\n", cancel).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        var log = new StringBuilder();
        var runs = new List<TestStatus>();
        for (var number = 1; number <= test.RunsPerTest; number++)
        {
            if (test.RunsPerTest > 1)
            {
                log.Append(CultureInfo.InvariantCulture, $"--- run {number} of {test.RunsPerTest} ---\n");
            }

            runs.Add(await RunAttemptsAsync(run, log, cancel).ConfigureAwait(false));
        }

        var status = Combine(runs);
        if (status == TestStatus.Inconsistent)
        {
            log.Append(CultureInfo.InvariantCulture,
                $"--- the runs disagree: {string.Join(", ", runs.Select((s, i) => $"run {i + 1} {(Passing(s) ? "passed" : "failed")}"))} ---\n");
            await File.WriteAllTextAsync(run.LogFile, log.ToString(), cancel).ConfigureAwait(false);
        }

        var outcome = Passing(status)
            ? Passed(run, status, watch.Elapsed, log)
            : new TestOutcome(run.Label, status, watch.Elapsed, log.ToString());
        return outcome with { LogFile = run.LogFile, Reports = ReportsOf(run.Logs) };
    }

    /// <summary>Where a shard of a test writes its JUnit XML file, if its framework writes one.</summary>
    private static string ReportOf(string logs, int shard, int shards) =>
        Path.Combine(logs, shards > 1 ? string.Create(CultureInfo.InvariantCulture, $"test-{shard + 1}.xml") : "test.xml");

    private static List<string> ReportsOf(string logs) =>
        [.. Directory.EnumerateFiles(logs, "test*.xml").OrderBy(file => file.Length).ThenBy(file => file, StringComparer.Ordinal)];

    private static bool Passing(TestStatus status) => status is TestStatus.Passed or TestStatus.Flaky;

    /// <summary>
    /// How the runs of a test end together: all passing is a pass (flaky when one needed a retry), all failing is a
    /// failure (out of time when every one ran out), and a mix is inconsistent.
    /// </summary>
    internal static TestStatus Combine(IReadOnlyList<TestStatus> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.All(Passing))
        {
            return runs.Contains(TestStatus.Flaky) ? TestStatus.Flaky : TestStatus.Passed;
        }

        if (runs.Any(Passing))
        {
            return TestStatus.Inconsistent;
        }

        return runs.All(s => s == TestStatus.TimedOut) ? TestStatus.TimedOut : TestStatus.Failed;
    }

    /// <summary>One run of a test: its attempts until one passes; flaky when a later attempt passed.</summary>
    private async Task<TestStatus> RunAttemptsAsync(TestRun run, StringBuilder log, CancellationToken cancel)
    {
        var attempts = test.AttemptsOf(run.Settings);
        var timedOut = false;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var (failed, outOfTime) = await AttemptAsync(run, log, cancel).ConfigureAwait(false);
            timedOut = outOfTime;
            await File.WriteAllTextAsync(run.LogFile, log.ToString(), cancel).ConfigureAwait(false);
            if (!failed)
            {
                return attempt == 1 ? TestStatus.Passed : TestStatus.Flaky;
            }

            if (attempt < attempts)
            {
                log.Append(CultureInfo.InvariantCulture, $"--- attempt {attempt} of {attempts} failed, so the test runs again ---\n");
            }
        }

        return timedOut ? TestStatus.TimedOut : TestStatus.Failed;
    }

    /// <summary>Clears what an earlier run left: its logs, and its pass unless <paramref name="keepPass"/>.</summary>
    private void Forget(TestRun run, bool keepPass)
    {
        if (!keepPass)
        {
            state!.WritePass(Configuration, run.Label, null);
        }

        if (Directory.Exists(run.Logs))
        {
            Directory.Delete(run.Logs, recursive: true);
        }

        Directory.CreateDirectory(run.Logs);
        // tazel log what-ran and tazel cache validate show the label, which the directory name only hashes.
        File.WriteAllText(Path.Combine(run.Logs, LabelFile), run.Label + "\n");
    }

    /// <summary>The directory below the test logs of a configuration where Tazel before schema 2 kept recorded passes.</summary>
    public const string PassedDirectory = ".passed";

    /// <summary>The file in a test's log directory that names its label.</summary>
    public const string LabelFile = "label";

    /// <summary>
    /// The file in a test's log directory with how many milliseconds its last run waited for a job and its Resources.
    /// </summary>
    public const string WaitFile = "waited";

    /// <summary>The outcome of a test that passed with the same key, or null when it has to run.</summary>
    private async Task<TestOutcome?> CachedAsync(TestRun run, CancellationToken cancel)
    {
        if (run.Key is null || !File.Exists(run.LogFile) || state!.ReadTest(Configuration, run.Label)?.Passed != run.Key)
        {
            return null;
        }

        var previous = await File.ReadAllTextAsync(run.LogFile, cancel).ConfigureAwait(false);
        return new TestOutcome(run.Label, TestStatus.Cached, TimeSpan.Zero, previous, run.LogFile) { Reports = ReportsOf(run.Logs) };
    }

    /// <summary>A test that passed; a first-time pass is remembered, a flaky one is not, so the next run shows it.</summary>
    private TestOutcome Passed(TestRun run, TestStatus status, TimeSpan elapsed, StringBuilder log)
    {
        if (run.Key is not null && status == TestStatus.Passed)
        {
            state!.WritePass(Configuration, run.Label, run.Key);
        }

        return new TestOutcome(run.Label, status, elapsed, log.ToString());
    }

    /// <summary>One attempt: every shard of the test, each with its own environment.</summary>
    private async Task<(bool Failed, bool TimedOut)> AttemptAsync(TestRun run, StringBuilder log, CancellationToken cancel)
    {
        var settings = run.Settings;
        var timeout = test.TimeoutOf(settings);
        var failed = false;
        var timedOut = false;
        for (var shard = 0; shard < settings.ShardCount; shard++)
        {
            var environment = Environment(run.Target, settings, test, run.Logs, shard, run.Runfiles);
            if (coverage)
            {
                // Each process of the test writes its own profile; tazel coverage merges them.
                environment["LLVM_PROFILE_FILE"] = Path.Combine(run.Logs, $"coverage-{shard}-%p.profraw");
            }

            // An attempt that crashes writes no file, and must not show the cases of the one before.
            File.Delete(ReportOf(run.Logs, shard, settings.ShardCount));
            Runfiles.AddLibraryPath(environment, run.Products, layout);
            List<string> command = [layout.Full(run.Products.Executable!), .. settings.Arguments, .. test.Arguments];
            Action<string>? stream = test.Output == TestOutputMode.Streamed ? line => reporter.TestLine(run.DisplayLabel, line) : null;
            var result = await Processes.RunAsync(command, run.Runfiles, environment, timeout, cancel, stream).ConfigureAwait(false);
            if (settings.ShardCount > 1)
            {
                log.Append(CultureInfo.InvariantCulture, $"--- shard {shard + 1} of {settings.ShardCount} ---\n");
            }

            log.Append(result.Output);
            if (result.TimedOut)
            {
                log.Append(CultureInfo.InvariantCulture, $"the test ran out of its {timeout.TotalSeconds:0} s\n");
                timedOut = true;
            }

            failed |= result.ExitCode != 0;
        }

        return (failed, timedOut);
    }

    /// <summary>
    /// What a run of the test depends on: its program and the shared libraries beside it by content, its data, its
    /// arguments, its environment less the parts that change every run, its shards, timeout and retries, and where its
    /// outputs are, which names the platform and mode.
    /// </summary>
    private string CacheKey(ProjectTarget target, ITestSettings settings, TargetProducts products, string runfiles)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"out {layout.OutRoot}\nprogram {Archive.Sha256Sums.Sha256(layout.Full(products.Executable!))}\n");
        foreach (var directory in products.SharedLibraryDirectories.Select(layout.Full).Where(Directory.Exists).Order(StringComparer.Ordinal))
        {
            foreach (var file in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
            {
                text.Append(CultureInfo.InvariantCulture, $"library {Path.GetFileName(file)} {Archive.Sha256Sums.Sha256(file)}\n");
            }
        }

        foreach (var file in Directory.EnumerateFiles(runfiles, "*", SearchOption.AllDirectories)
                     .Select(file => Path.GetRelativePath(runfiles, file).Replace('\\', '/')).Order(StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"data {file} {Archive.Sha256Sums.Sha256(Path.Combine(runfiles, file))}\n");
        }

        foreach (var argument in settings.Arguments.Concat(test.Arguments))
        {
            text.Append(CultureInfo.InvariantCulture, $"argument {argument.Length}:{argument}\n");
        }

        var environment = Environment(target, settings, test, "<log>", 0, "<runfiles>");
        foreach (var (name, value) in environment.Where(e => e.Key is not ("TEST_TMPDIR" or "TMPDIR" or "HOME"))
                     .OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"env {name}={value.Length}:{value}\n");
        }

        text.Append(CultureInfo.InvariantCulture,
            $"shards {settings.ShardCount}\ntimeout {test.TimeoutOf(settings).Ticks}\nattempts {test.AttemptsOf(settings)}\n");
        if (test.RunsPerTest > 1)
        {
            // Only --cache-test-results=yes keeps the pass of repeated runs, and it stands for that many runs alone.
            text.Append(CultureInfo.InvariantCulture, $"runs {test.RunsPerTest}\n");
        }

        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static Dictionary<string, string> Environment(
        ProjectTarget target, ITestSettings settings, TestOptions test, string logDirectory, int shard, string runfiles)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in settings.InheritedEnvironmentVariables.Concat(["PATH", "SYSTEMROOT", "SystemRoot"]))
        {
            if (System.Environment.GetEnvironmentVariable(name) is { } value)
            {
                environment[name] = value;
            }
        }

        var temporary = Path.Combine(logDirectory, $"tmp{shard}");
        if (logDirectory != "<log>")
        {
            Directory.CreateDirectory(temporary);
        }

        environment["TEST_TMPDIR"] = temporary;
        environment["TMPDIR"] = temporary;
        environment["HOME"] = temporary;
        environment["TEST_SRCDIR"] = runfiles;
        environment["TEST_TARGET"] = target.Label.ToString();
        // The names that test frameworks know from Bazel: GoogleTest writes its cases to the file, and Catch3 does so and runs
        // its shard alone once it is told that it runs under Bazel.
        environment["XML_OUTPUT_FILE"] = ReportOf(logDirectory, shard, settings.ShardCount);
        environment["BAZEL_TEST"] = "1";
        if (settings.ShardCount > 1)
        {
            environment["TEST_TOTAL_SHARDS"] = settings.ShardCount.ToString(CultureInfo.InvariantCulture);
            environment["TEST_SHARD_INDEX"] = shard.ToString(CultureInfo.InvariantCulture);
        }

        foreach (var (name, value) in settings.EnvironmentVariables)
        {
            environment[name] = value;
        }

        // The command line comes after the target, as it does for compiler options.
        foreach (var (name, value) in test.Environment)
        {
            if ((value ?? System.Environment.GetEnvironmentVariable(name)) is { } given)
            {
                environment[name] = given;
            }
        }

        if (test.Filter is { } filter)
        {
            environment["TESTBRIDGE_TEST_ONLY"] = filter;
        }

        return environment;
    }
}
