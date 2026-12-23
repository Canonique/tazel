// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Command lines tazel refuses before it does anything, and what it says about them.</summary>
public sealed class CommandLineErrorTests
{
    [Theory]
    [InlineData("options get platform --create", "--create is an option of tazel options update")]
    [InlineData("options update platform linux-amd64 --local", "tazel options update writes ./tazel_options.txt without a flag")]
    [InlineData("options updte platform x", "did you mean update?")]
    [InlineData("options what-is platform --local", "tazel options what-is reads no file, so it takes no layer")]
    [InlineData("ignore add", "tazel ignore add takes one pattern; quote a pattern with spaces")]
    [InlineData("ignore create-from a b", "tazel ignore create-from takes one path")]
    [InlineData("ignore valdate", "did you mean validate?")]
    [InlineData("tool launch", "tazel tool launch needs the name of a tool")]
    [InlineData("tool create-wrapper a b", "tazel tool create-wrapper takes one name")]
    [InlineData("tool lanch x", "did you mean launch?")]
    [InlineData("tool --output-dir d launch x", "-o and --output-dir are options of tazel tool create-wrapper")]
    [InlineData("cache frob", "tazel cache takes keygen")]
    [InlineData("machine-readable help", "tazel machine-readable takes one subcommand, cli")]
    [InlineData("machine-readable cli --format markdown", "tazel machine-readable cli takes --format proto or json, not 'markdown'")]
    [InlineData("plugins push a b", "tazel plugins push takes the path of one plugin archive (.tazel.tar.xz)")]
    [InlineData("plugins push a.tazel.tar.xz --reason r", "--allow-programs and --reason do not apply to tazel plugins push")]
    [InlineData("plugins yank com.example.p@1.0.0", "tazel plugins yank requires --reason <text>")]
    [InlineData("plugins unyank com.example.p@1.0.0 --reason r", "--reason belongs to tazel plugins yank")]
    [InlineData("plugins yank --reason r", "tazel plugins yank takes <group>.<name>@<version>")]
    [InlineData("plugins unyank com.example.p@1.0.0 --manifest m", "do not apply to tazel plugins unyank")]
    [InlineData("toolchain", "tazel toolchain takes list, which, doctor, fetch")]
    [InlineData("toolchain lst", "did you mean list?")]
    [InlineData("toolchain list x", "tazel toolchain list takes no 'x'")]
    [InlineData("toolchain doctor --platform linux-amd64", "--platform belongs to tazel toolchain which")]
    [InlineData("toolchain which --platform linux-amd64 --platform windows-x64", "tazel toolchain which takes one platform")]
    [InlineData("build --platform linux/amd64 //...", "did you mean linux-amd64?")]
    [InlineData("build --remote-retries=11 //...", "--remote-retries takes a number from 0 to 10, not '11'")]
    [InlineData("build --remote-max-connections=0 //...", "--remote-max-connections takes a number from 1 to 1024, not '0'")]
    [InlineData("build --remote-cache=ftp://h //...", "--remote-cache takes ")]
    [InlineData("build --remote-executor=s3://bucket //...", "--remote-executor takes ")]
    [InlineData("git", "tazel git takes add: tazel git add")]
    [InlineData("git ad", "tazel git add; did you mean add?")]
    [InlineData("custom-cmds check", "tazel custom-cmds takes validate")]
    [InlineData("envs", "tazel envs takes validate")]
    [InlineData("test --local-test-jobs=0 //...", "--local-test-jobs takes a number from 1 to 4096, not '0'")]
    [InlineData("build --mode=fast //...", "--mode takes debug, release, not 'fast'")]
    [InlineData("plugins yank com.example.p@1.0.0 --reason r --manifest m", "do not apply to tazel plugins yank")]
    [InlineData("plugins trusted --api https://portal.example", "--api, --reason, --manifest, and --sbom do not apply to tazel plugins trusted")]
    [InlineData("ignore delete a b", "tazel ignore delete takes one pattern")]
    [InlineData("dotnet daemon", "tazel dotnet daemon takes one action: start, restart, terminate or kill")]
    [InlineData("dotnet daemon stop", "tazel dotnet daemon has no 'stop'; did you mean terminate?")]
    [InlineData("dotnet daemon strt", "tazel dotnet daemon takes start, restart, terminate or kill; did you mean start?")]
    public void AWrongCommandLineSaysWhatItTakes(string line, string said)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(line.Split(' ')));

        Assert.Contains(said, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CPU", "many", "CPU takes a number of processors, host-cpus or host-cores")]
    [InlineData("CPU", "8+2", "CPU takes a number of processors")]
    [InlineData("CPU", "host-cpus+1", "CPU takes a number of processors")]
    [InlineData("CPU", "host-cpus-x", "CPU takes a number after -")]
    [InlineData("CPU", "host-ram", "CPU takes a number of processors")]
    [InlineData("Memory", "host-cpus", "Memory takes a size (with B, K, M, G or T after it if you like) or host-ram")]
    [InlineData("GPU", "host-cpus", "GPU takes a number, with -<number> or *<number> after it if you like")]
    [InlineData("CPU", "1*0", "CPU=1*0 comes to 0, and a resource needs at least 1")]
    [InlineData("GPU", "2*x", "GPU takes a number after *")]
    public void AResourceThatDoesNotComeToAnAmountSaysWhy(string name, string value, string said)
    {
        var host = new HostResources(8, 4, 16L << 30);

        var error = Assert.Throws<FormatException>(() => LocalResources.Evaluate(new LocalResource(name, value, "--local-resources"), host));

        Assert.StartsWith("--local-resources: ", error.Message, StringComparison.Ordinal);
        Assert.Contains(said, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACommandThatIsCanceledSaysItStoppedAndExits130()
    {
        using var module = new TemporaryModule()
            .Write("MODULE.csx", TemporaryModule.ModuleFile)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\n");
        using var output = new StringWriter();

        var status = await Program.RunAsync(["--color", "never", "build", "//..."], module.Root, output, new CancellationToken(canceled: true));

        Assert.Equal(130, status);
        Assert.Contains("stopped", output.ToString(), StringComparison.Ordinal);
    }
}
