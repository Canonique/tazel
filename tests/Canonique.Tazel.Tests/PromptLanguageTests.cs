// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Canonique.Tazel.Prompt;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>How <c>tazel prompt</c> reads an entry.</summary>
public sealed class PromptLanguageTests
{
    // build[a b]>file: the words in brackets, and before each command what has to hold for it.
    private static string Shown(string entry) => string.Join(" ", PromptLanguage.Parse(entry).Select(command =>
        command.Link switch { PromptLink.IfSucceeded => "&&", PromptLink.IfFailed => "||", _ => "" } + $"[{string.Join('|', command.Words)}]" +
        string.Concat(command.Redirections.Select(one =>
            $"{(one.OfOutput ? "1" : "")}{(one.OfErrors ? "2" : "")}{one.To switch { PromptTarget.Output => ">&1", PromptTarget.Errors => ">&2", PromptTarget.EndOfFile => ">>", _ => ">" }}{one.File}"))));

    [Theory]
    [InlineData("", "")]
    [InlineData("  # nothing but words", "")]
    [InlineData("build //app:hello", "[build|//app:hello]")]
    [InlineData("build //:app # the program", "[build|//:app]")]
    [InlineData("build C#/tools a#b", "[build|C#/tools|a#b]")]
    [InlineData("build '# no comment'", "[build|# no comment]")]
    [InlineData("""run "a b" 'c "d"' `e 'f'` ''""", """[run|a b|c "d"|e 'f'|]""")]
    [InlineData("""build --output="my file".txt""", "[build|--output=my file.txt]")]
    [InlineData("""build C:\tools\new""", """[build|C:\tools\new]""")]
    [InlineData("build a;test b ; ", "[build|a] [test|b]")]
    [InlineData("build&&test||doctor", "[build] &&[test] ||[doctor]")]
    [InlineData("build\n\n  test\r\n# so\nclean", "[build] [test] [clean]")]
    [InlineData("build && # first\n\n test", "[build] &&[test]")]
    [InlineData("exec 'one\ntwo'", "[exec|one\ntwo]")]
    [InlineData("build > a.log", "[build]1>a.log")]
    [InlineData("build 1>a 2>>b", "[build]1>a2>>b")]
    [InlineData("build &>a", "[build]12>a")]
    [InlineData("build &>> 'a b'", "[build]12>>a b")]
    [InlineData("build >a 2>&1", "[build]1>a2>&1")]
    [InlineData("build 1>&2;test", "[build]1>&2 [test]")]
    [InlineData("build app1>a", "[build|app1]1>a")]
    [InlineData("build '2'>a", "[build|2]1>a")]
    [InlineData("build 2 >a", "[build|2]1>a")]
    [InlineData(">a build", "[build]1>a")]
    [InlineData(":cd app && build > build.log 2>&1", "[:cd|app] &&[build]1>build.log2>&1")]
    public void ReadsAnEntryAsAShellDoes(string entry, string expected)
    {
        Assert.Equal(expected, Shown(entry));
    }

    [Theory]
    [InlineData("build &&", "&& needs a command after it")]
    [InlineData("build || # later", "|| needs a command after it")]
    [InlineData("build 'a", "a closing ' is missing")]
    [InlineData("build \"a\nb", "a closing \" is missing")]
    [InlineData("build 2>>", "2>> needs the name of a file after it")]
    public void SaysWhatIsMissing(string entry, string expected)
    {
        var error = Assert.Throws<PromptException>(() => PromptLanguage.Parse(entry));
        Assert.Equal(expected, error.Message);
        Assert.True(error.IsIncomplete);
    }

    [Theory]
    [InlineData("build | less", "the prompt has no |; exec '…'")]
    [InlineData("build < in", "the prompt has no <; exec '…'")]
    [InlineData("build & test", "the prompt has no &; exec '…'")]
    [InlineData("&& build", "there is no command before &&")]
    [InlineData("build\n&& test", "there is no command before &&")]
    [InlineData("build ;; test", "there is no command before ;")]
    [InlineData("build && ; test", "there is no command before ;")]
    [InlineData("> a", "a redirection needs a command")]
    [InlineData("> a\nbuild", "a redirection needs a command")]
    [InlineData("build && > a", "a redirection needs a command")]
    [InlineData("build > ; test", "> needs the name of a file, and ; stands there")]
    [InlineData("build > > a", "> needs the name of a file, and > stands there")]
    [InlineData("build >\n a", "> needs the name of a file in the same line")]
    [InlineData("build > ''", "> needs the name of a file, and this one is empty")]
    [InlineData("build 3> a", "3> leads nowhere")]
    [InlineData("build 2>&3", "2>& takes 1 for standard output or 2")]
    [InlineData("build 2>&12", "2>& takes 1 for standard output or 2")]
    [InlineData("build >&", ">& takes 1 for standard output or 2")]
    [InlineData("build &>&1", "&>& takes 1 for standard output or 2")]
    [InlineData("build >>&1", ">>& takes 1 for standard output or 2")]
    [InlineData("'' a", "the name of the command is empty")]
    public void RefusesWhatItHasNot(string entry, string expected)
    {
        var error = Assert.Throws<PromptException>(() => PromptLanguage.Parse(entry));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.False(error.IsIncomplete);
    }
}
