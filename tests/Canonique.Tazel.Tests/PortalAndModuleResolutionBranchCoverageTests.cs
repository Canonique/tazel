// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Lock;
using Canonique.Tazel.Portal;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class PortalAndModuleResolutionBranchCoverageTests
{

    [Fact]
    public void ModuleResolutionResolvedFromLockCoversAliasClash()
    {
        var doc = new LockDocument(
            "0.7.0", "demo", "app", "1.0.0",
            [],
            [
                new LockModule("com.a", "lib", "1.0.0", null, "registry", "r", "111", "222", null),
                new LockModule("com.b", "lib", "1.0.0", null, "registry", "r", "333", "444", null),
            ],
            []);
        Assert.Contains("give one of them an Alias", Assert.Throws<ProjectException>(() => ModuleResolution.Portal(doc)).Message, StringComparison.Ordinal);

        var okDoc = new LockDocument(
            "0.7.0", "demo", "app", "1.0.0",
            [],
            [
                new LockModule("com.a", "lib", "1.0.0", "lib_a", "registry", "r", "111", "222", null),
                new LockModule("com.b", "lib", "1.0.0", null, "registry", "r", "333", "444", null),
            ],
            []);
        Assert.Equal(2, ModuleResolution.Portal(okDoc).Count);
    }
}
