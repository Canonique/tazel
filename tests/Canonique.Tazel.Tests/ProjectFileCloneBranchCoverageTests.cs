// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class ProjectFileCloneBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-clone-cov-{Guid.NewGuid():N}");

    public ProjectFileCloneBranchCoverageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    [Fact]
    public void CopyHandlesSmallFilesLargeFilesCachedRefusalAndExistingDestination()
    {
        var smallSrc = Path.Combine(_root, "small.bin");
        var smallDst = Path.Combine(_root, "small-copy.bin");
        File.WriteAllBytes(smallSrc, [1, 2, 3, 4]);
        Assert.Equal(FileClone.Result.Copied, FileClone.Copy(smallSrc, smallDst));
        Assert.Equal(File.ReadAllBytes(smallSrc), File.ReadAllBytes(smallDst));

        var largeSrc = Path.Combine(_root, "large.bin");
        var largeDst1 = Path.Combine(_root, "large-copy1.bin");
        var largeDst2 = Path.Combine(_root, "large-copy2.bin");
        var payload = new byte[FileClone.Threshold + 1024];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }
        File.WriteAllBytes(largeSrc, payload);

        var r1 = FileClone.Copy(largeSrc, largeDst1);
        var r2 = FileClone.Copy(largeSrc, largeDst2);
        Assert.True(r1 is FileClone.Result.Cloned or FileClone.Result.Copied);
        Assert.True(r2 is FileClone.Result.Cloned or FileClone.Result.Copied);
        Assert.Equal(payload, File.ReadAllBytes(largeDst1));
        Assert.Equal(payload, File.ReadAllBytes(largeDst2));

        // Existing destination fails
        Assert.Throws<IOException>(() => FileClone.Copy(smallSrc, smallDst));
    }
}
