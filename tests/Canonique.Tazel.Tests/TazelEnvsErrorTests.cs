// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Canonique.Tazel.Dsl.Custom;
using Canonique.Tazel.Dsl.Envs;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What <c>tazel_envs.txt</c> accepts, and the code and place of what it refuses.</summary>
public sealed class TazelEnvsErrorTests
{
    [Theory]
    [InlineData("v: 'a'; v: 'b';", "E0401", "'v' is set twice")]
    [InlineData("v: s('a' 'b');", "E0402", "s(...) takes one string, the whole line")]
    [InlineData("v: ();", "E0403", "a program names at least itself")]
    [InlineData("v: yes;", "E0404", "expected the value of v")]
    [InlineData("v: ;", "E0404", "expected the value of v")]
    [InlineData("v: 'a' w: 'b';", "E0406", "expected ';' after the value of v")]
    [InlineData("v 'a';", "E0407", "expected ':' after v")]
    [InlineData("v", "E0407", "expected ':' after v")]
    [InlineData("v: ('git' 'describe'", "E0408", "expected ')' after the strings of a program")]
    [InlineData("v: s('date';", "E0408", "expected ')' after the line of s(...)")]
    [InlineData("v: s 'date';", "E0409", "expected '(' after s")]
    [InlineData(": 'a';", "E0410", "expected the name of a value")]
    [InlineData("v: ('echo' <1>);", "E0411", "a value of tazel_envs.txt takes no <N> or <*>")]
    public void AWrongFileIsRefusedWithItsCodeAndPlace(string text, string code, string message)
    {
        var error = Assert.Throws<CustomCommandsException>(() => TazelEnvsFile.Parse(text));

        Assert.Equal(code, error.Diagnostic!.Code);
        Assert.Contains(message, error.Diagnostic.Message, StringComparison.Ordinal);
        Assert.StartsWith("tazel_envs.txt:1:", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EachKindOfValueIsReadAndTheLastNeedsNoSemicolon()
    {
        var entries = TazelEnvsFile.Parse("name: 'tool';\nrevision: ('git' 'describe');\ntoday: s(`date`)");

        Assert.Equal(["name", "revision", "today"], entries.Select(entry => entry.Name));
        Assert.Equal([1, 2, 3], entries.Select(entry => entry.Line));
        Assert.Equal("tool", Assert.IsType<EnvValue.Text>(entries[0].Value).Value);
        Assert.Equal(["git", "describe"], Assert.IsType<EnvValue.Program>(entries[1].Value).Arguments);
        Assert.Equal("date", Assert.IsType<EnvValue.Shell>(entries[2].Value).Line);
    }
}
