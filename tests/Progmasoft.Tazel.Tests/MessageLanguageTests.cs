// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Dsl.Options;
using Progmasoft.Tazel.Output;
using Xunit;

namespace Progmasoft.Tazel.Tests;

public sealed class MessageLanguageTests
{
    [Fact]
    public void TryParse_And_Tag_Cover_All_Supported_Languages()
    {
        foreach (var value in MessageLanguages.CliValues)
        {
            Assert.True(MessageLanguages.TryParse(value, out var parsed));
            Assert.Equal(value, MessageLanguages.Tag(parsed));
            Assert.True(MessageLanguages.TryParse(value.ToUpperInvariant(), out var upper));
            Assert.Equal(parsed, upper);
            Assert.True(MessageLanguages.TryParse(value.Replace('-', '_'), out var underscore));
            Assert.Equal(parsed, underscore);
        }

        Assert.False(MessageLanguages.TryParse(null, out _));
        Assert.False(MessageLanguages.TryParse("", out _));
        Assert.False(MessageLanguages.TryParse("tr-tr", out _));
        Assert.Equal("en-us", MessageLanguages.Tag((MessageLanguage)999));
    }

    [Fact]
    public void ResolveFromSystemLocale_Follows_UsineTazel_Rules_With_EnUs_Fallback()
    {
        Assert.Equal(MessageLanguage.EnUs, MessageLanguages.ResolveFromSystemLocale(null, null, null, null));
        Assert.Equal(MessageLanguage.EnUs, MessageLanguages.ResolveFromSystemLocale("C", null, null, null));
        Assert.Equal(MessageLanguage.EnUs, MessageLanguages.ResolveFromSystemLocale("POSIX.UTF-8", null, null, null));
        Assert.Equal(MessageLanguage.EnUs, MessageLanguages.ResolveFromSystemLocale("tr_TR.UTF-8", null, null, null));
        Assert.Equal(MessageLanguage.FrFr, MessageLanguages.ResolveFromSystemLocale("fr_FR.UTF-8", "de_DE.UTF-8", "ru_RU.UTF-8", null));
        Assert.Equal(MessageLanguage.DeDe, MessageLanguages.ResolveFromSystemLocale(null, "de_DE@euro", "ru_RU.UTF-8", null));
        Assert.Equal(MessageLanguage.PtBr, MessageLanguages.ResolveFromSystemLocale(null, null, "pt_BR.UTF-8", null));
        Assert.Equal(MessageLanguage.KoKr, MessageLanguages.ResolveFromSystemLocale(null, null, "ko_KR.UTF-8", null));
        Assert.Equal(MessageLanguage.ZuZa, MessageLanguages.ResolveFromSystemLocale(null, null, "zu_ZA.UTF-8", null));
        Assert.Equal(MessageLanguage.EnAu, MessageLanguages.ResolveFromSystemLocale(null, null, "en_AU.UTF-8", null));
        Assert.Equal(MessageLanguage.RuRu, MessageLanguages.ResolveFromSystemLocale(null, null, "ru_RU.UTF-8", null));
        Assert.Equal(MessageLanguage.FrFr, MessageLanguages.ResolveFromSystemLocale(null, null, null, "fr-CA"));
        Assert.Equal(MessageLanguage.EnUs, MessageLanguages.ResolveFromSystemLocale(null, null, "en_GB.UTF-8", null));
        Assert.Equal(MessageLanguage.DeDe, MessageLanguages.ResolveFromSystemLocale(null, null, "de", null));
        Assert.Equal(MessageLanguage.PtBr, MessageLanguages.ResolveFromSystemLocale(null, null, "pt", null));
        Assert.Equal(MessageLanguage.KoKr, MessageLanguages.ResolveFromSystemLocale(null, null, "ko", null));
        Assert.Equal(MessageLanguage.ZuZa, MessageLanguages.ResolveFromSystemLocale(null, null, "zu", null));
        Assert.Equal(MessageLanguage.RuRu, MessageLanguages.ResolveFromSystemLocale(null, null, "ru", null));
    }

    [Fact]
    public void TerminalCapability_And_Precedence_Work_Correctly()
    {
        Assert.True(MessageLanguages.TerminalSupportsLanguage(MessageLanguage.FrFr, isUtf8Encoding: false, term: "dumb", isStructuredFormat: false));
        Assert.True(MessageLanguages.TerminalSupportsLanguage(MessageLanguage.KoKr, isUtf8Encoding: false, term: "dumb", isStructuredFormat: true));
        Assert.True(MessageLanguages.TerminalSupportsLanguage(MessageLanguage.RuRu, isUtf8Encoding: true, term: "xterm-256color", isStructuredFormat: false));
        Assert.False(MessageLanguages.TerminalSupportsLanguage(MessageLanguage.RuRu, isUtf8Encoding: false, term: "xterm-256color", isStructuredFormat: false));
        Assert.False(MessageLanguages.TerminalSupportsLanguage(MessageLanguage.RuRu, isUtf8Encoding: true, term: "dumb", isStructuredFormat: false));
        Assert.False(MessageLanguages.TerminalSupportsLanguage(MessageLanguage.KoKr, isUtf8Encoding: true, term: "linux", isStructuredFormat: false));
        Assert.True(MessageLanguages.TerminalSupportsLanguage(MessageLanguage.RuRu, isUtf8Encoding: true, term: "linux", isStructuredFormat: false));

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["LANG"] = "de_DE.UTF-8",
            ["TERM"] = "xterm-256color",
        };
        string? GetEnv(string key) => env.GetValueOrDefault(key);

        Assert.Equal(MessageLanguage.FrFr,
            MessageLanguages.ResolveEffective(MessageLanguage.FrFr, MessageLanguage.PtBr, MessageFormat.RichStdio, GetEnv, isUtf8Encoding: true));
        Assert.Equal(MessageLanguage.DeDe,
            MessageLanguages.ResolveEffective(MessageLanguage.Auto, MessageLanguage.PtBr, MessageFormat.RichStdio, GetEnv, isUtf8Encoding: true));
        Assert.Equal(MessageLanguage.PtBr,
            MessageLanguages.ResolveEffective(null, MessageLanguage.PtBr, MessageFormat.RichStdio, GetEnv, isUtf8Encoding: true));
        Assert.Equal(MessageLanguage.DeDe,
            MessageLanguages.ResolveEffective(null, MessageLanguage.Auto, MessageFormat.RichStdio, GetEnv, isUtf8Encoding: true));
        Assert.Equal(MessageLanguage.EnUs,
            MessageLanguages.ResolveEffective(MessageLanguage.KoKr, null, MessageFormat.RichStdio, GetEnv, isUtf8Encoding: false));
        Assert.Equal(MessageLanguage.KoKr,
            MessageLanguages.ResolveEffective(MessageLanguage.KoKr, null, MessageFormat.Jsonl, GetEnv, isUtf8Encoding: false));
    }

    [Fact]
    public void CommandLine_Parses_MessageLanguage_And_TazelOptions_Reads_It()
    {
        var cmd1 = CommandLine.Parse(["version", "--message-language=fr-fr"]);
        Assert.Equal(MessageLanguage.FrFr, cmd1.Output.Language);

        var cmd2 = CommandLine.Parse(["version", "--message-language:de-DE"]);
        Assert.Equal(MessageLanguage.DeDe, cmd2.Output.Language);

        var cmd3 = CommandLine.Parse(["version", "--message-language", "ko-kr"]);
        Assert.Equal(MessageLanguage.KoKr, cmd3.Output.Language);

        var err = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["version", "--message-language=fr-f"]));
        Assert.Contains("did you mean --message-language=fr-fr?", err.Message, StringComparison.Ordinal);

        Assert.Equal(MessageLanguage.RuRu, CommandLine.LanguageOf(["--message-language=ru-ru", "--bad-flag"]));
        Assert.Equal(MessageLanguage.PtBr, CommandLine.LanguageOf(["--message-language", "pt-br", "--", "--message-language=de-de"]));
        Assert.Null(CommandLine.LanguageOf(["--unknown"]));

        var ctx = Progmasoft.Tazel.Dsl.Configuration.ConfigurationContext.ForThisMachine();
        var (parsedOpt, _) = TazelOptionsFile.Read("message-language: fr-fr;", "tazel_options.txt", null, ctx);
        Assert.Equal(MessageLanguage.FrFr, parsedOpt.MessageLanguage);

        var (quotedOpt, _) = TazelOptionsFile.Read("message-language: \"en-AU\";", "tazel_options.txt", null, ctx);
        Assert.Equal(MessageLanguage.EnAu, quotedOpt.MessageLanguage);

        var (autoOpt, _) = TazelOptionsFile.Read("message-language: auto;", "tazel_options.txt", null, ctx);
        Assert.Equal(MessageLanguage.Auto, autoOpt.MessageLanguage);

        var optErr = Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Read("message-language: tr-tr;", "tazel_options.txt", null, ctx));
        Assert.Contains("not a supported message language", optErr.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reporter_Help_And_Completions_Support_MessageLanguage()
    {
        using var sw = new StringWriter();
        using (var reporter = new Reporter(MessageFormat.RichStdio, sw, When.Never, quiet: false, When.Never, MessageLanguage.FrFr))
        {
            Assert.Equal(MessageLanguage.FrFr, reporter.Language);
            reporter.Error(ErrorCodes.CommandLine, "bad", "try again");
            reporter.Warning("careful");
        }

        var text = sw.ToString();
        Assert.Contains($"erreur[{ErrorCodes.CommandLine}]:", text, StringComparison.Ordinal);
        Assert.Contains("aide:", text, StringComparison.Ordinal);
        Assert.Contains("avertissement:", text, StringComparison.Ordinal);

        using var earlyOut = new StringWriter();
        var exitCode = await Program.RunAsync(
            ["--message-language=de-de", "--not-a-real-flag"],
            Directory.GetCurrentDirectory(),
            earlyOut,
            TestContext.Current.CancellationToken);
        Assert.Equal(Program.UsageError, exitCode);
        Assert.Contains($"Fehler[{ErrorCodes.CommandLine}]:", earlyOut.ToString(), StringComparison.Ordinal);

        Assert.Contains("--message-language", Help.Text(null, HelpLength.Medium), StringComparison.Ordinal);
        foreach (var shell in new[] { ShellKind.Bash, ShellKind.Zsh, ShellKind.Fish, ShellKind.PowerShell })
        {
            Assert.Contains("--message-language", ShellCompletion.Generate(shell), StringComparison.Ordinal);
        }
    }
}
