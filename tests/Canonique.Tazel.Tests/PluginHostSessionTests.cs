// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Environment;
using Canonique.Tazel.Packaging;
using Canonique.Tazel.PluginApi;
using Canonique.Tazel.PluginApi.Steps;
using Canonique.Tazel.PluginHost;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>
/// Tazel's side of a plugin session against a scripted worker: what it takes from one, what it refuses, what it does
/// when one dies, and what the user is told.
/// </summary>
public sealed class PluginHostSessionTests
{
    private const string Shown = "greeter-0.1.0.tar.xz";

    private static readonly BuildContext Debug = new(BuildMode.Debug, Platform.LinuxAmd64, BuildSettingsRegistry.Empty);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed class Step : IStepContext
    {
        public string Label => "//:gen";
        public string ModuleRoot => Path.GetTempPath();
        public string PackageDirectory => ModuleRoot;
        public string OutputDirectory => ModuleRoot;
        public IReadOnlyList<string> Inputs => ["in.txt"];
        public IReadOnlyDictionary<string, string> Dependencies => new Dictionary<string, string>();
        public Platform Platform => Platform.LinuxAmd64;
        public BuildMode Mode => BuildMode.Debug;
        public string? FindProgram(string name) => null;

        public Task<StepRun> RunAsync(string program, IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public void Log(string message)
        {
            // The steps of these tests log nothing that is looked at.
        }
    }

    private static PreparedPlugin Plugin() => new(
        new TazelPluginManifest("com.example", "greeter", "0.1.0", PluginHostSession.PluginApiVersion, "greeter.dll"),
        Shown, new string('a', 64), Path.GetTempPath(), [new PluginFile("greeter.dll", new string('b', 64))], PluginCapabilities.None);

    private static DeclaredTarget StepTarget(string name, uint handle) =>
        new((int)Family.Plugin, (int)TargetKind.Step, name, 1, handle, DslValueCodec.Encode(new StepSettings(), typeof(StepSettings)));

    private static Task DeclareAsync(ScriptedWorker worker, uint id, params DeclaredTarget[] targets) =>
        worker.SendAsync(PluginHostMessageKind.Evaluated, id, PluginHostProtocol.Encode(new EvaluatedReply(targets, [], [])));

    private static Task FailAsync(ScriptedWorker worker, uint id, FailureKind kind, string message) =>
        worker.SendAsync(PluginHostMessageKind.Failed, id, PluginHostProtocol.Encode(new FailedReply(kind, message)));

    private static Task DoneAsync(ScriptedWorker worker, uint id, StepOutcome outcome, string message = "") =>
        worker.SendAsync(PluginHostMessageKind.StepDone, id, PluginHostProtocol.Encode(new StepDoneReply(outcome, message)));

    /// <summary>A session whose n-th worker runs the n-th script; the last script serves every later worker.</summary>
    private static (PluginHostSession Session, List<ScriptedWorker> Workers) Session(
        IReadOnlyList<PreparedPlugin> plugins, params Func<ScriptedWorker, PluginHostMessage, Task>[] scripts)
    {
        var workers = new List<ScriptedWorker>();
        var session = new PluginHostSession(plugins, _ =>
        {
            var worker = new ScriptedWorker(scripts[Math.Min(workers.Count, scripts.Length - 1)]);
            workers.Add(worker);
            return Task.FromResult<IPluginHostTransport>(worker);
        }, Path.GetTempPath(), Debug);
        return (session, workers);
    }

    private static async Task<Func<CancellationToken, Task>> DeclareStepAsync(PluginHostSession session, BuildContext? build = null)
    {
        await session.StartAsync(_ => { }, Cancel);
        var scope = new DeclarationScope("", "BUILD.csx");
        await session.RunBuildAsync("BUILD.csx", scope, [4, 2], build ?? Debug, null, Cancel);
        var run = ((StepSettings)Assert.Single(scope.Targets).Settings).Run!;
        return cancel => run(new Step(), cancel);
    }

    private static Func<ScriptedWorker, PluginHostMessage, Task> Dies(int status) => async (worker, message) =>
    {
        if (message.Kind == PluginHostMessageKind.Evaluate)
        {
            await DeclareAsync(worker, message.Id, StepTarget("gen", 1));
        }
        else if (message.Kind == PluginHostMessageKind.RunStep)
        {
            worker.Diagnostics = "boom\nat Plugin.Run()";
            worker.Exit(status);
        }
    };

    [Fact]
    public async Task ANewWorkerGetsTheProjectFileWithTheSameBuildSettings()
    {
        var sent = new List<EvaluateRequest>();
        var reply = new EvaluatedReply([StepTarget("gen", 1)], [], [],
            Settings: [new DeclaredSetting("own", 1, BuildSettingKind.Bool, ["false"], null, null, null)]);
        Task Evaluate(ScriptedWorker worker, PluginHostMessage message)
        {
            sent.Add(PluginHostProtocol.DecodeEvaluate(message.Body));
            return worker.SendAsync(PluginHostMessageKind.Evaluated, message.Id, PluginHostProtocol.Encode(reply));
        }

        var (session, _) = Session([],
            async (worker, message) =>
            {
                if (message.Kind == PluginHostMessageKind.Evaluate)
                {
                    await Evaluate(worker, message);
                }
                else
                {
                    worker.Exit(1);
                }
            },
            async (worker, message) =>
            {
                if (message.Kind == PluginHostMessageKind.Evaluate)
                {
                    await Evaluate(worker, message);
                }
                else
                {
                    await DoneAsync(worker, message.Id, StepOutcome.Succeeded);
                }
            });
        await using var owned = session;
        var build = new BuildContext(BuildMode.Debug, Platform.LinuxAmd64,
            new BuildSettingsRegistry([new("//:own", null, false, "--//:own")]));
        build.SettingsRegistry.Know("//lib:names", BuildSettingKind.StringList, new List<string> { "" }, "lib/BUILD.csx:2");
        var run = await DeclareStepAsync(session, build);
        await Assert.ThrowsAsync<PluginException>(() => run(Cancel));

        await run(Cancel);

        Assert.Equal(2, sent.Count);
        foreach (var request in sent)
        {
            Assert.Equal("--//:own", Assert.Single(request.Overrides!).Written);
            var known = Assert.Single(request.Known!);
            Assert.Equal(("//lib:names", "lib/BUILD.csx:2"), (known.Label, known.Place));
            Assert.Equal([""], known.Value);
        }

        Assert.Equal(["//:own", "//lib:names"], build.SettingsRegistry.Declared.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(true, build.SettingsRegistry.Declared["//:own"].EffectiveValue);
    }

    [Fact]
    public async Task AWorkerThatDiesFailsTheRunningStepAndTheNextOneGetsTheProjectFileAgain()
    {
        var replayed = new List<EvaluateRequest>();
        var handles = new List<uint>();
        var (session, workers) = Session([], Dies(3), async (worker, message) =>
        {
            if (message.Kind == PluginHostMessageKind.Evaluate)
            {
                replayed.Add(PluginHostProtocol.DecodeEvaluate(message.Body));
                await DeclareAsync(worker, message.Id, StepTarget("gen", 7));
            }
            else
            {
                handles.Add(PluginHostProtocol.DecodeRunStep(message.Body).StepHandle);
                await DoneAsync(worker, message.Id, StepOutcome.Succeeded);
            }
        });
        await using var owned = session;
        var run = await DeclareStepAsync(session);

        var died = await Assert.ThrowsAsync<PluginException>(() => run(Cancel));
        Assert.Equal(
            "tazel-plugin-host ended while //:gen ran, so nothing it made is taken: " +
            "tazel-plugin-host ended with 3; it wrote:\n  boom\n  at Plugin.Run()", died.Message);

        await run(Cancel);
        Assert.Equal(2, workers.Count);
        var again = Assert.Single(replayed);
        Assert.Equal("BUILD.csx", again.ShownPath);
        Assert.Equal([4, 2], again.Image);
        // The handle of the new worker is used, not the one the dead worker gave.
        Assert.Equal([7u], handles);
    }

    [Fact]
    public async Task AStepIsNotRunByAWorkerThatDeclaresOtherStepsAfterARestart()
    {
        var (session, _) = Session([], Dies(1), async (worker, message) =>
        {
            Assert.Equal(PluginHostMessageKind.Evaluate, message.Kind);
            await DeclareAsync(worker, message.Id, StepTarget("other", 1));
        });
        await using var owned = session;
        var run = await DeclareStepAsync(session);
        await Assert.ThrowsAsync<PluginException>(() => run(Cancel));

        var error = await Assert.ThrowsAsync<PluginHostException>(() => run(Cancel));
        Assert.Equal("BUILD.csx declared other steps after tazel-plugin-host started again, so its steps do not run", error.Message);
    }

    [Fact]
    public async Task AfterThreeRestartsNoMorePluginWorkRuns()
    {
        var (session, workers) = Session([], Dies(9));
        await using var owned = session;
        var run = await DeclareStepAsync(session);
        for (var i = 0; i <= PluginHostSession.MaxRestarts; i++)
        {
            await Assert.ThrowsAsync<PluginException>(() => run(Cancel));
        }

        var stopped = await Assert.ThrowsAsync<PluginHostException>(() => run(Cancel));
        Assert.StartsWith("tazel-plugin-host died 4 times, so no more of this module's plugin work runs: tazel-plugin-host ended with 9",
            stopped.Message, StringComparison.Ordinal);
        var again = await Assert.ThrowsAsync<PluginHostException>(
            () => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], Debug, null, Cancel));
        Assert.Equal(stopped.Message, again.Message);
        Assert.Equal(1 + PluginHostSession.MaxRestarts, workers.Count);

        await session.DisposeAsync();
        var closed = await Assert.ThrowsAsync<PluginHostException>(() => run(Cancel));
        Assert.Equal(stopped.Message, closed.Message);
    }

    [Fact]
    public async Task AStepEndsAsTheWorkerSays()
    {
        var next = new Queue<Func<ScriptedWorker, uint, Task>>(
        [
            (worker, id) => DoneAsync(worker, id, StepOutcome.Reported, "greeting.txt is empty"),
            (worker, id) => DoneAsync(worker, id, StepOutcome.Threw, "NullReferenceException"),
            (worker, id) => DoneAsync(worker, id, StepOutcome.Canceled),
            (worker, id) => FailAsync(worker, id, FailureKind.Refused, "no step has the handle 1"),
        ]);
        var (session, _) = Session([], async (worker, message) =>
        {
            if (message.Kind == PluginHostMessageKind.Evaluate)
            {
                await DeclareAsync(worker, message.Id, StepTarget("gen", 1));
            }
            else
            {
                await next.Dequeue()(worker, message.Id);
            }
        });
        await using var owned = session;
        var run = await DeclareStepAsync(session);

        Assert.Equal("greeting.txt is empty", (await Assert.ThrowsAsync<PluginException>(() => run(Cancel))).Message);
        Assert.Equal("//:gen: the step threw NullReferenceException", (await Assert.ThrowsAsync<PluginException>(() => run(Cancel))).Message);
        await Assert.ThrowsAsync<OperationCanceledException>(() => run(Cancel));
        Assert.Equal("tazel-plugin-host refused to run //:gen: no step has the handle 1",
            (await Assert.ThrowsAsync<PluginException>(() => run(Cancel))).Message);
    }

    public static TheoryData<string> BadDeclarations => new()
    {
        "twice", "no handle", "settings", "toolchain family", "definition",
    };

    [Theory]
    [MemberData(nameof(BadDeclarations))]
    public async Task ADeclarationTheWorkerMayNotMakeIsRefused(string what)
    {
        var (reply, message) = what switch
        {
            "twice" => (new EvaluatedReply([StepTarget("gen", 1), StepTarget("gen", 2)], [], []),
                "BUILD.csx: tazel-plugin-host declared the step gen twice"),
            "no handle" => (new EvaluatedReply([StepTarget("gen", 0)], [], []),
                "BUILD.csx: tazel-plugin-host declared gen with a step handle that does not fit it"),
            "settings" => (new EvaluatedReply([new DeclaredTarget((int)Family.CC, (int)TargetKind.Executable, "app", 1, 0, [9, 9, 9])], [], []),
                "BUILD.csx: tazel-plugin-host sent a CCExecutableSettings Tazel does not take: "),
            "definition" => (new EvaluatedReply([], [], [],
                    [new DeclaredDefinition("board", 1, DslValueCodec.Encode(TargetConstraint.FromLabel("//:x"), typeof(object)))]),
                "BUILD.csx: tazel-plugin-host declared board as a LabeledConstraint"),
            _ => (new EvaluatedReply([], [new DeclaredToolchain((int)Family.Plugin, "tools", 1, [])], []),
                "BUILD.csx: tazel-plugin-host declared a toolchain of the family "),
        };
        var (session, _) = Session([], (worker, request) =>
            worker.SendAsync(PluginHostMessageKind.Evaluated, request.Id, PluginHostProtocol.Encode(reply)));
        await using var owned = session;
        await session.StartAsync(_ => { }, Cancel);

        var error = await Assert.ThrowsAsync<PluginHostException>(
            () => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], Debug, null, Cancel));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, int, string[], string[]?, int?, int?, string> BadSettings => new()
    {
        { "other:x", (int)BuildSettingKind.Bool, ["true"], null, null, null, "'other:x', which Tazel does not take" },
        { "//other:x", (int)BuildSettingKind.Bool, ["true"], null, null, null, "'//other:x', which Tazel does not take" },
        { "@dep//:x", (int)BuildSettingKind.Bool, ["true"], null, null, null, "'@dep//:x', which Tazel does not take" },
        { "x", (int)BuildSettingKind.Bool, ["maybe"], null, null, null, "'x', which Tazel does not take" },
        { "x", (int)BuildSettingKind.Int, ["many"], null, null, null, "'x', which Tazel does not take" },
        { "x", (int)BuildSettingKind.IntList, ["1", "two"], null, null, null, "'x', which Tazel does not take" },
        { "x", (int)BuildSettingKind.String, ["a", "b"], null, null, null, "'x', which Tazel does not take" },
        { "x", (int)BuildSettingKind.Bool, ["true"], ["true"], null, null, "'x', which Tazel does not take" },
        { "x", (int)BuildSettingKind.String, ["a"], null, 1, null, "'x', which Tazel does not take" },
        { "x", (int)BuildSettingKind.String, ["a"], null, null, 1, "'x', which Tazel does not take" },
        { "x", (int)BuildSettingKind.String, ["c"], ["a", "b"], null, null, "Tazel does not take: BUILD.csx:3: " },
        { "x", (int)BuildSettingKind.String, ["a"], [], null, null, "Tazel does not take: BUILD.csx:3: " },
        { "x", (int)BuildSettingKind.Int, ["9"], null, 0, 3, "Tazel does not take: BUILD.csx:3: " },
    };

    [Theory]
    [MemberData(nameof(BadSettings))]
    public async Task ABuildSettingTheWorkerMayNotDeclareIsRefused(
        string name, int kind, string[] value, string[]? allowed, int? min, int? max, string why)
    {
        var declared = new DeclaredSetting(name, 3, (BuildSettingKind)kind, value, allowed, min, max);
        var build = new BuildContext(BuildMode.Debug, Platform.LinuxAmd64, new BuildSettingsRegistry());

        var error = await Assert.ThrowsAsync<PluginHostException>(() => RunBuildWithAsync(build, declared));

        Assert.StartsWith("BUILD.csx: tazel-plugin-host declared ", error.Message, StringComparison.Ordinal);
        Assert.Contains(why, error.Message, StringComparison.Ordinal);
        Assert.Empty(build.SettingsRegistry.Declared);
    }

    [Fact]
    public async Task ABuildSettingOfNoKindOrDeclaredTwiceByTheWorkerIsRefused()
    {
        var build = new BuildContext(BuildMode.Debug, Platform.LinuxAmd64, new BuildSettingsRegistry());
        var none = new DeclaredSetting("x", 1, (BuildSettingKind)99, ["true"], null, null, null);
        var broken = await Assert.ThrowsAsync<PluginHostException>(() => RunBuildWithAsync(build, none));
        Assert.Equal("BUILD.csx: tazel-plugin-host answered with a broken message: a build setting has the kind 99", broken.Message);

        var flag = new DeclaredSetting("x", 1, BuildSettingKind.Bool, ["true"], null, null, null);
        var twice = await Assert.ThrowsAsync<PluginHostException>(() => RunBuildWithAsync(build, flag, flag with { Line = 2 }));
        Assert.Contains("BUILD.csx:2: ", twice.Message, StringComparison.Ordinal);
        Assert.Contains("(first at BUILD.csx:1)", twice.Message, StringComparison.Ordinal);
    }

    // The value is worked out from Tazel's command line: the worker only says what the file declared.
    [Fact]
    public async Task ABuildSettingTheWorkerDeclaresTakesItsValueFromTazelsCommandLine()
    {
        var build = new BuildContext(BuildMode.Debug, Platform.LinuxAmd64,
            new BuildSettingsRegistry([new("//:level", "3", false, "--//:level=3")]));

        await RunBuildWithAsync(build, new DeclaredSetting("level", 1, BuildSettingKind.Int, ["1"], null, 0, 3));

        Assert.Equal(3, build.SettingsRegistry.Declared["//:level"].EffectiveValue);

        var outside = new BuildContext(BuildMode.Debug, Platform.LinuxAmd64,
            new BuildSettingsRegistry([new("//:level", "9", false, "--//:level=9")]));
        var refused = await Assert.ThrowsAsync<BuildSettingCliException>(
            () => RunBuildWithAsync(outside, new DeclaredSetting("level", 1, BuildSettingKind.Int, ["1"], null, 0, 3)));
        Assert.Contains("--//:level=9", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACommandLineTheWorkerRefusesIsACommandLineError()
    {
        var (session, _) = Session([], (worker, request) =>
            FailAsync(worker, request.Id, FailureKind.CommandLine, "'--//:x=2' for setting //:x"));
        await using var owned = session;
        await session.StartAsync(_ => { }, Cancel);

        var error = await Assert.ThrowsAsync<BuildSettingCliException>(
            () => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], Debug, null, Cancel));
        Assert.Equal("'--//:x=2' for setting //:x", error.Message);
    }

    private static async Task RunBuildWithAsync(BuildContext build, params DeclaredSetting[] settings)
    {
        var (session, _) = Session([], (worker, request) => worker.SendAsync(PluginHostMessageKind.Evaluated, request.Id,
            PluginHostProtocol.Encode(new EvaluatedReply([], [], [], Settings: settings))));
        await using var owned = session;
        await session.StartAsync(_ => { }, Cancel);
        await session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], build, null, Cancel);
    }

    [Fact]
    public async Task ABrokenAnswerEndsTheWorkerAndTheNextFileGetsANewOne()
    {
        var (session, workers) = Session([],
            (worker, request) => worker.SendAsync(PluginHostMessageKind.Evaluated, request.Id, [1, 2]),
            (worker, request) => DeclareAsync(worker, request.Id));
        await using var owned = session;
        await session.StartAsync(_ => { }, Cancel);

        var error = await Assert.ThrowsAsync<PluginHostException>(
            () => session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], Debug, null, Cancel));
        Assert.StartsWith("BUILD.csx: tazel-plugin-host answered with a broken message: ", error.Message, StringComparison.Ordinal);

        await session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], Debug, null, Cancel);
        Assert.Equal(2, workers.Count);
    }

    private static Func<ScriptedWorker, PluginHostMessage, Task> Plugins(
        Func<ScriptedWorker, uint, Task>? load = null, Func<ScriptedWorker, uint, Task>? apply = null) => async (worker, message) =>
        {
            if (message.Kind == PluginHostMessageKind.LoadPlugin)
            {
                await (load?.Invoke(worker, message.Id) ?? worker.SendAsync(PluginHostMessageKind.Loaded, message.Id, []));
            }
            else if (message.Kind == PluginHostMessageKind.ApplyPlugin)
            {
                await (apply?.Invoke(worker, message.Id) ?? Applied("Greeter")(worker, message.Id));
            }
            else
            {
                await DeclareAsync(worker, message.Id, StepTarget("gen", 1));
            }
        };

    private static Func<ScriptedWorker, uint, Task> Applied(params string[] imports) => (worker, id) =>
        worker.SendAsync(PluginHostMessageKind.Applied, id, PluginHostProtocol.Encode(new AppliedReply(imports)));

    [Fact]
    public async Task APluginThatCannotBeLoadedOrAppliedStopsTheProjectWithItsArchiveNamed()
    {
        async Task<Exception> StartAsync(Func<ScriptedWorker, PluginHostMessage, Task> script)
        {
            var (session, _) = Session([Plugin()], script);
            await using var owned = session;
            return (await Record.ExceptionAsync(() => session.StartAsync(_ => { }, Cancel)))!;
        }

        var load = await StartAsync(Plugins(load: (worker, id) => FailAsync(worker, id, FailureKind.Reported, "greeter.dll is not there")));
        Assert.Equal($"{Shown}: greeter.dll is not there", Assert.IsType<ProjectException>(load).Message);

        var threw = await StartAsync(Plugins(apply: (worker, id) => FailAsync(worker, id, FailureKind.Threw, "DivideByZeroException")));
        Assert.Equal($"{Shown}: the plugin failed when it was applied: DivideByZeroException", Assert.IsType<ProjectException>(threw).Message);

        var refused = await StartAsync(Plugins(apply: (worker, id) => FailAsync(worker, id, FailureKind.Refused, "apply it once")));
        Assert.Equal($"{Shown}: apply it once", Assert.IsType<ProjectException>(refused).Message);

        foreach (var name in new[] { "", "Greeter..Rules", "Greeter;using System" })
        {
            var import = await StartAsync(Plugins(apply: Applied(name)));
            Assert.Equal($"{Shown}: '{name}' is not a namespace", Assert.IsType<PluginHostException>(import).Message);
        }
    }

    [Fact]
    public async Task WhatAPluginSaysWhileItIsAppliedCarriesItsIdAndEachImportIsTakenOnce()
    {
        var said = new List<string>();
        var (session, _) = Session([Plugin()], Plugins(apply: async (worker, id) =>
        {
            await worker.SendAsync(PluginHostMessageKind.Status, id, PluginHostProtocol.EncodeText("looking for greetings"));
            await Applied("Greeter", "Greeter.Rules", "Greeter")(worker, id);
        }));
        await using var owned = session;

        await session.StartAsync(said.Add, Cancel);

        Assert.Equal(["com.example.greeter: looking for greetings"], said);
        Assert.Equal(["Greeter", "Greeter.Rules"], session.Imports);
        Assert.Equal("scripted", session.WorkerVersion);
        Assert.False(session.MayRunPrograms);
        Assert.Contains($"com.example.greeter@0.1.0#{new string('a', 64)}", session.Identity, StringComparison.Ordinal);
        Assert.EndsWith("greeter.dll", Assert.Single(session.References), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APluginThatAsksForOtherImportsAfterARestartStopsTheBuild()
    {
        var (session, _) = Session([Plugin()],
            async (worker, message) =>
            {
                if (message.Kind == PluginHostMessageKind.RunStep)
                {
                    worker.Exit(1);
                }
                else
                {
                    await Plugins()(worker, message);
                }
            },
            Plugins(apply: Applied("Other")));
        await using var owned = session;
        var run = await DeclareStepAsync(session);
        await Assert.ThrowsAsync<PluginException>(() => run(Cancel));

        var error = await Assert.ThrowsAsync<PluginHostException>(() => run(Cancel));
        Assert.Equal("the plugins asked for other imports after tazel-plugin-host started again", error.Message);
    }

    private sealed class Values : IEnvironmentValues
    {
        public string? Get(string name) => name switch
        {
            "SET" => "yes",
            "UNSET" => null,
            _ => throw new DslException($"tazel_envs.txt does not name {name}"),
        };
    }

    [Fact]
    public async Task AProjectFileGetsTheValuesOfItsEnvironmentFileAndWhyItGetsNone()
    {
        var replies = new List<EnvironmentValueReply>();
        var (session, _) = Session([], async (worker, request) =>
        {
            uint question = 0;
            foreach (var name in new[] { "SET", "UNSET", "HOME" })
            {
                await worker.SendAsync(PluginHostMessageKind.GetEnvironmentValue, PluginHostProtocol.WorkerRequest | ++question,
                    PluginHostProtocol.Encode(new EnvironmentValueRequest(request.Id, name)));
                var answer = await worker.ReceiveAsync();
                replies.Add(PluginHostProtocol.DecodeEnvironmentValueReply(answer.Body));
            }

            await DeclareAsync(worker, request.Id);
        });
        await using var owned = session;
        await session.StartAsync(_ => { }, Cancel);

        await session.RunBuildAsync("BUILD.csx", new DeclarationScope("", "BUILD.csx"), [], Debug, new Values(), Cancel);

        Assert.Equal(
        [
            new EnvironmentValueReply("yes", null),
            new EnvironmentValueReply(null, null),
            new EnvironmentValueReply(null, "tazel_envs.txt does not name HOME"),
        ], replies);
    }

    private static async Task<(PluginHostConnection Connection, ScriptedWorker Worker)> ConnectAsync(
        Func<ScriptedWorker, PluginHostMessage, Task> script)
    {
        var worker = new ScriptedWorker(script);
        return (await PluginHostConnection.OpenAsync(worker, PluginHostSession.PluginApiVersion, Cancel), worker);
    }

    [Theory]
    [InlineData("unknown id", "the worker sent Evaluated for 999, which is not a running request")]
    [InlineData("wrong kind", "the worker answered Evaluate with Loaded")]
    [InlineData("question of another kind", "the worker asked RunProgram for 1, which is not a running RunStep")]
    [InlineData("no question", "the worker sent Loaded as a question")]
    [InlineData("status", "the worker answered Evaluate with Status")]
    public async Task AMessageThatDoesNotFitEndsTheConnection(string what, string why)
    {
        var (connection, _) = await ConnectAsync((worker, request) => what switch
        {
            "unknown id" => worker.SendAsync(PluginHostMessageKind.Evaluated, 999, []),
            "wrong kind" => worker.SendAsync(PluginHostMessageKind.Loaded, request.Id, []),
            "question of another kind" => worker.SendAsync(PluginHostMessageKind.RunProgram, PluginHostProtocol.WorkerRequest | 1,
                PluginHostProtocol.Encode(new ProgramRequest(request.Id, "sh", [], null))),
            "no question" => worker.SendAsync(PluginHostMessageKind.Loaded, PluginHostProtocol.WorkerRequest | 1, []),
            _ => worker.SendAsync(PluginHostMessageKind.Status, request.Id, PluginHostProtocol.EncodeText("hello")),
        });
        await using var owned = connection;

        var error = await Assert.ThrowsAsync<PluginHostException>(() => connection.RequestAsync(
            PluginHostMessageKind.Evaluate, [], PluginHostMessageKind.Evaluated, PluginHostObserver.None, null, Cancel));

        Assert.Equal($"tazel-plugin-host broke the protocol: {why}", error.Message);
        Assert.Equal(error.Message, connection.Broken);
        await connection.Completion;
    }

    [Fact]
    public async Task ACanceledRequestIsCanceledInTheWorkerAndEndsAsCanceled()
    {
        using var running = new CancellationTokenSource();
        var kinds = new List<PluginHostMessageKind>();
        var (connection, _) = await ConnectAsync(async (worker, message) =>
        {
            kinds.Add(message.Kind);
            if (message.Kind == PluginHostMessageKind.Cancel)
            {
                await FailAsync(worker, message.Id, FailureKind.Canceled, "stopped");
            }
            else
            {
                await running.CancelAsync();
            }
        });
        await using var owned = connection;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.RequestAsync(
            PluginHostMessageKind.Evaluate, [], PluginHostMessageKind.Evaluated, PluginHostObserver.None, null, running.Token));

        Assert.Equal([PluginHostMessageKind.Evaluate, PluginHostMessageKind.Cancel], kinds);
        Assert.Null(connection.Broken);
    }

    [Fact]
    public async Task AWorkerThatDiesOnACanceledRequestLeavesItCanceled()
    {
        using var running = new CancellationTokenSource();
        var (connection, _) = await ConnectAsync(async (worker, message) =>
        {
            if (message.Kind == PluginHostMessageKind.Cancel)
            {
                worker.Exit(1);
            }
            else
            {
                await running.CancelAsync();
            }
        });
        await using var owned = connection;

        await Assert.ThrowsAsync<OperationCanceledException>(() => connection.RequestAsync(
            PluginHostMessageKind.Evaluate, [], PluginHostMessageKind.Evaluated, PluginHostObserver.None, null, running.Token));
        Assert.NotNull(connection.Broken);
    }

    [Fact]
    public async Task AWorkerThatClosesItsOutputAndStaysIsStopped()
    {
        var (connection, scripted) = await ConnectAsync((worker, _) =>
        {
            worker.CloseOutput();
            return Task.CompletedTask;
        });
        await using var owned = connection;

        // The connection waits five seconds for the worker to end before it stops it.
        var error = await Assert.ThrowsAsync<PluginHostException>(() => connection.RequestAsync(
            PluginHostMessageKind.Evaluate, [], PluginHostMessageKind.Evaluated, PluginHostObserver.None, null, Cancel));

        Assert.Equal("tazel-plugin-host closed its output and did not end", error.Message);
        Assert.Equal(137, await scripted.Exited);
    }

    [Fact]
    public async Task AWorkerIsNotTrustedWithMoreThanItAsked()
    {
        var other = Plugin() with { Manifest = Plugin().Manifest with { Name = "other" }, Shown = "other.tar.xz" };
        var observer = new PluginHostSession.StepObserver(new Step(), mayRunPrograms: false, [Plugin(), other]);

        var refused = await observer.RunProgramAsync(new ProgramRequest(1, "curl", [], null), Cancel);
        Assert.Equal(-1, refused.ExitCode);
        Assert.Equal(
            "//:gen asked to run curl, and com.example.greeter, com.example.other are not trusted to run programs; " +
            $"if you trust them to: tazel plugins trust --allow-programs {Shown} other.tar.xz", refused.Refusal);
        Assert.Null((await observer.FindProgramAsync(new FindProgramRequest(1, "curl"), Cancel)).Path);
    }
}
