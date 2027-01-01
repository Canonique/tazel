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
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class CacheEncryptionTests
{
    private static void SkipWithoutCompiler()
    {
        Assert.SkipWhen(Host.Which("clang") is null && Host.Which("gcc") is null, "no C compiler on PATH");
        Assert.SkipWhen(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INCLUDE") is null,
            "no MSVC environment (INCLUDE) for the headers of clang on Windows");
    }

    /// <summary>A module that uses the cache at <paramref name="url"/>, with the sealing keys given.</summary>
    private static TemporaryModule Module(string url, bool write, string? encryptionKey, string? decryptionKey)
    {
        static string Text(string? value) => value is null ? "null" : $"\"{value}\"";
        return new TemporaryModule()
            .Write("MODULE.csx", $$"""
                using Canonique.Tazel.Dsl.Module.Prelude;
                module = Module.Define(new() { Group = "com.example", Name = "sample", Version = "0.1.0" });
                cache = Cache.Define(new() {
                    Remote = Remote.From("{{url}}", new() {
                        Read = true, Write = {{(write ? "true" : "false")}},
                        EncryptionKey = {{Text(encryptionKey)}}, DecryptionKey = {{Text(decryptionKey)}}
                    })
                });
                """)
            .Write("BUILD.csx", "using Canonique.Tazel.Dsl.Build.Prelude;\nCC.Executable(\"app\", new() { Sources = [\"main.c\"] });\n")
            .Write("main.c", "int main(void) { return 0; }\n");
    }

    private static (CacheEncryptionKey Encryption, CacheEncryptionKey Decryption) Pair()
    {
        var (encryption, decryption) = CacheEncryptionKey.Generate();
        return (CacheEncryptionKey.ParseEncryption(encryption, "the EncryptionKey"),
            CacheEncryptionKey.ParseDecryption(decryption, "the DecryptionKey"));
    }

    private static async Task<byte[]> SealAsync(byte[] key, int index, string path, byte[] plain)
    {
        using var sealedStream = new MemoryStream();
        await CacheEncryptionKey.SealAsync(key, index, path, new MemoryStream(plain), sealedStream, TestContext.Current.CancellationToken);
        return sealedStream.ToArray();
    }

    private static async Task<byte[]?> OpenAsync(byte[] key, int index, string path, byte[] sealedBytes)
    {
        using var opened = new MemoryStream();
        return await CacheEncryptionKey.OpenAsync(key, index, path, new MemoryStream(sealedBytes), opened,
            TestContext.Current.CancellationToken) ? opened.ToArray() : null;
    }

    [Fact]
    public void TheDecryptionKeyFindsTheSecretOfEachResultAndNoOtherKeyDoes()
    {
        var (encryption, decryption) = Pair();
        var (encapsulation, key) = encryption.Encapsulate("action-1");
        Assert.Equal(32, key.Length);
        Assert.Equal(key, decryption.Decapsulate(encapsulation, "action-1"));
        // The secret is bound to the action: the same encapsulation under another action's key opens nothing.
        Assert.NotEqual(key, decryption.Decapsulate(encapsulation, "action-2"));
        // Each result gets a secret of its own.
        Assert.NotEqual(key, encryption.Encapsulate("action-1").Key);
        Assert.NotEqual(key, Pair().Decryption.Decapsulate(encapsulation, "action-1"));
        Assert.Null(decryption.Decapsulate(encapsulation[..^1], "action-1"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(CacheEncryptionKey.ChunkLength - 1)]
    [InlineData(CacheEncryptionKey.ChunkLength)]
    [InlineData((2 * CacheEncryptionKey.ChunkLength) + 7)]
    public async Task AFileComesBackAsItWasAndHasTheLengthSaid(int length)
    {
        var key = Pair().Encryption.Encapsulate("action").Key;
        var plain = new byte[length];
        new Random(length).NextBytes(plain);
        var sealedBytes = await SealAsync(key, 3, "out/app", plain);
        Assert.Equal(CacheEncryptionKey.SealedLength(length), sealedBytes.Length);
        Assert.Equal(plain, await OpenAsync(key, 3, "out/app", sealedBytes));
    }

    [Fact]
    public async Task ASealedFileOpensOnlyWholeUnchangedWithItsKeyAsItsFile()
    {
        var key = Pair().Encryption.Encapsulate("action").Key;
        var plain = new byte[(2 * CacheEncryptionKey.ChunkLength) + 100];
        new Random(1).NextBytes(plain);
        var sealedBytes = await SealAsync(key, 0, "out/app", plain);
        var chunk = CacheEncryptionKey.ChunkLength + CacheEncryptionKey.TagLength;

        var flipped = (byte[])sealedBytes.Clone();
        flipped[10] ^= 1;
        Assert.Null(await OpenAsync(key, 0, "out/app", flipped));
        Assert.Null(await OpenAsync(Pair().Encryption.Encapsulate("action").Key, 0, "out/app", sealedBytes));
        // Another file of the result, by its index or its path.
        Assert.Null(await OpenAsync(key, 1, "out/app", sealedBytes));
        Assert.Null(await OpenAsync(key, 0, "out/lib", sealedBytes));
        // Cut after a whole chunk, or with the chunks swapped.
        Assert.Null(await OpenAsync(key, 0, "out/app", sealedBytes[..chunk]));
        Assert.Null(await OpenAsync(key, 0, "out/app", sealedBytes[..(2 * chunk)]));
        Assert.Null(await OpenAsync(key, 0, "out/app", [.. sealedBytes[chunk..(2 * chunk)], .. sealedBytes[..chunk], .. sealedBytes[(2 * chunk)..]]));
        Assert.Null(await OpenAsync(key, 0, "out/app", []));
        Assert.Null(await OpenAsync(key, 0, "out/app", [.. sealedBytes, 0]));
    }

    [Theory]
    [InlineData("AAAA", "does not start with ml-kem-768:")]
    [InlineData("ml-kem-768:not base64!", "is not base64")]
    [InlineData("ml-kem-768:AAAA", "is not")]
    public void AKeyThatIsNotOfMlKem768IsRefused(string text, string said)
    {
        Assert.Contains(said, Assert.Throws<FormatException>(() => CacheEncryptionKey.ParseEncryption(text, "the EncryptionKey")).Message,
            StringComparison.Ordinal);
        Assert.Contains(said, Assert.Throws<FormatException>(() => CacheEncryptionKey.ParseDecryption(text, "the DecryptionKey")).Message,
            StringComparison.Ordinal);
        var (encryption, decryption) = CacheEncryptionKey.Generate();
        Assert.Throws<FormatException>(() => CacheEncryptionKey.ParseEncryption(decryption, "the EncryptionKey"));
        Assert.Throws<FormatException>(() => CacheEncryptionKey.ParseDecryption(encryption, "the DecryptionKey"));
    }

    [Fact]
    public void KeygenMakesAnEncryptionPairWithMlKem768()
    {
        var command = Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen", "--algorithm", "ml-kem-768"]));
        Assert.True(command.Encryption);
        Assert.False(Assert.IsType<CacheKeygenCommand>(CommandLine.Parse(["cache", "keygen"])).Encryption);
    }

    [Fact]
    public async Task OnlyTheHoldersOfTheDecryptionKeyTakeSealedResultsAndTheCacheSeesNoContent()
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        var (encryptionKey, decryptionKey) = CacheEncryptionKey.Generate();
        using (var writer = Module(server.Address, write: true, encryptionKey, decryptionKey: null))
        {
            var (status, output) = await writer.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
        }

        // Every result carries its encryption record, and no stored content is the list of discovered inputs in the clear.
        Assert.All(server.Actions.Values, bytes =>
            Assert.Contains(ActionResultMessage.Decode(bytes)!, file => file.Path == RemoteActions.Encryption));
        Assert.DoesNotContain(server.Content.Values, bytes => Encoding.UTF8.GetString(bytes).Contains("main.c", StringComparison.Ordinal) &&
            !Encoding.UTF8.GetString(bytes).StartsWith("tazel encryption", StringComparison.Ordinal));

        using (var reader = Module(server.Address, write: false, encryptionKey: null, decryptionKey))
        {
            var (status, output) = await reader.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
            Assert.Contains("main.c (remote cache)", output, StringComparison.Ordinal);
        }

        foreach (var key in new[] { null, CacheEncryptionKey.Generate().DecryptionKey })
        {
            using var stranger = Module(server.Address, write: false, encryptionKey: null, key);
            var (status, output) = await stranger.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
            Assert.DoesNotContain("(remote cache)", output, StringComparison.Ordinal);
            Assert.True(output.Split("\n").Count(line => line.Contains("they are not taken", StringComparison.Ordinal)) == 1, output);
        }
    }

    [Fact]
    public async Task AReaderWithSeveralDecryptionKeysOpensWhatIsSealedForOneOfThem()
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        var (encryptionKey, decryptionKey) = CacheEncryptionKey.Generate();
        var other = CacheEncryptionKey.Generate().DecryptionKey;
        using (var writer = Module(server.Address, write: true, encryptionKey, decryptionKey: null))
        {
            Assert.Equal(0, (await writer.TazelAsync(".", "build", "//:app")).Status);
        }

        using var reader = Module(server.Address, write: false, encryptionKey: null, decryptionKey: null);
        var file = Path.Combine(reader.Root, "MODULE.csx");
        var text = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
        reader.Write("MODULE.csx", text.Replace("DecryptionKey = null", $"DecryptionKey = [\"{other}\", \"{decryptionKey}\"]", StringComparison.Ordinal));
        var (status, output) = await reader.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.Contains("main.c (remote cache)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void BothHalvesOfAPairNameIt()
    {
        var (encryption, decryption) = Pair();
        Assert.Equal(encryption.PairId, decryption.PairId);
        Assert.NotEqual(encryption.PairId, Pair().Encryption.PairId);
    }

    [Fact]
    public async Task AReaderWithADecryptionKeyTakesNoPlainResult()
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        using (var writer = Module(server.Address, write: true, encryptionKey: null, decryptionKey: null))
        {
            Assert.Equal(0, (await writer.TazelAsync(".", "build", "//:app")).Status);
        }

        using var reader = Module(server.Address, write: false, encryptionKey: null, CacheEncryptionKey.Generate().DecryptionKey);
        var (status, output) = await reader.TazelAsync(".", "build", "//:app");
        Assert.True(status == 0, output);
        Assert.DoesNotContain("(remote cache)", output, StringComparison.Ordinal);
        Assert.Contains("not sealed for the DecryptionKey", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a record of another version")]
    [InlineData("a record with another line")]
    [InlineData("an encapsulation that is not base64")]
    [InlineData("an encapsulation cut short")]
    [InlineData("a sealed output changed")]
    [InlineData("a sealed input list changed")]
    [InlineData("an input list that is gone")]
    [InlineData("an output of another size")]
    public async Task ASealedResultThatIsDamagedIsBuiltHereInstead(string damage)
    {
        SkipWithoutCompiler();
        using var server = new FakeRemoteCache();
        var (encryptionKey, decryptionKey) = CacheEncryptionKey.Generate();
        using (var writer = Module(server.Address, write: true, encryptionKey, decryptionKey: null))
        {
            var (status, output) = await writer.TazelAsync(".", "build", "//:app");
            Assert.True(status == 0, output);
        }

        foreach (var (key, stored) in server.Actions.ToArray())
        {
            var files = ActionResultMessage.Decode(stored)!.ToList();
            var at = files.FindIndex(file => damage switch
            {
                "a sealed output changed" or "an output of another size" =>
                    file.Path is not (RemoteActions.Encryption or RemoteActions.DiscoveredInputs or RemoteActions.Signature),
                "a sealed input list changed" or "an input list that is gone" => file.Path == RemoteActions.DiscoveredInputs,
                _ => file.Path == RemoteActions.Encryption,
            });
            if (at < 0)
            {
                continue;
            }

            if (damage == "an input list that is gone")
            {
                server.Content.TryRemove(files[at].Hash, out _);
            }
            else if (damage == "an output of another size")
            {
                files[at] = files[at] with { Size = files[at].Size + 1 };
            }
            else
            {
                var bytes = server.Content[files[at].Hash].ToArray();
                if (damage.StartsWith("a sealed", StringComparison.Ordinal))
                {
                    bytes[^1] ^= 1;
                }
                else
                {
                    var record = Encoding.UTF8.GetString(bytes).Split('\n');
                    bytes = Encoding.UTF8.GetBytes(damage switch
                    {
                        "a record of another version" => string.Join('\n', ["tazel encryption 1", .. record[1..]]),
                        "a record with another line" => string.Join('\n', [record[0], record[1], record[2], "salt " + record[3]]),
                        "an encapsulation that is not base64" => string.Join('\n', [record[0], record[1], record[2], "encapsulation !!!!"]),
                        _ => string.Join('\n', [record[0], record[1], record[2], "encapsulation AAAA"]),
                    });
                }

                var hash = Digests.Sha256(bytes);
                server.Content[hash] = bytes;
                files[at] = files[at] with { Hash = hash, Size = bytes.Length };
            }

            server.Actions[key] = ActionResultMessage.Encode(files);
        }

        using var reader = Module(server.Address, write: false, encryptionKey: null, decryptionKey);
        var (read, said) = await reader.TazelAsync(".", "build", "//:app");

        Assert.True(read == 0, said);
        // The reader compiles for itself; a damaged result never becomes its object file.
        Assert.DoesNotContain("main.c (remote cache)", said, StringComparison.Ordinal);
    }
}
