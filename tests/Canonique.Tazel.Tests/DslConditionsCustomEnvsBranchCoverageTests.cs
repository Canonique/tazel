// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Custom.Parser;
using Canonique.Tazel.Dsl.Envs;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class DslConditionsCustomEnvsBranchCoverageTests
{
    [Theory]
    [InlineData("", "missing")]
    [InlineData("true = false", "'=' is not an operator")]
    [InlineData("true & false", "'&' is not an operator")]
    [InlineData("true | false", "'|' is not an operator")]
    [InlineData("true false", "cannot follow")]
    [InlineData("true &&", "ends where a value should be")]
    [InlineData("(true", "no ')'")]
    [InlineData("@", "is not an operator")]
    [InlineData("tru", "did you mean true?")]
    [InlineData("zzzz", "is not a name")]
    [InlineData("host_system", "needs a field")]
    [InlineData("host_system.bad", "is not a field")]
    [InlineData("defined", "is called")]
    [InlineData("defined()", "in quotes")]
    [InlineData("defined(123)", "in quotes")]
    [InlineData("defined(\"X\"", "no ')'")]
    [InlineData("\"unterminated", "no closing")]
    [InlineData("true == \"yes\"", "compares a boolean with a string")]
    [InlineData("!\"x\"", "takes true or false")]
    public void ConditionReaderCoversAllErrorBranches(string text, string expected)
    {
        var error = Assert.Throws<ConditionException>(() => new ConditionReader(text).Read());
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConditionExceptionConstructorsAndSystemFactsCoverBranches()
    {
        Assert.NotNull(new ConditionException());
        Assert.Equal("m", new ConditionException("m").Message);
        Assert.Equal("m", new ConditionException("m", new InvalidOperationException()).Message);
        var cond = new ConditionReader("!(target_system.os == \"linux\" || defined('X')) && env(`Y`) != \"z\"").Read();
        Assert.True(cond.UsesTarget);
    }

    [Fact]
    public void CustomParserCoversNameLimitsArityAndSyntaxErrorBranches()
    {
        var ctx = ConfigurationContext.ForThisMachine();
        var tooManyWords = string.Join(' ', Enumerable.Range(0, CustomCommandFiles.MaxArguments + 1).Select(i => $"w{i}")) + ": (\"echo\");";
        Assert.Throws<CustomCommandsException>(() => CustomParser.Parse(tooManyWords, "tazel_custom.txt", null, ctx));

        var tooManyArgs = string.Join(' ', Enumerable.Range(0, CustomCommandFiles.MaxArguments).Select(i => $"w{i}")) + ": (\"echo\" <1>);";
        Assert.Throws<CustomCommandsException>(() => CustomParser.Parse(tooManyArgs, "tazel_custom.txt", null, ctx));

        Assert.Throws<CustomCommandsException>(() => CustomParser.Parse("a (\"echo\");", "tazel_custom.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => CustomParser.Parse("a: (\"echo\") b: (\"echo\");", "tazel_custom.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => CustomParser.Parse("a: s \"echo\";", "tazel_custom.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => CustomParser.Parse("a: (\"echo\";", "tazel_custom.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => CustomParser.Parse(": (\"echo\");", "tazel_custom.txt", null, ctx));
    }

    [Fact]
    public void TazelEnvsParserCoversValueKindsAndSyntaxErrorBranches()
    {
        var ctx = ConfigurationContext.ForThisMachine();
        var valid = TazelEnvsFile.Parse("A: '1'; B: s(`echo hi`); C: (\"echo\" \"ok\")", "tazel_envs.txt", null, ctx);
        Assert.Equal(3, valid.Count);

        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A:", "tazel_envs.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A: bare;", "tazel_envs.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A: ;", "tazel_envs.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A: s(\"a\" \"b\");", "tazel_envs.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A: ();", "tazel_envs.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A: (\"echo\" <1>);", "tazel_envs.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A: '1' B: '2';", "tazel_envs.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A '1';", "tazel_envs.txt", null, ctx));
        Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse("A: (\"echo\";", "tazel_envs.txt", null, ctx));
    }
}
