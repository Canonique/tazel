// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Canonique.Tazel.PluginApi.Steps;
using Canonique.Tazel.PluginHost;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class TazelSharedProtocolBranchCoverageTests
{
    [Fact]
    public async Task TazelPluginHostProtocolCoversAllFramingAndPayloadBranches()
    {
        var ct = TestContext.Current.CancellationToken;

        // WriteAsync payload over MaxPayload - 4
        var huge = new byte[PluginHostProtocol.MaxPayload];
        await Assert.ThrowsAsync<PluginHostProtocolException>(
            () => PluginHostProtocol.WriteAsync(Stream.Null, PluginHostMessageKind.Hello, 0, huge, ct));

        // ReadAsync errors: length < 4, length > MaxPayload, unknown kind, truncated header, 0-byte body EOF, partial body EOF
        await AssertReadThrowsAsync([1, 2, 0, 0, 0], ct);
        await AssertReadThrowsAsync([1, 0, 0, 0, 2], ct);
        await AssertReadThrowsAsync([255, 4, 0, 0, 0], ct);
        await AssertReadThrowsAsync([1, 2], ct);
        await AssertReadThrowsAsync([1, 8, 0, 0, 0], ct);
        await AssertReadThrowsAsync([1, 8, 0, 0, 0, 1, 2], ct);

        // LoadPlugin, Evaluate, Evaluated, RunStep, StepDone, Failed, DecodeEmpty
        var load = PluginHostProtocol.DecodeLoadPlugin(PluginHostProtocol.Encode(
            new LoadPluginRequest("id", "g", "n", "1.0", "/d", "a.dll", [new PluginFile("a.dll", "00")])));
        Assert.Single(load.Files);

        var eval = PluginHostProtocol.DecodeEvaluate(PluginHostProtocol.Encode(
            new EvaluateRequest(ScriptKind.Build, "s", "", [], "linux-amd64", 0, [], null)));
        Assert.Equal(ScriptKind.Build, eval.Kind);
        var badKind = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(badKind, 99);
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeEvaluate(badKind));

        var reply = PluginHostProtocol.DecodeEvaluated(PluginHostProtocol.Encode(new EvaluatedReply(
            [new DeclaredTarget(0, 0, "t", 1, 0, [1])],
            [new DeclaredToolchain(0, "tc", 2, [2])],
            [])));
        Assert.Single(reply.Targets);
        Assert.Single(reply.Toolchains);

        var step = PluginHostProtocol.DecodeRunStep(PluginHostProtocol.Encode(new RunStepRequest(
            1, "//a:b", "/m", "/p", "/o", ["in"], new Dictionary<string, string> { ["k"] = "v" }, "linux-amd64", 0, null)));
        Assert.Equal("v", step.Dependencies["k"]);

        Assert.Equal(StepOutcome.Succeeded, PluginHostProtocol.DecodeStepDone(PluginHostProtocol.Encode(new StepDoneReply(StepOutcome.Succeeded, ""))).Outcome);
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeStepDone(PluginHostProtocol.Encode(new StepDoneReply((StepOutcome)(-1), ""))));
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeStepDone(PluginHostProtocol.Encode(new StepDoneReply((StepOutcome)99, ""))));

        Assert.Equal(FailureKind.Reported, PluginHostProtocol.DecodeFailed(PluginHostProtocol.Encode(new FailedReply(FailureKind.Reported, "m"))).Kind);
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeFailed(PluginHostProtocol.Encode(new FailedReply((FailureKind)(-1), "m"))));
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeFailed(PluginHostProtocol.Encode(new FailedReply((FailureKind)99, "m"))));

        PluginHostProtocol.DecodeEmpty([]);
        Assert.Throws<PluginHostProtocolException>(() => PluginHostProtocol.DecodeEmpty([1]));

        // PayloadReader / PayloadWriter edge cases
        Assert.Throws<ArgumentNullException>(() => new PluginHostProtocol.PayloadReader(null!));
        var w = new PluginHostProtocol.PayloadWriter();
        w.OptionalString(null);
        w.OptionalString("hi");
        w.Byte(2);
        var r = new PluginHostProtocol.PayloadReader(w.ToArray());
        Assert.Null(r.OptionalString());
        Assert.Equal("hi", r.OptionalString());
        Assert.Throws<PluginHostProtocolException>(() => r.OptionalString());

        var wDup = new PluginHostProtocol.PayloadWriter();
        wDup.Int(2);
        wDup.String("dup");
        wDup.String("1");
        wDup.String("dup");
        wDup.String("2");
        Assert.Throws<PluginHostProtocolException>(() => new PluginHostProtocol.PayloadReader(wDup.ToArray()).Map());

        var wNeg = new PluginHostProtocol.PayloadWriter();
        wNeg.Int(-1);
        Assert.Throws<PluginHostProtocolException>(() => new PluginHostProtocol.PayloadReader(wNeg.ToArray()).Count(1));

        var wHuge = new PluginHostProtocol.PayloadWriter();
        wHuge.Int(100);
        Assert.Throws<PluginHostProtocolException>(() => new PluginHostProtocol.PayloadReader(wHuge.ToArray()).Count(4));

        var wTrail = new PluginHostProtocol.PayloadWriter();
        wTrail.Byte(1);
        Assert.Throws<PluginHostProtocolException>(() => new PluginHostProtocol.PayloadReader(wTrail.ToArray()).End());
        Assert.Throws<PluginHostProtocolException>(() => new PluginHostProtocol.PayloadReader([1, 2]).Int());
    }

    [Fact]
    public void TazelDslValueCodecCoversAllTypesTagsAndErrorBranches()
    {
        Assert.Null(DslValueCodec.Decode(DslValueCodec.Encode(null, typeof(string)), typeof(string)));
        Assert.Equal("hi", DslValueCodec.Decode(DslValueCodec.Encode("hi", typeof(string)), typeof(string)));
        Assert.Equal("obj", DslValueCodec.Decode(DslValueCodec.Encode("obj", typeof(object)), typeof(object)));
        Assert.Equal(true, DslValueCodec.Decode(DslValueCodec.Encode(true, typeof(bool)), typeof(bool)));
        Assert.Equal(false, DslValueCodec.Decode(DslValueCodec.Encode(false, typeof(bool)), typeof(bool)));
        Assert.Equal(42, DslValueCodec.Decode(DslValueCodec.Encode(42, typeof(int)), typeof(int)));
        Assert.Equal(42, DslValueCodec.Decode(DslValueCodec.Encode(42, typeof(int?)), typeof(int?)));
        Assert.Equal(123L, DslValueCodec.Decode(DslValueCodec.Encode(123L, typeof(long)), typeof(long)));
        Assert.Equal(3.5, DslValueCodec.Decode(DslValueCodec.Encode(3.5, typeof(double)), typeof(double)));
        Assert.Equal(BuildMode.Release, DslValueCodec.Decode(DslValueCodec.Encode(BuildMode.Release, typeof(BuildMode)), typeof(BuildMode)));
        Assert.Equal(new Version(1, 2, 3), DslValueCodec.Decode(DslValueCodec.Encode(new Version(1, 2, 3), typeof(Version)), typeof(Version)));
        Assert.Equal(new Uri("https://example.com/"), DslValueCodec.Decode(DslValueCodec.Encode(new Uri("https://example.com/"), typeof(Uri)), typeof(Uri)));
        Assert.Equal(new Uri("http://127.0.0.1:8080/"), DslValueCodec.Decode(DslValueCodec.Encode(new Uri("http://127.0.0.1:8080/"), typeof(Uri)), typeof(Uri)));
        Assert.Equal(TimeSpan.FromSeconds(5), DslValueCodec.Decode(DslValueCodec.Encode(TimeSpan.FromSeconds(5), typeof(TimeSpan)), typeof(TimeSpan)));

        var map = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" };
        var decMap = Assert.IsAssignableFrom<IDictionary<string, string>>(
            DslValueCodec.Decode(DslValueCodec.Encode(map, typeof(Dictionary<string, string>)), typeof(IReadOnlyDictionary<string, string>)));
        Assert.Equal("1", decMap["a"]);
        Assert.NotNull(DslValueCodec.Decode(DslValueCodec.Encode(map, typeof(IDictionary<string, string>)), typeof(IDictionary<string, string>)));

        var arr = new[] { "x", "y" };
        Assert.Equal(arr, DslValueCodec.Decode(DslValueCodec.Encode(arr, typeof(string[])), typeof(string[])));
        var decList = Assert.IsType<List<string>>(DslValueCodec.Decode(DslValueCodec.Encode(new List<string> { "x" }, typeof(List<string>)), typeof(List<string>)));
        Assert.Equal(["x"], decList);
        Assert.NotNull(DslValueCodec.Decode(DslValueCodec.Encode(arr, typeof(IReadOnlyList<string>)), typeof(IList<string>)));
        Assert.NotNull(DslValueCodec.Decode(DslValueCodec.Encode(arr, typeof(IEnumerable<string>)), typeof(IReadOnlyCollection<string>)));
        Assert.NotNull(DslValueCodec.Decode(DslValueCodec.Encode(arr, typeof(ICollection<string>)), typeof(ICollection<string>)));

        Assert.Throws<NotSupportedException>(() => DslValueCodec.Encode(new Dictionary<int, string> { [1] = "a" }, typeof(Dictionary<int, string>)));
        Assert.Throws<NotSupportedException>(() => DslValueCodec.Encode(new int[1, 1], typeof(int[,])));
        Assert.Throws<NotSupportedException>(() => DslValueCodec.Encode(DateTime.UtcNow, typeof(DateTime)));
        Assert.Throws<NotSupportedException>(() => DslValueCodec.Encode(new Dictionary<string, string?> { ["k"] = null }, typeof(Dictionary<string, string?>)));
        Assert.Throws<NotSupportedException>(() => DslValueCodec.Encode(new BuildContext(BuildMode.Debug, Platform.LinuxAmd64), typeof(object)));

        var tf = new ToolchainFetch(ToolchainKind.Zig, "0.15.2");
        Assert.Equal(tf, DslValueCodec.Decode(DslValueCodec.Encode(tf, typeof(ToolchainFetch)), typeof(ToolchainFetch)));

        var step = new StepSettings { Inputs = [], Outputs = [] };
        var stepBytes = DslValueCodec.Encode(step, typeof(StepSettings));
        Func<IStepContext, CancellationToken, Task> stubRun = (_, _) => Task.CompletedTask;
        var decStep = Assert.IsType<StepSettings>(DslValueCodec.Decode(stepBytes, typeof(StepSettings), (_, _) => stubRun));
        Assert.Same(stubRun, decStep.Run);
        Assert.NotNull(DslValueCodec.Decode(stepBytes, typeof(StepSettings), (_, _) => null));

        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode([0], typeof(int)));
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode([2, 2], typeof(bool)));
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode([250], typeof(string)));

        var wBadEnum = new PluginHostProtocol.PayloadWriter();
        wBadEnum.Byte(6);
        wBadEnum.Long(999);
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wBadEnum.ToArray(), typeof(BuildMode)));

        var wBadVer = new PluginHostProtocol.PayloadWriter();
        wBadVer.Byte(7);
        wBadVer.String("not-a-ver");
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wBadVer.ToArray(), typeof(Version)));

        foreach (var badUrl in new[] { "not-a-uri", "http://example.com/", "ftp://127.0.0.1/" })
        {
            var wBadUri = new PluginHostProtocol.PayloadWriter();
            wBadUri.Byte(8);
            wBadUri.String(badUrl);
            Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wBadUri.ToArray(), typeof(Uri)));
        }

        var wDupMap = new PluginHostProtocol.PayloadWriter();
        wDupMap.Byte(10);
        wDupMap.Int(2);
        wDupMap.String("k");
        wDupMap.Byte(1);
        wDupMap.String("1");
        wDupMap.String("k");
        wDupMap.Byte(1);
        wDupMap.String("2");
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wDupMap.ToArray(), typeof(Dictionary<string, string>)));

        var wUnkType = new PluginHostProtocol.PayloadWriter();
        wUnkType.Byte(12);
        wUnkType.String("No.Such.Type");
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wUnkType.ToArray(), typeof(object)));

        var wWrongCnt = new PluginHostProtocol.PayloadWriter();
        wWrongCnt.Byte(12);
        wWrongCnt.String(typeof(ToolchainFetch).FullName!);
        wWrongCnt.Int(0);
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wWrongCnt.ToArray(), typeof(ToolchainFetch)));

        var wUnkMem = new PluginHostProtocol.PayloadWriter();
        wUnkMem.Byte(12);
        wUnkMem.String(typeof(ToolchainFetch).FullName!);
        wUnkMem.Int(2);
        wUnkMem.String("NoSuchMember");
        wUnkMem.Byte(0);
        wUnkMem.String("Version");
        wUnkMem.Byte(1);
        wUnkMem.String("1");
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wUnkMem.ToArray(), typeof(ToolchainFetch)));

        var wDupMem = new PluginHostProtocol.PayloadWriter();
        wDupMem.Byte(12);
        wDupMem.String(typeof(ToolchainFetch).FullName!);
        wDupMem.Int(2);
        wDupMem.String("Version");
        wDupMem.Byte(1);
        wDupMem.String("1");
        wDupMem.String("Version");
        wDupMem.Byte(1);
        wDupMem.String("2");
        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wDupMem.ToArray(), typeof(ToolchainFetch)));

        // MaxValues exceeded on Encode & Decode
        var bigArr = new int[DslValueCodec.MaxValues + 5];
        Assert.Throws<NotSupportedException>(() => DslValueCodec.Encode(bigArr, typeof(int[])));

        var wBig = new PluginHostProtocol.PayloadWriter();
        wBig.Byte(11);
        wBig.Int(DslValueCodec.MaxValues + 5);
        for (var i = 0; i < DslValueCodec.MaxValues + 5; i++)
        {
            wBig.Byte(3);
            wBig.Int(0);
        }

        Assert.Throws<PluginHostProtocolException>(() => DslValueCodec.Decode(wBig.ToArray(), typeof(int[])));
    }

    private static async Task AssertReadThrowsAsync(byte[] bytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(bytes);
        await Assert.ThrowsAsync<PluginHostProtocolException>(() => PluginHostProtocol.ReadAsync(ms, ct));
    }
}
