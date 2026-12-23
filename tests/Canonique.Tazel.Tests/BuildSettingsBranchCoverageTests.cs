// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Build.Prelude;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class BuildSettingsBranchCoverageTests
{
    [Fact]
    public void BuildSettingsRegistryCoversAllValidationWireAndFallbackBranches()
    {
        // Current outside Enter throws
        Assert.Throws<DslException>(() => BuildSettingsRegistry.Current);

        // Name checks
        Assert.Throws<DslException>(() => BuildSettingsRegistry.CheckSettingName("bad!", "p"));
        Assert.False(BuildSettingsRegistry.IsValidSettingName(""));
        Assert.False(BuildSettingsRegistry.IsValidSettingName("bad!"));
        Assert.True(BuildSettingsRegistry.IsValidSettingName("ok_1-2.3"));

        // ValidateDefault error branches
        Assert.Throws<DslException>(() => BuildSettingsRegistry.ValidateDefault("//:s", BuildSettingKind.String, "a", [], null, null, "p"));
        Assert.Throws<DslException>(() => BuildSettingsRegistry.ValidateDefault("//:i", BuildSettingKind.Int, 5, null, 10, 5, "p"));
        Assert.Throws<DslException>(() => BuildSettingsRegistry.ValidateDefault("//:i", BuildSettingKind.Int, 1, null, 5, null, "p"));
        Assert.Throws<DslException>(() => BuildSettingsRegistry.ValidateDefault("//:i", BuildSettingKind.Int, 9, null, null, 5, "p"));
        BuildSettingsRegistry.ValidateDefault("//:i", BuildSettingKind.Int, 5, null, null, null, "p");

        // Texts that are no value of their kind
        Assert.Null(BuildSettingsRegistry.FromTexts(BuildSettingKind.Bool, ["maybe"]));
        Assert.Null(BuildSettingsRegistry.FromTexts(BuildSettingKind.Bool, []));
        Assert.Null(BuildSettingsRegistry.FromTexts(BuildSettingKind.String, ["a", "b"]));
        Assert.Null(BuildSettingsRegistry.FromTexts(BuildSettingKind.Int, ["nan"]));
        Assert.Null(BuildSettingsRegistry.FromTexts(BuildSettingKind.IntList, ["1", "oops"]));
        Assert.Null(BuildSettingsRegistry.FromTexts((BuildSettingKind)99, ["x"]));

        // ResolveLabel all forms
        Assert.Equal("//:a", BuildSettingsRegistry.ResolveLabel(":a", "", null, "f"));
        Assert.Equal("//pkg:a", BuildSettingsRegistry.ResolveLabel(":a", "pkg", null, "f"));
        Assert.Equal("@dep//pkg:a", BuildSettingsRegistry.ResolveLabel(":a", "pkg", "dep", "f"));
        Assert.Equal("//pkg:a", BuildSettingsRegistry.ResolveLabel("//pkg:a", "", null, "f"));
        Assert.Equal("@dep//pkg:a", BuildSettingsRegistry.ResolveLabel("//pkg:a", "", "dep", "f"));
        Assert.Equal("@dep//pkg:a", BuildSettingsRegistry.ResolveLabel("@dep//pkg:a", "", null, "f"));
        Assert.Throws<DslException>(() => BuildSettingsRegistry.ResolveLabel("@//pkg:a", "", null, "f"));
        Assert.Throws<DslException>(() => BuildSettingsRegistry.ResolveLabel("//nocolon", "", null, "f"));
        Assert.Throws<DslException>(() => BuildSettingsRegistry.ResolveLabel("bare", "", null, "f"));

        // SplitEscapedList edge cases
        Assert.Empty(BuildSettingsRegistry.SplitEscapedList(""));
        Assert.Equal(["a\\"], BuildSettingsRegistry.SplitEscapedList("a\\"));
        Assert.Equal(["a\\x"], BuildSettingsRegistry.SplitEscapedList("a\\x"));

        // FormatValue unknown kind fallback
        Assert.Equal("abc", BuildSettingsRegistry.FormatValue((BuildSettingKind)99, "abc"));

        // Setting.List<string> with null item
        var reg0 = new BuildSettingsRegistry();
        using (Declarations.Enter(new DeclarationScope("", "BUILD.csx")))
        using (reg0.Enter())
        {
            Assert.Throws<DslException>(() => Setting.List<string>("badlist", ["ok", null!]));
            Assert.Throws<DslException>(() => Setting.List<double>("baddouble", [1.0]));
        }
    }

    [Fact]
    public void BuildSettingsRegistryCoversKnownSettingsOverridesAndNearestBranches()
    {
        var overrides = new List<BuildSettingOverride>
        {
            new("//:free_str", "abc", false, "--//:free_str=abc"),
            new("//:free_int", "7", false, "--//:free_int=7"),
            new("//:unknown_far_xyz", "1", false, "--//:unknown_far_xyz=1"),
        };

        var loaderCalls = 0;
        var reg = new BuildSettingsRegistry(overrides, _ => { loaderCalls++; return loaderCalls == 1; });
        using (Declarations.Enter(new DeclarationScope("", "BUILD.csx")))
        using (reg.Enter())
        {
            // Duplicate Declare throws
            reg.Declare("//:pre_decl", BuildSettingKind.String, "def", null, null, null, "p:1");
            Assert.Throws<DslException>(() => reg.Declare("//:pre_decl", BuildSettingKind.String, "def", null, null, null, "p:2"));

            // String with allowed == null, Int with min == null and max == null
            var fs = reg.Declare("//:free_str", BuildSettingKind.String, "d", null, null, null, "p:3");
            Assert.Equal("abc", fs.EffectiveValue);
            var fi = reg.Declare("//:free_int", BuildSettingKind.Int, 0, null, null, null, "p:4");
            Assert.Equal(7, fi.EffectiveValue);

            // A known setting keeps the value it came with, and is read as a declared one.
            reg.Know("//:worker", (BuildSettingKind)99, "x", "w:1");
            reg.Know("//:known", BuildSettingKind.IntList, new List<int> { 1, 2 }, "w:2");
            Assert.Equal([1, 2], reg.Get<List<int>>("//:known"));

            // CastValue & KindName for every BuildSettingKind including unknown enum kind
            reg.Declare("//:k_bool", BuildSettingKind.Bool, true, null, null, null, "p:5");
            reg.Declare("//:k_slist", BuildSettingKind.StringList, new List<string>(), null, null, null, "p:6");
            reg.Declare("//:k_ilist", BuildSettingKind.IntList, new List<int>(), null, null, null, "p:7");
            Assert.Throws<DslException>(() => reg.Get<double>("//:k_bool"));
            Assert.Throws<DslException>(() => reg.Get<double>("//:free_str"));
            Assert.Throws<DslException>(() => reg.Get<double>("//:free_int"));
            Assert.Throws<DslException>(() => reg.Get<double>("//:k_slist"));
            Assert.Throws<DslException>(() => reg.Get<double>("//:k_ilist"));
            Assert.Throws<DslException>(() => reg.Get<string>("//:worker"));

            // ensurePackageLoaded returns true (1st call) and false (2nd call), plus Nearest with/without match
            Assert.Throws<DslException>(() => reg.Get<string>("//:free_str1"));
            Assert.Throws<DslException>(() => reg.Get<string>("//:completely_unrelated_setting_name_zzzzz"));

            // ValidateAllOverrides without near match & with near match
            Assert.Throws<BuildSettingCliException>(() => reg.ValidateAllOverrides());
        }

        var regNear = new BuildSettingsRegistry([new("//:free_str1", "x", false, "--//:free_str1=x")]);
        regNear.Declare("//:free_str", BuildSettingKind.String, "d", null, null, null, "p:1");
        var nearErr = Assert.Throws<BuildSettingCliException>(() => regNear.ValidateAllOverrides());
        Assert.Contains("did you mean", nearErr.Message, StringComparison.Ordinal);

        // Nearest with empty candidates & ValidateAllOverrides with near == null
        var regEmpty = new BuildSettingsRegistry([new("//:completely_unrelated_xyz", "1", false, "--//:completely_unrelated_xyz=1")]);
        Assert.DoesNotContain("did you mean",
            Assert.Throws<BuildSettingCliException>(() => regEmpty.ValidateAllOverrides()).Message, StringComparison.Ordinal);
        using (Declarations.Enter(new DeclarationScope("", "BUILD.csx")))
        using (regEmpty.Enter())
        {
            Assert.Throws<DslException>(() => regEmpty.Get<string>("//:missing"));
        }
    }
}
