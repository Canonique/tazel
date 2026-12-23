// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What <c>tazel_options.txt</c> accepts, and the code and place of what it refuses.</summary>
public sealed class TazelOptionsErrorTests
{
    [Theory]
    [InlineData("platform linux-amd64;", "E0205", "':' after platform")]
    [InlineData(": linux-amd64;", "E0206", "the name of an option")]
    [InlineData("platform:", "E0203", "expected a value for platform")]
    [InlineData("message-language:", "E0203", "expected a value for message-language")]
    [InlineData("microvm-memory: ;", "E0203", "expected a value for microvm-memory")]
    [InlineData("platform: linux-amd64 microvm-cpus: 2;", "E0204", "';' after the value of platform")]
    [InlineData("local-resources: [\"CPU=2\"] platform: linux-amd64;", "E0204", "';' after the list of local-resources")]
    [InlineData("working-set: [\"src\"] platform: linux-amd64;", "E0204", "';' after the list of working-set")]
    [InlineData("dotnet-settings: [] platform: linux-amd64;", "E0204", "';' after the list of dotnet-settings")]
    [InlineData("local-resources: \"CPU=2\";", "E0206", "'[' to open the list of local-resources")]
    [InlineData("local-resources: [ \"CPU=2\"", "E0213", "the list of local-resources, opened at line 1")]
    [InlineData("local-resources: [ CPU ]", "E0213", "the list of local-resources, opened at line 1")]
    [InlineData("local-resources: [ \"CPU=many\" ]", "E0213", "CPU")]
    [InlineData("working-set: [ \"src\"", "E0213", "the list of working-set, opened at line 1")]
    [InlineData("working-set: [ 5 ]", "E0213", "the list of working-set, opened at line 1")]
    [InlineData("working-set: [ \"../outside\" ]", "E0213", "outside")]
    [InlineData("dotnet-settings: [", "E0213", "the list of dotnet-settings, opened at line 1")]
    [InlineData("dotnet-settings: [ x ]", "E0213", "the list of dotnet-settings, opened at line 1")]
    [InlineData("microvm-network: maybe;", "E0207", "expected true or false")]
    [InlineData("working-set-strict: \"true\";", "E0207", "expected true or false")]
    [InlineData("microvm-cpus: \"two\";", "E0208", "the only string here is \"auto\"")]
    [InlineData("microvm-cpus: 02;", "E0209", "a number of processors")]
    [InlineData("microvm-memory: 1234567890;", "E0209", "a number of MiB")]
    [InlineData("microvm-memory: lots;", "E0209", "a number of MiB")]
    [InlineData("microvm-memory: 255;", "E0210", "255 is outside 256 to 1048576 MiB")]
    [InlineData("microvm-cpus: 257;", "E0210", "257 is outside 1 to 256 processors")]
    [InlineData("trash-max-age: soon;", "E0210", "'soon' is not a whole number of days")]
    [InlineData("platform: nowhere;", "E0211", "'nowhere' is not a platform")]
    [InlineData("platform: \"linux-amd64\";", "E0211", "is not a platform")]
    [InlineData("message-language: xx;", "E0206", "'xx' is not a supported message language")]
    [InlineData("colour: true;", "E0201", "'colour' is not an option")]
    [InlineData("microvm-cpus: 2; microvm-cpus: 3;", "E0202", "'microvm-cpus' is set twice")]
    [InlineData("microvm-cpus:", "E0203", "expected a value for microvm-cpus")]
    [InlineData("microvm-network:", "E0203", "expected a value for microvm-network")]
    [InlineData("local-resources: [\"CPU=2\"] x", "E0204", "';' after the list of local-resources")]
    [InlineData("local-resources:", "E0206", "'[' to open the list of local-resources")]
    public void AWrongFileIsRefusedWithItsCodeAndPlace(string text, string code, string message)
    {
        var error = Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Parse(text, "tazel_options.txt"));
        Assert.NotNull(error.Diagnostic);
        Assert.Equal(code, error.Diagnostic.Code);
        Assert.Contains(message, error.Diagnostic.Message, StringComparison.Ordinal);
        Assert.StartsWith("tazel_options.txt:1:", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("platform: linux-amd46;", "did you mean linux-amd64?")]
    [InlineData("platform: nowhere;", "the platforms are ")]
    [InlineData("message-language: de-d;", "did you mean de-de?")]
    [InlineData("message-language: xx;", "supported values are ")]
    [InlineData("colour: true;", "the options are ")]
    [InlineData("microvm-cpu: 2;", "did you mean microvm-cpus?")]
    public void TheHelpSaysWhatWasMeant(string text, string help)
    {
        var error = Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Parse(text, "tazel_options.txt"));
        Assert.Contains(help, error.Diagnostic!.Help, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheListsAndTheLastValueNeedNoSemicolon()
    {
        Assert.Equal(["CPU"], TazelOptionsFile.Parse("local-resources: [\"CPU=2\"]", "o").LocalResources.Select(limit => limit.Name));
        Assert.Equal(["src", "auto"], TazelOptionsFile.Parse("working-set: [\"src\" 'auto']", "o").WorkingSet);
        Assert.Single(TazelOptionsFile.Parse("dotnet-settings: [`GCHeapHardLimit=512M`]", "o").DotnetSettings);
        Assert.Same(Platform.LinuxAarch64, TazelOptionsFile.Parse("platform: linux-aarch64", "o").Platform);

        var ended = TazelOptionsFile.Parse(
            "local-resources: [\"CPU=2\"]; working-set: [\"src\"]; dotnet-settings: []; microvm-cpus: \"auto\"; message-language: de-de;", "o");
        Assert.Equal(["src"], ended.WorkingSet);
        Assert.Empty(ended.DotnetSettings);
        Assert.Equal(MessageLanguage.DeDe, ended.MessageLanguage);
    }
}
