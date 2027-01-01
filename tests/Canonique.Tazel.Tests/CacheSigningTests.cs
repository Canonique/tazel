// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Canonique.Tazel.Cache;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.PluginHost;
using Xunit;
using KeyList = Canonique.Tazel.Dsl.Module.Prelude.KeyList;
using RemoteSettings = Canonique.Tazel.Dsl.Module.Prelude.RemoteSettings;

namespace Canonique.Tazel.Tests;

public sealed class CacheSigningTests
{
    private static void SkipWithoutCompiler()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null, "no C compiler on PATH");
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null,
            "no MSVC environment (INCLUDE) for the headers of clang on Windows");
    }

    /// <summary>A module that uses the cache at <paramref name="url"/>, with the keys given.</summary>
    private static TemporaryModule Module(string url, bool write, string? publicKey, string? signingKey)
    {
        static string Text(string? value) => value is null ? "null" : $"\"{value}\"";
        return new TemporaryModule()
            .Write("MODULE.csx", $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "com.example", Name = "sample", Version = "0.1.0" });
                cache = Cache.Define(new() {
                    Remote = Remote.From("{{url}}", new() {
                        Read = true, Write = {{(write ? "true" : "false")}},
                        PublicKey = {{Text(publicKey)}}, SigningKey = {{Text(signingKey)}}
                    })
                });
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.Executable(\"app\", new() { Sources = [\"main.c\"] });\n")
            .Write("main.c", "int main(void) { return 0; }\n");
    }

    [Theory]
    [InlineData("ed25519")]
    [InlineData("ml-dsa-65")]
    [InlineData("ed25519+ml-dsa-65")]
    [InlineData("ml-dsa-87")]
    [InlineData("ecdsa-p384")]
    public void EachAlgorithmSignsAndChecks(string name)
    {
        var algorithm = CacheKey.AlgorithmNamed(name)!.Value;
        var (publicText, signingText) = CacheKey.Generate(algorithm);
        Assert.StartsWith(name + ":", publicText, StringComparison.Ordinal);
        Assert.StartsWith(name + ":", signingText, StringComparison.Ordinal);

        var publicKey = CacheKey.ParsePublic(publicText, "the key");
        var signingKey = CacheKey.ParseSigning(signingText, "the key");
        var message = Encoding.UTF8.GetBytes("tazel signed result 1\nkey\n");
        var signature = signingKey.Sign(message);

        Assert.True(publicKey.Verify(message, signature));
        Assert.False(publicKey.Verify([.. message, 0x0A], signature));
        signature[^1] ^= 0x01;
        Assert.False(publicKey.Verify(message, signature));
        var other = CacheKey.ParsePublic(CacheKey.Generate(algorithm).PublicKey, "the other key");
        Assert.False(other.Verify(message, signingKey.Sign(message)));
    }

    [Fact]
    public void AHybridSignatureNeedsBothHalvesAndNeitherHalfStandsAlone()
    {
        var (publicText, signingText) = CacheKey.Generate(SigningAlgorithm.Ed25519MlDsa65);
        var publicKey = CacheKey.ParsePublic(publicText, "the key");
        var message = Encoding.UTF8.GetBytes("tazel signed result 1\nkey\n");
        var signature = CacheKey.ParseSigning(signingText, "the key").Sign(message);
        Assert.True(publicKey.Verify(message, signature));

        // A broken Ed25519 half, or a broken ML-DSA-65 half, is not taken.
        var classicalBroken = (byte[])signature.Clone();
        classicalBroken[0] ^= 0x01;
        Assert.False(publicKey.Verify(message, classicalBroken));
        var postQuantumBroken = (byte[])signature.Clone();
        postQuantumBroken[64] ^= 0x01;
        Assert.False(publicKey.Verify(message, postQuantumBroken));
        Assert.False(publicKey.Verify(message, signature[..64]));
        Assert.False(publicKey.Verify(message, []));

        // Each half signs the message after the label: the Ed25519 half alone is no signature of the message.
        var halves = Convert.FromBase64String(publicText["ed25519+ml-dsa-65:".Length..]);
        var classical = CacheKey.ParsePublic("ed25519:" + Convert.ToBase64String(halves[..32]), "the Ed25519 half");
        Assert.False(classical.Verify(message, signature[..64]));
        Assert.True(classical.Verify([.. CacheKey.HybridLabel, .. message], signature[..64]));
    }

    [Theory]
    [InlineData("AAAA", "does not start with")]
    [InlineData("ed448:AAAA", "does not start with")]
    [InlineData("ed25519:not base64!", "is not base64")]
    [InlineData("ed25519:AAAA", "is not a public key of ed25519")]
    [InlineData("ml-dsa-65:AAAA", "is not a public key of ml-dsa-65")]
    [InlineData("ed25519+ml-dsa-65:AAAA", "is not a public key of ed25519+ml-dsa-65")]
    [InlineData("ml-dsa-87:AAAA", "is not a public key of ml-dsa-87")]
    [InlineData("ecdsa-p384:AAAA", "is not a public key of ecdsa-p384")]
    [InlineData("ecdsa-p256:AAAA", "is an ecdsa-p256 key, which Tazel does not take")]
    [InlineData("rsa-4096:AAAA", "is an rsa-4096 key, which Tazel no longer takes")]
    public void AKeyThatDoesNotSayItsAlgorithmOrHasTheWrongSizeIsRefused(string text, string said)
    {
        var error = Assert.Throws<FormatException>(() => CacheKey.ParsePublic(text, "the PublicKey"));
        Assert.Contains(said, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KeygenTakesTheAlgorithmAndNothingElse()
    {
        Assert.Equal(SigningAlgorithm.Ed25519MlDsa65, Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen"])).Algorithm);
        Assert.Equal(SigningAlgorithm.MlDsa65,
            Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm=ml-dsa"])).Algorithm);
        Assert.Equal(SigningAlgorithm.MlDsa65,
            Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm=ml-dsa-65"])).Algorithm);
        Assert.Equal(SigningAlgorithm.Ed25519,
            Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm", "ed25519"])).Algorithm);
        Assert.Equal(SigningAlgorithm.Ed25519MlDsa65,
            Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm", "ed25519+ml-dsa-65"])).Algorithm);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["cache", "keygen", "--algorithm", "rsa-4096"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["cache"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["cache", "keygen", "--algorithm=dsa"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "--algorithm=ed25519"]));
    }

    [Fact]
    public async Task AKeyTazelCannotReadStopsTheBuildWithItsCode()
    {
        using var module = Module("https://cache.example.com", write: false, publicKey: "AAAA", signingKey: null);
        var (status, output) = await module.TazelAsync(".", "build", "//:app");
        Assert.Equal(1, status);
        Assert.Contains("error[E0505]", output, StringComparison.Ordinal);
        Assert.Contains($"does not start with {CacheKey.Names}", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("another version")]
    [InlineData("an algorithm Tazel does not know")]
    [InlineData("a signature that is not base64")]
    [InlineData("a record over 64 KiB")]
    [InlineData("the signature before the outputs")]
    public async Task AResultWhoseSignatureRecordIsDamagedIsBuiltHereInstead(string damage)
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        var (publicKey, signingKey) = CacheKey.Generate(SigningAlgorithm.Ed25519);
        using (var writer = Module(server.Address, write: true, publicKey, signingKey))
        {
            var (status, output) = await writer.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
        }

        foreach (var (key, stored) in server.Actions.ToArray())
        {
            var files = ActionResultMessage.Decode(stored)!.ToList();
            var signature = files[^1];
            if (damage == "the signature before the outputs")
            {
                files.RemoveAt(files.Count - 1);
                files.Insert(0, signature);
            }
            else
            {
                var record = Encoding.UTF8.GetString(server.Content[signature.Hash]).Split('\n');
                var bytes = Encoding.UTF8.GetBytes(damage switch
                {
                    "another version" => string.Join('\n', ["tazel signature 2", .. record[1..]]),
                    "an algorithm Tazel does not know" => string.Join('\n', [record[0], "algorithm rot13", .. record[2..]]),
                    "a signature that is not base64" => string.Join('\n', [record[0], record[1], "signature !!!!"]),
                    _ => string.Join('\n', record) + new string('\n', 64 * 1024),
                });
                var hash = Digests.Sha256(bytes);
                server.Content[hash] = bytes;
                files[^1] = signature with { Hash = hash, Size = bytes.Length };
            }

            server.Actions[key] = ActionResultMessage.Encode(files);
        }

        using var reader = Module(server.Address, write: false, publicKey, signingKey: null);
        var (read, said) = await reader.TazelAsync(".", "build", "//:app");

        Assert.True(read == 0, said);
        Assert.DoesNotContain("(remote cache)", said, StringComparison.Ordinal);
        Assert.Single(said.Split('\n'), line => line.Contains("not signed with the PublicKey", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyResultsSignedByTheTrustedKeyAreTaken()
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        var (publicKey, signingKey) = CacheKey.Generate(SigningAlgorithm.Ed25519);
        using (var writer = Module(server.Address, write: true, publicKey, signingKey))
        {
            var (status, output) = await writer.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
        }

        using (var reader = Module(server.Address, write: false, publicKey, signingKey: null))
        {
            var (status, output) = await reader.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
            Assert.Contains("main.c (remote cache)", output, StringComparison.Ordinal);
        }

        // Another key of the same algorithm, and a key of another algorithm: nothing is taken, and that is said once.
        foreach (var algorithm in new[] { SigningAlgorithm.Ed25519, SigningAlgorithm.MlDsa65, SigningAlgorithm.Ed25519MlDsa65 })
        {
            using var stranger = Module(server.Address, write: false, CacheKey.Generate(algorithm).PublicKey, signingKey: null);
            var (status, output) = await stranger.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
            Assert.DoesNotContain("(remote cache)", output, StringComparison.Ordinal);
            Assert.Single(output.Split('\n'), line => line.Contains("not signed with the PublicKey", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task WhileOneKeyTakesThePlaceOfAnotherBothAreTaken()
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        // Another algorithm too, as when everybody goes over to one.
        var (oldKey, oldSigning) = CacheKey.Generate(SigningAlgorithm.Ed25519);
        var (newKey, newSigning) = CacheKey.Generate(SigningAlgorithm.Ed25519MlDsa65);
        async Task<string> BuildAsync(bool write, string keys, string signing, string body)
        {
            using var module = Module(server.Address, write, publicKey: null, signingKey: null);
            var file = Path.Combine(module.Root, "MODULE.csx");
            var text = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
            module.Write("MODULE.csx", text.Replace("PublicKey = null, SigningKey = null", $"PublicKey = {keys}, SigningKey = {signing}", StringComparison.Ordinal))
                .Write("main.c", body);
            var (status, output) = await module.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
            return output;
        }

        const string First = "int main(void) { return 0; }\n";
        const string Second = "int main(void) { return 0 * 2; }\n";
        await BuildAsync(write: true, $"\"{oldKey}\"", $"\"{oldSigning}\"", First);
        await BuildAsync(write: true, $"\"{newKey}\"", $"\"{newSigning}\"", Second);

        var both = $"[\"{newKey}\", \"{oldKey}\", System.Environment.GetEnvironmentVariable(\"NO_SUCH_VARIABLE\")]";
        Assert.Contains("main.c (remote cache)", await BuildAsync(write: false, both, "null", First), StringComparison.Ordinal);
        Assert.Contains("main.c (remote cache)", await BuildAsync(write: false, both, "null", Second), StringComparison.Ordinal);

        // The old one is gone, and with it what it signed.
        var after = await BuildAsync(write: false, $"[\"{newKey}\"]", "null", First);
        Assert.DoesNotContain("main.c (remote cache)", after, StringComparison.Ordinal);
        Assert.Contains("not signed with the PublicKey (ed25519+ml-dsa-65)", after, StringComparison.Ordinal);
    }

    [Fact]
    public void AListOfKeysHoldsWhatIsGivenAndCrossesToTheHostOfPlugins()
    {
        KeyList one = "a";
        KeyList none = (string?)null;
        KeyList several = ["a", null, "", "b"];
        Assert.Equal(["a"], one.Items);
        Assert.Empty(none);
        Assert.Equal(["a", "b"], several.Items);
        static KeyList KeysOf(RemoteSettings settings) => settings.PublicKey;
        Assert.Empty(KeysOf(new RemoteSettings { PublicKey = null, DecryptionKey = null }));

        var read = (RemoteSettings)DslValueCodec.Decode(
            DslValueCodec.Encode(new RemoteSettings { PublicKey = several, DecryptionKey = one }, typeof(RemoteSettings)), typeof(RemoteSettings))!;
        Assert.Equal(["a", "b"], read.PublicKey.Items);
        Assert.Equal(["a"], read.DecryptionKey.Items);
    }

    [Fact]
    public async Task AnUnsignedResultIsNotTakenByAReaderThatTrustsAKey()
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        using (var writer = Module(server.Address, write: true, publicKey: null, signingKey: null))
        {
            Assert.Equal(0, (await writer.TazelAsync(".", "build", "//:app")).Status);
        }

        Assert.DoesNotContain(server.Actions.Values, bytes =>
            ActionResultMessage.Decode(bytes)!.Any(file => file.Path == RemoteActions.Signature));
        using var reader = Module(server.Address, write: false, CacheKey.Generate(SigningAlgorithm.Ed25519MlDsa65).PublicKey, signingKey: null);
        var (status, output) = await reader.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.DoesNotContain("(remote cache)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WritingWithAPublicKeyAndNoSigningKeyIsSaid()
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        using var writer = Module(server.Address, write: true, CacheKey.Generate(SigningAlgorithm.Ed25519).PublicKey, signingKey: null);
        var (status, output) = await writer.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.Contains("without a SigningKey", output, StringComparison.Ordinal);
    }
}
