// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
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

        // ParseWireEntries null
        Assert.Empty(BuildSettingsRegistry.ParseWireEntries(null));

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
    public void BuildSettingsRegistryCoversWireOverridesMergeAndNearestBranches()
    {
        var wire = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["//:b_true"] = "true",
            ["//:b_false"] = "false",
            ["//:b_bad"] = "maybe",
            ["//:str"] = "hello",
            ["//:num"] = "42",
            ["//:num_bad"] = "nan",
            ["//:sl_empty"] = "",
            ["//:sl_vals"] = "a,b",
            ["//:il_empty"] = "",
            ["//:il_vals"] = "1,2",
            ["//:il_bad"] = "1,oops",
            ["//:pre_decl"] = "from_wire",
        };
        var overrides = new List<BuildSettingOverride>
        {
            new("//:o_neg", null, true, "--no//:o_neg"),
            new("//:o_bare", null, false, "--//:o_bare"),
            new("//:o_val", "v", false, "--//:o_val=v"),
            new("//:free_str", "abc", false, "--//:free_str=abc"),
            new("//:free_int", "7", false, "--//:free_int=7"),
            new("//:unknown_far_xyz", "1", false, "--//:unknown_far_xyz=1"),
        };

        var loaderCalls = 0;
        var reg = new BuildSettingsRegistry(overrides, _ => { loaderCalls++; return loaderCalls == 1; }, wire);
        using (Declarations.Enter(new DeclarationScope("", "BUILD.csx")))
        using (reg.Enter())
        {
            // Declare with preResolvedWire fallback
            var pre = reg.Declare("//:pre_decl", BuildSettingKind.String, "def", null, null, null, "p:1");
            Assert.Equal("from_wire", pre.EffectiveValue);

            // Duplicate Declare throws
            Assert.Throws<DslException>(() => reg.Declare("//:pre_decl", BuildSettingKind.String, "def", null, null, null, "p:2"));

            // String with allowed == null, Int with min == null and max == null
            var fs = reg.Declare("//:free_str", BuildSettingKind.String, "d", null, null, null, "p:3");
            Assert.Equal("abc", fs.EffectiveValue);
            var fi = reg.Declare("//:free_int", BuildSettingKind.Int, 0, null, null, null, "p:4");
            Assert.Equal(7, fi.EffectiveValue);

            // MergeFromWorker: add, same-place idempotent, different-place throws
            var w = new DeclaredBuildSetting("//:worker", (BuildSettingKind)99, "x", "x", false, "w:1", null, null, null);
            reg.MergeFromWorker(w);
            reg.MergeFromWorker(w);
            Assert.Throws<DslException>(() => reg.MergeFromWorker(w with { Place = "w:2" }));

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

            // DecodeWire<T> all branches
            Assert.True(reg.Get<bool>("//:b_true"));
            Assert.False(reg.Get<bool>("//:b_false"));
            Assert.Throws<DslException>(() => reg.Get<bool>("//:b_bad"));
            Assert.Equal("hello", reg.Get<string>("//:str"));
            Assert.Equal(42, reg.Get<int>("//:num"));
            Assert.Throws<DslException>(() => reg.Get<int>("//:num_bad"));
            Assert.Empty(reg.Get<List<string>>("//:sl_empty"));
            Assert.Equal(["a", "b"], reg.Get<List<string>>("//:sl_vals"));
            Assert.Empty(reg.Get<List<int>>("//:il_empty"));
            Assert.Equal([1, 2], reg.Get<List<int>>("//:il_vals"));
            Assert.Throws<DslException>(() => reg.Get<List<int>>("//:il_bad"));
            Assert.Throws<DslException>(() => reg.Get<double>("//:str"));

            // ensurePackageLoaded returns true (1st call) and false (2nd call), plus Nearest with/without match
            Assert.Throws<DslException>(() => reg.Get<string>("//:free_str1"));
            Assert.Throws<DslException>(() => reg.Get<string>("//:completely_unrelated_setting_name_zzzzz"));

            // AllWireEntries with overrides + declared
            var allWire = reg.AllWireEntries();
            Assert.Contains("//:o_neg=false", allWire);
            Assert.Contains("//:o_bare=true", allWire);
            Assert.Contains("//:o_val=v", allWire);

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
