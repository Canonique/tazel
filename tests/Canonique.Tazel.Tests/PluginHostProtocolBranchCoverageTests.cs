// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias pluginhost;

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
using Xunit;
using PhCodec = pluginhost::Canonique.Tazel.PluginHost.DslValueCodec;
using PhDeclaredTarget = pluginhost::Canonique.Tazel.PluginHost.DeclaredTarget;
using PhDeclaredToolchain = pluginhost::Canonique.Tazel.PluginHost.DeclaredToolchain;
using PhEvaluateRequest = pluginhost::Canonique.Tazel.PluginHost.EvaluateRequest;
using PhEvaluatedReply = pluginhost::Canonique.Tazel.PluginHost.EvaluatedReply;
using PhFailedReply = pluginhost::Canonique.Tazel.PluginHost.FailedReply;
using PhFailureKind = pluginhost::Canonique.Tazel.PluginHost.FailureKind;
using PhKind = pluginhost::Canonique.Tazel.PluginHost.PluginHostMessageKind;
using PhLoadFile = pluginhost::Canonique.Tazel.PluginHost.PluginFile;
using PhLoadReq = pluginhost::Canonique.Tazel.PluginHost.LoadPluginRequest;
using PhProto = pluginhost::Canonique.Tazel.PluginHost.PluginHostProtocol;
using PhProtoEx = pluginhost::Canonique.Tazel.PluginHost.PluginHostProtocolException;
using PhRunStep = pluginhost::Canonique.Tazel.PluginHost.RunStepRequest;
using PhScriptKind = pluginhost::Canonique.Tazel.PluginHost.ScriptKind;
using PhStepDone = pluginhost::Canonique.Tazel.PluginHost.StepDoneReply;
using PhStepOutcome = pluginhost::Canonique.Tazel.PluginHost.StepOutcome;

namespace Canonique.Tazel.Tests;

public sealed class PluginHostProtocolBranchCoverageTests
{
    [Fact]
    public async Task PluginHostProtocolCoversFramingEncodingAndDecodingErrors()
    {
        var ct = TestContext.Current.CancellationToken;

        // WriteAsync payload over MaxPayload - 4
        var huge = new byte[PhProto.MaxPayload];
        await Assert.ThrowsAsync<PhProtoEx>(() => PhProto.WriteAsync(Stream.Null, PhKind.Hello, 0, huge, ct));

        // ReadAsync: length < 4, length > MaxPayload, unknown kind, truncated header, truncated body, 0-byte body EOF
        await AssertReadThrowsAsync([1, 2, 0, 0, 0], ct);
        await AssertReadThrowsAsync([1, 0, 0, 0, 2], ct);
        await AssertReadThrowsAsync([255, 4, 0, 0, 0], ct);
        await AssertReadThrowsAsync([1, 2], ct);
        await AssertReadThrowsAsync([1, 8, 0, 0, 0], ct);
        await AssertReadThrowsAsync([1, 8, 0, 0, 0, 1, 2], ct);

        // LoadPlugin with files
        var loadBytes = PhProto.Encode(new PhLoadReq("id", "g", "n", "1.0", "/d", "a.dll", [new PhLoadFile("a.dll", "00")]));
        var loadDecoded = PhProto.DecodeLoadPlugin(loadBytes);
        Assert.Single(loadDecoded.Files);

        // Evaluate with null settings and invalid ScriptKind
        var evalBytes = PhProto.Encode(new PhEvaluateRequest(PhScriptKind.Build, "s", "", [], "linux-amd64", 0, [], null));
        Assert.Equal(PhScriptKind.Build, PhProto.DecodeEvaluate(evalBytes).Kind);
        var badKind = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(badKind, 99);
        Assert.Throws<PhProtoEx>(() => PhProto.DecodeEvaluate(badKind));

        // Evaluated with targets & toolchains
        var evalReply = PhProto.DecodeEvaluated(PhProto.Encode(new PhEvaluatedReply(
            [new PhDeclaredTarget(0, 0, "t", 1, 0, [1])],
            [new PhDeclaredToolchain(0, "tc", 2, [2])],
            [])));
        Assert.Single(evalReply.Targets);
        Assert.Single(evalReply.Toolchains);

        // RunStep with null settings and non-empty Dependencies map
        var stepReq = PhProto.DecodeRunStep(PhProto.Encode(new PhRunStep(
            1, "//a:b", "/m", "/p", "/o", ["in"], new Dictionary<string, string> { ["k"] = "v" }, "linux-amd64", 0, null)));
        Assert.Equal("v", stepReq.Dependencies["k"]);

        // StepDone valid & invalid outcomes (< Succeeded and > Canceled)
        Assert.Equal(PhStepOutcome.Succeeded, PhProto.DecodeStepDone(PhProto.Encode(new PhStepDone(PhStepOutcome.Succeeded, ""))).Outcome);
        Assert.Throws<PhProtoEx>(() => PhProto.DecodeStepDone(PhProto.Encode(new PhStepDone((PhStepOutcome)(-1), ""))));
        Assert.Throws<PhProtoEx>(() => PhProto.DecodeStepDone(PhProto.Encode(new PhStepDone((PhStepOutcome)99, ""))));

        // Failed valid & invalid kinds (< Reported and > Canceled)
        Assert.Equal(PhFailureKind.Reported, PhProto.DecodeFailed(PhProto.Encode(new PhFailedReply(PhFailureKind.Reported, "m"))).Kind);
        Assert.Throws<PhProtoEx>(() => PhProto.DecodeFailed(PhProto.Encode(new PhFailedReply((PhFailureKind)(-1), "m"))));
        Assert.Throws<PhProtoEx>(() => PhProto.DecodeFailed(PhProto.Encode(new PhFailedReply((PhFailureKind)99, "m"))));

        // DecodeEmpty non-empty
        PhProto.DecodeEmpty([]);
        Assert.Throws<PhProtoEx>(() => PhProto.DecodeEmpty([1]));

        // PayloadWriter / PayloadReader edge cases: null payload, negative count, huge count, OptionalString (0, 1, 2), duplicate map key, trailing bytes, truncated Need
        Assert.Throws<ArgumentNullException>(() => new PhProto.PayloadReader(null!));
        var w = new PhProto.PayloadWriter();
        w.OptionalString(null);
        w.OptionalString("hi");
        w.Byte(2);
        var r = new PhProto.PayloadReader(w.ToArray());
        Assert.Null(r.OptionalString());
        Assert.Equal("hi", r.OptionalString());
        Assert.Throws<PhProtoEx>(() => r.OptionalString());

        var wBadMap = new PhProto.PayloadWriter();
        wBadMap.Int(2);
        wBadMap.String("dup");
        wBadMap.String("1");
        wBadMap.String("dup");
        wBadMap.String("2");
        Assert.Throws<PhProtoEx>(() => new PhProto.PayloadReader(wBadMap.ToArray()).Map());

        var wNeg = new PhProto.PayloadWriter();
        wNeg.Int(-1);
        Assert.Throws<PhProtoEx>(() => new PhProto.PayloadReader(wNeg.ToArray()).Count(1));

        var wHuge = new PhProto.PayloadWriter();
        wHuge.Int(100);
        Assert.Throws<PhProtoEx>(() => new PhProto.PayloadReader(wHuge.ToArray()).Count(4));

        var wTrail = new PhProto.PayloadWriter();
        wTrail.Byte(1);
        Assert.Throws<PhProtoEx>(() => new PhProto.PayloadReader(wTrail.ToArray()).End());

        Assert.Throws<PhProtoEx>(() => new PhProto.PayloadReader([1, 2]).Int());
    }

    [Fact]
    public void DslValueCodecCoversAllTypesTagsAndErrorBranches()
    {
        // Primitive round-trips
        Assert.Null(PhCodec.Decode(PhCodec.Encode(null, typeof(string)), typeof(string)));
        Assert.Equal("hi", PhCodec.Decode(PhCodec.Encode("hi", typeof(string)), typeof(string)));
        Assert.Equal("obj", PhCodec.Decode(PhCodec.Encode("obj", typeof(object)), typeof(object)));
        Assert.Equal(true, PhCodec.Decode(PhCodec.Encode(true, typeof(bool)), typeof(bool)));
        Assert.Equal(false, PhCodec.Decode(PhCodec.Encode(false, typeof(bool)), typeof(bool)));
        Assert.Equal(42, PhCodec.Decode(PhCodec.Encode(42, typeof(int)), typeof(int)));
        Assert.Equal(42, PhCodec.Decode(PhCodec.Encode(42, typeof(int?)), typeof(int?)));
        Assert.Equal(123L, PhCodec.Decode(PhCodec.Encode(123L, typeof(long)), typeof(long)));
        Assert.Equal(3.5, PhCodec.Decode(PhCodec.Encode(3.5, typeof(double)), typeof(double)));
        Assert.Equal(BuildMode.Release, PhCodec.Decode(PhCodec.Encode(BuildMode.Release, typeof(BuildMode)), typeof(BuildMode)));
        Assert.Equal(new Version(1, 2, 3), PhCodec.Decode(PhCodec.Encode(new Version(1, 2, 3), typeof(Version)), typeof(Version)));
        Assert.Equal(new Uri("https://example.com/"), PhCodec.Decode(PhCodec.Encode(new Uri("https://example.com/"), typeof(Uri)), typeof(Uri)));
        Assert.Equal(new Uri("http://127.0.0.1:8080/"), PhCodec.Decode(PhCodec.Encode(new Uri("http://127.0.0.1:8080/"), typeof(Uri)), typeof(Uri)));
        Assert.Equal(TimeSpan.FromSeconds(5), PhCodec.Decode(PhCodec.Encode(TimeSpan.FromSeconds(5), typeof(TimeSpan)), typeof(TimeSpan)));

        // Map & List (Dictionary, IReadOnlyDictionary, IDictionary, array, List, IReadOnlyList, IEnumerable, ICollection)
        var map = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" };
        var decMap = Assert.IsAssignableFrom<IDictionary<string, string>>(
            PhCodec.Decode(PhCodec.Encode(map, typeof(Dictionary<string, string>)), typeof(IReadOnlyDictionary<string, string>)));
        Assert.Equal("1", decMap["a"]);
        Assert.NotNull(PhCodec.Decode(PhCodec.Encode(map, typeof(IDictionary<string, string>)), typeof(IDictionary<string, string>)));

        var arr = new[] { "x", "y" };
        Assert.Equal(arr, PhCodec.Decode(PhCodec.Encode(arr, typeof(string[])), typeof(string[])));
        var decList = (List<string>)PhCodec.Decode(PhCodec.Encode(new List<string> { "x" }, typeof(List<string>)), typeof(List<string>))!;
        Assert.Equal(["x"], decList);
        Assert.NotNull(PhCodec.Decode(PhCodec.Encode(arr, typeof(IReadOnlyList<string>)), typeof(IList<string>)));
        Assert.NotNull(PhCodec.Decode(PhCodec.Encode(arr, typeof(IEnumerable<string>)), typeof(IReadOnlyCollection<string>)));
        Assert.NotNull(PhCodec.Decode(PhCodec.Encode(arr, typeof(ICollection<string>)), typeof(ICollection<string>)));

        // Non-string-keyed map & 2D array & non-carried types -> NotSupportedException
        Assert.Throws<NotSupportedException>(() => PhCodec.Encode(new Dictionary<int, string> { [1] = "a" }, typeof(Dictionary<int, string>)));
        Assert.Throws<NotSupportedException>(() => PhCodec.Encode(new int[1, 1], typeof(int[,])));
        Assert.Throws<NotSupportedException>(() => PhCodec.Encode(DateTime.UtcNow, typeof(DateTime)));
        Assert.Throws<NotSupportedException>(() => PhCodec.Encode(new Dictionary<string, string?> { ["k"] = null }, typeof(Dictionary<string, string?>)));

        // Object with constructor parameters (ToolchainFetch) & delegate property (StepSettings)
        var tf = new ToolchainFetch(ToolchainKind.Zig, "0.15.2");
        Assert.Equal(tf, PhCodec.Decode(PhCodec.Encode(tf, typeof(ToolchainFetch)), typeof(ToolchainFetch)));

        var step = new StepSettings { Inputs = [], Outputs = [] };
        var stepBytes = PhCodec.Encode(step, typeof(StepSettings));
        Func<IStepContext, CancellationToken, Task> stubRun = (_, _) => Task.CompletedTask;
        var decStep = (StepSettings)PhCodec.Decode(stepBytes, typeof(StepSettings), (_, _) => stubRun)!;
        Assert.Same(stubRun, decStep.Run);
        Assert.NotNull(PhCodec.Decode(stepBytes, typeof(StepSettings), (_, _) => null));

        // Corrupt decode tags & invalid values
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode([0], typeof(int))); // Null for non-nullable value type
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode([2, 2], typeof(bool))); // invalid bool byte
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode([250], typeof(string))); // unknown tag

        // Invalid enum value
        var wBadEnum = new PhProto.PayloadWriter();
        wBadEnum.Byte(6);
        wBadEnum.Long(999);
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wBadEnum.ToArray(), typeof(BuildMode)));

        // Invalid Version & invalid Uri (non-URI, non-loopback http, ftp)
        var wBadVer = new PhProto.PayloadWriter();
        wBadVer.Byte(7);
        wBadVer.String("not-a-ver");
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wBadVer.ToArray(), typeof(Version)));

        foreach (var badUrl in new[] { "not-a-uri", "http://example.com/", "ftp://127.0.0.1/" })
        {
            var wBadUri = new PhProto.PayloadWriter();
            wBadUri.Byte(8);
            wBadUri.String(badUrl);
            Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wBadUri.ToArray(), typeof(Uri)));
        }

        // Duplicate map key on decode (tag 11 = Map)
        var wDupMap = new PhProto.PayloadWriter();
        wDupMap.Byte(11);
        wDupMap.Int(2);
        wDupMap.String("k");
        wDupMap.Byte(1);
        wDupMap.String("1");
        wDupMap.String("k");
        wDupMap.Byte(1);
        wDupMap.String("2");
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wDupMap.ToArray(), typeof(Dictionary<string, string>)));

        // Object decode errors: unknown type, wrong member count, unknown member, duplicate member
        var wUnkType = new PhProto.PayloadWriter();
        wUnkType.Byte(12);
        wUnkType.String("No.Such.Type");
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wUnkType.ToArray(), typeof(object)));

        var wWrongCnt = new PhProto.PayloadWriter();
        wWrongCnt.Byte(12);
        wWrongCnt.String(typeof(ToolchainFetch).FullName!);
        wWrongCnt.Int(0);
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wWrongCnt.ToArray(), typeof(ToolchainFetch)));

        var wUnkMem = new PhProto.PayloadWriter();
        wUnkMem.Byte(12);
        wUnkMem.String(typeof(ToolchainFetch).FullName!);
        wUnkMem.Int(2);
        wUnkMem.String("NoSuchMember");
        wUnkMem.Byte(0);
        wUnkMem.String("Version");
        wUnkMem.Byte(1);
        wUnkMem.String("1");
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wUnkMem.ToArray(), typeof(ToolchainFetch)));

        var wDupMem = new PhProto.PayloadWriter();
        wDupMem.Byte(12);
        wDupMem.String(typeof(ToolchainFetch).FullName!);
        wDupMem.Int(2);
        wDupMem.String("Version");
        wDupMem.Byte(1);
        wDupMem.String("1");
        wDupMem.String("Version");
        wDupMem.Byte(1);
        wDupMem.String("2");
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wDupMem.ToArray(), typeof(ToolchainFetch)));

        // Unsupported shape for a carried assembly type (BuildContext has no matching constructor/parameterless shape)
        Assert.Throws<NotSupportedException>(() => PhCodec.Encode(new BuildContext(BuildMode.Debug, Platform.LinuxAmd64), typeof(object)));

        // MaxDepth exceeded on Encode & Decode using a 35-deep List<List<...<int>...>>
        var deepType = typeof(int);
        object deepVal = 1;
        for (var i = 0; i < 35; i++)
        {
            deepType = typeof(List<>).MakeGenericType(deepType);
            var list = (System.Collections.IList)Activator.CreateInstance(deepType)!;
            list.Add(deepVal);
            deepVal = list;
        }

        Assert.Throws<NotSupportedException>(() => PhCodec.Encode(deepVal, deepType));

        var wDeep = new PhProto.PayloadWriter();
        for (var i = 0; i < 35; i++)
        {
            wDeep.Byte(10); // List
            wDeep.Int(1);
        }

        wDeep.Byte(3); // Int32
        wDeep.Int(1);
        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wDeep.ToArray(), deepType));

        // MaxValues exceeded on Encode & Decode (tag 10 = List)
        var bigArr = new int[PhCodec.MaxValues + 5];
        Assert.Throws<NotSupportedException>(() => PhCodec.Encode(bigArr, typeof(int[])));

        var wBig = new PhProto.PayloadWriter();
        wBig.Byte(10);
        wBig.Int(PhCodec.MaxValues + 5);
        for (var i = 0; i < PhCodec.MaxValues + 5; i++)
        {
            wBig.Byte(3); // Int32
            wBig.Int(0);
        }

        Assert.Throws<PhProtoEx>(() => PhCodec.Decode(wBig.ToArray(), typeof(int[])));
    }

    private static async Task AssertReadThrowsAsync(byte[] bytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(bytes);
        await Assert.ThrowsAsync<PhProtoEx>(() => PhProto.ReadAsync(ms, ct));
    }
}
