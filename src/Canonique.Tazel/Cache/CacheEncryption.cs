// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Canonique.Tazel.Cache;

/// <summary>
/// A key that encrypts the results of a remote cache, written as <c>ml-kem-768:base64</c>: the 1184-byte encapsulation
/// key of ML-KEM-768 (FIPS 203) as the <c>EncryptionKey</c> of the writers, or its 64-byte seed as the
/// <c>DecryptionKey</c> of the readers.
/// </summary>
/// <remarks>
/// <para>
/// Each result gets its own secret. The writer encapsulates a fresh ML-KEM-768 secret to the EncryptionKey, and derives
/// an AES-256 key from it with HKDF-SHA-256, bound to the action's key. Only the encapsulation goes into the result,
/// in a record named <see cref="RemoteActions.Encryption"/>.
/// </para>
/// <para>
/// Each file of the result is sealed with AES-256-GCM in chunks of <see cref="ChunkLength"/> bytes. The nonce of a chunk
/// is the file's index in the result and the chunk's index. Its additional data is the file's path and whether it is
/// the last chunk, so chunks cannot be reordered, moved between files or cut off at the end.
/// </para>
/// <para>
/// What stays visible to the cache: the paths of the files and their exact sizes. Their content, and the inputs
/// the action found by itself, do not. The signature, when there is one, covers the encapsulation and the sealed files.
/// </para>
/// </remarks>
internal sealed class CacheEncryptionKey
{
    /// <summary>The name of the algorithm as keys and records write it.</summary>
    public const string Name = "ml-kem-768";

    /// <summary>The scheme as a result's encryption record names it.</summary>
    public const string Scheme = "ml-kem-768+aes-256-gcm";

    /// <summary>The length of the plain text in a chunk; the last chunk of a file may be shorter, even empty.</summary>
    public const int ChunkLength = 64 * 1024;

    /// <summary>The length of an AES-GCM tag, after each chunk.</summary>
    public const int TagLength = 16;

    private const int EncapsulationKeyLength = 1184;
    private const int SeedLength = 64;

    private CacheEncryptionKey(byte[] bytes, bool isDecryption)
    {
        Bytes = bytes;
        IsDecryption = isDecryption;
    }

    /// <summary>Whether this is a DecryptionKey (the seed), rather than an EncryptionKey.</summary>
    public bool IsDecryption { get; }

    private byte[] Bytes { get; }

    /// <summary>Names the pair: 32 hexadecimal digits of the SHA-256 of its EncryptionKey, which is no secret.</summary>
    public string PairId => _pairId ??= Driver.Digests.Sha256(
        IsDecryption ? MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, Bytes).GetPublicKeyEncoded() : Bytes)[..32];

    private string? _pairId;

    /// <summary>A new pair, as text: the EncryptionKey for the writers and the DecryptionKey for the readers.</summary>
    public static (string EncryptionKey, string DecryptionKey) Generate()
    {
        var generator = new MLKemKeyPairGenerator();
        generator.Init(new MLKemKeyGenerationParameters(new SecureRandom(), MLKemParameters.ml_kem_768));
        var pair = generator.GenerateKeyPair();
        return ($"{Name}:{Convert.ToBase64String(((MLKemPublicKeyParameters)pair.Public).GetEncoded())}",
            $"{Name}:{Convert.ToBase64String(((MLKemPrivateKeyParameters)pair.Private).GetSeed())}");
    }

    /// <summary>Reads an EncryptionKey; <paramref name="what"/> names it in an error.</summary>
    public static CacheEncryptionKey ParseEncryption(string text, string what) => Parse(text, what, isDecryption: false);

    /// <summary>Reads a DecryptionKey; <paramref name="what"/> names it in an error.</summary>
    public static CacheEncryptionKey ParseDecryption(string text, string what) => Parse(text, what, isDecryption: true);

    /// <summary>
    /// A fresh secret for one result: the encapsulation to store with it, and the AES-256 key of
    /// <paramref name="actionKey"/>. This must be an EncryptionKey.
    /// </summary>
    public (byte[] Encapsulation, byte[] Key) Encapsulate(string actionKey)
    {
        if (IsDecryption)
        {
            throw new InvalidOperationException("a DecryptionKey does not encrypt");
        }

        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        encapsulator.Init(new ParametersWithRandom(
            MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, Bytes), new SecureRandom()));
        var encapsulation = new byte[encapsulator.EncapsulationLength];
        var secret = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(encapsulation, 0, encapsulation.Length, secret, 0, secret.Length);
        return (encapsulation, Derive(secret, actionKey));
    }

    /// <summary>
    /// The AES-256 key of <paramref name="actionKey"/> from the <paramref name="encapsulation"/> stored with its result;
    /// null when the encapsulation does not have the length of one. This must be a DecryptionKey.
    /// </summary>
    public byte[]? Decapsulate(byte[] encapsulation, string actionKey)
    {
        ArgumentNullException.ThrowIfNull(encapsulation);
        if (!IsDecryption)
        {
            throw new InvalidOperationException("an EncryptionKey does not decrypt");
        }

        var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
        decapsulator.Init(MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, Bytes));
        if (encapsulation.Length != decapsulator.EncapsulationLength)
        {
            return null;
        }

        // ML-KEM never fails here: a wrong encapsulation gives another secret, and AES-GCM refuses what it opens.
        var secret = new byte[decapsulator.SecretLength];
        decapsulator.Decapsulate(encapsulation, 0, encapsulation.Length, secret, 0, secret.Length);
        return Derive(secret, actionKey);
    }

    /// <summary>The length of <paramref name="plainLength"/> bytes once sealed.</summary>
    public static long SealedLength(long plainLength) => plainLength + (Chunks(plainLength) * TagLength);

    /// <summary>Seals <paramref name="source"/> into <paramref name="destination"/> as file <paramref name="index"/> of a result.</summary>
    public static async Task SealAsync(byte[] key, int index, string path, Stream source, Stream destination, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        using var aes = new AesGcm(key, TagLength);
        var plain = new byte[ChunkLength];
        var next = new byte[ChunkLength];
        var sealedChunk = new byte[ChunkLength + TagLength];
        var length = await FillAsync(source, plain, cancel).ConfigureAwait(false);
        var last = false;
        long chunk = 0;
        while (!last)
        {
            // A chunk is the last when nothing follows it, so a file of a whole number of chunks needs one read ahead.
            var nextLength = length == ChunkLength ? await FillAsync(source, next, cancel).ConfigureAwait(false) : 0;
            last = nextLength == 0;
            aes.Encrypt(Nonce(index, chunk), plain.AsSpan(0, length), sealedChunk.AsSpan(0, length),
                sealedChunk.AsSpan(length, TagLength), AdditionalData(path, last));
            await destination.WriteAsync(sealedChunk.AsMemory(0, length + TagLength), cancel).ConfigureAwait(false);
            (plain, next, length) = (next, plain, nextLength);
            chunk++;
        }
    }

    /// <summary>
    /// Opens <paramref name="source"/>, sealed as file <paramref name="index"/> of a result, into
    /// <paramref name="destination"/>; false when it was not sealed with this key, for this file, or whole.
    /// </summary>
    public static async Task<bool> OpenAsync(byte[] key, int index, string path, Stream source, Stream destination, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        using var aes = new AesGcm(key, TagLength);
        var sealedChunk = new byte[ChunkLength + TagLength];
        var next = new byte[ChunkLength + TagLength];
        var plain = new byte[ChunkLength];
        var length = await FillAsync(source, sealedChunk, cancel).ConfigureAwait(false);
        var last = false;
        long chunk = 0;
        while (!last)
        {
            if (length < TagLength)
            {
                return false;
            }

            var nextLength = length == sealedChunk.Length ? await FillAsync(source, next, cancel).ConfigureAwait(false) : 0;
            last = nextLength == 0;
            var plainLength = length - TagLength;
            try
            {
                aes.Decrypt(Nonce(index, chunk), sealedChunk.AsSpan(0, plainLength), sealedChunk.AsSpan(plainLength, TagLength),
                    plain.AsSpan(0, plainLength), AdditionalData(path, last));
            }
            catch (AuthenticationTagMismatchException)
            {
                return false;
            }

            await destination.WriteAsync(plain.AsMemory(0, plainLength), cancel).ConfigureAwait(false);
            (sealedChunk, next, length) = (next, sealedChunk, nextLength);
            chunk++;
        }

        return true;
    }

    private static long Chunks(long plainLength) => plainLength == 0 ? 1 : ((plainLength - 1) / ChunkLength) + 1;

    private static byte[] Derive(byte[] secret, string actionKey) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, salt: [],
            info: Encoding.UTF8.GetBytes($"tazel cache encryption 1\n{actionKey}\n"));

    private static byte[] Nonce(int index, long chunk)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(nonce, index);
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), chunk);
        return nonce;
    }

    private static byte[] AdditionalData(string path, bool last) =>
        Encoding.UTF8.GetBytes($"tazel sealed file 1\0{path}\0{(last ? "last" : "more")}");

    /// <summary>Reads until <paramref name="buffer"/> is full or the stream ends; the number of bytes read.</summary>
    private static async Task<int> FillAsync(Stream source, byte[] buffer, CancellationToken cancel)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = await source.ReadAsync(buffer.AsMemory(filled), cancel).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        return filled;
    }

    private static CacheEncryptionKey Parse(string text, string what, bool isDecryption)
    {
        ArgumentNullException.ThrowIfNull(text);
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || text[..colon] != Name)
        {
            throw new FormatException($"{what} does not start with {Name}:");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text[(colon + 1)..].Trim());
        }
        catch (FormatException ex)
        {
            throw new FormatException($"{what} is not base64 after {Name}:", ex);
        }

        if (bytes.Length != (isDecryption ? SeedLength : EncapsulationKeyLength))
        {
            throw new FormatException($"{what} is not {(isDecryption ? "a DecryptionKey" : "an EncryptionKey")} of {Name}");
        }

        return new CacheEncryptionKey(bytes, isDecryption);
    }
}
