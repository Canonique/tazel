// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Canonique.Tazel.Cache;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CacheActionResultMessageBranchCoverageTests
{
    private static readonly string ValidHash = new('a', 64);

    [Fact]
    public void EncodeAndDecodeRoundTripExecutableNonExecutableAndLargeVarints()
    {
        var files = new[]
        {
            new OutputFile("bin/app", ValidHash, 16384, IsExecutable: true),
            new OutputFile("lib/a.o", ValidHash, 42, IsExecutable: false),
        };
        var encoded = ActionResultMessage.Encode(files);
        var decoded = ActionResultMessage.Decode(encoded);
        Assert.NotNull(decoded);
        Assert.Equal(2, decoded.Count);
        Assert.Equal("bin/app", decoded[0].Path);
        Assert.True(decoded[0].IsExecutable);
        Assert.Equal(16384, decoded[0].Size);
        Assert.False(decoded[1].IsExecutable);
    }

    [Fact]
    public void DecodeCoversAllMalformedAndSkipWireTypeBranches()
    {
        // Empty message -> 0 files
        Assert.Empty(ActionResultMessage.Decode([])!);

        // Exit code == 0 is accepted; exit code != 0 returns null
        Assert.Empty(ActionResultMessage.Decode([0x20, 0x00])!);
        Assert.Null(ActionResultMessage.Decode([0x20, 0x01]));

        // Wire type 1 (64-bit) and 5 (32-bit) unknown fields skipped cleanly
        byte[] withSkips = [0x09, 1, 2, 3, 4, 5, 6, 7, 8, 0x1D, 1, 2, 3, 4];
        Assert.Empty(ActionResultMessage.Decode(withSkips)!);

        // Truncated 64-bit (wire 1) and 32-bit (wire 5) skip -> null
        Assert.Null(ActionResultMessage.Decode([0x09, 1, 2, 3]));
        Assert.Null(ActionResultMessage.Decode([0x1D, 1, 2]));

        // Unsupported wire type 3 -> null
        Assert.Null(ActionResultMessage.Decode([0x0B]));

        // Field number 0 (tag == 0) -> null
        Assert.Null(ActionResultMessage.Decode([0x00]));

        // Truncated varint (MSB set at end of span) -> null
        Assert.Null(ActionResultMessage.Decode([0x80]));

        // Overlong varint (> 10 continuation bytes) -> null
        Assert.Null(ActionResultMessage.Decode([0x20, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80]));

        // Truncated length-delimited field -> null
        Assert.Null(ActionResultMessage.Decode([0x12, 0x05, 0x01, 0x02]));

        // OutputFile (field 2) with malformed nested bytes -> null
        Assert.Null(ActionResultMessage.Decode([0x12, 0x01, 0x0B]));

        // OutputFile missing path/digest -> null
        Assert.Null(ActionResultMessage.Decode([0x12, 0x00]));

        // OutputFile with short hash (not 64 chars) -> null
        using (var ms = new MemoryStream())
        {
            // nested digest: field 1 = "short", field 2 = 10
            byte[] digest = [0x0A, 0x05, (byte)'s', (byte)'h', (byte)'o', (byte)'r', (byte)'t', 0x10, 0x0A];
            // output file: field 1 = "a", field 2 = digest
            byte[] output = [0x0A, 0x01, (byte)'a', 0x12, (byte)digest.Length, .. digest];
            ms.WriteByte(0x12);
            ms.WriteByte((byte)output.Length);
            ms.Write(output);
            Assert.Null(ActionResultMessage.Decode(ms.ToArray()));
        }
    }
}
